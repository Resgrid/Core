using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class PrivateVoiceConferenceService(IDispatcherQueueItemsRepository items, IDispatcherRoutingService routing,
	IDispatcherVoiceProvider carrier, IDispatcherVoiceService voice, IDispatcherPresenceService presence, IDispatchAccessService access,
	TimeProvider clock, IDispatcherDeskNotifier notifier = null) : IPrivateVoiceConferenceService
{
	private const int LivenessChecksPerTick = 4;
	private const int RecoveriesPerTick = 4;
	private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);
	private static long _recoveryCursor;
	private static long _livenessCursor;
	private static readonly PrivateVoiceHandoffStatus Unavailable = new(false, false, false);

	public async Task<PrivateVoiceConference> StartAsync(DispatcherQueueItem item, string dispatcherId, string dispatcherLeg, CancellationToken token)
	{
		if (!IntakeConfig.PrivateDeskConferenceEnabled || item?.IsPrivateVoice != true || item.PrivateVoiceCallbackRequestedOn.HasValue ||
			!HostedDispatchVoiceIntakeService.Sid(dispatcherLeg, "CA") || !HostedDispatchVoiceIntakeService.Sid(item.ExternalReference, "CA"))
			return null;

		var current = await items.GetItemAsync(item.DispatcherQueueItemId);
		if (!Held(current, item.DepartmentId, dispatcherId) || current.ExternalReference != item.ExternalReference ||
			!await presence.CanTakePrivateVoiceAsync(current, dispatcherId, Now))
			return null;

		var state = Read(current);
		if (state != null)
			return !state.Ended && state.OwnerLeg == dispatcherLeg ? state : null;

		var detail = await routing.GetItemDetailAsync(current.DepartmentId, current.DispatcherQueueItemId);
		if (detail?.Events?.Any(e => e.EventType == (int)DispatcherQueueEventTypes.VoiceConnected) == true)
			return null;

		state = new PrivateVoiceConference(NewToken(), dispatcherLeg, StartedOn: Now);
		if (!await SaveAsync(current, state, token))
			return null;

		var url = Url(DispatcherVoiceRoutes.ConferenceCaller, current.DispatcherQueueItemId, "bridge", state.Token);
		if (await carrier.RedirectCallAsync(current.ExternalReference, url, token))
			return state;

		// An uncertain redirect can still be followed by a signed caller request. That request also checks Desk ownership.
		await routing.RecordVoiceEventAsync(current, DispatcherQueueEventTypes.VoiceConnecting, dispatcherId,
			"Waiting for the carrier to confirm the conference route.", CancellationToken.None);
		return state;
	}

	public async Task<bool> CanJoinCallerAsync(string itemId, string callSid, string challenge, CancellationToken token)
	{
		var item = await items.GetItemAsync(itemId);
		var state = Read(item);
		return state is { Ended: false } && item.IsOpen() && item.ExternalReference == callSid && state.Token == challenge;
	}

	public async Task ObserveAsync(string itemId, string challenge, string conferenceSid, string leg, string kind, CancellationToken token)
	{
		if (!HostedDispatchVoiceIntakeService.Sid(conferenceSid, "CF"))
			return;

		for (var attempt = 0; attempt < 3; attempt++)
		{
			var item = await items.GetItemAsync(itemId);
			var current = Read(item);
			if (current == null || current.Token != challenge || (current.ConferenceSid != null && current.ConferenceSid != conferenceSid))
				return;
			if (current.Ended)
			{
				await RecoverCarrierAsync(item, current, token);
				return;
			}

			var caller = leg == item.ExternalReference;
			var owner = leg == current.OwnerLeg;
			var replacement = leg == current.ReplacementLeg && leg != null;
			var next = current with { ConferenceSid = conferenceSid };
			if (kind == "participant-join" && caller)
				next = next with { CallerJoined = true };
			else if (kind == "participant-join" && owner)
				next = next with { OwnerJoined = true };
			else if (kind == "participant-join" && replacement && item.PrivateVoiceHandoffExpiresOn > Now)
				next = next with { ReplacementJoined = true };
			else if (kind == "participant-leave" && replacement)
				ClearInvitation(item, ref next);
			else if (kind == "conference-end" || kind == "participant-leave" && (caller || owner))
			{
				next = next with
				{
					Ended = true,
					ReporterRedirectPending = kind == "participant-leave" && owner && next.CallerJoined && !next.ReporterFallbackStarted,
					OwnerReleasePending = kind == "participant-leave" && caller,
					CancelledReplacementLeg = next.ReplacementLeg ?? next.CancelledReplacementLeg
				};
				ClearInvitation(item, ref next);
			}
			else
				return;

			if (next == current)
				return;
			if (!await SaveAsync(item, next, token))
				continue;

			if (!current.OwnerJoined && next.OwnerJoined || !current.CallerJoined && next.CallerJoined)
			{
				if (next.CallerJoined && next.OwnerJoined)
					await NoteAsync(item, DispatcherQueueEventTypes.VoiceConnected, item.AssignedUserId, "The carrier connected the reporter and dispatcher.");
			}
			if (next.Ended)
			{
				await NoteAsync(item, caller && kind == "participant-leave" ? DispatcherQueueEventTypes.VoiceEnded : DispatcherQueueEventTypes.ConferenceEnded,
					null, "The private conference ended.");
				await RecoverCarrierAsync(item, next, token);
			}
			else if (replacement && next.ReplacementJoined)
				await NoteAsync(item, DispatcherQueueEventTypes.VoiceConnecting, item.AssignedUserId, "The invited dispatcher joined. The current dispatcher can confirm the handoff.");
			return;
		}
	}

	public async Task<PrivateVoiceHandoffStatus> StatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var item = await OwnedAsync(actor, itemId);
		var state = Read(item);
		if (!Connected(state) || state.CancelledReplacementLeg != null)
			return Unavailable;
		if (item.PrivateVoiceHandoffExpiresOn > Now)
			return new(true, true, state.ReplacementJoined);
		return new(state.ReplacementLeg == null && ReviewedInviteAvailable() && await MatchAsync(item) != null, false, false);
	}

	public async Task<bool> InviteAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var item = await OwnedAsync(actor, itemId);
		var state = Read(item);
		if (!Connected(state) || item.PrivateVoiceHandoffExpiresOn > Now || state.CancelledReplacementLeg != null || !ReviewedInviteAvailable())
			return false;
		if (state.InviteToken != null && state.ReplacementLeg != null)
		{
			await ClearAsync(itemId, state.InviteToken, null, token);
			return false;
		}

		var candidate = await MatchAsync(item);
		if (candidate == null || !await presence.CanTakePrivateVoiceAsync(item, candidate.UserId, Now))
			return false;
		// The candidate's desk callback number counts against the department's external text and call cap; their verified profile
		// mobile does not, and an unverified one is never rung.
		var acquired = await voice.AcquireCallbackNumberAsync(item.DepartmentId, candidate.UserId, null, token);
		var destination = acquired.Success ? acquired.Value : null;
		if (string.IsNullOrWhiteSpace(destination))
			return false;

		var invitation = NewToken();
		var next = state with { InviteToken = invitation, ReplacementLeg = null, ReplacementJoined = false };
		item.PrivateVoiceHandoffUserId = candidate.UserId;
		item.PrivateVoiceHandoffExpiresOn = Now.AddSeconds(45);
		if (!await SaveAsync(item, next, token))
			return false;

		var dialed = await carrier.PlaceCallAsync(destination, item.TargetAddress,
			Url(DispatcherVoiceRoutes.HandoffInvite, itemId, "invitation", invitation),
			Url(DispatcherVoiceRoutes.HandoffEnded, itemId, "invitation", invitation), 18, token);
		if (!HostedDispatchVoiceIntakeService.Sid(dialed, "CA"))
		{
			await ClearAsync(itemId, invitation, null, CancellationToken.None);
			return false;
		}

		// The carrier can deliver the pickup before its call-create response arrives. Both observations must identify the same leg.
		var bound = await BindReplacementAsync(itemId, invitation, dialed, requireEligibility: false, CancellationToken.None);
		if (!bound)
			await carrier.EndCallAsync(dialed, CancellationToken.None);
		else
			await NoteAsync(item, DispatcherQueueEventTypes.VoiceConnecting, actor.UserId, "A matching dispatcher was invited to the conference.");
		return bound;
	}

	public async Task<bool> CanJoinReplacementAsync(string itemId, string invitation, string leg, bool accepted, CancellationToken token)
	{
		var item = await items.GetItemAsync(itemId);
		var state = Read(item);
		if (item?.State != (int)DispatcherQueueItemStates.Accepted || !Connected(state) ||
			state.InviteToken != invitation || item.PrivateVoiceHandoffExpiresOn <= Now ||
			!HostedDispatchVoiceIntakeService.Sid(leg, "CA") || (state.ReplacementLeg != null && state.ReplacementLeg != leg) ||
			!await presence.CanTakePrivateVoiceAsync(item, item.PrivateVoiceHandoffUserId, Now))
			return false;
		return !accepted || await BindReplacementAsync(itemId, invitation, leg, requireEligibility: true, token);
	}

	public Task CancelLegAsync(string itemId, string invitation, string leg, CancellationToken token) => ClearAsync(itemId, invitation, leg, token);

	public async Task<bool> ConfirmAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var item = await OwnedAsync(actor, itemId);
		var state = Read(item);
		if (!Connected(state) || !state.ReplacementJoined || item.PrivateVoiceHandoffExpiresOn <= Now ||
			!await presence.CanTakePrivateVoiceAsync(item, item.PrivateVoiceHandoffUserId, Now))
			return false;

		var participants = await Task.WhenAll(
			carrier.IsConferenceParticipantAsync(state.ConferenceSid, item.ExternalReference, token),
			carrier.IsConferenceParticipantAsync(state.ConferenceSid, state.OwnerLeg, token),
			carrier.IsConferenceParticipantAsync(state.ConferenceSid, state.ReplacementLeg, token));
		if (participants.Any(joined => !joined) || item.PrivateVoiceHandoffExpiresOn <= Now)
			return false;

		var previousOwner = item.AssignedUserId;
		item.AssignedUserId = item.PrivateVoiceHandoffUserId;
		item.AcceptedOn = Now;
		var next = state with { PreviousLeg = state.OwnerLeg, OwnerLeg = state.ReplacementLeg };
		ClearInvitation(item, ref next);
		if (!await SaveAsync(item, next, token))
			return false;

		// Ownership is durable before the former leg is released. A late leave event for it cannot close the replacement's call.
		await carrier.EndCallAsync(state.OwnerLeg, CancellationToken.None);
		await NoteAsync(item, DispatcherQueueEventTypes.Transferred, actor.UserId, "The dispatcher confirmed the live language handoff.");
		if (notifier != null)
		{
			await notifier.PublishDeskChangedAsync(item.DepartmentId, previousOwner);
			await notifier.PublishDeskChangedAsync(item.DepartmentId, item.AssignedUserId);
		}
		return true;
	}

	public async Task<bool> CancelAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var item = await OwnedAsync(actor, itemId);
		var state = Read(item);
		return state?.InviteToken != null && await ClearAsync(itemId, state.InviteToken, null, token);
	}

	public async Task<bool> TryBeginReporterFallbackAsync(string itemId, string bridge, string callSid, CancellationToken token)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var item = await items.GetItemAsync(itemId, token);
			var state = Read(item);
			if (item?.IsPrivateVoice != true || item.ExternalReference != callSid || state?.Token != bridge)
				return false;
			// The exit has reached the signed callback. Stop further REST redirects, but return the same Dial on a webhook replay.
			if (state.ReporterFallbackStarted)
				return true;
			if (await SaveAsync(item, state with { ReporterFallbackStarted = true, ReporterRedirectPending = false }, token))
				return true;
		}
		throw new InvalidOperationException("The private conference fallback could not be recorded.");
	}

	public async Task<int> ReconcileAsync(CancellationToken token)
	{
		using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
		budget.CancelAfter(ReconcileBudget);
		var changes = 0;
		var now = Now;
		try
		{
			var work = (await items.GetConferenceRecoveryItemsAsync(budget.Token) ?? []).Select(item => (Item: item, State: Read(item)))
				.Where(entry => entry.State != null).OrderBy(entry => entry.Item.DispatcherQueueItemId, StringComparer.Ordinal).ToArray();
			var live = work.Where(entry => !entry.State.Ended && entry.State.StartedOn < now.AddSeconds(-30)).ToArray();
			var pending = work.Where(entry => HasPendingRecovery(entry.State) ||
				entry.State.InviteToken != null && entry.Item.PrivateVoiceHandoffExpiresOn <= now).ToArray();
			var liveStart = StartAt(ref _livenessCursor, live.Length);
			var recoveryStart = StartAt(ref _recoveryCursor, pending.Length);

			// Interleave the two queues so a slow recovery cannot consume all liveness checks, or vice versa.
			for (var index = 0; index < Math.Max(Math.Min(live.Length, LivenessChecksPerTick), Math.Min(pending.Length, RecoveriesPerTick)); index++)
			{
				budget.Token.ThrowIfCancellationRequested();
				if (index < Math.Min(pending.Length, RecoveriesPerTick))
				{
					Interlocked.Increment(ref _recoveryCursor);
					var (item, state) = pending[(recoveryStart + index) % pending.Length];
					var changed = state.InviteToken != null && item.PrivateVoiceHandoffExpiresOn <= now
						? await ClearAsync(item.DispatcherQueueItemId, state.InviteToken, null, budget.Token)
						: await RecoverCarrierAsync(item, state, budget.Token);
					if (changed)
						changes++;
				}
				if (index < Math.Min(live.Length, LivenessChecksPerTick))
				{
					Interlocked.Increment(ref _livenessCursor);
					if (await CheckLivenessAsync(live[(liveStart + index) % live.Length].Item, budget.Token))
						changes++;
				}
			}
		}
		catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
		{
			// Pending operations stay durable for the next desk tick.
		}
		return changes;
	}

	private static int StartAt(ref long cursor, int length) =>
		length == 0 ? 0 : (int)((ulong)Interlocked.Read(ref cursor) % (ulong)length);

	private static bool HasPendingRecovery(PrivateVoiceConference state) => state.ReporterRedirectPending || state.OwnerReleasePending ||
		state.CancelledReplacementLeg != null || state.PreviousLeg != null;

	private async Task<bool> CheckLivenessAsync(DispatcherQueueItem item, CancellationToken token)
	{
		item = await items.GetItemAsync(item.DispatcherQueueItemId, token);
		var state = Read(item);
		if (state is not { Ended: false })
			return false;

		var terminal = await Task.WhenAll(carrier.IsCallTerminalAsync(item.ExternalReference, token),
			carrier.IsCallTerminalAsync(state.OwnerLeg, token));
		if (!terminal[0] && !terminal[1])
		{
			if (state.ConferenceSid == null)
				return false;
			var checkReplacement = state.ReplacementLeg != null && !state.ReplacementJoined &&
				item.PrivateVoiceHandoffExpiresOn > Now;
			if (Connected(state) && !checkReplacement)
				return false;

			var joined = await Task.WhenAll(
				state.CallerJoined ? Task.FromResult(true) : carrier.IsConferenceParticipantAsync(state.ConferenceSid, item.ExternalReference, token),
				state.OwnerJoined ? Task.FromResult(true) : carrier.IsConferenceParticipantAsync(state.ConferenceSid, state.OwnerLeg, token),
				checkReplacement ? carrier.IsConferenceParticipantAsync(state.ConferenceSid, state.ReplacementLeg, token) : Task.FromResult(state.ReplacementJoined));
			var next = state with { CallerJoined = joined[0], OwnerJoined = joined[1], ReplacementJoined = joined[2] };
			if (next == state || !await SaveAsync(item, next, token))
				return false;
			if (!Connected(state) && Connected(next))
				await NoteAsync(item, DispatcherQueueEventTypes.VoiceConnected, item.AssignedUserId, "The carrier connected the reporter and dispatcher.", token);
			if (!state.ReplacementJoined && next.ReplacementJoined)
				await NoteAsync(item, DispatcherQueueEventTypes.VoiceConnected, item.PrivateVoiceHandoffUserId, "The replacement dispatcher joined the private conference.", token);
			return true;
		}

		var ended = state with
		{
			Ended = true, ReporterRedirectPending = !terminal[0] && !state.ReporterFallbackStarted, OwnerReleasePending = !terminal[1],
			CancelledReplacementLeg = state.ReplacementLeg ?? state.CancelledReplacementLeg
		};
		ClearInvitation(item, ref ended);
		if (!await SaveAsync(item, ended, token))
			return false;
		// The ended state has committed, so finish its notification even if the worker's probe budget has elapsed.
		using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		await NoteAsync(item, terminal[0] ? DispatcherQueueEventTypes.VoiceEnded : DispatcherQueueEventTypes.ConferenceEnded,
			null, "The private conference ended.", completion.Token);
		return true;
	}

	private async Task<bool> RecoverCarrierAsync(DispatcherQueueItem item, PrivateVoiceConference state, CancellationToken token)
	{
		if (!HasPendingRecovery(state))
			return false;
		var current = await items.GetItemAsync(item.DispatcherQueueItemId, token);
		var pending = Read(current);
		if (pending?.Token != state.Token)
			return false;

		var redirected = pending.ReporterRedirectPending &&
			(await carrier.IsCallTerminalAsync(current.ExternalReference, token) ||
				await RedirectReporterAsync(current, pending, token));
		var ownerReleased = pending.OwnerReleasePending && await ReleaseLegAsync(pending.OwnerLeg, token);
		var replacementReleased = pending.CancelledReplacementLeg != null && await ReleaseLegAsync(pending.CancelledReplacementLeg, token);
		var previousReleased = pending.PreviousLeg != null && await ReleaseLegAsync(pending.PreviousLeg, token);
		if (!redirected && !ownerReleased && !replacementReleased && !previousReleased)
			return false;

		using var reconcile = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		for (var attempt = 0; attempt < 3; attempt++)
		{
			current = await items.GetItemAsync(item.DispatcherQueueItemId, reconcile.Token);
			var latest = Read(current);
			if (latest?.Token != pending.Token)
				return false;

			var next = latest with
			{
				ReporterRedirectPending = latest.ReporterRedirectPending && !(redirected && current.ExternalReference == item.ExternalReference),
				OwnerReleasePending = latest.OwnerReleasePending && !(ownerReleased && latest.OwnerLeg == pending.OwnerLeg),
				CancelledReplacementLeg = replacementReleased && latest.CancelledReplacementLeg == pending.CancelledReplacementLeg ? null : latest.CancelledReplacementLeg,
				PreviousLeg = previousReleased && latest.PreviousLeg == pending.PreviousLeg ? null : latest.PreviousLeg
			};
			if (next == latest || await SaveAsync(current, next, reconcile.Token))
				return true;
		}
		return false;
	}

	private async Task<bool> RedirectReporterAsync(DispatcherQueueItem item, PrivateVoiceConference pending, CancellationToken token)
	{
		var latest = Read(await items.GetItemAsync(item.DispatcherQueueItemId, token));
		return latest != null && latest.Token == pending.Token && latest.ReporterRedirectPending && !latest.ReporterFallbackStarted &&
			await carrier.RedirectCallAsync(item.ExternalReference,
				Url(DispatcherVoiceRoutes.ConferenceCallerExit, item.DispatcherQueueItemId, "bridge", pending.Token), token);
	}

	private async Task<bool> ReleaseLegAsync(string leg, CancellationToken token) =>
		await carrier.IsCallTerminalAsync(leg, token) || await carrier.EndCallAsync(leg, token);

	private async Task<bool> ClearAsync(string itemId, string invitation, string leg, CancellationToken token)
	{
		var item = await items.GetItemAsync(itemId);
		var state = Read(item);
		if (state?.InviteToken == null || state.InviteToken != invitation || (state.ReplacementLeg != null && leg != null && state.ReplacementLeg != leg))
			return false;
		var next = state with { CancelledReplacementLeg = leg == null ? state.ReplacementLeg ?? state.CancelledReplacementLeg : state.CancelledReplacementLeg };
		ClearInvitation(item, ref next);
		if (!await SaveAsync(item, next, token))
			return false;
		await RecoverCarrierAsync(item, next, token);
		await NoteAsync(item, DispatcherQueueEventTypes.VoiceEnded, item.AssignedUserId, "The handoff invitation ended. The dispatcher remains connected.");
		return true;
	}

	private async Task<bool> BindReplacementAsync(string itemId, string invitation, string leg, bool requireEligibility, CancellationToken token)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var item = await items.GetItemAsync(itemId);
			var state = Read(item);
			if (item?.State != (int)DispatcherQueueItemStates.Accepted || !Connected(state) ||
				state.InviteToken != invitation || item.PrivateVoiceHandoffExpiresOn <= Now ||
				(requireEligibility && !await presence.CanTakePrivateVoiceAsync(item, item.PrivateVoiceHandoffUserId, Now)))
				return false;
			if (state.ReplacementLeg != null)
				return state.ReplacementLeg == leg;
			if (await SaveAsync(item, state with { ReplacementLeg = leg }, token))
				return true;
		}
		return false;
	}

	private async Task<DispatcherDeskMember> MatchAsync(DispatcherQueueItem item)
	{
		var site = item.ReadPrivateVoiceSite();
		if (item.ReporterLanguage == null || site == null && item.PrivateVoiceSiteRouting != null)
			return null;
		return (await presence.GetRoutableAsync(item.DepartmentId, Now, [item.AssignedUserId]))
			.Where(member => member.HasVoiceEndpoint && !member.IsVoiceOccupied)
			.Where(member => PrivateDispatchSiteRoute.TeamPriority(site, member) > 0)
			.Where(member => DispatcherLanguageRules.Weight(member.LanguageProfile, DispatcherQueueItemKinds.Voice, item.ReporterLanguage) > 0)
			.OrderByDescending(member => DispatcherLanguageRules.Weight(member.LanguageProfile, DispatcherQueueItemKinds.Voice, item.ReporterLanguage))
			.ThenByDescending(member => PrivateDispatchSiteRoute.TeamPriority(site, member)).FirstOrDefault();
	}

	private async Task<DispatcherQueueItem> OwnedAsync(HostedDispatchLanguageApprovalActor actor, string itemId)
	{
		if (actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId) || !Guid.TryParse(itemId, out _) ||
			!await access.CanUseDispatchAsync(actor.DepartmentId, actor.UserId))
			return null;
		var item = await items.GetItemAsync(itemId);
		return Held(item, actor.DepartmentId, actor.UserId) ? item : null;
	}

	private async Task<bool> SaveAsync(DispatcherQueueItem item, PrivateVoiceConference state, CancellationToken token)
	{
		item.LastActivityOn = Now;
		item.PrivateVoiceConferenceState = JsonSerializer.Serialize(state);
		return await items.TryUpdateAsync(item, item.Version, token);
	}

	private async Task NoteAsync(DispatcherQueueItem item, DispatcherQueueEventTypes type, string user, string text, CancellationToken token = default)
	{
		try { await routing.RecordVoiceEventAsync(item, type, user, text, token); }
		catch (Exception error)
		{
			Logging.LogStructuredError(error, "{Operation} could not publish conference event {EventType} for dispatcher queue item {ItemId}.",
				nameof(NoteAsync), type, item.DispatcherQueueItemId);
		}
	}

	private static void ClearInvitation(DispatcherQueueItem item, ref PrivateVoiceConference state)
	{
		item.PrivateVoiceHandoffUserId = null;
		item.PrivateVoiceHandoffExpiresOn = null;
		state = state with { InviteToken = null, ReplacementLeg = null, ReplacementJoined = false };
	}

	private DateTime Now => clock.GetUtcNow().UtcDateTime;
	private static bool Held(DispatcherQueueItem item, int departmentId, string userId) =>
		item?.IsPrivateVoice == true && item.DepartmentId == departmentId && item.State == (int)DispatcherQueueItemStates.Accepted &&
		string.Equals(item.AssignedUserId, userId, StringComparison.OrdinalIgnoreCase);
	private static bool Connected(PrivateVoiceConference state) => state is { Ended: false, CallerJoined: true, OwnerJoined: true, ConferenceSid: not null };
	private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
	private static string Url(string route, string id, string field, string value) => DispatcherVoiceRoutes.Url(route, id) + "&" + field + "=" + value;
	private static bool ReviewedInviteAvailable() =>
		Uri.TryCreate(IntakeConfig.PrivateDeskTransferInviteAudioUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps &&
		string.IsNullOrEmpty(url.UserInfo);

	private static PrivateVoiceConference Read(DispatcherQueueItem item) =>
		item?.PrivateVoiceConferenceState == null ? null : JsonSerializer.Deserialize<PrivateVoiceConference>(item.PrivateVoiceConferenceState);
}
