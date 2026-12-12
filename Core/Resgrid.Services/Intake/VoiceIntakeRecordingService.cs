using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Intake
{
	/// <summary>
	/// Voice intake call recording on the Private Inbound Dispatch Number. A caller who accepts the recording notice authorizes a
	/// specific carrier leg. Callbacks and worker 80 reconcile each recording against the durable manifest and case retention controls.
	/// The legacy session still owns the primary attachment attempt while it is available.
	/// </summary>
	public class VoiceIntakeRecordingService : IVoiceIntakeRecordingService
	{
		/// <summary>The Web.Services route of the status callback (TwilioController.VoiceIntakeRecordingCallback, route api/Twilio/VoiceIntakeRecording).</summary>
		public const string StatusCallbackPath = "/api/Twilio/VoiceIntakeRecording";

		/// <summary>Minutes one attach attempt holds its lease; an attempt that died is taken over after this.</summary>
		public const int LeaseMinutes = 5;

		private const int BatchSize = 200;

		private readonly IVoiceIntakeSessionsRepository _sessions;
		private readonly IVoiceRecordingProvider _provider;
		private readonly ICallsService _calls;
		private readonly ICallAttachmentRepository _attachments;
		private readonly TimeProvider _clock;
		private readonly IHostedDispatchLegacyRecordingArchive _restrictedArchive;
		private readonly IVoiceCarrierRecordingRepository _manifest;
		private readonly IHostedCarrierRecordingRepository _hostedControl;
		private readonly IHostedCarrierRecordingService _hostedRecording;
		private readonly Lazy<IHostedDispatchVoiceIntakeService> _hostedVoice;

		public VoiceIntakeRecordingService(IVoiceIntakeSessionsRepository sessions, IVoiceRecordingProvider provider, ICallsService calls,
			ICallAttachmentRepository attachments, TimeProvider clock, IVoiceCarrierRecordingRepository manifest,
			IHostedDispatchLegacyRecordingArchive restrictedArchive, IHostedCarrierRecordingRepository hostedControl = null,
			IHostedCarrierRecordingService hostedRecording = null, Lazy<IHostedDispatchVoiceIntakeService> hostedVoice = null)
		{
			_sessions = sessions;
			_provider = provider;
			_calls = calls;
			_attachments = attachments;
			_clock = clock;
			_restrictedArchive = restrictedArchive;
			_manifest = manifest;
			_hostedControl = hostedControl;
			_hostedRecording = hostedRecording;
			_hostedVoice = hostedVoice;
		}

		/// <summary>
		/// Twilio's connection override on the callback URL: a 5xx answer (or a failed connection) makes Twilio send the callback again, so
		/// a recording nothing durable holds yet is never lost to one failed request. The fragment is never sent and never signed.
		/// </summary>
		public const string StatusCallbackRetryOverride = "rp=5xx,ct,rt";

		public static string StatusCallbackUrl() => $"{SystemBehaviorConfig.ResgridApiBaseUrl?.TrimEnd('/')}{StatusCallbackPath}#{StatusCallbackRetryOverride}";

		public async Task<bool> StartAsync(DepartmentPhoneNumber number, string providerCallId, CancellationToken cancellationToken = default)
		{
			var accountSid = NumberProviderConfig.TwilioAccountSid?.Trim();
			if (!VoiceIntakeRecording.IsEnabledFor(number) || !HostedDispatchVoiceIntakeService.Sid(providerCallId?.Trim(), "CA") ||
				!HostedDispatchVoiceIntakeService.Sid(accountSid, "AC"))
				return false;

			var callSid = providerCallId.Trim();
			try
			{
				var session = await _sessions.GetByProviderCallIdAsync(callSid);
				if (session == null || session.DepartmentId != number.DepartmentId || session.RecordingState != (int)VoiceIntakeRecordingStates.None)
					return false;

				// One start per call: a Twilio retry of the gate webhook (or a second press) finds the session Requested already.
				if (!await _sessions.TryBeginRecordingAsync(callSid, CancellationToken.None))
					return false;

				var leg = Leg(accountSid, session);
				if (!await _manifest.AuthorizeLegAsync(leg, CancellationToken.None))
					return false;

				string recordingSid;
				using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
				{
					wait.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(IntakeConfig.VoiceRecordingStartTimeoutSeconds, 1, 10)));
					try
					{
						recordingSid = await _provider.StartCallRecordingAsync(callSid, StatusCallbackUrl(), wait.Token);
					}
					catch (OperationCanceledException)
					{
						// Twilio is slow to answer, or the caller hung up: the session stays Requested. The status callback carries the CallSid, so a
						// recording that did start is still bound; one that never did is discarded by worker 80 after VoiceRecordingWaitMinutes.
						Framework.Logging.LogInfo($"[Voice Recording] CallSid={callSid}: the start was not confirmed in time; waiting for the status callback.");
						return true;
					}
				}

				if (!HostedDispatchVoiceIntakeService.Sid(recordingSid, "RE"))
				{
					await _sessions.TryDiscardUnconfirmedRecordingAsync(session.VoiceIntakeSessionId, CancellationToken.None);
					return false;
				}

				await _manifest.ObserveAsync(leg, recordingSid, VoiceCarrierRecordingState.Requested, null, null,
					session.StartedOn + WaitWindow(), CancellationToken.None);
				await _sessions.SetRecordingSidAsync(callSid, recordingSid, CancellationToken.None);
				return true;
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				// Fail open: the caller still leaves the request, unrecorded.
				Framework.Logging.LogException(ex, $"[Voice Recording] CallSid={callSid}: the recording could not be started.");
				return false;
			}
		}

		public async Task<VoiceRecordingOutcomes> HandleStatusAsync(VoiceRecordingStatus status, CancellationToken cancellationToken = default)
		{
			var accountSid = NumberProviderConfig.TwilioAccountSid?.Trim();
			var callSid = status?.CallSid?.Trim();
			var recordingSid = status?.RecordingSid?.Trim();
			if (!HostedDispatchVoiceIntakeService.Sid(accountSid, "AC") || !string.Equals(accountSid, status?.AccountSid?.Trim(), StringComparison.Ordinal) ||
				!HostedDispatchVoiceIntakeService.Sid(callSid, "CA") || !HostedDispatchVoiceIntakeService.Sid(recordingSid, "RE"))
				return VoiceRecordingOutcomes.Unknown;

			if (!string.IsNullOrWhiteSpace(status.Source) && !string.Equals(status.Source.Trim(), "StartCallRecordingAPI", StringComparison.Ordinal))
				return VoiceRecordingOutcomes.Unknown;

			var carrierStatus = status.Status?.Trim().ToLowerInvariant();
			if (carrierStatus is not ("completed" or "absent" or "failed" or "in-progress"))
				return VoiceRecordingOutcomes.Unknown;

			var now = _clock.GetUtcNow().UtcDateTime;
			var session = await _sessions.GetByProviderCallIdAsync(callSid);
			var leg = await _manifest.GetLegAsync(accountSid, callSid, cancellationToken);
			// Upgrade a pre-manifest recording only when a live session already proves the service requested it.
			if (leg == null && IsLegacyRecording(session, recordingSid))
				leg = await AuthorizeLegacyLegAsync(accountSid, session);
			if (leg == null)
				return VoiceRecordingOutcomes.Unknown;

			if (leg.HostedConsentRevision.HasValue)
			{
				if (!string.Equals(status.Track?.Trim(), "inbound", StringComparison.OrdinalIgnoreCase) ||
					!string.Equals(status.Source?.Trim(), "StartCallRecordingAPI", StringComparison.Ordinal) ||
					!await _hostedControl.SaveHostedCarrierStatusAsync(leg, recordingSid,
						carrierStatus is "completed" or "absent" ? now : null, CancellationToken.None))
					return VoiceRecordingOutcomes.Unknown;
			}
			else if (carrierStatus == "in-progress")
				return VoiceRecordingOutcomes.Unknown;

			var ready = carrierStatus is "completed" or "absent";
			var recording = await _manifest.ObserveAsync(leg, recordingSid,
				ready ? VoiceCarrierRecordingState.Available : VoiceCarrierRecordingState.Requested,
				status.StartedOnUtc, status.DurationSeconds is >= 0 ? status.DurationSeconds : null,
				ready ? now : session?.StartedOn + WaitWindow() ?? now + WaitWindow(), CancellationToken.None);
			if (recording == null)
				return VoiceRecordingOutcomes.Unknown;
			if (recording.CarrierDeletedOnUtc.HasValue || recording.State is VoiceCarrierRecordingState.Archived or VoiceCarrierRecordingState.Attached
				or VoiceCarrierRecordingState.MissingAtCarrier)
				return VoiceRecordingOutcomes.Duplicate;

			if (recording.HasAmbiguousCase || recording.CaseExpired)
				return VoiceRecordingOutcomes.Waiting;

			if (!leg.HostedConsentRevision.HasValue && session?.VoiceIntakeSessionId == leg.SessionId && session.DepartmentId == leg.DepartmentId && IsLegacyRecording(session, recordingSid))
			{
				var state = carrierStatus == "completed" ? VoiceIntakeRecordingStates.Completed : VoiceIntakeRecordingStates.Discarded;
				if (await _sessions.CompleteRecordingAsync(callSid, recordingSid, status.DurationSeconds, (int)state, CancellationToken.None))
				{
					if (state == VoiceIntakeRecordingStates.Discarded)
						return VoiceRecordingOutcomes.Discarded;
					var current = await _sessions.GetByProviderCallIdAsync(callSid);
					if (current != null)
						return await TryAttachAsync(current, recording, now, cancellationToken);
				}

				var latest = await _sessions.GetByProviderCallIdAsync(callSid);
				if (latest?.RecordingSid == recordingSid &&
					latest.RecordingState is (int)VoiceIntakeRecordingStates.Completed or (int)VoiceIntakeRecordingStates.Attached)
					return VoiceRecordingOutcomes.Duplicate;
			}

			// The manifest is already durable. Worker 80 can process late or additional recordings without delaying this callback.
			return VoiceRecordingOutcomes.Waiting;
		}

		public async Task<int> ProcessPendingAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var accountSid = NumberProviderConfig.TwilioAccountSid?.Trim();
			if (!HostedDispatchVoiceIntakeService.Sid(accountSid, "AC"))
				return 0;

			var purgeBefore = AbandonedBefore(nowUtc);
			var rows = await _sessions.GetRecordingWorkAsync(purgeBefore, IntakeConfig.VoiceRecordingDeleteCarrierCopy, BatchSize, cancellationToken);
			var changed = 0;

			foreach (var row in rows)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					var recording = await ObserveLegacyAsync(accountSid, row, nowUtc, cancellationToken);
					switch ((VoiceIntakeRecordingStates)row.RecordingState)
					{
						case VoiceIntakeRecordingStates.Requested:
							if (nowUtc - row.StartedOn < WaitWindow())
								break;

							if (string.IsNullOrWhiteSpace(row.RecordingSid))
							{
								// The start was never confirmed and no callback came: as far as anything shows, nothing was recorded. Only while that
								// is still so: a callback that bound the sid (and completed it) since this row was read keeps its recording.
								if (await _sessions.TryDiscardUnconfirmedRecordingAsync(row.VoiceIntakeSessionId, CancellationToken.None))
									changed++;
								break;
							}

							// The status callback was lost: the call ended long ago, so the recording is fetched by its sid.
							if (recording != null && await _sessions.CompleteRecordingAsync(row.ProviderCallId, row.RecordingSid, row.RecordingDurationSeconds,
								(int)VoiceIntakeRecordingStates.Completed, CancellationToken.None))
							{
								row.RecordingState = (int)VoiceIntakeRecordingStates.Completed;
								if (await TryAttachAsync(row, recording, nowUtc, cancellationToken) != VoiceRecordingOutcomes.Waiting)
									changed++;
							}
							break;

						case VoiceIntakeRecordingStates.Completed:
							if (await TryAttachAsync(row, recording, nowUtc, cancellationToken) != VoiceRecordingOutcomes.Waiting)
								changed++;
							break;

						default:
							if (recording != null && await ReconcileLegacyOutcomeAsync(row, recording, nowUtc, cancellationToken))
								changed++;
							break;
					}
				}
				catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
				{
					Framework.Logging.LogException(ex, $"[Voice Recording] session {row.VoiceIntakeSessionId}: the recording step failed; worker 80 tries again.");
				}
			}

			if (_hostedRecording != null)
				await _hostedRecording.ProcessAsync(accountSid, nowUtc, cancellationToken);

			var due = await _manifest.ListDueAsync(accountSid, nowUtc, IntakeConfig.VoiceRecordingDeleteCarrierCopy, BatchSize, cancellationToken);
			foreach (var recording in due)
			{
				try
				{
					if (await ReconcileManifestAsync(recording, nowUtc, cancellationToken))
						changed++;
				}
				catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
				{
					Framework.Logging.LogException(ex, $"[Voice Recording] recording {recording.RecordingSid}: durable reconciliation will retry.");
				}
			}
			return changed;
		}

		/// <summary>A Completed recording: attach it to the session's call, wait for the call, or give up on it.</summary>
		private async Task<VoiceRecordingOutcomes> TryAttachAsync(VoiceIntakeSession session, VoiceCarrierRecording recording, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (recording == null || recording.HasAmbiguousCase)
				return VoiceRecordingOutcomes.Waiting;
			if (recording.CaseExpired)
				return await DeleteCarrierCopyAsync(recording, nowUtc, cancellationToken)
					? VoiceRecordingOutcomes.Discarded : VoiceRecordingOutcomes.Waiting;

			if (!session.CallId.HasValue)
			{
				// No pending call (yet). Guided intake creates it before the closing prompt, so a finished session without one, or a long
				// wait, means the caller hung up first: the recording of a request that was never made is not kept.
				var step = (VoiceIntakeSteps)session.Step;
				var finished = step == VoiceIntakeSteps.Completed || step == VoiceIntakeSteps.Abandoned;
				if (!finished && nowUtc - session.StartedOn < WaitWindow())
					return VoiceRecordingOutcomes.Waiting;

				// Only while the stored session still has no call: intake may have saved the pending call since this snapshot was read, and
				// that call keeps its recording (read again and attached).
				if (!await _sessions.TryDiscardWithoutCallAsync(session.VoiceIntakeSessionId, CancellationToken.None))
				{
					var current = await _sessions.GetByProviderCallIdAsync(session.ProviderCallId);
					if (current?.CallId.HasValue == true && current.RecordingState == (int)VoiceIntakeRecordingStates.Completed)
						return await TryAttachAsync(current, recording, nowUtc, cancellationToken);
					return VoiceRecordingOutcomes.Waiting;
				}

				await DeleteCarrierCopyAsync(recording, nowUtc, cancellationToken);
				return VoiceRecordingOutcomes.Discarded;
			}

			// The lease: every write after this one holds only while the lease is still this attempt's (a stalled attempt taken over after
			// LeaseMinutes changes nothing, saves nothing and deletes nothing).
			var claim = nowUtc;
			if (!await _sessions.TryClaimRecordingAsync(session.VoiceIntakeSessionId, (int)VoiceIntakeRecordingStates.Completed, claim,
				nowUtc.AddMinutes(-LeaseMinutes), CancellationToken.None))
				return VoiceRecordingOutcomes.Waiting;

			var attempt = session.RecordingAttempts + 1;
			try
			{
				var call = await _calls.GetCallByIdAsync(session.CallId.Value);
				if (call == null || call.IsDeleted || call.DepartmentId != session.DepartmentId)
				{
					if (_restrictedArchive != null && await _restrictedArchive.IsHeldAsync(session.DepartmentId, session.CallId.Value, cancellationToken))
						return VoiceRecordingOutcomes.Waiting;
					if (!await _sessions.SetClaimedRecordingStateAsync(session.VoiceIntakeSessionId, claim, (int)VoiceIntakeRecordingStates.Discarded, null, CancellationToken.None))
						return LeaseLost(session);
					await DeleteCarrierCopyAsync(recording, nowUtc, cancellationToken);
					return VoiceRecordingOutcomes.Discarded;
				}

				var archive = IntakeConfig.RestrictedPrivateRecordingArchiveEnabled ? _restrictedArchive : null;
				if (archive != null && await VerifiedArchiveAsync(recording, call.CallId, cancellationToken) is { } existingArchive)
					return await CompleteRestrictedRecordingAsync(session, recording, claim, existingArchive, nowUtc, cancellationToken);
				var maxBytes = Math.Max(1, IntakeConfig.VoiceRecordingMaxBytes);
				if (archive != null)
					maxBytes = Math.Min(maxBytes, HostedDispatchLegacyRecordingArchive.MaxSize);
				var download = await _provider.DownloadRecordingAsync(session.RecordingSid, maxBytes, cancellationToken);
				switch (download?.Status ?? VoiceRecordingDownloadStatuses.Unavailable)
				{
					case VoiceRecordingDownloadStatuses.NotFound:
						if (recording.State == VoiceCarrierRecordingState.Requested && session.StartedOn > AbandonedBefore(nowUtc))
							return await ReleaseOrFailAsync(session, recording, claim, attempt, call.CallId, "the carrier has not confirmed the recording");
						if (archive != null && !await archive.StoreLegAsync(recording, call.CallId, null, "MissingAtCarrier", cancellationToken))
							return await ReleaseOrFailAsync(session, recording, claim, attempt, call.CallId, "the recording gap could not be saved");
						Framework.Logging.LogError($"[Voice Recording] call {call.CallId}: Twilio has no recording {session.RecordingSid}; nothing attached.");
						if (!await _sessions.SetClaimedRecordingStateAsync(session.VoiceIntakeSessionId, claim, (int)VoiceIntakeRecordingStates.Discarded, null, CancellationToken.None))
							return LeaseLost(session);
						await _manifest.SaveOutcomeAsync(recording, VoiceCarrierRecordingState.MissingAtCarrier, null, null, nowUtc, null, CancellationToken.None);
						await _sessions.MarkRecordingCarrierDeletedAsync(session.VoiceIntakeSessionId, nowUtc, CancellationToken.None);
						return VoiceRecordingOutcomes.Discarded;

					case VoiceRecordingDownloadStatuses.TooLarge:
						if (archive != null && !await archive.StoreLegAsync(recording, call.CallId, null, "ExceedsArchiveLimit", cancellationToken))
							return await ReleaseOrFailAsync(session, recording, claim, attempt, call.CallId, "the recording gap could not be saved");
						await _manifest.SaveOutcomeAsync(recording, VoiceCarrierRecordingState.ExceedsArchiveLimit, null, null, nowUtc.AddHours(6), null, CancellationToken.None);
						Framework.Logging.LogError($"[Voice Recording] call {call.CallId}: recording {session.RecordingSid} exceeds the archive limit and requires recovery from the carrier.");
						if (!await _sessions.SetClaimedRecordingStateAsync(session.VoiceIntakeSessionId, claim, (int)VoiceIntakeRecordingStates.Failed, null, CancellationToken.None))
							return LeaseLost(session);
						return VoiceRecordingOutcomes.Failed;

					case VoiceRecordingDownloadStatuses.Downloaded when download.Data is { Length: > 0 }:
						break;

					default:
						return await ReleaseOrFailAsync(session, recording, claim, attempt, call.CallId, "the carrier could not hand it over");
				}

				// The download can take a while: renew the lease right before the save, so a takeover cannot start while this attempt writes
				// the file (and an attempt that already lost it never writes one).
				var renewed = Later(_clock.GetUtcNow().UtcDateTime, claim);
				if (!await _sessions.RenewRecordingClaimAsync(session.VoiceIntakeSessionId, claim, renewed, CancellationToken.None))
					return LeaseLost(session);
				claim = renewed;
				if (archive != null)
				{
					var digest = Digest(download.Data);
					if (!await archive.StoreLegAsync(recording, call.CallId, download.Data, "Captured", cancellationToken) ||
						await VerifiedArchiveAsync(recording, call.CallId, cancellationToken) is not { } verified || verified.Sha256 != digest)
						return await ReleaseOrFailAsync(session, recording, claim, attempt, call.CallId, "the restricted recording could not be verified");
					return await CompleteRestrictedRecordingAsync(session, recording, claim, verified, nowUtc, cancellationToken);
				}

				// A file an earlier attempt saved before it died is completed rather than added again: saved once more by its id, which runs
				// the protected-write step that attempt may not have finished (ADP seals the file only after the first insert).
				var fileName = VoiceIntakeRecording.FileName(session);
				var stamp = RecordingStamp(session);
				var existing = await FindAttachedAsync(call.CallId, fileName, download.Data.Length, stamp);
				var saved = await _calls.SaveCallAttachmentAsync(new CallAttachment
				{
					CallAttachmentId = existing?.CallAttachmentId ?? 0,
					CallId = call.CallId,
					CallAttachmentType = (int)CallAttachmentTypes.File,
					IsPrivateVoiceRecording = true,
					FileName = fileName,
					Name = DisplayName(session.RecordingDurationSeconds),
					Data = download.Data,
					Size = download.Data.Length,
					UserId = call.ReportingUserId,
					// When the recorded call began, to the second: the file's identity on a retry even where ADP seals its name.
					Timestamp = stamp
				}, CancellationToken.None);
				if (saved?.CallAttachmentId is not > 0)
					return await ReleaseOrFailAsync(session, recording, claim, attempt, call.CallId, "the call attachment could not be saved");
				var attachmentId = saved.CallAttachmentId;

				if (!await _sessions.SetClaimedRecordingStateAsync(session.VoiceIntakeSessionId, claim, (int)VoiceIntakeRecordingStates.Attached, attachmentId, CancellationToken.None))
				{
					// The save outlasted the lease and another attempt holds it now. A file this attempt added is removed once that attempt
					// has linked a different one; until then it stays for that attempt to find (or to sweep after it attaches its own).
					if (existing == null && saved != null && saved.CallAttachmentId > 0)
						await RemoveStaleFileAsync(session, saved);
					return LeaseLost(session);
				}
				Framework.Logging.LogInfo($"[Voice Recording] call {call.CallId}: caller recording attached as file {attachmentId} ({download.Data.Length} bytes).");
				await RemoveDuplicateFilesAsync(call.CallId, fileName, stamp, download.Data.Length, attachmentId);
				await _manifest.SaveOutcomeAsync(recording, VoiceCarrierRecordingState.Attached, attachmentId, Digest(download.Data), nowUtc, null, CancellationToken.None);
				await DeleteCarrierCopyAsync(recording, nowUtc, cancellationToken);
				return VoiceRecordingOutcomes.Attached;
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				Framework.Logging.LogException(ex, $"[Voice Recording] call {session.CallId}: recording {session.RecordingSid} could not be attached (attempt {attempt}).");
				return await ReleaseOrFailAsync(session, recording, claim, attempt, session.CallId.Value, ex.GetType().Name);
			}
		}

		private async Task<VoiceRecordingOutcomes> CompleteRestrictedRecordingAsync(VoiceIntakeSession session, VoiceCarrierRecording recording,
			DateTime claim, HostedLegacyRecordingManifest archive, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (!await _sessions.SetClaimedRecordingStateAsync(session.VoiceIntakeSessionId, claim,
				(int)VoiceIntakeRecordingStates.Attached, null, CancellationToken.None))
				return LeaseLost(session);
			await _manifest.SaveOutcomeAsync(recording, VoiceCarrierRecordingState.Archived, null, archive.Sha256, nowUtc, null, CancellationToken.None, archive.Chunks);
			await DeleteCarrierCopyAsync(recording, nowUtc, cancellationToken);
			return VoiceRecordingOutcomes.Attached;
		}

		private async Task<VoiceRecordingOutcomes> ReleaseOrFailAsync(VoiceIntakeSession session, VoiceCarrierRecording recording, DateTime claim, int attempt, int callId, string reason)
		{
			if (attempt >= Math.Max(1, IntakeConfig.VoiceRecordingMaxAttempts))
			{
				// A file an earlier attempt saved (its insert went through, its protected write or the state write did not) is not left
				// behind unowned: it becomes the attachment once its protected write completes, else it is removed (no transient plaintext
				// stays on a protected department's call).
				var (adopted, held) = await AdoptOrRemoveOrphanAsync(session, callId, claim);
				if (held == null)
					return LeaseLost(session);
				claim = held.Value;

				if (adopted.HasValue)
				{
					if (!await _sessions.SetClaimedRecordingStateAsync(session.VoiceIntakeSessionId, claim, (int)VoiceIntakeRecordingStates.Attached, adopted, CancellationToken.None))
						return LeaseLost(session);
					Framework.Logging.LogInfo($"[Voice Recording] call {callId}: the file an earlier attempt saved ({adopted}) is the caller recording.");
					var now = _clock.GetUtcNow().UtcDateTime;
					await _manifest.SaveOutcomeAsync(recording, VoiceCarrierRecordingState.Attached, adopted, null, now, null, CancellationToken.None);
					await DeleteCarrierCopyAsync(recording, now, CancellationToken.None);
					return VoiceRecordingOutcomes.Attached;
				}

				Framework.Logging.LogError($"[Voice Recording] call {callId}: recording {session.RecordingSid} was not attached after {attempt} attempts ({reason}); carrier recovery remains pending.");
				if (!await _sessions.SetClaimedRecordingStateAsync(session.VoiceIntakeSessionId, claim, (int)VoiceIntakeRecordingStates.Failed, null, CancellationToken.None))
					return LeaseLost(session);
				return VoiceRecordingOutcomes.Failed;
			}

			if (!await _sessions.SetClaimedRecordingStateAsync(session.VoiceIntakeSessionId, claim, (int)VoiceIntakeRecordingStates.Completed, null, CancellationToken.None))
				return LeaseLost(session);
			return VoiceRecordingOutcomes.Waiting;
		}

		/// <summary>Another attempt took the lease over: this one stops, and that one finishes the recording.</summary>
		private static VoiceRecordingOutcomes LeaseLost(VoiceIntakeSession session)
		{
			Framework.Logging.LogInfo($"[Voice Recording] session {session.VoiceIntakeSessionId}: the attach lease was taken over by another attempt; this one stops.");
			return VoiceRecordingOutcomes.Waiting;
		}

		/// <summary>
		/// The session's file on the call already, from an earlier attempt that saved it but died before recording it: its name, or (under
		/// ADP, where names are sealed) its size and the exact timestamp the recording is saved with. Nothing else on the call carries that
		/// timestamp: it is the second the call began, before the pending call (and so any other file on it) existed.
		/// </summary>
		private async Task<CallAttachment> FindAttachedAsync(int callId, string fileName, int size, DateTime stamp)
		{
			var files = await _attachments.ReadRecordingRecoveryFilesAsync(callId);
			return files?.FirstOrDefault(a => a != null && !a.IsDeleted && !a.IsUnverifiedVoiceRecording && a.CallAttachmentType == (int)CallAttachmentTypes.File &&
				(string.Equals(a.FileName, fileName, StringComparison.OrdinalIgnoreCase) || (a.Size == size && a.Timestamp == stamp)));
		}

		/// <summary>The session's files on the call (by name, or by the exact timestamp the recording is saved with), size not known.</summary>
		private async Task<System.Collections.Generic.List<CallAttachment>> SessionFilesAsync(int callId, string fileName, DateTime stamp)
		{
			var files = await _attachments.ReadRecordingRecoveryFilesAsync(callId);
			return files?.Where(a => a != null && !a.IsDeleted && !a.IsUnverifiedVoiceRecording && a.CallAttachmentType == (int)CallAttachmentTypes.File &&
				(string.Equals(a.FileName, fileName, StringComparison.OrdinalIgnoreCase) || a.Timestamp == stamp)).ToList() ?? new System.Collections.Generic.List<CallAttachment>();
		}

		/// <summary>
		/// A file this attempt saved after its lease was taken over: removed once the session links another file (the attempt holding the
		/// lease attached its own); kept while it links none, for that attempt to adopt or sweep.
		/// </summary>
		private async Task RemoveStaleFileAsync(VoiceIntakeSession session, CallAttachment mine)
		{
			try
			{
				var current = await _sessions.GetByProviderCallIdAsync(session.ProviderCallId);
				if (current?.RecordingState == (int)VoiceIntakeRecordingStates.Attached && current.RecordingCallAttachmentId.HasValue &&
					current.RecordingCallAttachmentId.Value != mine.CallAttachmentId)
				{
					if (await _attachments.DeleteOrphanedRestrictedVoiceFileAsync(mine, CancellationToken.None))
						Framework.Logging.LogInfo($"[Voice Recording] call {mine.CallId}: file {mine.CallAttachmentId} saved after the lease was lost is removed (the recording is file {current.RecordingCallAttachmentId}).");
				}
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"[Voice Recording] call {mine.CallId}: a duplicate recording file {mine.CallAttachmentId} could not be removed.");
			}
		}

		/// <summary>After the recording is attached: any other copy of it on the call (a stale attempt's save that landed meanwhile) goes.</summary>
		private async Task RemoveDuplicateFilesAsync(int callId, string fileName, DateTime stamp, int size, int keepAttachmentId)
		{
			try
			{
				foreach (var duplicate in (await SessionFilesAsync(callId, fileName, stamp)).Where(a => a.CallAttachmentId != keepAttachmentId && a.Size == size))
				{
					if (await _attachments.DeleteOrphanedRestrictedVoiceFileAsync(duplicate, CancellationToken.None))
						Framework.Logging.LogInfo($"[Voice Recording] call {callId}: duplicate recording file {duplicate.CallAttachmentId} removed (the recording is file {keepAttachmentId}).");
				}
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"[Voice Recording] call {callId}: duplicate recording files could not be removed.");
			}
		}

		/// <summary>
		/// On the last attempt: a file an earlier attempt saved becomes the attachment (sealed already, or once saving it again completes its
		/// protected write); one whose protected write still fails is removed — only while this attempt still holds the lease, since another
		/// attempt that took over during the save may have linked that same file. Adopted is null when there is none to adopt; Claim is the
		/// lease this attempt holds afterwards, null when it was lost (the caller writes nothing more).
		/// </summary>
		private async Task<(int? Adopted, DateTime? Claim)> AdoptOrRemoveOrphanAsync(VoiceIntakeSession session, int callId, DateTime claim)
		{
			CallAttachment orphan;
			try
			{
				orphan = (await SessionFilesAsync(callId, VoiceIntakeRecording.FileName(session), RecordingStamp(session))).FirstOrDefault();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"[Voice Recording] call {callId}: the call's files could not be read for an earlier attempt's recording.");
				return (null, claim);
			}

			if (orphan == null)
				return (null, claim);

			if (ProtectedDataEnvelope.IsEnveloped(orphan.FileName))
				return (orphan.CallAttachmentId, claim);

			try
			{
				orphan.IsPrivateVoiceRecording = true;
				var saved = await _calls.SaveCallAttachmentAsync(orphan, CancellationToken.None);
				return (saved?.CallAttachmentId ?? orphan.CallAttachmentId, claim);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"[Voice Recording] call {callId}: file {orphan.CallAttachmentId} an earlier attempt saved could not be completed.");

				var renewed = Later(_clock.GetUtcNow().UtcDateTime, claim);
				bool holds;
				try
				{
					holds = await _sessions.RenewRecordingClaimAsync(session.VoiceIntakeSessionId, claim, renewed, CancellationToken.None);
				}
				catch (Exception renewEx)
				{
					Framework.Logging.LogException(renewEx, $"[Voice Recording] call {callId}: the lease could not be checked before removing file {orphan.CallAttachmentId}.");
					holds = false;
				}

				if (!holds)
				{
					Framework.Logging.LogInfo($"[Voice Recording] call {callId}: another attempt holds the recording now; file {orphan.CallAttachmentId} is left to it.");
					return (null, null);
				}

				try
				{
					await _attachments.DeleteOrphanedRestrictedVoiceFileAsync(orphan, CancellationToken.None);
				}
				catch (Exception deleteEx)
				{
					Framework.Logging.LogException(deleteEx, $"[Voice Recording] call {callId}: file {orphan.CallAttachmentId} could not be removed.");
				}
				return (null, renewed);
			}
		}

		/// <summary>The recording file's timestamp: when the session began, whole seconds (exact in every engine's datetime type).</summary>
		public static DateTime RecordingStamp(VoiceIntakeSession session) =>
			new DateTime(session.StartedOn.Ticks - session.StartedOn.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

		private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

		private async Task<bool> DeleteCarrierCopyAsync(VoiceCarrierRecording recording, DateTime now, CancellationToken token)
		{
			if (!IntakeConfig.VoiceRecordingDeleteCarrierCopy ||
				!string.Equals(recording.AccountSid, NumberProviderConfig.TwilioAccountSid?.Trim(), StringComparison.Ordinal))
				return false;

			try
			{
				if (!await _manifest.DeleteIfEligibleAsync(recording, now, AbandonedBefore(now),
					deadline => _provider.DeleteRecordingAsync(recording.RecordingSid, deadline), token))
					return false;

				var session = await _sessions.GetByIdAsync(recording.SessionId);
				if (session?.RecordingSid == recording.RecordingSid && session.RecordingCarrierDeletedOn == null)
					await _sessions.MarkRecordingCarrierDeletedAsync(recording.SessionId, now, CancellationToken.None);
				return true;
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
			{
				Framework.Logging.LogException(ex, $"[Voice Recording] recording {recording.RecordingSid}: carrier cleanup will retry.");
				return false;
			}
		}

		private static bool IsLegacyRecording(VoiceIntakeSession session, string recordingSid) =>
			session != null && session.RecordingState != (int)VoiceIntakeRecordingStates.None &&
			(session.RecordingSid == null || session.RecordingSid == recordingSid);

		private static VoiceCarrierRecordingLeg Leg(string accountSid, VoiceIntakeSession session) => new()
		{
			AccountSid = accountSid, CallSid = session.ProviderCallId, DepartmentId = session.DepartmentId,
			SessionId = session.VoiceIntakeSessionId, StartedOnUtc = session.StartedOn, CallId = session.CallId
		};

		private async Task<VoiceCarrierRecordingLeg> AuthorizeLegacyLegAsync(string accountSid, VoiceIntakeSession session)
		{
			var leg = Leg(accountSid, session);
			return await _manifest.AuthorizeLegAsync(leg, CancellationToken.None) ? leg : null;
		}

		private async Task<VoiceCarrierRecording> ObserveLegacyAsync(string accountSid, VoiceIntakeSession session, DateTime now, CancellationToken token)
		{
			if (!HostedDispatchVoiceIntakeService.Sid(session.ProviderCallId, "CA") ||
				!HostedDispatchVoiceIntakeService.Sid(session.RecordingSid, "RE"))
				return null;
			var leg = await _manifest.GetLegAsync(accountSid, session.ProviderCallId, token) ?? await AuthorizeLegacyLegAsync(accountSid, session);
			if (leg?.SessionId != session.VoiceIntakeSessionId || leg.DepartmentId != session.DepartmentId)
				return null;

			var requested = session.RecordingState == (int)VoiceIntakeRecordingStates.Requested;
			return await _manifest.ObserveAsync(leg, session.RecordingSid, requested ? VoiceCarrierRecordingState.Requested : VoiceCarrierRecordingState.Available,
				null, session.RecordingDurationSeconds, requested ? session.StartedOn + WaitWindow() : now, token);
		}

		private async Task<bool> ReconcileLegacyOutcomeAsync(VoiceIntakeSession session, VoiceCarrierRecording recording, DateTime now, CancellationToken token)
		{
			if (recording.CarrierDeletedOnUtc is DateTime deleted && session.RecordingCarrierDeletedOn == null)
			{
				await _sessions.MarkRecordingCarrierDeletedAsync(session.VoiceIntakeSessionId, deleted, CancellationToken.None);
				return true;
			}
			if (session.RecordingState == (int)VoiceIntakeRecordingStates.Attached && session.CallId is > 0 &&
				recording.State is VoiceCarrierRecordingState.Requested or VoiceCarrierRecordingState.Available &&
				!recording.HasAmbiguousCase && !recording.CaseExpired)
			{
				if (await VerifiedArchiveAsync(recording, session.CallId.Value, token) is { } archive)
					await _manifest.SaveOutcomeAsync(recording, VoiceCarrierRecordingState.Archived, null, archive.Sha256, now, null, token, archive.Chunks);
				else if (session.RecordingCallAttachmentId is > 0)
					await _manifest.SaveOutcomeAsync(recording, VoiceCarrierRecordingState.Attached, session.RecordingCallAttachmentId, null, now, null, token);
			}

			return false;
		}

		private async Task<bool> ReconcileManifestAsync(VoiceCarrierRecording recording, DateTime now, CancellationToken token)
		{
			var session = await _sessions.GetByProviderCallIdAsync(recording.CallSid);
			if (session?.VoiceIntakeSessionId == recording.SessionId &&
				(session.RecordingSid == recording.RecordingSid ||
				 session.RecordingSid == null && session.RecordingState == (int)VoiceIntakeRecordingStates.Requested) &&
				session.RecordingState is (int)VoiceIntakeRecordingStates.Requested or (int)VoiceIntakeRecordingStates.Completed)
				return false; // The legacy primary attachment worker owns this attempt while the session is live.

			var lease = Guid.NewGuid().ToString("N");
			var current = await _manifest.ClaimAsync(recording, now, now.AddMinutes(LeaseMinutes), lease, token);
			if (current == null)
				return false;

			var retryAt = now.AddMinutes(15);
			if (current.CaseExpired || current.State is VoiceCarrierRecordingState.Archived or VoiceCarrierRecordingState.Attached or
				VoiceCarrierRecordingState.ConsentBoundaryUnverified)
				return await DeleteCarrierCopyAsync(current, now, token);

			var hosted = current.HostedConsentRevision.HasValue;
			if (hosted && current.State == VoiceCarrierRecordingState.Requested)
			{
				using var metadataDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
				metadataDeadline.CancelAfter(TimeSpan.FromSeconds(5));
				var info = await _provider.ReadInboundRecordingAsync(current.AccountSid, current.CallSid, current.RecordingSid, metadataDeadline.Token);
				if (info?.Status == "missing" && current.CarrierExpiryOnUtc <= now)
				{
					if (current.CallId is int missingCall && !await _restrictedArchive.StoreLegAsync(current, missingCall, null, "MissingAtCarrier", token))
						return false;
					return await _manifest.SaveOutcomeAsync(current, VoiceCarrierRecordingState.MissingAtCarrier, null, null, now, lease, token);
				}
				if (info?.Status is not ("completed" or "absent"))
					return false;
				var leg = await _manifest.GetLegAsync(current.AccountSid, current.CallSid, token);
				if (leg == null || !await _hostedControl.SaveHostedCarrierStatusAsync(leg, current.RecordingSid, now, token))
					return false;
				current = await _manifest.ObserveAsync(leg, current.RecordingSid, VoiceCarrierRecordingState.Available,
					info.StartedOnUtc, info.DurationSeconds, now, token);
				if (current == null || current.HasAmbiguousCase)
					return false;
				if (current.CaseExpired)
					return await DeleteCarrierCopyAsync(current, now, token);
			}
			if (current.CallId == null && !hosted)
				return await DeleteCarrierCopyAsync(current, now, token);
			if (hosted && current.ConsentWithdrawnOnUtc is DateTime withdrawal && !BeforeWithdrawal(current, withdrawal))
			{
				// The provider hosts one complete file. A mixed or indeterminate consent interval cannot be safely archived as a whole.
				// Wait for the terminal status before recording the gap or requesting carrier cleanup.
				if (current.State == VoiceCarrierRecordingState.Requested || !current.CaptureEndedOnUtc.HasValue)
					return false;

				if (current.CallId == null && current.CoverageStartedOnUtc < withdrawal && current.DurationSeconds > 0)
					current.CallId = await RecoverHostedReportAsync(current, token);
				if (current.CallId is int gapCall &&
					!await _restrictedArchive.StoreLegAsync(current, gapCall, null, "ConsentBoundaryUnverified", token))
					return false;
				if (current.CallId == null && current.CoverageStartedOnUtc < withdrawal && current.DurationSeconds > 0)
					return false; // The call-owned gap and review link still need to be saved.
				if (!await _manifest.SaveOutcomeAsync(current, VoiceCarrierRecordingState.ConsentBoundaryUnverified, null, null, now, lease, token))
					return false;
				await DeleteCarrierCopyAsync(current, now, token);
				return true;
			}

			if (current.CallId is int existingCall && await VerifiedArchiveAsync(current, existingCall, token) is { } existingArchive)
			{
				if (!await _manifest.SaveOutcomeAsync(current, VoiceCarrierRecordingState.Archived, null, existingArchive.Sha256, retryAt, lease, token, existingArchive.Chunks))
					return false;
				await DeleteCarrierCopyAsync(current, now, token);
				return true;
			}

			var maximum = Math.Clamp(IntakeConfig.VoiceRecordingMaxBytes, 1, IHostedDispatchLegacyRecordingArchive.MaximumAudioBytes);
			var download = await _provider.DownloadRecordingAsync(current.RecordingSid, maximum, token);
			var downloadStatus = download?.Status;
			if (hosted && downloadStatus == VoiceRecordingDownloadStatuses.NotFound &&
				current.CaptureEndedOnUtc is DateTime captureEnded && now < captureEnded.AddMinutes(5) && current.CarrierExpiryOnUtc > now)
				downloadStatus = VoiceRecordingDownloadStatuses.Unavailable;
			if (hosted && current.CallId == null && (downloadStatus == VoiceRecordingDownloadStatuses.TooLarge ||
				downloadStatus == VoiceRecordingDownloadStatuses.Downloaded && download.Data is { Length: > 0 }))
				current.CallId = await RecoverHostedReportAsync(current, token);

			if (current.CallId is int callId)
			{
				switch (downloadStatus)
				{
					case VoiceRecordingDownloadStatuses.Downloaded when download.Data is { Length: > 0 }:
						var digest = Digest(download.Data);
						if (await _restrictedArchive.StoreLegAsync(current, callId, download.Data, "Captured", token) &&
							await VerifiedArchiveAsync(current, callId, token) is { } verified && verified.Sha256 == digest &&
							await _manifest.SaveOutcomeAsync(current, VoiceCarrierRecordingState.Archived, null, digest, retryAt, lease, token, verified.Chunks))
						{
							await DeleteCarrierCopyAsync(current, now, token);
							return true;
						}
						break;

					case VoiceRecordingDownloadStatuses.NotFound when current.State != VoiceCarrierRecordingState.Requested || current.StartedOnUtc <= AbandonedBefore(now):
						if (await _restrictedArchive.StoreLegAsync(current, callId, null, "MissingAtCarrier", token))
							return await _manifest.SaveOutcomeAsync(current, VoiceCarrierRecordingState.MissingAtCarrier, null, null, now, lease, token);
						break;

					case VoiceRecordingDownloadStatuses.TooLarge:
						var gapSaved = await _restrictedArchive.StoreLegAsync(current, callId, null, "ExceedsArchiveLimit", token);
						if (current.State != VoiceCarrierRecordingState.ExceedsArchiveLimit || !gapSaved)
							Framework.Logging.LogError($"[Voice Recording] call {callId}: recording {current.RecordingSid} requires manual recovery from the carrier.");
						return await _manifest.SaveOutcomeAsync(current, VoiceCarrierRecordingState.ExceedsArchiveLimit, null, null,
							gapSaved ? now.AddHours(6) : retryAt, lease, token);
				}
			}
			else if (hosted && downloadStatus == VoiceRecordingDownloadStatuses.NotFound && current.State == VoiceCarrierRecordingState.Available)
				return await _manifest.SaveOutcomeAsync(current, VoiceCarrierRecordingState.MissingAtCarrier, null, null, now, lease, token);

			if (now - current.StartedOnUtc >= WaitWindow())
				Framework.Logging.LogError($"[Voice Recording] recording {current.RecordingSid} still requires recovery.");
			await _manifest.SaveOutcomeAsync(current, current.State, current.AttachmentId, current.Sha256, retryAt, lease, token);
			return false;
		}

		private Task<int?> RecoverHostedReportAsync(VoiceCarrierRecording recording, CancellationToken token) =>
			_hostedVoice.Value.RecoverCarrierReportAsync(recording.DepartmentId, recording.AccountSid, recording.CallSid,
				recording.HostedConsentRevision.Value, token);

		private static bool BeforeWithdrawal(VoiceCarrierRecording recording, DateTime withdrawn) =>
			recording.CoverageStartedOnUtc is DateTime start && recording.DurationSeconds is int duration && duration >= 0 &&
			// The carrier reports whole seconds. Treat the final partial second as uncertain.
			(withdrawn - start).TotalSeconds >= (long)duration + 1;

		private async Task<HostedLegacyRecordingManifest> VerifiedArchiveAsync(VoiceCarrierRecording recording, int callId, CancellationToken token)
		{
			var entry = (await _restrictedArchive.ListAsync(recording.DepartmentId, callId, token)).LastOrDefault(item =>
				item.CallSid == recording.CallSid && item.RecordingSid == recording.RecordingSid && item.Outcome == "Captured" &&
				(item.AccountSid == null || item.AccountSid == recording.AccountSid));
			return entry != null && await _restrictedArchive.ReadAudioAsync(recording.DepartmentId, callId, entry, token) is { } audio &&
				Digest(audio) == entry.Sha256 ? entry : null;
		}

		private static string Digest(byte[] audio) => Convert.ToHexString(SHA256.HashData(audio));

		private static DateTime AbandonedBefore(DateTime now) => now.AddHours(-Math.Max(1, IntakeConfig.VoiceSessionRetentionHours));

		/// <summary>The file's title on the call: "Caller recording (2:41)".</summary>
		public static string DisplayName(int? durationSeconds)
		{
			if (!durationSeconds.HasValue || durationSeconds.Value <= 0)
				return "Caller recording";

			var length = TimeSpan.FromSeconds(durationSeconds.Value);
			return $"Caller recording ({(int)length.TotalMinutes}:{length.Seconds:00})";
		}

		private static TimeSpan WaitWindow() => TimeSpan.FromMinutes(Math.Max(1, IntakeConfig.VoiceRecordingWaitMinutes));
	}
}
