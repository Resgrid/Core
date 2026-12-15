using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Providers.Bus.Rabbit;
using Resgrid.Services;

namespace Resgrid.Tests.Providers
{
	/// <summary>
	/// Writes publish to RabbitMQ after their database commit, so a broker that is down must not hold the request open.
	/// Found on the 2026-12-08 Shifts walk: with a relay on 5672 and the broker container stopped, saving a shift day, a
	/// sign-up or a status hung until the broker came back. RabbitMQ.Client 7.1.2's CreateConnectionAsync never returns
	/// against a peer that accepts TCP but never speaks AMQP (its HandshakeContinuationTimeout does not apply; a cancelled
	/// token is honoured about five seconds late), and RabbitConnection held its connect lock across that call, so every
	/// publisher queued behind it. These tests stand up exactly that peer: a listener that accepts and stays silent.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class RabbitBrokerUnavailableTests
	{
		// Connect and publish limits are 1 second in these tests. The bound leaves room for a slow build agent while staying
		// under the five seconds the client takes to honour a cancelled token, and far under "never".
		private static readonly TimeSpan Bound = TimeSpan.FromSeconds(4);
		private static readonly TimeSpan Hang = TimeSpan.FromSeconds(20);

		private string _hostname, _hostname2, _hostname3;
		private int _connectTimeout, _publishTimeout, _backoff;

		private TcpListener _silentBroker;
		private readonly List<TcpClient> _held = new List<TcpClient>();
		private int _accepted;
		private CancellationTokenSource _stop;

		[SetUp]
		public async Task SetUp()
		{
			_hostname = ServiceBusConfig.RabbitHostname;
			_hostname2 = ServiceBusConfig.RabbitHostname2;
			_hostname3 = ServiceBusConfig.RabbitHostname3;
			_connectTimeout = ServiceBusConfig.RabbitConnectTimeoutSeconds;
			_publishTimeout = ServiceBusConfig.RabbitPublishTimeoutSeconds;
			_backoff = ServiceBusConfig.RabbitUnavailableBackoffSeconds;

			ServiceBusConfig.RabbitHostname = "127.0.0.1";
			ServiceBusConfig.RabbitHostname2 = "";
			ServiceBusConfig.RabbitHostname3 = "";
			ServiceBusConfig.RabbitConnectTimeoutSeconds = 1;
			ServiceBusConfig.RabbitPublishTimeoutSeconds = 1;
			ServiceBusConfig.RabbitUnavailableBackoffSeconds = 30;

			_stop = new CancellationTokenSource();
			_accepted = 0;
			_silentBroker = new TcpListener(IPAddress.Loopback, 0);
			_silentBroker.Start();
			_ = AcceptAndStaySilentAsync(_silentBroker, _stop.Token);

			RabbitConnection.Port = ((IPEndPoint)_silentBroker.LocalEndpoint).Port;
			await RabbitConnection.ForceResetAsync();
			RabbitConnection.MarkAvailable();
		}

		[TearDown]
		public async Task TearDown()
		{
			_stop.Cancel();
			_silentBroker.Stop();
			lock (_held)
			{
				foreach (var client in _held)
					client.Dispose();
				_held.Clear();
			}

			ServiceBusConfig.RabbitHostname = _hostname;
			ServiceBusConfig.RabbitHostname2 = _hostname2;
			ServiceBusConfig.RabbitHostname3 = _hostname3;
			ServiceBusConfig.RabbitConnectTimeoutSeconds = _connectTimeout;
			ServiceBusConfig.RabbitPublishTimeoutSeconds = _publishTimeout;
			ServiceBusConfig.RabbitUnavailableBackoffSeconds = _backoff;

			RabbitConnection.Port = RabbitMQ.Client.AmqpTcpEndpoint.UseDefaultPort;
			await RabbitConnection.ForceResetAsync();
			RabbitConnection.MarkAvailable();
			_stop.Dispose();
		}

		private async Task AcceptAndStaySilentAsync(TcpListener listener, CancellationToken stop)
		{
			try
			{
				while (!stop.IsCancellationRequested)
				{
					var client = await listener.AcceptTcpClientAsync(stop);
					Interlocked.Increment(ref _accepted);
					lock (_held)
						_held.Add(client);
				}
			}
			catch (Exception)
			{
				// Listener stopped.
			}
		}

		/// <summary>Runs the call, failing the test (instead of hanging the run) if it never returns.</summary>
		private static async Task<(T Result, TimeSpan Elapsed)> Timed<T>(Func<Task<T>> call)
		{
			var stopwatch = Stopwatch.StartNew();
			var task = call();
			var finished = await Task.WhenAny(task, Task.Delay(Hang));
			finished.Should().BeSameAs(task, "a broker that never answers must not hold the caller");
			var result = await task;
			return (result, stopwatch.Elapsed);
		}

		private static NotificationItem Notification() => new NotificationItem { DepartmentId = 1, Type = 1, Value = "test" };

		[Test]
		public async Task CreateConnection_gives_up_at_the_connect_limit_when_the_broker_accepts_but_never_answers()
		{
			var (connection, elapsed) = await Timed(() => RabbitConnection.CreateConnection("Resgrid-Test"));

			connection.Should().BeNull();
			elapsed.Should().BeLessThan(Bound);
			_accepted.Should().Be(1);
			RabbitConnection.IsInUnavailableBackoff().Should().BeTrue();
		}

		[Test]
		public async Task A_queue_publish_reports_failure_within_the_limit_when_the_broker_never_answers()
		{
			var (published, elapsed) = await Timed(() => new RabbitOutboundQueueProvider().EnqueueNotification(Notification()));

			published.Should().BeFalse("the caller must learn the message was not published");
			elapsed.Should().BeLessThan(Bound);
		}

		[Test]
		public async Task A_confirmed_call_broadcast_reports_failure_within_the_limit_so_the_outbox_keeps_it()
		{
			var (published, elapsed) = await Timed(() => new RabbitOutboundQueueProvider().EnqueueCall(
				new CallQueueItem { Call = new Call { CallId = 7, DepartmentId = 1 } }));

			published.Should().BeFalse("CallBroadcastOutbox keeps the row pending only when the enqueue reports failure");
			elapsed.Should().BeLessThan(Bound);
		}

		[Test]
		public async Task A_topic_publish_reports_failure_within_the_limit_when_the_broker_never_answers()
		{
			var (published, elapsed) = await Timed(() => new RabbitTopicProvider().ShiftRosterUpdated(1, "55", "{}"));

			published.Should().BeFalse();
			elapsed.Should().BeLessThan(Bound);
		}

		[Test]
		public async Task An_inbound_event_provider_start_returns_disconnected_within_the_limit_when_the_broker_never_answers()
		{
			await using var provider = new RabbitInboundEventProvider();

			var (connected, elapsed) = await Timed(async () =>
			{
				await provider.Start("Eventing-Web", "EventingWeb");
				return provider.IsConnected();
			});

			connected.Should().BeFalse("Start must leave IsConnected() false instead of throwing NRE when no broker connection is available");
			elapsed.Should().BeLessThan(Bound);
			_accepted.Should().Be(1);
			RabbitConnection.IsInUnavailableBackoff().Should().BeTrue();
		}

		[Test]
		public async Task An_inbound_event_provider_start_returns_disconnected_when_the_connection_is_refused()
		{
			var probe = new TcpListener(IPAddress.Loopback, 0);
			probe.Start();
			RabbitConnection.Port = ((IPEndPoint)probe.LocalEndpoint).Port;
			probe.Stop();

			await using var provider = new RabbitInboundEventProvider();

			var (connected, elapsed) = await Timed(async () =>
			{
				await provider.Start("Eventing-Web", "EventingWeb");
				return provider.IsConnected();
			});

			connected.Should().BeFalse();
			elapsed.Should().BeLessThan(Bound);
		}

		[Test]
		public async Task Concurrent_publishers_during_a_hung_connect_wait_at_most_the_connect_limit_and_connect_once()
		{
			var provider = new RabbitOutboundQueueProvider();

			var (results, elapsed) = await Timed(() => Task.WhenAll(Enumerable.Range(0, 10).Select(_ => provider.EnqueueNotification(Notification()))));

			results.Should().OnlyContain(x => !x);
			elapsed.Should().BeLessThan(Bound, "publishers must not queue behind one connect attempt after another");
			_accepted.Should().Be(1, "only the first caller connects; the rest wait for it, then see the backoff");
		}

		[Test]
		public async Task Publishers_after_a_failed_connect_fail_at_once_without_connecting_again()
		{
			var provider = new RabbitOutboundQueueProvider();
			(await provider.EnqueueNotification(Notification())).Should().BeFalse();

			var (results, elapsed) = await Timed(() => Task.WhenAll(Enumerable.Range(0, 20).Select(_ => provider.EnqueueNotification(Notification()))));

			results.Should().OnlyContain(x => !x);
			elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
			_accepted.Should().Be(1);
		}

		[Test]
		public async Task A_failed_connect_is_tried_again_once_the_backoff_has_passed()
		{
			ServiceBusConfig.RabbitUnavailableBackoffSeconds = 1;
			var provider = new RabbitOutboundQueueProvider();
			(await provider.EnqueueNotification(Notification())).Should().BeFalse();
			_accepted.Should().Be(1);

			await Task.Delay(TimeSpan.FromSeconds(1.2));
			RabbitConnection.IsInUnavailableBackoff().Should().BeFalse();
			(await provider.EnqueueNotification(Notification())).Should().BeFalse();

			_accepted.Should().Be(2);
		}

		[Test]
		public async Task A_refused_connection_reports_failure_within_the_limit()
		{
			var probe = new TcpListener(IPAddress.Loopback, 0);
			probe.Start();
			RabbitConnection.Port = ((IPEndPoint)probe.LocalEndpoint).Port;
			probe.Stop();

			var (published, elapsed) = await Timed(() => new RabbitOutboundQueueProvider().EnqueueNotification(Notification()));

			published.Should().BeFalse();
			elapsed.Should().BeLessThan(Bound);
		}

		[Test]
		public async Task The_checklist_outbox_listener_fails_within_the_limit_so_the_outbox_retries()
		{
			var aggregator = new EventAggregator();
			_ = new OutboundEventProvider(aggregator, Mock.Of<IOutboundQueueProvider>(), Mock.Of<ISignalrProvider>());

			var stopwatch = Stopwatch.StartNew();
			var send = aggregator.SendMessageAsync(new DomainEventDispatchedEvent
			{
				DepartmentId = 1,
				ProducerSubsystem = "Checklists",
				AggregateId = "completion-1"
			});
			(await Task.WhenAny(send, Task.Delay(Hang))).Should().BeSameAs(send);

			Func<Task> act = () => send;
			await act.Should().ThrowAsync<InvalidOperationException>("DomainEventOutboxService retries only a dispatch that throws");
			stopwatch.Elapsed.Should().BeLessThan(Bound);
		}

		[Test]
		public async Task A_shift_signup_saves_and_returns_within_the_limit_when_the_broker_never_answers()
		{
			const int departmentId = 61, shiftId = 10, shiftDayId = 55, groupId = 100;

			var day = new ShiftDay { ShiftDayId = shiftDayId, ShiftId = shiftId, Day = DateTime.UtcNow.Date.AddDays(3) };
			var personnel = new List<ShiftPerson>();
			var groups = new List<ShiftGroup> { new ShiftGroup { ShiftGroupId = 1, ShiftId = shiftId, DepartmentGroupId = groupId, Roles = new List<ShiftGroupRole>() } };
			var shift = new Shift
			{
				ShiftId = shiftId,
				DepartmentId = departmentId,
				Name = "MCOT Day",
				Code = "MD",
				StartTime = "07:00",
				EndTime = "19:00",
				AssignmentType = (int)ShiftAssignmentTypes.Signup,
				Days = new List<ShiftDay> { day },
				Personnel = personnel
			};

			var shiftsRepository = new Mock<IShiftsRepository>();
			var shiftPersonRepository = new Mock<IShiftPersonRepository>();
			var shiftDaysRepository = new Mock<IShiftDaysRepository>();
			shiftDaysRepository.Setup(x => x.LockMemberForAdmissionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			var shiftGroupsRepository = new Mock<IShiftGroupsRepository>();
			var shiftSignupRepository = new Mock<IShiftSignupRepository>();
			var shiftSignupTradeRepository = new Mock<IShiftSignupTradeRepository>();
			var personnelRolesService = new Mock<IPersonnelRolesService>();
			var departmentsService = new Mock<IDepartmentsService>();
			var departmentGroupsService = new Mock<IDepartmentGroupsService>();
			var shiftGroupRolesRepository = new Mock<IShiftGroupRolesRepository>();
			var departmentSettingsService = new Mock<IDepartmentSettingsService>();

			departmentsService.Setup(x => x.GetDepartmentByIdAsync(departmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = departmentId, TimeZone = "UTC" });
			departmentsService.Setup(x => x.GetDepartmentMemberAsync(It.IsAny<string>(), departmentId, It.IsAny<bool>()))
				.ReturnsAsync((string userId, int _, bool __) => new DepartmentMember { UserId = userId, DepartmentId = departmentId });
			shiftsRepository.Setup(x => x.GetShiftAndDaysByShiftIdAsync(shiftId)).ReturnsAsync(shift);
			shiftsRepository.Setup(x => x.GetByIdAsync(shiftId)).ReturnsAsync(shift);
			shiftsRepository.Setup(x => x.GetShiftAndDaysByDepartmentIdAsync(departmentId)).ReturnsAsync(new List<Shift> { shift });
			shiftPersonRepository.Setup(x => x.GetAllShiftPersonsByShiftIdAsync(shiftId)).ReturnsAsync(personnel);
			shiftGroupsRepository.Setup(x => x.GetShiftGroupsByShiftIdAsync(shiftId)).ReturnsAsync(groups);
			shiftGroupRolesRepository.Setup(x => x.GetShiftGroupRolesByGroupIdAsync(It.IsAny<int>())).ReturnsAsync(new List<ShiftGroupRole>());
			shiftDaysRepository.Setup(x => x.GetShiftDayByIdAsync(shiftDayId)).ReturnsAsync(day);
			shiftDaysRepository.Setup(x => x.GetAllShiftDaysByShiftIdAsync(shiftId)).ReturnsAsync(new List<ShiftDay> { day });
			shiftSignupRepository.Setup(x => x.GetAllShiftSignupsByShiftIdAndDateAsync(shiftId, It.IsAny<DateTime>())).ReturnsAsync(new List<ShiftSignup>());
			shiftSignupRepository.Setup(x => x.GetShiftSignupsByDepartmentIdAndDateRangeAsync(departmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<ShiftSignup>());
			shiftSignupRepository.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftSignup signup, CancellationToken _, bool __) =>
				{
					signup.ShiftSignupId = 900;
					return signup;
				});
			shiftSignupTradeRepository.Setup(x => x.GetShiftSignupTradesByDepartmentIdAsync(departmentId, It.IsAny<DateTime>())).ReturnsAsync(new List<ShiftSignupTrade>());
			personnelRolesService.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(departmentId)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>());
			departmentSettingsService.Setup(x => x.GetTextToCallNumberForDepartmentAsync(departmentId)).ReturnsAsync("");

			RosterService BuildRoster()
			{
				var reads = new Mock<IRosterReadRepository>();
				reads.Setup(x => x.GetShiftDefinitionsAsync(departmentId, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
				{
					shift.Personnel = personnel;
					shift.Groups = groups;
					return new List<Shift> { shift };
				});
				reads.Setup(x => x.GetShiftDaysInRangeAsync(departmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int _, DateTime from, DateTime to, CancellationToken __) => shift.Days.Where(d => d.Day.Date >= from.Date && d.Day.Date <= to.Date).ToList());
				var staffing = new Mock<IShiftStaffingService>();
				staffing.Setup(x => x.GetStaffingForRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<bool>()))
					.ReturnsAsync(new List<ShiftDayStaffing>());

				return new RosterService(reads.Object, shiftsRepository.Object, shiftDaysRepository.Object, shiftSignupRepository.Object, shiftSignupTradeRepository.Object,
					departmentsService.Object, personnelRolesService.Object, departmentGroupsService.Object, departmentSettingsService.Object,
					new Mock<IMemberLeaveService>().Object, null, new Mock<IDeploymentPersonnelRepository>().Object, new Mock<IDeploymentRepository>().Object,
					new Lazy<IShiftStaffingService>(() => staffing.Object), null, null, null, null);
			}

			// The real event path: ShiftsService -> EventAggregator.SendMessageAsync -> OutboundEventProvider -> RabbitTopicProvider.
			var aggregator = new EventAggregator();
			_ = new OutboundEventProvider(aggregator, Mock.Of<IOutboundQueueProvider>(), Mock.Of<ISignalrProvider>());

			var service = new ShiftsService(shiftsRepository.Object, shiftPersonRepository.Object, shiftDaysRepository.Object, shiftGroupsRepository.Object,
				shiftSignupRepository.Object, shiftSignupTradeRepository.Object, personnelRolesService.Object, new Mock<IShiftSignupTradeUserRepository>().Object,
				new Mock<IShiftSignupTradeUserShiftsRepository>().Object, new Mock<IShiftStaffingRepository>().Object, new Mock<IShiftStaffingPersonRepository>().Object,
				departmentsService.Object, departmentGroupsService.Object, new Mock<IShiftGroupAssignmentsRepository>().Object, shiftGroupRolesRepository.Object,
				aggregator, departmentSettingsService.Object, roster: new Lazy<IRosterService>(BuildRoster),
				admission: Resgrid.Tests.Shifts.AdmissionFixture.Create(shiftDaysRepository.Object, shiftSignupRepository.Object, departmentsService.Object, departmentSettingsService.Object, personnelRolesService.Object,
					new Lazy<IRosterService>(BuildRoster)));

			var (result, elapsed) = await Timed(() => service.SignupUserForShiftDayAsync(shiftDayId, groupId, "alice"));

			result.Success.Should().BeTrue("the sign-up is saved; the realtime hint is best effort");
			shiftSignupRepository.Verify(x => x.SaveOrUpdateAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.AtLeastOnce());
			elapsed.Should().BeLessThan(Bound);
			_accepted.Should().Be(1, "the roster update tried the broker once");
		}
	}

	[TestFixture]
	[NonParallelizable]
	public class RabbitTimeoutsTests
	{
		[Test]
		public async Task RunAsync_returns_at_the_limit_even_when_the_operation_ignores_cancellation()
		{
			var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
			var stopwatch = Stopwatch.StartNew();

			Func<Task> act = () => RabbitTimeouts.RunAsync(_ => never.Task, TimeSpan.FromMilliseconds(200), "test operation");

			await act.Should().ThrowAsync<TimeoutException>().WithMessage("*test operation*");
			stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
		}

		[Test]
		public async Task RunAsync_cancels_the_operation_at_the_limit()
		{
			var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			Func<Task> act = () => RabbitTimeouts.RunAsync(async token =>
			{
				token.Register(() => observed.TrySetResult(true));
				await Task.Delay(Timeout.Infinite, token);
				return true;
			}, TimeSpan.FromMilliseconds(200), "test operation");

			await act.Should().ThrowAsync<TimeoutException>();
			(await Task.WhenAny(observed.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(observed.Task);
		}

		[Test]
		public async Task RunAsync_hands_a_result_that_arrives_after_the_limit_to_the_cleanup()
		{
			var late = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
			var cleaned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

			Func<Task> act = () => RabbitTimeouts.RunAsync(_ => late.Task, TimeSpan.FromMilliseconds(100), "test operation",
				abandoned =>
				{
					cleaned.TrySetResult(abandoned);
					return Task.CompletedTask;
				});

			await act.Should().ThrowAsync<TimeoutException>();
			late.SetResult("connection opened too late");

			(await Task.WhenAny(cleaned.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(cleaned.Task);
			(await cleaned.Task).Should().Be("connection opened too late", "a connection nobody waits for any more must still be disposed");
		}

		[Test]
		public async Task RunAsync_surfaces_the_operations_own_failure_unchanged()
		{
			Func<Task> act = () => RabbitTimeouts.RunAsync<bool>(_ => throw new InvalidOperationException("broker refused"),
				TimeSpan.FromSeconds(5), "test operation");

			await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("broker refused");
		}

		[Test]
		public async Task RunAsync_returns_the_result_when_the_operation_finishes_in_time()
		{
			var result = await RabbitTimeouts.RunAsync(_ => Task.FromResult(42), TimeSpan.FromSeconds(5), "test operation");

			result.Should().Be(42);
		}

		[Test]
		public void Confirmed_publishes_keep_the_longer_confirm_wait()
		{
			var publish = ServiceBusConfig.RabbitPublishTimeoutSeconds;
			var confirm = UnitTrackingConfig.QueuePublishTimeoutSeconds;
			try
			{
				ServiceBusConfig.RabbitPublishTimeoutSeconds = 2;
				UnitTrackingConfig.QueuePublishTimeoutSeconds = 9;
				RabbitTimeouts.PublishFor(true).Should().Be(TimeSpan.FromSeconds(9));
				RabbitTimeouts.PublishFor(false).Should().Be(TimeSpan.FromSeconds(2));

				UnitTrackingConfig.QueuePublishTimeoutSeconds = 1;
				RabbitTimeouts.PublishFor(true).Should().Be(TimeSpan.FromSeconds(2));
			}
			finally
			{
				ServiceBusConfig.RabbitPublishTimeoutSeconds = publish;
				UnitTrackingConfig.QueuePublishTimeoutSeconds = confirm;
			}
		}
	}
}
