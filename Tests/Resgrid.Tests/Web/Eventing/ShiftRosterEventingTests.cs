extern alias Eventing;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Services;
using EventingHubs = Eventing::Resgrid.Web.Eventing.Hubs;
using EventingServices = Eventing::Resgrid.Web.Eventing.Services;
using EventingWorker = Eventing::Resgrid.Web.Eventing.Worker;

namespace Resgrid.Tests.Web.Eventing
{
	/// <summary>
	/// Shifts SM1 realtime: ShiftRosterUpdatedEvent (EventingTypes 22) rides the eventing rail (OutboundEventProvider -> RabbitTopicProvider ->
	/// EventingTopic -> RabbitInboundEventProvider -> Eventing Worker) and reaches the department's SignalR group as <c>shiftRosterUpdated</c>
	/// (shift day id or empty, payload { shiftId, shiftDayId, day, change }), never with names.
	/// </summary>
	[TestFixture]
	public class ShiftRosterEventingTests
	{
		private const int DepartmentId = 42;

		[Test]
		public void Eventing_type_value_is_pinned()
		{
			((int)EventingTypes.ShiftRosterUpdated).Should().Be(22);
		}

		[Test]
		public void Outbound_provider_listens_for_the_shift_roster_event()
		{
			var aggregator = new Mock<IEventAggregator>();

			_ = new OutboundEventProvider(aggregator.Object, Mock.Of<IOutboundQueueProvider>(), Mock.Of<ISignalrProvider>());

			aggregator.Verify(x => x.AddAsyncListener(It.IsAny<Func<ShiftRosterUpdatedEvent, Task>>(), It.IsAny<Action<Exception>>()), Times.Once);
		}

		[Test]
		public void A_day_change_carries_the_day_id_and_a_camel_cased_payload_with_ids_and_the_local_day_only()
		{
			var e = ShiftRosterUpdatedEvent.ForDay(DepartmentId, 12, 345, new DateTime(2026, 12, 8, 7, 0, 0), ShiftRosterChanges.Assigned);

			e.ItemId.Should().Be("345");
			var payload = JObject.Parse(e.ToPayload());
			payload.Properties().Select(x => x.Name).Should().BeEquivalentTo("shiftId", "shiftDayId", "day", "change");
			payload["shiftId"]!.Value<int>().Should().Be(12);
			payload["shiftDayId"]!.Value<int>().Should().Be(345);
			payload["day"]!.Value<string>().Should().Be("2026-12-08");
			payload["change"]!.Value<string>().Should().Be("assigned");
		}

		[Test]
		public void A_shift_wide_change_has_an_empty_item_id_day_zero_and_a_null_day()
		{
			var e = ShiftRosterUpdatedEvent.ForShift(DepartmentId, 12, ShiftRosterChanges.Days);

			e.ItemId.Should().Be("");
			var payload = JObject.Parse(e.ToPayload());
			payload["shiftDayId"]!.Value<int>().Should().Be(0);
			payload["day"]!.Type.Should().Be(JTokenType.Null);
			payload["change"]!.Value<string>().Should().Be("days");
		}

		[Test]
		public void A_missing_change_code_reads_updated()
		{
			JObject.Parse(new ShiftRosterUpdatedEvent { DepartmentId = DepartmentId, ShiftId = 1 }.ToPayload())["change"]!.Value<string>().Should().Be("updated");
		}

		[Test]
		public async Task Roster_event_goes_to_the_department_group_with_day_id_and_payload()
		{
			using var harness = await Harness.StartAsync();

			harness.RosterHandler.Should().NotBeNull("the eventing worker must register for shift roster events");
			await harness.RosterHandler(DepartmentId, "345", "{\"shiftId\":12,\"shiftDayId\":345,\"day\":\"2026-12-08\",\"change\":\"assigned\"}");

			harness.GroupNames.Should().Contain(DepartmentId.ToString());
			harness.Sent.Should().ContainSingle(x => x.Method == "shiftRosterUpdated");
			harness.Sent.Single().Args.Should().Equal("345", "{\"shiftId\":12,\"shiftDayId\":345,\"day\":\"2026-12-08\",\"change\":\"assigned\"}");
		}

		[Test]
		public async Task A_shift_wide_roster_event_sends_an_empty_id_never_null()
		{
			using var harness = await Harness.StartAsync();

			await harness.RosterHandler(DepartmentId, null, "{}");

			harness.Sent.Should().ContainSingle(x => x.Method == "shiftRosterUpdated");
			harness.Sent.Single().Args[0].Should().Be("", "clients key on a string, never null");
		}

		private sealed class Harness : IDisposable
		{
			private readonly CancellationTokenSource _stop = new CancellationTokenSource();
			private EventingWorker _worker;
			private ServiceProvider _services;

			public Func<int, string, string, Task> RosterHandler { get; private set; }
			public List<string> GroupNames { get; } = new List<string>();
			public List<(string Method, object[] Args)> Sent { get; } = new List<(string, object[])>();

			public static async Task<Harness> StartAsync()
			{
				var harness = new Harness();

				var inbound = new Mock<IRabbitInboundEventProvider>();
				inbound.Setup(x => x.RegisterForShiftRosterEvents(It.IsAny<Func<int, string, string, Task>>()))
					.Callback((Func<int, string, string, Task> handler) => harness.RosterHandler = handler);
				inbound.Setup(x => x.Start(It.IsAny<string>(), It.IsAny<string>())).Returns(Task.CompletedTask);
				inbound.Setup(x => x.IsConnected()).Returns(true);

				var proxy = new Mock<IClientProxy>();
				proxy.Setup(x => x.SendCoreAsync(It.IsAny<string>(), It.IsAny<object[]>(), It.IsAny<CancellationToken>()))
					.Callback((string method, object[] args, CancellationToken _) => harness.Sent.Add((method, args)))
					.Returns(Task.CompletedTask);

				var clients = new Mock<IHubClients>();
				clients.Setup(x => x.Group(It.IsAny<string>()))
					.Callback((string group) => harness.GroupNames.Add(group))
					.Returns(proxy.Object);

				var eventingHub = new Mock<IHubContext<EventingHubs.EventingHub>>();
				eventingHub.Setup(x => x.Clients).Returns(clients.Object);

				harness._services = new ServiceCollection().AddSingleton(inbound.Object).BuildServiceProvider();
				harness._worker = new EventingWorker(harness._services, eventingHub.Object, Mock.Of<IHubContext<EventingHubs.GeolocationHub>>(),
					Mock.Of<IHubContext<EventingHubs.ChatHub>>(), new EventingServices.GeolocationBroadcaster(Mock.Of<ILocationVisibilityService>()),
					new SessionConnectionRegistry());

				await harness._worker.StartAsync(harness._stop.Token);

				return harness;
			}

			public void Dispose()
			{
				_stop.Cancel();
				try
				{
					_worker?.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
				}
				catch (OperationCanceledException)
				{
				}

				_worker?.Dispose();
				_services?.Dispose();
				_stop.Dispose();
			}
		}
	}
}
