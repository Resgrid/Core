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
