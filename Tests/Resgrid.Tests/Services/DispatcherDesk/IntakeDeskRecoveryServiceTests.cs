using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services.DispatcherDesk;

[TestFixture]
public sealed class IntakeDeskRecoveryServiceTests
{
	private const int Department = 44;
	private const int CallId = 408;
	private const string Caller = "+15555550123";
	private const string Number = "+15555550128";
	private const string VoiceSid = "CA11111111111111111111111111111111";
	private static readonly DateTime Now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
	private static readonly CancellationToken Token = CancellationToken.None;

	[Test]
	public async Task An_orphaned_sms_call_restores_its_thread_and_escalates_if_still_pending_under_its_existing_owner()
	{
		var h = new Harness(IntakeDeskRecoveryKinds.SmsThread, bound: false);
		var thread = new IntakeConversation
		{
			DepartmentId = Department, CallId = CallId, IntakeConversationId = h.Report.IntakeMessageId,
			State = (int)IntakeConversationStates.Open, AssignedUserId = "dispatcher", DeskItemId = "existing"
		};
		var item = new DispatcherQueueItem
		{
			DepartmentId = Department, CallId = CallId, DispatcherQueueItemId = "existing", AssignedUserId = "dispatcher",
			ExternalReference = DispatcherRoutingPolicy.IntakeReference(thread.IntakeConversationId), State = (int)DispatcherQueueItemStates.Accepted
		};
		h.Conversations.Setup(x => x.RestoreDeskThreadAsync(h.Report, h.Channel, h.Call, Token)).ReturnsAsync(thread);
		h.Routing.Setup(x => x.RouteIntakeConversationAsync(thread, h.Call, Token)).ReturnsAsync(new DispatcherRouteResult { Item = item });
		h.Configuration.Setup(x => x.GetConfigAsync(Department, It.IsAny<bool>())).ReturnsAsync(new DispatcherDeskConfig { QueueEscalationMinutes = 8 });
		h.Items.Setup(x => x.GetItemAsync("existing", Token)).ReturnsAsync(item);
		h.Notifier.Setup(x => x.NotifyUnresolvedIntakeAsync(Department, h.Report.IntakeMessageId, "existing", new[] { "supervisor" }, Token))
			.ReturnsAsync(true);

		(await h.NewService().RecoverAsync(Now, Token)).Should().Be(1);
		h.Report.CallId.Should().Be(CallId);
		h.Notifier.Invocations.Should().BeEmpty();

		h.Report.DeskReviewStartedOnUtc = h.Report.ReceivedOn;
		h.Report.ReceivedOn = Now.AddMinutes(2);
		await h.NewService().RecoverAsync(Now.AddMinutes(4), Token);
		h.Report.DeskEscalatedOnUtc.Should().NotBeNull();
		h.Notifier.Verify(x => x.NotifyUnresolvedIntakeAsync(Department, h.Report.IntakeMessageId, "existing", new[] { "supervisor" }, Token), Times.Once);

		h.Call.State = (int)CallStates.Active;
		await h.NewService().RecoverAsync(Now.AddMinutes(8), Token);
		h.Report.NextDeskRecoveryOnUtc.Should().BeNull();
		h.Routing.Verify(x => x.EnqueueAsync(It.IsAny<DispatcherEnqueueRequest>(), Token), Times.Never);
		h.Routing.Verify(x => x.RouteIntakeConversationAsync(thread, h.Call, Token), Times.Exactly(2));
	}

	[Test]
	public async Task Explicit_desk_completion_restores_the_historical_thread_pointer_without_reopening_or_escalating()
	{
		var h = new Harness(IntakeDeskRecoveryKinds.SmsThread);
		var thread = new IntakeConversation { DepartmentId = Department, CallId = CallId, IntakeConversationId = h.Report.IntakeMessageId };
		var item = new DispatcherQueueItem
		{
			DepartmentId = Department, CallId = CallId, DispatcherQueueItemId = "finished", CompletedByUserId = "dispatcher",
			ExternalReference = DispatcherRoutingPolicy.IntakeReference(thread.IntakeConversationId), State = (int)DispatcherQueueItemStates.Completed
		};
		h.Conversations.Setup(x => x.RestoreDeskThreadAsync(h.Report, h.Channel, h.Call, Token)).ReturnsAsync(thread);
		h.Items.Setup(x => x.GetLatestForCallAsync(Department, CallId, Token)).ReturnsAsync(item);
		h.Items.Setup(x => x.GetByExternalReferenceAsync(item.ExternalReference)).ReturnsAsync(item);

		await h.NewService().RecoverAsync(Now, Token);

		h.Conversations.Verify(x => x.SetDeskItemAsync(Department, thread.IntakeConversationId, item.DispatcherQueueItemId, Token), Times.Once);
		h.Report.NextDeskRecoveryOnUtc.Should().BeNull();
		h.Routing.Invocations.Should().BeEmpty();
		h.Notifier.Invocations.Should().BeEmpty();
	}

