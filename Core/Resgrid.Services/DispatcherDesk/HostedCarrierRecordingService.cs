using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Intake;

namespace Resgrid.Services;

public sealed class HostedCarrierRecordingService(IHostedCarrierRecordingRepository control, IVoiceCarrierRecordingRepository manifest,
	IVoiceRecordingProvider carrier, IHostedDispatchLanguageApprovalService approvals, IDepartmentPhoneNumbersService numbers,
	IDispatcherQueueItemsRepository items, IDispatchAccessService access, IDispatcherPresenceService presence,
	IDepartmentsService departments, IIntakeMessagesRepository messages, IDispatcherDeskNotifier notifier, TimeProvider clock,
	Lazy<IHostedDispatchVoiceIntakeService> hostedVoice)
	: IHostedCarrierRecordingService
{
	public async Task StartAsync(HostedVoiceIntakeReceipt receipt, CancellationToken token)
	{
		if (receipt?.CarrierRecordingConsentRevision != receipt?.Revision || receipt?.CarrierRecordingNotice == null ||
			receipt.CarrierRecordingConsentRevision is null || !HostedDispatchLanguageConfig.HasCarrierRecordingSchedule ||
			!HostedDispatchVoiceIntakeService.Sid(receipt.Leg.CallSid, "CA") || !HostedDispatchVoiceIntakeService.Sid(receipt.Leg.AccountSid, "AC") ||
			receipt.Leg.AccountSid != NumberProviderConfig.TwilioAccountSid)
			return;

		var now = clock.GetUtcNow().UtcDateTime;
		var expiry = now.AddHours(HostedDispatchLanguageConfig.CarrierRecordingRetentionHours);
		var leg = new VoiceCarrierRecordingLeg
		{
			AccountSid = receipt.Leg.AccountSid, CallSid = receipt.Leg.CallSid, DepartmentId = receipt.Leg.DepartmentId,
			SessionId = receipt.Leg.CallSid, StartedOnUtc = now, HostedConsentRevision = receipt.CarrierRecordingConsentRevision,
			HostedApprovalRevision = receipt.ApprovalRevision, HostedNumberId = receipt.Leg.NumberId,
			ControlDueOnUtc = now.AddMinutes(1), CarrierExpiryOnUtc = expiry,
			AlertDueOnUtc = expiry.AddHours(-HostedDispatchLanguageConfig.CarrierRecordingAlertLeadHours)
		};

		try
		{
			if (!await HasGrantAsync(leg, token) || !await control.TryAuthorizeHostedLegAsync(leg, token))
				return;
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
			deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(IntakeConfig.VoiceRecordingStartTimeoutSeconds, 1, 10)));
			var sid = await carrier.StartInboundRecordingAsync(leg.CallSid, VoiceIntakeRecordingService.StatusCallbackUrl(), deadline.Token);
			if (!HostedDispatchVoiceIntakeService.Sid(sid, "RE"))
			{
				await control.SaveHostedCarrierStatusAsync(leg, null, now, CancellationToken.None);
				await control.SetHostedAlertDueAsync(leg, null, CancellationToken.None);
				return;
			}

			if (!await control.SaveHostedCarrierStatusAsync(leg, sid, null, CancellationToken.None))
				return;
			await manifest.ObserveAsync(leg, sid, VoiceCarrierRecordingState.Requested, null, null, now.AddMinutes(30), CancellationToken.None);
			var current = await manifest.GetLegAsync(leg.AccountSid, leg.CallSid, CancellationToken.None);
			if (current?.ConsentWithdrawnOnUtc != null)
				await StopCarrierAsync(current, CancellationToken.None);
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
		{
			// Never retry an uncertain start. In-progress and terminal carrier callbacks can reconcile its SID.
			Logging.LogInfo($"[Hosted Recording] caller leg {leg.CallSid}: start was not confirmed.");
		}
	}

	public async Task WithdrawAsync(HostedVoiceLeg reporter, string actor, CancellationToken token)
	{
		var leg = await manifest.GetLegAsync(reporter.AccountSid, reporter.CallSid, token);
		if (leg?.DepartmentId != reporter.DepartmentId || leg.HostedNumberId != reporter.NumberId)
			return;
		var withdrawn = await control.WithdrawAsync(leg, clock.GetUtcNow().UtcDateTime, actor, token);
		if (withdrawn?.CaptureEndedOnUtc == null && withdrawn?.ConsentWithdrawnOnUtc != null)
			await StopCarrierAsync(withdrawn, token);
	}

	public async Task<string> DeskStatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var leg = await DeskLegAsync(actor, itemId, token);
		return leg switch
		{
			null => null,
			{ CaptureEndedOnUtc: not null } => "stopped",
			{ ConsentWithdrawnOnUtc: not null } => "stopping",
			{ HostedRecordingSid: not null } => "recording",
			_ => "starting"
		};
	}

	public async Task<bool> StopFromDeskAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var leg = await DeskLegAsync(actor, itemId, token);
		if (leg == null)
			return false;

		var withdrawn = await control.WithdrawAsync(leg, clock.GetUtcNow().UtcDateTime, actor.UserId, token);
		if (withdrawn?.CaptureEndedOnUtc == null && withdrawn?.ConsentWithdrawnOnUtc != null)
			await StopCarrierAsync(withdrawn, token);
		return withdrawn != null;
	}

	private async Task<VoiceCarrierRecordingLeg> DeskLegAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		if (actor == null || !Guid.TryParse(itemId, out _) || !await access.CanUseDispatchAsync(actor.DepartmentId, actor.UserId))
			return null;
		var item = await items.GetItemAsync(itemId, token);
		if (item?.DepartmentId != actor.DepartmentId || !item.IsPrivateVoice || item.State != (int)DispatcherQueueItemStates.Accepted ||
			!string.Equals(item.AssignedUserId, actor.UserId, StringComparison.OrdinalIgnoreCase))
			return null;

		var leg = await manifest.GetLegAsync(NumberProviderConfig.TwilioAccountSid, item.ExternalReference, token);
		return leg?.DepartmentId == actor.DepartmentId && leg.HostedConsentRevision.HasValue ? leg : null;
	}

	public async Task ProcessAsync(string accountSid, DateTime now, CancellationToken token)
	{
		foreach (var leg in await control.ListHostedControlsAsync(accountSid, now, 80, token))
		{
			try
			{
				if (!await control.ClaimHostedControlAsync(leg, now, now.AddMinutes(1), token))
					continue;
				var current = await manifest.GetLegAsync(accountSid, leg.CallSid, token);
				if (current == null || current.CaptureEndedOnUtc.HasValue)
					continue;
				if (!current.ConsentWithdrawnOnUtc.HasValue)
				{
					var requested = await hostedVoice.Value.ReadCarrierWithdrawalAsync(current.DepartmentId, current.CallSid,
						current.HostedConsentRevision.Value, token);
					if (requested.HasValue)
						current = await control.WithdrawAsync(current, requested.Value, "Reporter", token);
					else if (!await HasGrantAsync(current, token))
						current = await control.WithdrawAsync(current, now, "DepartmentAuthorization", token);
				}
				if (current?.ConsentWithdrawnOnUtc.HasValue == true && current.CaptureEndedOnUtc == null)
					await StopCarrierAsync(current, token);
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
			{
				Logging.LogException(ex, "Hosted recording stop or authorization check will retry.");
			}
		}

		foreach (var leg in await control.ListHostedAlertsAsync(accountSid, now, 80, token))
		{
			try
			{
				// Persist the retry time first. Provider idempotency also covers simultaneous workers and a crash after sending.
				await control.SetHostedAlertDueAsync(leg, now.AddMinutes(5), token);
				if (await AlertAsync(leg, now, token))
					await control.SetHostedAlertDueAsync(leg, null, token);
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
			{
				Logging.LogException(ex, "Hosted recording expiry alert will retry.");
			}
		}
	}

	private async Task<bool> HasGrantAsync(VoiceCarrierRecordingLeg leg, CancellationToken token)
	{
		if (!HostedDispatchLanguageConfig.Enabled || !HostedDispatchLanguageConfig.CarrierRecordingEnabled ||
			!IntakeConfig.VoiceRecordingEnabled)
			return false;
		var grant = await approvals.GetCurrentGrantAsync(leg.DepartmentId, leg.HostedNumberId, token);
		if (grant?.Revision != leg.HostedApprovalRevision || grant?.Qualification?.CarrierRecordingAllowed != true ||
			(grant.Purposes & HostedDispatchLanguageScope.Voice) == 0)
			return false;
		var number = await numbers.GetForDepartmentAsync(leg.DepartmentId, leg.HostedNumberId);
		return number?.DepartmentId == leg.DepartmentId && number.DepartmentPhoneNumberId == leg.HostedNumberId &&
			number.Status == (int)DepartmentPhoneNumberStatuses.Active &&
			VoiceIntakeRecording.IsEnabledFor(number);
	}

	private async Task StopCarrierAsync(VoiceCarrierRecordingLeg leg, CancellationToken token)
	{
		try
		{
			using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
			deadline.CancelAfter(TimeSpan.FromSeconds(3));
			if (await carrier.StopCallRecordingAsync(leg.AccountSid, leg.CallSid, leg.HostedRecordingSid, deadline.Token))
				await control.SaveHostedCarrierStatusAsync(leg, leg.HostedRecordingSid, clock.GetUtcNow().UtcDateTime, CancellationToken.None);
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogInfo($"[Hosted Recording] caller leg {leg.CallSid}: stop is pending carrier confirmation.");
		}
	}

	private async Task<bool> AlertAsync(VoiceCarrierRecordingLeg leg, DateTime now, CancellationToken token)
	{
		if (leg.CarrierExpiryOnUtc == null)
			return false;
		var department = await departments.GetDepartmentByIdAsync(leg.DepartmentId, bypassCache: true);
		var reviewers = (await presence.GetSupervisorUserIdsAsync(leg.DepartmentId, now) ?? [])
			.Append(department?.ManagingUserId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		var item = await items.GetOpenByExternalReferenceAsync(leg.DepartmentId, leg.CallSid);
		var reportId = (leg.CallId ?? item?.CallId) is int callId
			? (await messages.GetByCallIdsAsync(leg.DepartmentId, [callId]))?.FirstOrDefault(row => row.DeskRecoveryKind is
				(int)IntakeDeskRecoveryKinds.Voice or (int)IntakeDeskRecoveryKinds.GuidedVoice)?.IntakeMessageId
			: null;
		var eventCode = reportId != null ? "DR:" + reportId : item?.DepartmentId == leg.DepartmentId ? "DQ:" + item.DispatcherQueueItemId : "DREC";
		return await notifier.NotifyRecordingRecoveryAsync(leg.DepartmentId, leg.CallSid, leg.CarrierExpiryOnUtc.Value, now, eventCode, reviewers, token);
	}
}
