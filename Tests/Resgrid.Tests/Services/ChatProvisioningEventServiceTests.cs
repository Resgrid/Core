using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public class ChatProvisioningEventServiceTests
	{
		private static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(10);

		private EventAggregator _eventAggregator;
		private Mock<IChatChannelService> _chatChannelService;
		private Mock<IIncidentCommandService> _incidentCommandService;
		private Mock<IChatChannelRepository> _chatChannelRepository;
		private Mock<IChatPermissionService> _chatPermissionService;
		private Mock<ICallsService> _callsService;
		private IContainer _container;

		[SetUp]
		public void SetUp()
		{
			// The real aggregator, not a mock: the bug this guards against is a listener registered on one of
			// its two rails (sync MessageHub / async listener dictionary) while every producer publishes on the
			// other, which a mocked IEventAggregator can never show.
			_eventAggregator = new EventAggregator();
			_chatChannelService = new Mock<IChatChannelService>();
			_incidentCommandService = new Mock<IIncidentCommandService>();
			_chatChannelRepository = new Mock<IChatChannelRepository>();
			_chatPermissionService = new Mock<IChatPermissionService>();
			_callsService = new Mock<ICallsService>();

			var builder = new ContainerBuilder();
			builder.RegisterInstance(_chatChannelService.Object).As<IChatChannelService>();
			builder.RegisterInstance(_incidentCommandService.Object).As<IIncidentCommandService>();
			builder.RegisterInstance(_chatChannelRepository.Object).As<IChatChannelRepository>();
			builder.RegisterInstance(_chatPermissionService.Object).As<IChatPermissionService>();
			builder.RegisterInstance(_callsService.Object).As<ICallsService>();
			_container = builder.Build();

			_ = new ChatProvisioningEventService(_eventAggregator, _container);
		}

		[TearDown]
		public void TearDown()
		{
			_container?.Dispose();
		}

		[Test]
		public void constructor_should_leave_incident_authorization_updates_to_the_eventing_worker()
		{
			var eventAggregator = new Mock<IEventAggregator>();
			var lifetimeScope = new Mock<ILifetimeScope>();

			_ = new ChatProvisioningEventService(eventAggregator.Object, lifetimeScope.Object);

			eventAggregator.Verify(x => x.AddListener(
				It.IsAny<Action<IncidentCommandUpdatedEvent>>()), Times.Never);
		}

		[Test]
		public async Task call_added_raised_with_SendMessage_should_ensure_the_incident_channel()
		{
			var call = ActiveCall();
			var ensured = Signal<(int, int, string)>();
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback<int, int, string, CancellationToken>((departmentId, callId, name, _) => ensured.TrySetResult((departmentId, callId, name)))
				.ReturnsAsync(new ChatChannel());

			_eventAggregator.SendMessage(new CallAddedEvent { DepartmentId = call.DepartmentId, Call = call });

			(await Completes(ensured)).Should().Be((call.DepartmentId, call.CallId, call.GetDisplayName()));
		}

		[Test]
		public async Task call_updated_raised_with_SendMessage_should_ensure_the_incident_channel_for_an_active_call()
		{
			var call = ActiveCall();
			var ensured = Signal<int>();
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelAsync(call.DepartmentId, call.CallId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback(() => ensured.TrySetResult(call.CallId))
				.ReturnsAsync(new ChatChannel());

			_eventAggregator.SendMessage(new CallUpdatedEvent { DepartmentId = call.DepartmentId, Call = call });

			(await Completes(ensured)).Should().Be(call.CallId);
		}

		[Test]
		public async Task call_closed_raised_with_SendMessage_should_archive_the_incident_channels()
		{
			var call = ActiveCall();
			var archived = Signal<(int, bool)>();
			_chatChannelService
				.Setup(x => x.SetIncidentChannelsArchivedAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<int, bool, CancellationToken>((callId, value, _) => archived.TrySetResult((callId, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new CallClosedEvent { DepartmentId = call.DepartmentId, Call = call });

			(await Completes(archived)).Should().Be((call.CallId, true));
		}

		[Test]
		public async Task command_established_raised_with_SendMessage_should_ensure_the_command_channels()
		{
			var command = new IncidentCommand { IncidentCommandId = "ic-1", DepartmentId = 7, CallId = 42 };
			var nodes = new List<CommandStructureNode> { new CommandStructureNode { CommandStructureNodeId = "lane-1" } };
			_incidentCommandService.Setup(x => x.GetCommandByIdAsync("ic-1")).ReturnsAsync(command);
			_incidentCommandService.Setup(x => x.GetNodesForCallAsync(7, 42)).ReturnsAsync(nodes);
			var ensured = Signal<(IncidentCommand, IEnumerable<CommandStructureNode>)>();
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelsAsync(It.IsAny<IncidentCommand>(), It.IsAny<IEnumerable<CommandStructureNode>>(), It.IsAny<CancellationToken>()))
				.Callback<IncidentCommand, IEnumerable<CommandStructureNode>, CancellationToken>((c, n, _) => ensured.TrySetResult((c, n)))
				.Returns(Task.CompletedTask);

			_eventAggregator.SendMessage(new CommandEstablishedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			var (ensuredCommand, ensuredNodes) = await Completes(ensured);
			ensuredCommand.Should().BeSameAs(command);
			ensuredNodes.Should().BeSameAs(nodes);
		}

		[Test]
		public async Task incident_closed_raised_with_SendMessage_should_archive_the_command_channels()
		{
			var archived = Signal<(string, bool)>();
			_chatChannelService
				.Setup(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<string, bool, CancellationToken>((id, value, _) => archived.TrySetResult((id, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new IncidentClosedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			(await Completes(archived)).Should().Be(("ic-1", true));
		}

		[Test]
		public async Task incident_reopened_raised_with_SendMessage_should_thaw_command_and_open_call_channels()
		{
			_callsService.Setup(x => x.GetCallByIdAsync(42, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 42, DepartmentId = 7 });
			var commandThawed = Signal<(string, bool)>();
			var callThawed = Signal<(int, bool)>();
			_chatChannelService
				.Setup(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<string, bool, CancellationToken>((id, value, _) => commandThawed.TrySetResult((id, value)))
				.ReturnsAsync(true);
			_chatChannelService
				.Setup(x => x.SetIncidentChannelsArchivedAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<int, bool, CancellationToken>((callId, value, _) => callThawed.TrySetResult((callId, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new IncidentReopenedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			(await Completes(commandThawed)).Should().Be(("ic-1", false));
			(await Completes(callThawed)).Should().Be((42, false));
		}

		[Test]
		public async Task lane_lead_changed_raised_with_SendMessage_should_invalidate_leads_and_lane_channel_permissions()
		{
			_chatChannelRepository.Setup(x => x.GetByCallIdAndTypeAsync(42, (int)ChatChannelType.IncidentLeads))
				.ReturnsAsync(new ChatChannel { ChatChannelId = "leads" });
			_chatChannelRepository.Setup(x => x.GetByCommandStructureNodeIdAsync("lane-1"))
				.ReturnsAsync(new ChatChannel { ChatChannelId = "lane" });
			var invalidated = new List<string>();
			var bothInvalidated = Signal<bool>();
			_chatPermissionService
				.Setup(x => x.InvalidateChannelCacheAsync(It.IsAny<string>()))
				.Callback<string>(id =>
				{
					lock (invalidated)
					{
						invalidated.Add(id);
						if (invalidated.Count == 2)
							bothInvalidated.TrySetResult(true);
					}
				})
				.Returns(Task.CompletedTask);

			_eventAggregator.SendMessage(new LaneLeadChangedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1", CommandStructureNodeId = "lane-1" });

			await Completes(bothInvalidated);
			invalidated.Should().BeEquivalentTo(new[] { "leads", "lane" });
		}

		[Test]
		public void SendMessage_should_not_wait_for_chat_provisioning_to_finish()
		{
			// Hand-off, not a blocking bridge: a slow chat backend must not hold up the call save that raised the event.
			var neverCompletes = new TaskCompletionSource<ChatChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Returns(neverCompletes.Task);
			var call = ActiveCall();

			var publish = Task.Run(() => _eventAggregator.SendMessage(new CallAddedEvent { DepartmentId = call.DepartmentId, Call = call }));

			publish.Wait(HandlerTimeout).Should().BeTrue("SendMessage should return while the chat work is still pending");
			_chatChannelService.Verify(x => x.EnsureIncidentChannelAsync(call.DepartmentId, call.CallId, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
			neverCompletes.TrySetResult(new ChatChannel());
		}

		[Test]
		public void a_chat_failure_should_not_reach_the_publisher_or_other_listeners()
		{
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("Chat store is down."));
			var otherListenerRan = false;
			_eventAggregator.AddListener<CallAddedEvent>(_ => otherListenerRan = true);
			var call = ActiveCall();

			Action publish = () => _eventAggregator.SendMessage(new CallAddedEvent { DepartmentId = call.DepartmentId, Call = call });

			publish.Should().NotThrow();
			otherListenerRan.Should().BeTrue();
		}

		[TestCase(CallStates.Closed)]
		[TestCase(CallStates.Cancelled)]
		[TestCase(CallStates.Unfounded)]
		[TestCase(CallStates.Founded)]
		[TestCase(CallStates.Minor)]
		[TestCase(CallStates.Transferred)]
		[TestCase(CallStates.FalseAlarm)]
		public void call_added_for_a_closed_call_should_not_provision_a_channel(CallStates state)
		{
			// An archived call is saved closed and raises CallAddedEvent; no CallClosedEvent follows to archive a channel made for it.
			var call = ActiveCall();
			call.State = (int)state;

			_eventAggregator.SendMessage(new CallAddedEvent { DepartmentId = call.DepartmentId, Call = call });

			_chatChannelService.Verify(x => x.EnsureIncidentChannelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public void call_added_for_a_deleted_call_should_not_provision_a_channel()
		{
			var call = ActiveCall();
			call.IsDeleted = true;

			_eventAggregator.SendMessage(new CallAddedEvent { DepartmentId = call.DepartmentId, Call = call });

			_chatChannelService.Verify(x => x.EnsureIncidentChannelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task call_added_should_archive_the_channel_when_the_call_closed_while_it_was_provisioned()
		{
			// The close's archive ran over the rows that existed then; the channel created after it must not stay live.
			var call = ActiveCall();
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChatChannel());
			_callsService.Setup(x => x.GetCallByIdAsync(call.CallId, It.IsAny<bool>()))
				.ReturnsAsync(new Call { CallId = call.CallId, DepartmentId = call.DepartmentId, State = (int)CallStates.Closed });
			var archived = Signal<(int, bool)>();
			_chatChannelService
				.Setup(x => x.SetIncidentChannelsArchivedAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<int, bool, CancellationToken>((callId, value, _) => archived.TrySetResult((callId, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new CallAddedEvent { DepartmentId = call.DepartmentId, Call = call });

			(await Completes(archived)).Should().Be((call.CallId, true));
		}

		[Test]
		public async Task call_closed_should_not_archive_a_call_that_was_reopened_since()
		{
			var call = ActiveCall();
			_callsService.Setup(x => x.GetCallByIdAsync(call.CallId, It.IsAny<bool>())).ReturnsAsync(ActiveCall());
			var ensured = Signal<int>();
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback(() => ensured.TrySetResult(call.CallId))
				.ReturnsAsync(new ChatChannel());

			_eventAggregator.SendMessage(new CallClosedEvent { DepartmentId = call.DepartmentId, Call = new Call { CallId = call.CallId, DepartmentId = call.DepartmentId, State = (int)CallStates.Closed } });
			// Handled after the close (same call, one at a time), so once it runs the close handler has finished.
			_eventAggregator.SendMessage(new CallUpdatedEvent { DepartmentId = call.DepartmentId, Call = ActiveCall() });

			await Completes(ensured);
			_chatChannelService.Verify(x => x.SetIncidentChannelsArchivedAsync(call.CallId, true, It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task command_established_should_archive_the_channels_when_the_command_closed_while_they_were_provisioned()
		{
			var nodes = new List<CommandStructureNode>();
			_incidentCommandService.SetupSequence(x => x.GetCommandByIdAsync("ic-1"))
				.ReturnsAsync(new IncidentCommand { IncidentCommandId = "ic-1", DepartmentId = 7, CallId = 42, Status = (int)IncidentCommandStatus.Active })
				.ReturnsAsync(new IncidentCommand { IncidentCommandId = "ic-1", DepartmentId = 7, CallId = 42, Status = (int)IncidentCommandStatus.Closed });
			_incidentCommandService.Setup(x => x.GetNodesForCallAsync(7, 42)).ReturnsAsync(nodes);
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelsAsync(It.IsAny<IncidentCommand>(), It.IsAny<IEnumerable<CommandStructureNode>>(), It.IsAny<CancellationToken>()))
				.Returns(Task.CompletedTask);
			var archived = Signal<(string, bool)>();
			_chatChannelService
				.Setup(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<string, bool, CancellationToken>((id, value, _) => archived.TrySetResult((id, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new CommandEstablishedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			(await Completes(archived)).Should().Be(("ic-1", true));
		}

		[Test]
		public async Task a_close_handled_after_the_reopen_that_followed_it_should_leave_the_command_channels_live()
		{
			// Close then reopen, published back to back. The close handler is held at its read; the reopen must wait for it
			// (one handler per command at a time), and both settle on the command as it is now: reopened, so thawed.
			var closeRead = new TaskCompletionSource<IncidentCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
			var reads = 0;
			var firstReadStarted = Signal<bool>();
			_incidentCommandService.Setup(x => x.GetCommandByIdAsync("ic-1"))
				.Returns(() =>
				{
					if (Interlocked.Increment(ref reads) == 1)
					{
						firstReadStarted.TrySetResult(true);
						return closeRead.Task;
					}

					return Task.FromResult(new IncidentCommand { IncidentCommandId = "ic-1", Status = (int)IncidentCommandStatus.Active });
				});
			var thawed = Signal<(string, bool)>();
			_chatChannelService
				.Setup(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
				.Callback<string, bool, CancellationToken>((id, value, _) => thawed.TrySetResult((id, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new IncidentClosedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });
			await Completes(firstReadStarted);
			_eventAggregator.SendMessage(new IncidentReopenedEvent { DepartmentId = 7, CallId = 0, IncidentCommandId = "ic-1" });

			await Task.Delay(200);
			Volatile.Read(ref reads).Should().Be(1, "the reopen handler waits for the close handler of the same command");

			closeRead.SetResult(new IncidentCommand { IncidentCommandId = "ic-1", Status = (int)IncidentCommandStatus.Active });

			(await Completes(thawed)).Should().Be(("ic-1", false));
			_chatChannelService.Verify(x => x.SetCommandChannelsArchivedAsync("ic-1", true, It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task incident_closed_should_archive_a_command_that_is_still_closed()
		{
			_incidentCommandService.Setup(x => x.GetCommandByIdAsync("ic-1"))
				.ReturnsAsync(new IncidentCommand { IncidentCommandId = "ic-1", Status = (int)IncidentCommandStatus.Closed });
			var archived = Signal<(string, bool)>();
			_chatChannelService
				.Setup(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<string, bool, CancellationToken>((id, value, _) => archived.TrySetResult((id, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new IncidentClosedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			(await Completes(archived)).Should().Be(("ic-1", true));
		}

		[Test]
		public async Task call_updated_for_a_reopened_call_should_thaw_its_archived_incident_channel()
		{
			// PR #598 round 3 (A19): Dispatch reopens a call with only a CallUpdatedEvent; the close had archived the call-wide channel.
			var call = ActiveCall();
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelAsync(call.DepartmentId, call.CallId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChatChannel { ChatChannelId = "incident", CallId = call.CallId, IsArchived = true });
			_callsService.Setup(x => x.GetCallByIdAsync(call.CallId, It.IsAny<bool>())).ReturnsAsync(ActiveCall());
			var written = Signal<(int, bool)>();
			_chatChannelService
				.Setup(x => x.SetIncidentChannelsArchivedAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<int, bool, CancellationToken>((callId, value, _) => written.TrySetResult((callId, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new CallUpdatedEvent { DepartmentId = call.DepartmentId, Call = call });

			(await Completes(written)).Should().Be((call.CallId, false));
		}

		[Test]
		public async Task call_updated_should_not_write_the_archive_state_of_a_live_channel_on_a_running_call()
		{
			// Every call edit raises CallUpdatedEvent; a live channel on a running call needs no write.
			var call = ActiveCall();
			var ensures = 0;
			var secondEnsure = Signal<bool>();
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelAsync(call.DepartmentId, call.CallId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback(() =>
				{
					if (Interlocked.Increment(ref ensures) == 2)
						secondEnsure.TrySetResult(true);
				})
				.ReturnsAsync(new ChatChannel { ChatChannelId = "incident", CallId = call.CallId });
			_callsService.Setup(x => x.GetCallByIdAsync(call.CallId, It.IsAny<bool>())).ReturnsAsync(ActiveCall());

			_eventAggregator.SendMessage(new CallUpdatedEvent { DepartmentId = call.DepartmentId, Call = call });
			// Same call, one handler at a time: the second ensure starts only once the first handler has finished.
			_eventAggregator.SendMessage(new CallUpdatedEvent { DepartmentId = call.DepartmentId, Call = call });

			await Completes(secondEnsure);
			_chatChannelService.Verify(x => x.SetIncidentChannelsArchivedAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task call_closed_should_still_archive_when_the_call_cannot_be_read()
		{
			// PR #598 round 3 (M7): the read is only a shortcut; the archive checks the call itself, so a failed read must not drop it.
			var call = ActiveCall();
			_callsService.Setup(x => x.GetCallByIdAsync(call.CallId, It.IsAny<bool>())).ThrowsAsync(new TimeoutException("Database timeout."));
			var archived = Signal<(int, bool)>();
			_chatChannelService
				.Setup(x => x.SetIncidentChannelsArchivedAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<int, bool, CancellationToken>((callId, value, _) => archived.TrySetResult((callId, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new CallClosedEvent { DepartmentId = call.DepartmentId, Call = new Call { CallId = call.CallId, DepartmentId = call.DepartmentId, State = (int)CallStates.Closed } });

			(await Completes(archived)).Should().Be((call.CallId, true));
		}

		[Test]
		public async Task incident_closed_should_still_archive_when_the_command_cannot_be_read()
		{
			_incidentCommandService.Setup(x => x.GetCommandByIdAsync("ic-1")).ThrowsAsync(new TimeoutException("Database timeout."));
			var archived = Signal<(string, bool)>();
			_chatChannelService
				.Setup(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback<string, bool, CancellationToken>((id, value, _) => archived.TrySetResult((id, value)))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new IncidentClosedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			(await Completes(archived)).Should().Be(("ic-1", true));
		}

		[Test]
		public async Task command_established_should_archive_the_call_channels_when_the_command_and_then_the_call_closed_while_they_were_provisioned()
		{
			// PR #598 round 3 (A21): the ensure can create the call-wide channel, which has no command id, after the call's close ran.
			_incidentCommandService.SetupSequence(x => x.GetCommandByIdAsync("ic-1"))
				.ReturnsAsync(new IncidentCommand { IncidentCommandId = "ic-1", DepartmentId = 7, CallId = 42, Status = (int)IncidentCommandStatus.Active })
				.ReturnsAsync(new IncidentCommand { IncidentCommandId = "ic-1", DepartmentId = 7, CallId = 42, Status = (int)IncidentCommandStatus.Closed });
			_incidentCommandService.Setup(x => x.GetNodesForCallAsync(7, 42)).ReturnsAsync(new List<CommandStructureNode>());
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelsAsync(It.IsAny<IncidentCommand>(), It.IsAny<IEnumerable<CommandStructureNode>>(), It.IsAny<CancellationToken>()))
				.Returns(Task.CompletedTask);
			_chatChannelService
				.Setup(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_callsService.Setup(x => x.GetCallByIdAsync(42, It.IsAny<bool>()))
				.ReturnsAsync(new Call { CallId = 42, DepartmentId = 7, State = (int)CallStates.Closed });
			var archived = Signal<int>();
			_chatChannelService
				.Setup(x => x.ArchiveCallWideChannelsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.Callback<int, CancellationToken>((callId, _) => archived.TrySetResult(callId))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new CommandEstablishedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			(await Completes(archived)).Should().Be(42);
			_chatChannelService.Verify(x => x.SetCommandChannelsArchivedAsync("ic-1", true, It.IsAny<CancellationToken>()), Times.Once);
			// PR #598 round 4 (N1): this handler can run after a later command on the call made its own channels, so it never
			// sweeps every channel of the call.
			_chatChannelService.Verify(x => x.SetIncidentChannelsArchivedAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task command_established_should_still_archive_the_call_wide_channel_when_the_call_cannot_be_read()
		{
			// PR #598 round 4 (K2): the read is a shortcut; the archive checks the call itself, so a failed read does not drop it.
			_incidentCommandService.SetupSequence(x => x.GetCommandByIdAsync("ic-1"))
				.ReturnsAsync(new IncidentCommand { IncidentCommandId = "ic-1", DepartmentId = 7, CallId = 42, Status = (int)IncidentCommandStatus.Active })
				.ReturnsAsync(new IncidentCommand { IncidentCommandId = "ic-1", DepartmentId = 7, CallId = 42, Status = (int)IncidentCommandStatus.Closed });
			_incidentCommandService.Setup(x => x.GetNodesForCallAsync(7, 42)).ReturnsAsync(new List<CommandStructureNode>());
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelsAsync(It.IsAny<IncidentCommand>(), It.IsAny<IEnumerable<CommandStructureNode>>(), It.IsAny<CancellationToken>()))
				.Returns(Task.CompletedTask);
			_chatChannelService
				.Setup(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_callsService.Setup(x => x.GetCallByIdAsync(42, It.IsAny<bool>())).ThrowsAsync(new TimeoutException("database busy"));
			var archived = Signal<int>();
			_chatChannelService
				.Setup(x => x.ArchiveCallWideChannelsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.Callback<int, CancellationToken>((callId, _) => archived.TrySetResult(callId))
				.ReturnsAsync(true);

			_eventAggregator.SendMessage(new CommandEstablishedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			(await Completes(archived)).Should().Be(42);
		}

		[Test]
		public async Task command_established_on_a_closed_call_should_leave_an_active_commands_channels_live()
		{
			// An active command's channels stay live even when the call is closed (as a reopened command's are), so the call check
			// runs only once the command itself is closed.
			var reads = 0;
			var thirdRead = Signal<bool>();
			_incidentCommandService.Setup(x => x.GetCommandByIdAsync("ic-1"))
				.Returns(() =>
				{
					if (Interlocked.Increment(ref reads) == 3)
						thirdRead.TrySetResult(true);
					return Task.FromResult(new IncidentCommand { IncidentCommandId = "ic-1", DepartmentId = 7, CallId = 42, Status = (int)IncidentCommandStatus.Active });
				});
			_incidentCommandService.Setup(x => x.GetNodesForCallAsync(7, 42)).ReturnsAsync(new List<CommandStructureNode>());
			_chatChannelService
				.Setup(x => x.EnsureIncidentChannelsAsync(It.IsAny<IncidentCommand>(), It.IsAny<IEnumerable<CommandStructureNode>>(), It.IsAny<CancellationToken>()))
				.Returns(Task.CompletedTask);
			_callsService.Setup(x => x.GetCallByIdAsync(42, It.IsAny<bool>()))
				.ReturnsAsync(new Call { CallId = 42, DepartmentId = 7, State = (int)CallStates.Closed });

			_eventAggregator.SendMessage(new CommandEstablishedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });
			// Same command, one handler at a time: the second handler's first read (the third in all) waits for the first handler.
			_eventAggregator.SendMessage(new CommandEstablishedEvent { DepartmentId = 7, CallId = 42, IncidentCommandId = "ic-1" });

			await Completes(thirdRead);
			_chatChannelService.Verify(x => x.SetIncidentChannelsArchivedAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
			_chatChannelService.Verify(x => x.ArchiveCallWideChannelsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
			_chatChannelService.Verify(x => x.SetCommandChannelsArchivedAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task keyed_gates_should_run_one_holder_per_key_and_forget_released_keys()
		{
			var gates = new ChatProvisioningEventService.KeyedGates();

			var first = await gates.EnterAsync("call:42");
			var second = gates.EnterAsync("call:42");
			var other = await gates.EnterAsync("command:ic-1");

			second.IsCompleted.Should().BeFalse("a second holder of the same key waits");
			gates.Count.Should().Be(2);

			first.Dispose();
			var secondHandle = await second.WaitAsync(HandlerTimeout);
			gates.Count.Should().Be(2, "the key is still held by the second entrant");

			secondHandle.Dispose();
			secondHandle.Dispose();
			other.Dispose();
			gates.Count.Should().Be(0, "a key nobody holds or waits for is removed, so the map never grows with every call seen");
		}

		private static Call ActiveCall()
		{
			return new Call { CallId = 42, DepartmentId = 7, Name = "Structure Fire", Number = "26-100", State = (int)CallStates.Active };
		}

		private static TaskCompletionSource<T> Signal<T>()
		{
			return new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
		}

		private static async Task<T> Completes<T>(TaskCompletionSource<T> signal)
		{
			var finished = await Task.WhenAny(signal.Task, Task.Delay(HandlerTimeout));
			finished.Should().BeSameAs(signal.Task, "the chat provisioning handler should run for an event raised with SendMessage");
			return await signal.Task;
		}
	}
}