	[Test]
	public async Task A_report_left_pending_escalates_from_its_claim_without_reopening_the_desk_offer()
	{
		var h = new Harness(IntakeDeskRecoveryKinds.SmsReview);
		var item = new DispatcherQueueItem { DepartmentId = Department, CallId = CallId, CompletedByUserId = "dispatcher",
			State = (int)DispatcherQueueItemStates.Completed, Outcome = (int)DispatcherQueueItemOutcomes.LeftPending };
		h.Items.Setup(x => x.GetLatestForCallAsync(Department, CallId, Token)).ReturnsAsync(item);
		h.Notifier.Setup(x => x.NotifyUnresolvedIntakeAsync(Department, h.Report.IntakeMessageId, null, new[] { "supervisor" }, Token)).ReturnsAsync(true);

		await h.NewService().RecoverAsync(Now, Token);

		h.Report.NextDeskRecoveryOnUtc.Should().NotBeNull();
		h.Report.DeskEscalatedOnUtc.Should().NotBeNull();
		h.Routing.Invocations.Should().BeEmpty();
	}

	[Test]
	public async Task A_failed_claim_is_reviewable_even_without_a_saved_call_or_desk_item()
	{
		var h = new Harness(IntakeDeskRecoveryKinds.SmsReview, bound: false);
		h.Report.State = (int)IntakeMessageStates.Failed;
		h.Report.DeskEscalatedOnUtc = Now;
		h.Messages.Setup(x => x.GetDeskRecoveryAsync(Department, h.Report.IntakeMessageId, Token)).ReturnsAsync(h.Report);
		h.Messages.Setup(x => x.TryReviewMissingIntakeAsync(h.Report, "supervisor", Now, Now.AddMinutes(-10), Token)).ReturnsAsync(true);

		var service = h.NewService();
		var review = await service.GetReviewAsync(Department, h.Report.IntakeMessageId, Now, Token);

		review.CanClose.Should().BeTrue();
		review.CallId.Should().BeNull();
		review.DeskItemId.Should().BeNull();
		(await service.ReviewMissingIntakeAsync(Department, h.Report.IntakeMessageId, "supervisor", Now, Token)).Should().BeTrue();
	}

	[Test]
	public async Task Unresolved_report_retries_supervisor_delivery_after_restart_and_records_the_escalation_once()
	{
		var h = new Harness(IntakeDeskRecoveryKinds.SmsReview);
		var item = new DispatcherQueueItem { DepartmentId = Department, CallId = CallId, DispatcherQueueItemId = "review", Version = 3 };
		h.Routing.Setup(x => x.EnqueueAsync(It.Is<DispatcherEnqueueRequest>(request => request.CallId == CallId &&
			request.IntakeRecoveryKind == IntakeDeskRecoveryKinds.SmsReview), Token)).ReturnsAsync(new DispatcherRouteResult { Item = item });
		h.Items.Setup(x => x.GetItemAsync("review", Token)).ReturnsAsync(item);
		h.Items.Setup(x => x.TryUpdateAsync(item, 3, Token)).ReturnsAsync(true);
		h.Notifier.SetupSequence(x => x.NotifyUnresolvedIntakeAsync(Department, h.Report.IntakeMessageId, "review", new[] { "supervisor" }, Token))
			.ReturnsAsync(false).ReturnsAsync(true);

		await h.NewService().RecoverAsync(Now, Token);
		h.Report.DeskEscalatedOnUtc.Should().BeNull();
		await h.NewService().RecoverAsync(Now.AddMinutes(3), Token);
		await h.NewService().RecoverAsync(Now.AddMinutes(6), Token);

		h.Report.DeskEscalatedOnUtc.Should().NotBeNull();
		item.EscalatedOn.Should().Be(h.Report.DeskEscalatedOnUtc);
		h.Notifier.Verify(x => x.NotifyUnresolvedIntakeAsync(Department, h.Report.IntakeMessageId, "review", new[] { "supervisor" }, Token), Times.Exactly(2));
		h.Events.Verify(x => x.TryInsertAsync(It.Is<DispatcherQueueEvent>(entry => entry.EventType == (int)DispatcherQueueEventTypes.Escalated &&
			entry.DispatcherQueueItemId == "review"), Token), Times.Once);
	}

