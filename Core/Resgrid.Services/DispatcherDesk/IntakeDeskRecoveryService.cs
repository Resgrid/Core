using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

/// <summary>Repairs private report links from durable intake claims, without replaying the webhook or sending acknowledgements.</summary>
public sealed class IntakeDeskRecoveryService(IIntakeMessagesRepository messages, IIntakeChannelsRepository channels,
	IVoiceIntakeSessionsRepository sessions, IDispatcherQueueItemsRepository items, Lazy<ICallsService> calls,
	IIntakeConversationService conversations, IHostedDispatchVoiceIntakeService guidedVoice, IDispatcherRoutingService routing,
	IDispatcherDeskConfigService configuration, IDispatcherPresenceService presence, IDispatcherDeskNotifier notifier,
	IDispatcherQueueEventsRepository events) : IIntakeDeskRecoveryService
{
	private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

	public async Task<IntakeDeskReview> GetReviewAsync(int departmentId, string reviewId, DateTime nowUtc, CancellationToken token)
	{
		var report = await messages.GetDeskRecoveryAsync(departmentId, reviewId, token);
		if (report == null)
			return null;

		var callId = report.CallId ?? await messages.GetCallIdByIntakeClaimAsync(departmentId, reviewId, token);
		var call = callId.HasValue ? await calls.Value.GetCallByIdAsync(callId.Value, bypassCache: true) : null;
		var visibleCallId = call is { IsDeleted: false } && call.DepartmentId == departmentId && BelongsToReview(report, call) ? call.CallId : (int?)null;
		var openItems = visibleCallId.HasValue ? await items.GetOpenForCallAsync(departmentId, visibleCallId.Value) : null;
		var itemId = openItems?.FirstOrDefault(x => x.DepartmentId == departmentId && x.CallId == visibleCallId && x.IsOpen())?.DispatcherQueueItemId;
		return new(report.IntakeMessageId, (IntakeChannelTypes)report.ChannelType, report.DeskReviewStartedOnUtc ?? report.ReceivedOn,
			report.DeskEscalatedOnUtc, report.DeskReviewedOnUtc, report.NextDeskRecoveryOnUtc.HasValue,
			!callId.HasValue && CanCloseMissingReview(report, nowUtc), visibleCallId, itemId);
	}

	public async Task<bool?> ReviewMissingIntakeAsync(int departmentId, string reviewId, string userId, DateTime nowUtc, CancellationToken token)
	{
		var report = await messages.GetDeskRecoveryAsync(departmentId, reviewId, token);
		if (report == null)
			return null;
		if (!report.NextDeskRecoveryOnUtc.HasValue && report.DeskReviewedOnUtc.HasValue && !report.CallId.HasValue)
			return true;
		return CanCloseMissingReview(report, nowUtc) &&
			await messages.TryReviewMissingIntakeAsync(report, userId, nowUtc, nowUtc - Intake.IntakeService.AbandonedClaim, token);
	}

	private static bool CanCloseMissingReview(IntakeMessage report, DateTime nowUtc) => report is
		{ CallId: null, NextDeskRecoveryOnUtc: not null, DeskEscalatedOnUtc: not null } &&
		(report.State == (int)IntakeMessageStates.Failed ||
		 report.State == (int)IntakeMessageStates.Received && report.ReceivedOn <= nowUtc - Intake.IntakeService.AbandonedClaim);

	private static bool BelongsToReview(IntakeMessage report, Call call) =>
		(call.IntakeClaimId == null || call.IntakeClaimId == report.IntakeMessageId) &&
		string.Equals(call.SourceIdentifier, report.ProviderMessageId, StringComparison.OrdinalIgnoreCase) &&
		call.CallSource == (int)((IntakeDeskRecoveryKinds)report.DeskRecoveryKind is IntakeDeskRecoveryKinds.Voice or IntakeDeskRecoveryKinds.GuidedVoice
			? CallSources.VoiceIntake : CallSources.Intake);

	public async Task<int> RecoverAsync(DateTime nowUtc, CancellationToken token)
	{
		var changes = 0;
		var started = Stopwatch.GetTimestamp();
		foreach (var report in await messages.ListDueDeskRecoveryAsync(nowUtc, 64, token) ?? [])
		{
			token.ThrowIfCancellationRequested();
			try
			{
				var now = nowUtc + Stopwatch.GetElapsedTime(started);
				var due = now + Lease;
				if (!await messages.TryMoveDeskRecoveryAsync(report, due, null, token))
					continue;
				report.NextDeskRecoveryOnUtc = due;
				changes += await RecoverReportAsync(report, now, token);
			}
			catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
			{
				Logging.LogStructuredError(error, "Desk recovery will retry intake claim {IntakeMessageId}.", report.IntakeMessageId);
			}
		}
		return changes;
	}

	private async Task<int> RecoverReportAsync(IntakeMessage report, DateTime now, CancellationToken token)
	{
		var kind = (IntakeDeskRecoveryKinds)report.DeskRecoveryKind.Value;
		var voice = kind is IntakeDeskRecoveryKinds.Voice or IntakeDeskRecoveryKinds.GuidedVoice;
		var source = voice ? CallSources.VoiceIntake : CallSources.Intake;
		var call = await ResolveCallAsync(report, source, now, token);
		DispatcherQueueItem item = null;
		if (call != null)
		{
			if (call.IsDeleted)
				return await FinishAsync(report, token);
			try
			{
				IntakeConversation thread = null;
				if (kind == IntakeDeskRecoveryKinds.SmsThread)
				{
					var channel = await channels.GetByIdAsync(report.IntakeChannelId);
					thread = await conversations.RestoreDeskThreadAsync(report, channel, call, token);
				}
				var sourceLinked = kind switch
				{
					IntakeDeskRecoveryKinds.SmsThread => thread != null,
					IntakeDeskRecoveryKinds.Voice => await RestoreVoiceSessionAsync(report, call, now, token),
					IntakeDeskRecoveryKinds.GuidedVoice => await RestoreGuidedEvidenceAsync(report, call, token),
					_ => true
				};
				var pending = call.State == (int)CallStates.Pending;
				var latest = pending ? await items.GetLatestForCallAsync(report.DepartmentId, call.CallId, token) : null;
				if (!pending || latest is { CompletedByUserId: not null } && !latest.IsOpen())
				{
					if (thread != null)
						await RestoreExistingDeskPointerAsync(thread, token);
					if (!pending || latest.Outcome != (int)DispatcherQueueItemOutcomes.LeftPending)
						return sourceLinked ? await FinishAsync(report, token) : 0;
				}
				else
				{
					// An accepted report still needs review. Left Pending retains its history and can escalate without opening another offer.
					item = await RecoverItemAsync(report, kind, call, thread, token);
				}
			}
			catch (Exception error) when (call.State == (int)CallStates.Pending && (error is not OperationCanceledException || !token.IsCancellationRequested))
			{
				Logging.LogStructuredError(error, "Desk recovery could not route pending intake claim {IntakeMessageId}.", report.IntakeMessageId);
				item = null;
			}
		}

		if (report.DeskEscalatedOnUtc.HasValue)
		{
			await RecordDeskEscalationAsync(report, item, report.DeskEscalatedOnUtc.Value, token);
			return item == null ? 0 : 1;
		}
		if (await EscalateAsync(report, item, now, token))
		{
			if (await messages.TryMoveDeskRecoveryAsync(report, report.NextDeskRecoveryOnUtc, now, token))
				await RecordDeskEscalationAsync(report, item, now, token);
			return 1;
		}
		return item == null ? 0 : 1;
	}

	private async Task<Call> ResolveCallAsync(IntakeMessage report, CallSources source, DateTime now, CancellationToken token)
	{
		var callId = report.CallId ?? await messages.GetCallIdByIntakeClaimAsync(report.DepartmentId, report.IntakeMessageId, token) ??
			await messages.GetUnclaimedIntakeCallIdAsync(report.DepartmentId, report.ProviderMessageId,
			[(int)source], (report.DeskReviewStartedOnUtc ?? report.ReceivedOn).AddDays(-1), token);
		if (!callId.HasValue)
			return null;
		var call = await calls.Value.GetCallByIdAsync(callId.Value, bypassCache: true);
		if (call == null || call.DepartmentId != report.DepartmentId || !BelongsToReview(report, call))
			return null;
		if (!report.CallId.HasValue)
		{
			if (!await messages.CompleteAsync(report.IntakeMessageId, (int)IntakeMessageStates.CallCreated, callId, "DeskRecovery", now, token))
				return null;
			report.CallId = callId;
		}
		return call;
	}

	private async Task<bool> RestoreVoiceSessionAsync(IntakeMessage report, Call call, DateTime now, CancellationToken token)
	{
		var session = await sessions.GetByProviderCallIdAsync(report.ProviderMessageId);
		if (session?.DepartmentId != report.DepartmentId || session.FromNumber != report.Sender)
			return false;
		if (session.CallId.HasValue)
			return session.CallId == call.CallId;
		var channel = await channels.GetByIdAsync(report.IntakeChannelId);
		return channel?.DepartmentId == report.DepartmentId && channel.Address == session.ToNumber &&
			await sessions.RestoreCompletedCallAsync(session, call.CallId, now, token);
	}

	private async Task<bool> RestoreGuidedEvidenceAsync(IntakeMessage report, Call call, CancellationToken token)
	{
		if (await guidedVoice.ReadGuidedReportRouteAsync(call, token) != null)
			return true;
		var channel = await channels.GetByIdAsync(report.IntakeChannelId);
		return channel?.DepartmentId == report.DepartmentId &&
			await guidedVoice.RestoreReportLinkAsync(call, report.Sender, channel.Address, token);
	}

	private async Task RestoreExistingDeskPointerAsync(IntakeConversation thread, CancellationToken token)
	{
		var reference = DispatcherRoutingPolicy.IntakeReference(thread.IntakeConversationId);
		var item = await items.GetByExternalReferenceAsync(reference);
		if (item?.DepartmentId == thread.DepartmentId && item.CallId == thread.CallId &&
			string.Equals(item.ExternalReference, reference, StringComparison.OrdinalIgnoreCase) && item.DispatcherQueueItemId != thread.DeskItemId)
			await conversations.SetDeskItemAsync(thread.DepartmentId, thread.IntakeConversationId, item.DispatcherQueueItemId, token);
	}

	private async Task<DispatcherQueueItem> RecoverItemAsync(IntakeMessage report, IntakeDeskRecoveryKinds kind, Call call, IntakeConversation thread,
		CancellationToken token)
	{
		if (thread?.IsOpen == true)
		{
			var routed = await routing.RouteIntakeConversationAsync(thread, call, token);
			if (routed?.Item?.IsOpen() == true)
				return routed.Item;
		}
		if (kind == IntakeDeskRecoveryKinds.GuidedVoice && await guidedVoice.ReadGuidedReportRouteAsync(call, token) is { } guided)
		{
			var live = await items.GetOpenByExternalReferenceAsync(report.DepartmentId, guided.Leg.CallSid);
			if (live?.IsPrivateVoice == true && await routing.LinkGuidedReportToLiveItemAsync(live, call.CallId, token))
				return live;
		}

		var result = await routing.EnqueueAsync(new DispatcherEnqueueRequest
		{
			DepartmentId = report.DepartmentId, Kind = DispatcherQueueItemKinds.PendingCall, CallId = call.CallId,
			IntakeRecoveryKind = kind
		}, token);
		return result?.Item?.IsOpen() == true ? result.Item : null;
	}

	private async Task<bool> EscalateAsync(IntakeMessage report, DispatcherQueueItem item, DateTime now, CancellationToken token)
	{
		var config = await configuration.GetConfigAsync(report.DepartmentId);
		var minutes = config?.EffectiveQueueEscalationMinutes() ?? DispatcherDeskConfig.DefaultQueueEscalationMinutes;
		if (minutes <= 0 || (report.DeskReviewStartedOnUtc ?? report.ReceivedOn) > now.AddMinutes(-minutes))
			return false;

		var recipients = await presence.GetSupervisorUserIdsAsync(report.DepartmentId, now);
		if (recipients == null || recipients.Count == 0)
			return false;
		if (item != null)
		{
			var current = await items.GetItemAsync(item.DispatcherQueueItemId, token);
			if (current?.DepartmentId != report.DepartmentId || current.Version != item.Version || !current.IsOpen())
				return false;
		}
		return await notifier.NotifyUnresolvedIntakeAsync(report.DepartmentId, report.IntakeMessageId, item?.DispatcherQueueItemId, recipients, token);
	}

	private async Task RecordDeskEscalationAsync(IntakeMessage report, DispatcherQueueItem item, DateTime escalatedOn, CancellationToken token)
	{
		if (item?.IsOpen() != true || item.DepartmentId != report.DepartmentId || item.CallId != report.CallId || item.EscalatedOn.HasValue)
			return;
		var key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
			$"intake-escalation/{report.IntakeMessageId}/{item.DispatcherQueueItemId}"));
		await events.TryInsertAsync(new DispatcherQueueEvent
		{
			DispatcherQueueEventId = new Guid(key.AsSpan(0, 16)).ToString("D"), DepartmentId = item.DepartmentId,
			DispatcherQueueItemId = item.DispatcherQueueItemId, EventType = (int)DispatcherQueueEventTypes.Escalated,
			OccurredOn = escalatedOn, Detail = "Private intake escalated to a supervisor"
		}, token);
		var version = item.Version;
		item.EscalatedOn = escalatedOn;
		if (await items.TryUpdateAsync(item, version, token))
			await notifier.PublishQueueChangedAsync(item.DepartmentId, item.DispatcherQueueItemId);
	}

	private async Task<int> FinishAsync(IntakeMessage report, CancellationToken token) =>
		await messages.TryMoveDeskRecoveryAsync(report, null, null, token) ? 1 : 0;
}
