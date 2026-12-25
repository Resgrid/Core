using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus.Rabbit;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Workers
{
	[TestFixture]
	public class DispatchLanesTests
	{
		private static DispatchLanes Lanes(int places, TimeSpan limit, int retries = 2) =>
			new DispatchLanes("Call 1", _ => places, limit, Enumerable.Repeat(TimeSpan.Zero, retries).ToArray());

		[Test]
		public async Task A_channel_that_hangs_does_not_hold_up_another()
		{
			var lanes = Lanes(1, TimeSpan.FromSeconds(30));
			var never = new TaskCompletionSource<DispatchSendOutcome>();
			_ = lanes.SendAsync(DispatchRenotifyChannels.Email, "a", () => never.Task);

			var voice = await lanes.SendAsync(DispatchRenotifyChannels.Voice, "a", () => Task.FromResult(DispatchSendOutcome.Sent)).WaitAsync(TimeSpan.FromSeconds(10));

			voice.Outcome.Should().Be(DispatchSendOutcome.Sent);
		}

		[Test]
		public async Task A_send_over_the_limit_gives_its_place_back_and_is_tried_once_more_only()
		{
			var lanes = Lanes(1, TimeSpan.FromMilliseconds(100), retries: 5);
			var never = new TaskCompletionSource<DispatchSendOutcome>();
			var tries = 0;

			var hung = lanes.SendAsync(DispatchRenotifyChannels.Push, "a", () => { Interlocked.Increment(ref tries); return never.Task; });
			var next = lanes.SendAsync(DispatchRenotifyChannels.Push, "b", () => Task.FromResult(DispatchSendOutcome.Sent));

			(await next.WaitAsync(TimeSpan.FromSeconds(10))).Outcome.Should().Be(DispatchSendOutcome.Sent);
			var result = await hung.WaitAsync(TimeSpan.FromSeconds(10));
			result.Outcome.Should().Be(DispatchSendOutcome.Failed);
			result.Eligible.Should().BeTrue("it may have gone out, so reminders still apply");
			tries.Should().Be(2);
		}

		[Test]
		public async Task A_failed_send_is_tried_again_and_one_that_worked_is_not()
		{
			var lanes = Lanes(1, TimeSpan.FromSeconds(30));
			int flaky = 0, good = 0;

			(await lanes.SendAsync(DispatchRenotifyChannels.Push, "a", () =>
				++flaky < 3 ? throw new TimeoutException() : Task.FromResult(DispatchSendOutcome.Sent))).Outcome.Should().Be(DispatchSendOutcome.Sent);
			await lanes.SendAsync(DispatchRenotifyChannels.Push, "b", () => { good++; return Task.FromResult(DispatchSendOutcome.Sent); });

			flaky.Should().Be(3);
			good.Should().Be(1);
		}

		[Test]
		public async Task No_more_sends_run_at_once_than_the_lane_has_places()
		{
			var lanes = Lanes(3, TimeSpan.FromSeconds(30));
			int running = 0, most = 0;
			var gate = new object();

			await Task.WhenAll(Enumerable.Range(0, 20).Select(i => lanes.SendAsync(DispatchRenotifyChannels.Sms, i.ToString(), async () =>
			{
				lock (gate) most = Math.Max(most, ++running);
				await Task.Delay(10);
				lock (gate) running--;
				return DispatchSendOutcome.Sent;
			})));

			most.Should().BeInRange(1, 3);
		}
	}

	[TestFixture]
	public class CallDeliveryGuardTests
	{
		private static CallQueueItem Item(DateTime? queued) => new CallQueueItem { Call = new Call { CallId = 5 }, EnqueuedOn = queued };

		[Test]
		public async Task A_broadcast_delivered_again_joins_the_one_running_and_pages_once()
		{
			var guard = new CallDeliveryGuard();
			var queued = DateTime.UtcNow;
			var paging = new TaskCompletionSource();
			var runs = 0;
			Task Page(CallQueueItem _) { runs++; return paging.Task; }

			var first = guard.RunAsync(Item(queued), Page);
			var second = guard.RunAsync(Item(queued), Page);
			second.IsCompleted.Should().BeFalse("acknowledging it before the pages are out could lose them");
			paging.SetResult();
			await Task.WhenAll(first, second);
			await guard.RunAsync(Item(queued), Page);

			runs.Should().Be(1);
		}

		[Test]
		public async Task A_failed_broadcast_and_a_deliberate_rebroadcast_both_run_again()
		{
			var guard = new CallDeliveryGuard();
			var queued = DateTime.UtcNow;
			var runs = 0;

			await guard.Invoking(g => g.RunAsync(Item(queued), _ => { runs++; throw new TimeoutException(); })).Should().ThrowAsync<TimeoutException>();
			await guard.RunAsync(Item(queued), _ => { runs++; return Task.CompletedTask; });
			await guard.RunAsync(Item(queued.AddSeconds(1)), _ => { runs++; return Task.CompletedTask; });

			runs.Should().Be(3);
		}

		[Test]
		public void The_pause_before_a_retry_grows_to_a_minute()
		{
			Enumerable.Range(0, 6).Select(x => RabbitInboundQueueProvider.CallRetryDelay(x).TotalSeconds).Should().Equal(5, 10, 20, 40, 60, 60);
		}
	}

	/// <summary>The whole broadcast, with the senders and the database replaced.</summary>
	[TestFixture]
	public class CallBroadcastDeliveryTests
	{
		private readonly ConcurrentQueue<(string User, DispatchRenotifyChannels Channel)> _sent = new();
		private Func<string, DispatchRenotifyChannels, Task<DispatchSendOutcome>> _send;
		private Mock<IDispatchRenotificationService> _renotify;

		[SetUp]
		public void SetUp()
		{
			_sent.Clear();
			_send = (_, _) => Task.FromResult(DispatchSendOutcome.Sent);
			_renotify = new Mock<IDispatchRenotificationService>();
		}

		private IContainer Container(params string[] released)
		{
			var communication = new Mock<ICommunicationService>();
			communication.Setup(x => x.SendCallChannelsAsync(It.IsAny<Call>(), It.IsAny<CallDispatch>(), It.IsAny<string>(), It.IsAny<int>(),
					It.IsAny<DispatchRenotifyChannels>(), It.IsAny<UserProfile>(), It.IsAny<string>()))
				.Returns(async (Call _, CallDispatch d, string _, int _, DispatchRenotifyChannels channel, UserProfile _, string _) =>
				{
					var outcome = await _send(d.UserId, channel);
					_sent.Enqueue((d.UserId, channel));
					return outcome;
				});
			var releases = new Mock<ICallPersonnelReleasesRepository>();
			releases.Setup(x => x.GetByCallIdAsync(It.IsAny<int>())).ReturnsAsync(released.Select(x => new CallPersonnelRelease { UserId = x }).ToList());
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = 1, Code = "ABCD" });
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(x => x.GetAllMembersOfRoleAsync(It.IsAny<int>())).ReturnsAsync(new List<PersonnelRoleUser> { new() { UserId = "u1" }, new() { UserId = "u9" } });

			var builder = new ContainerBuilder();
			builder.RegisterInstance(communication.Object);
			builder.RegisterInstance(releases.Object);
			builder.RegisterInstance(departments.Object);
			builder.RegisterInstance(roles.Object);
			builder.RegisterInstance(_renotify.Object);
			builder.RegisterInstance(Mock.Of<ICallsService>());
			builder.RegisterInstance(Mock.Of<IDepartmentSettingsService>());
			builder.RegisterInstance(Mock.Of<IDepartmentGroupsService>());
			builder.RegisterInstance(Mock.Of<IPrinterProvider>());
			builder.RegisterInstance(Mock.Of<IExternalResourcePagingService>());
			return builder.Build();
		}

		private static CallQueueItem Item(int members) => new CallQueueItem
		{
			Call = new Call
			{
				CallId = 88, DepartmentId = 1, Name = "Fire",
				Dispatches = Enumerable.Range(1, members).Select(x => new CallDispatch { UserId = "u" + x }).ToList()
			},
			// Voice stays off: the profile would start audio generation, which is not under test here.
			Profiles = Enumerable.Range(1, members).Select(x => new UserProfile { UserId = "u" + x, SendPush = true, SendSms = true, SendEmail = true }).ToList(),
			EnqueuedOn = DateTime.UtcNow
		};

		[Test]
		public async Task An_email_server_that_hangs_delays_nobodys_push_or_text()
		{
			var email = new TaskCompletionSource();
			_send = async (_, channel) =>
			{
				if (channel == DispatchRenotifyChannels.Email)
					await email.Task;
				return DispatchSendOutcome.Sent;
			};
			using var container = Container();

			var broadcast = BroadcastCallLogic.ProcessCallQueueItem(Item(45), container);
			var urgent = 0;
			for (var i = 0; i < 200 && urgent < 90; i++)
			{
				await Task.Delay(50);
				urgent = _sent.Count(x => x.Channel is DispatchRenotifyChannels.Push or DispatchRenotifyChannels.Sms);
			}

			urgent.Should().Be(90, "all 45 members have their push and text while no email has gone out");
			_sent.Should().NotContain(x => x.Channel == DispatchRenotifyChannels.Email);
			broadcast.IsCompleted.Should().BeFalse();
			email.SetResult();
			(await broadcast.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
		}

		[Test]
		public async Task Everyone_is_paged_once_per_channel_and_a_released_member_not_at_all()
		{
			using var container = Container("u2");
			var item = Item(3);
			item.Call.RoleDispatches = new List<CallDispatchRole> { new() { RoleId = 4 } };

			await BroadcastCallLogic.ProcessCallQueueItem(item, container);

			_sent.Should().OnlyHaveUniqueItems();
			_sent.Select(x => x.User).Distinct().Should().BeEquivalentTo("u1", "u3", "u9");
			_renotify.Verify(x => x.RegisterBroadcastAsync(It.IsAny<Call>(), It.Is<IEnumerable<DispatchRenotifyRecipient>>(r => r.Count() == 3),
				It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_broadcast_goes_back_to_the_queue_only_when_it_reached_nobody()
		{
			using var container = Container();

			_send = (user, channel) => Task.FromResult(channel != DispatchRenotifyChannels.Push ? DispatchSendOutcome.NothingToSend
				: user == "u1" ? DispatchSendOutcome.Sent : DispatchSendOutcome.NothingToSend);
			(await BroadcastCallLogic.ProcessCallQueueItem(Item(2), container)).Should().BeTrue();

			_send = (_, _) => Task.FromResult(DispatchSendOutcome.NothingToSend);
			(await BroadcastCallLogic.ProcessCallQueueItem(Item(2), container)).Should().BeTrue("a push refused for good is refused again next time");

			_send = (_, channel) => Task.FromResult(channel == DispatchRenotifyChannels.Push ? DispatchSendOutcome.Failed : DispatchSendOutcome.NothingToSend);
			await FluentActions.Awaiting(() => BroadcastCallLogic.ProcessCallQueueItem(Item(1), container)).Should().ThrowAsync<InvalidOperationException>();
		}
	}
}