	[Test]
	public async Task A_desk_routing_failure_does_not_block_supervisor_escalation_for_the_saved_call()
	{
		var h = new Harness(IntakeDeskRecoveryKinds.SmsReview);
		h.Routing.Setup(x => x.EnqueueAsync(It.IsAny<DispatcherEnqueueRequest>(), Token)).ThrowsAsync(new TimeoutException("routing down"));
		h.Notifier.Setup(x => x.NotifyUnresolvedIntakeAsync(Department, h.Report.IntakeMessageId, null, new[] { "supervisor" }, Token)).ReturnsAsync(true);

		await h.NewService().RecoverAsync(Now, Token);

		h.Report.DeskEscalatedOnUtc.Should().NotBeNull();
		h.Report.NextDeskRecoveryOnUtc.Should().NotBeNull();
	}

	[Test]
	public async Task A_pending_guided_report_returns_to_desk_review_after_its_linked_voice_leg_ends()
	{
		var h = new Harness(IntakeDeskRecoveryKinds.GuidedVoice);
		var leg = new HostedVoiceLeg(Department, "number", "account", VoiceSid, Caller, Number);
		var live = new DispatcherQueueItem { DepartmentId = Department, CallId = CallId, DispatcherQueueItemId = "live", ExternalReference = VoiceSid,
			Kind = (int)DispatcherQueueItemKinds.Voice, PrivateVoiceFallbackNumber = Number, State = (int)DispatcherQueueItemStates.Accepted };
		h.Guided.Setup(x => x.ReadGuidedReportRouteAsync(h.Call, Token)).ReturnsAsync(new HostedGuidedReportRoute(leg, "es", null));
		h.Items.SetupSequence(x => x.GetOpenByExternalReferenceAsync(Department, VoiceSid)).ReturnsAsync(live).ReturnsAsync((DispatcherQueueItem)null);
		h.Routing.Setup(x => x.LinkGuidedReportToLiveItemAsync(live, CallId, Token)).ReturnsAsync(true);
		await h.NewService().RecoverAsync(Now, Token);
		h.Report.NextDeskRecoveryOnUtc.Should().NotBeNull();
		h.Routing.Verify(x => x.EnqueueAsync(It.IsAny<DispatcherEnqueueRequest>(), Token), Times.Never);

		await h.NewService().RecoverAsync(Now.AddMinutes(3), Token);

		h.Routing.Verify(x => x.EnqueueAsync(It.Is<DispatcherEnqueueRequest>(request => request.CallId == CallId &&
			request.IntakeRecoveryKind == IntakeDeskRecoveryKinds.GuidedVoice && request.Kind == DispatcherQueueItemKinds.PendingCall), Token), Times.Once);
	}

	[Test]
	public async Task A_completed_voice_report_repairs_the_session_without_offering_the_call_again()
	{
		var h = new Harness(IntakeDeskRecoveryKinds.Voice);
		h.Call.State = (int)CallStates.Active;
		var session = new VoiceIntakeSession { DepartmentId = Department, ProviderCallId = VoiceSid, FromNumber = Caller, ToNumber = Number };
		h.Sessions.Setup(x => x.GetByProviderCallIdAsync(VoiceSid)).ReturnsAsync(session);
		h.Sessions.Setup(x => x.RestoreCompletedCallAsync(session, CallId, It.IsAny<DateTime>(), Token)).ReturnsAsync(true);

		await h.NewService().RecoverAsync(Now, Token);

		h.Report.NextDeskRecoveryOnUtc.Should().BeNull();
		h.Routing.Invocations.Should().BeEmpty();
		h.Notifier.Invocations.Should().BeEmpty();
	}

	private sealed class Harness
	{
		public readonly Mock<IIntakeMessagesRepository> Messages = new();
		public readonly Mock<IIntakeChannelsRepository> Channels = new();
		public readonly Mock<IVoiceIntakeSessionsRepository> Sessions = new();
		public readonly Mock<IDispatcherQueueItemsRepository> Items = new();
		public readonly Mock<ICallsService> Calls = new();
		public readonly Mock<IIntakeConversationService> Conversations = new();
		public readonly Mock<IHostedDispatchVoiceIntakeService> Guided = new();
		public readonly Mock<IDispatcherRoutingService> Routing = new();
		public readonly Mock<IDispatcherDeskConfigService> Configuration = new();
		public readonly Mock<IDispatcherPresenceService> Presence = new();
		public readonly Mock<IDispatcherDeskNotifier> Notifier = new();
		public readonly Mock<IDispatcherQueueEventsRepository> Events = new();
		public readonly IntakeChannel Channel = new() { DepartmentId = Department, IntakeChannelId = "channel", Address = Number, IsEnabled = true };
		public readonly IntakeMessage Report;
		public readonly Call Call;

		public Harness(IntakeDeskRecoveryKinds kind, bool bound = true)
		{
			var voice = kind is IntakeDeskRecoveryKinds.GuidedVoice or IntakeDeskRecoveryKinds.Voice;
			var source = voice ? CallSources.VoiceIntake : CallSources.Intake;
			Report = new IntakeMessage { DepartmentId = Department, IntakeMessageId = Guid.NewGuid().ToString("D"), IntakeChannelId = Channel.IntakeChannelId,
				ProviderMessageId = voice ? VoiceSid : "SM11111111111111111111111111111111", CallId = bound ? CallId : null, Sender = Caller,
				DeskRecoveryKind = (int)kind, ReceivedOn = Now.AddMinutes(-5), NextDeskRecoveryOnUtc = Now };
			Call = new Call { DepartmentId = Department, CallId = CallId, SourceIdentifier = Report.ProviderMessageId,
				CallSource = (int)source, State = (int)CallStates.Pending };
			Messages.Setup(x => x.ListDueDeskRecoveryAsync(It.IsAny<DateTime>(), It.IsAny<int>(), Token))
				.ReturnsAsync((DateTime now, int _, CancellationToken _) => Report.NextDeskRecoveryOnUtc <= now ? [Report] : []);
			Messages.Setup(x => x.TryMoveDeskRecoveryAsync(Report, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), Token))
				.ReturnsAsync((IntakeMessage _, DateTime? due, DateTime? escalated, CancellationToken _) =>
				{
					Report.NextDeskRecoveryOnUtc = due;
					Report.DeskEscalatedOnUtc ??= escalated;
					return true;
				});
			Messages.Setup(x => x.GetUnclaimedIntakeCallIdAsync(Department, Report.ProviderMessageId, It.IsAny<int[]>(), It.IsAny<DateTime>(), Token)).ReturnsAsync(CallId);
			Messages.Setup(x => x.CompleteAsync(Report.IntakeMessageId, (int)IntakeMessageStates.CallCreated, CallId, "DeskRecovery", It.IsAny<DateTime>(), Token)).ReturnsAsync(true);
			Calls.Setup(x => x.GetCallByIdAsync(CallId, true)).ReturnsAsync(Call);
			Channels.Setup(x => x.GetByIdAsync(Channel.IntakeChannelId)).ReturnsAsync(Channel);
			Configuration.Setup(x => x.GetConfigAsync(Department, It.IsAny<bool>())).ReturnsAsync(new DispatcherDeskConfig());
			Presence.Setup(x => x.GetSupervisorUserIdsAsync(Department, It.IsAny<DateTime>())).ReturnsAsync(["supervisor"]);
		}

		public IntakeDeskRecoveryService NewService() => new(Messages.Object, Channels.Object, Sessions.Object, Items.Object, new(() => Calls.Object),
			Conversations.Object, Guided.Object, Routing.Object, Configuration.Object, Presence.Object, Notifier.Object, Events.Object);
	}
}
