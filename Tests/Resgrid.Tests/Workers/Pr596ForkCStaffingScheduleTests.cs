using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Services;
using Resgrid.Workers.Framework;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Workers
{
	/// <summary>
	/// PR #596 review (CR46): scheduled staffing catch-up never leaves an older assignment as the member's final state. A pass applies its due
	/// occurrences oldest first, and each item carries its occurrence, checked against the occurrences that already ran on the local day: an older
	/// occurrence retried after a newer one ran (a failure or a department lock) is logged and skipped instead of undoing it.
	/// </summary>
	[TestFixture]
	public sealed class Pr596ForkCStaffingScheduleTests
	{
		private const int Dept = 71;
		private const string Member = "member-1";
		private const int Available = 0;
		private const int Unavailable = 1;
		// 2026-11-23 is a Monday.
		private static readonly DateTime Day = new DateTime(2026, 11, 23, 0, 0, 0, DateTimeKind.Utc);
		private static readonly TimeSpan LookAhead = new TimeSpan(0, 5, 30);
		private static readonly TimeSpan CatchUp = TimeSpan.FromMinutes(60);

		private List<(string UserId, int State)> _written;
		private HashSet<int> _logged;
		private Mock<IUserStateService> _states;
		private Mock<IScheduledTasksService> _scheduled;
		private Mock<IDepartmentsService> _departments;
		private Mock<ICustomStateService> _custom;

		[SetUp]
		public void SetUp()
		{
			_written = new List<(string, int)>();
			_logged = new HashSet<int>();
			_states = new Mock<IUserStateService>();
			_states.Setup(s => s.CreateUserState(It.IsAny<string>(), Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((string user, int dept, int state, string note, CancellationToken _, bool _) => { _written.Add((user, state)); return new UserState(); });
			_scheduled = new Mock<IScheduledTasksService>();
			_scheduled.Setup(s => s.CreateScheduleTaskLogAsync(It.IsAny<ScheduledTask>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ScheduledTask task, CancellationToken _) => { _logged.Add(task.ScheduledTaskId); return new ScheduledTaskLog(); });
			_departments = new Mock<IDepartmentsService>();
			_custom = new Mock<ICustomStateService>();
		}

		private static ScheduledTask Weekly(int id, string time, TaskTypes type, string data, string userId = Member) => new ScheduledTask
		{
			ScheduledTaskId = id, DepartmentId = Dept, UserId = userId, TaskType = (int)type, Data = data, Active = true,
			ScheduleType = (int)ScheduleTypes.Weekly, Time = time, Sunday = true, Monday = true, Tuesday = true, Wednesday = true, Thursday = true, Friday = true, Saturday = true
		};

		private static ScheduledTask Staffing(int id, string time, int level, string userId = Member) => Weekly(id, time, TaskTypes.UserStaffingLevel, level.ToString(), userId);

		private static Department Department(string zone = "UTC") => new Department { DepartmentId = Dept, TimeZone = zone };

		private Task<Tuple<bool, string>> Run(StaffingScheduleQueueItem item) =>
			StaffingScheduleLogic.Process(item, _states.Object, _departments.Object, _scheduled.Object, _custom.Object, null);

		/// <summary>
		/// One scheduler pass at <paramref name="utcNow"/> over <paramref name="tasks"/>, as the task runs it: the ones not logged yet are upcoming, the
		/// logged ones ran today; the due items run in the order DueItems returns them.
		/// </summary>
		private async Task<List<(StaffingScheduleQueueItem Item, Tuple<bool, string> Result)>> Pass(DateTime utcNow, params ScheduledTask[] tasks)
		{
			var upcoming = tasks.Where(t => !_logged.Contains(t.ScheduledTaskId)).ToList();
			var ranToday = tasks.Where(t => _logged.Contains(t.ScheduledTaskId)).ToList();
			var results = new List<(StaffingScheduleQueueItem, Tuple<bool, string>)>();
			foreach (var item in StaffingScheduleLogic.DueItems(upcoming, ranToday, new[] { Department() }, utcNow, LookAhead, CatchUp))
				results.Add((item, await Run(item)));
			return results;
		}

		[Test]
		public void A_pass_lists_its_due_occurrences_oldest_first_with_the_occurrence_in_utc()
		{
			var later = Staffing(1, "10:00", Unavailable);
			var earlier = Staffing(2, "09:58", Available);

			var items = StaffingScheduleLogic.DueItems(new[] { later, earlier }, null, new[] { Department() }, Day.AddHours(10).AddMinutes(3), LookAhead, CatchUp);

			items.Select(i => i.ScheduledTask.ScheduledTaskId).Should().Equal(2, 1);
			items[0].DueUtc.Should().Be(Day.AddHours(9).AddMinutes(58));
			items[1].DueUtc.Should().Be(Day.AddHours(10));
			items.Should().OnlyContain(i => !i.Superseded);

			// A department-local time: 10:00 in New York on a November Monday is 15:00 UTC.
			var eastern = StaffingScheduleLogic.DueItems(new[] { later }, null, new[] { Department("Eastern Standard Time") }, Day.AddHours(15).AddMinutes(3), LookAhead, CatchUp);
			eastern.Single().DueUtc.Should().Be(Day.AddHours(15));
		}

		[Test]
		public async Task Catching_up_two_changes_in_one_pass_leaves_the_later_one()
		{
			// 09:58 Available and 10:00 Unavailable were both missed; the 10:03 pass gets them in the repository's (unordered) order.
			await Pass(Day.AddHours(10).AddMinutes(3), Staffing(1, "10:00", Unavailable), Staffing(2, "09:58", Available));

			_written.Should().Equal((Member, Available), (Member, Unavailable));
			_logged.Should().BeEquivalentTo(new[] { 1, 2 });
		}

		[Test]
		public async Task A_retried_older_occurrence_never_overwrites_a_newer_applied_assignment()
		{
			var available = Staffing(2, "09:58", Available);
			var unavailable = Staffing(1, "10:00", Unavailable);
			// 09:55 pass: both are within the look-ahead; 09:58 fails (the database blinked), 10:00 is applied and logged.
			_states.Setup(s => s.CreateUserState(Member, Dept, Available, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ThrowsAsync(new TimeoutException());
			var first = await Pass(Day.AddHours(9).AddMinutes(55), available, unavailable);
			first.Select(r => r.Result.Item1).Should().Equal(false, true);
			_written.Should().Equal((Member, Unavailable));

			// 10:03 pass: the 09:58 retry is late, and the 10:00 change that already ran would be undone by it.
			_states.Setup(s => s.CreateUserState(Member, Dept, Available, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((string user, int dept, int state, string note, CancellationToken _, bool _) => { _written.Add((user, state)); return new UserState(); });
			var retry = await Pass(Day.AddHours(10).AddMinutes(3), available, unavailable);

			retry.Should().ContainSingle();
			retry[0].Item.Superseded.Should().BeTrue();
			retry[0].Result.Item1.Should().BeTrue();
			retry[0].Result.Item2.Should().StartWith("superseded");
			_written.Should().Equal(new[] { (Member, Unavailable) }, "the member keeps the 10:00 assignment");
			_logged.Should().Contain(2, "the superseded occurrence is resolved, not retried on every pass");
		}

		[Test]
		public async Task A_late_occurrence_still_applies_when_nothing_newer_ran()
		{
			var earlier = Staffing(3, "08:00", Unavailable);
			_logged.Add(earlier.ScheduledTaskId);

			await Pass(Day.AddHours(10).AddMinutes(3), earlier, Staffing(2, "09:58", Available), Staffing(4, "10:30", Unavailable, "someone-else"));

			_written.Should().Equal((Member, Available));
		}

		[Test]
		public async Task Another_members_later_change_supersedes_nothing()
		{
			var other = Staffing(1, "10:00", Unavailable, "someone-else");
			_logged.Add(other.ScheduledTaskId);

			await Pass(Day.AddHours(10).AddMinutes(3), other, Staffing(2, "09:58", Available));

			_written.Should().Equal((Member, Available));
		}

		[Test]
		public async Task A_later_reset_that_ran_supersedes_a_members_older_change()
		{
			var reset = Weekly(9, "10:00", TaskTypes.DepartmentStaffingReset, "b0", null);
			_logged.Add(reset.ScheduledTaskId);

			var results = await Pass(Day.AddHours(10).AddMinutes(3), reset, Staffing(2, "09:58", Unavailable));

			results.Single().Item.Superseded.Should().BeTrue();
			_written.Should().BeEmpty();
		}

		[Test]
		public async Task A_caught_up_reset_leaves_the_members_whose_later_change_ran_and_yields_to_a_later_reset()
		{
			var reset = Weekly(9, "07:00", TaskTypes.DepartmentStaffingReset, "b0", null);
			var changed = Staffing(5, "07:05", Unavailable, "changed");
			_logged.Add(changed.ScheduledTaskId);
			_custom.Setup(c => c.ResolveStaffingResetAsync(Dept, "b0")).ReturnsAsync(Available);
			_departments.Setup(d => d.GetAllUsersForDepartment(Dept, false, false)).ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = "changed" }, new IdentityUser { Id = "unchanged" } });

			var results = await Pass(Day.AddHours(7).AddMinutes(10), reset, changed);

			results.Single().Item.SupersededUserIds.Should().BeEquivalentTo(new[] { "changed" });
			_written.Should().Equal(("unchanged", Available));
			_logged.Should().Contain(9);

			// A later reset that already ran supersedes the whole older one.
			_written.Clear(); _logged.Clear();
			var laterReset = Weekly(10, "07:30", TaskTypes.DepartmentStaffingReset, "b0", null);
			_logged.Add(laterReset.ScheduledTaskId);
			var superseded = await Pass(Day.AddHours(7).AddMinutes(40), reset, laterReset);
			superseded.Single().Item.Superseded.Should().BeTrue();
			_written.Should().BeEmpty();
			_custom.Verify(c => c.ResolveStaffingResetAsync(Dept, "b0"), Times.Once(), "the superseded reset resolves nothing");
		}

		[Test]
		public void An_on_time_run_ahead_of_its_time_is_not_superseded_by_an_earlier_change()
		{
			var earlier = Staffing(3, "09:30", Unavailable);
			var items = StaffingScheduleLogic.DueItems(new[] { Staffing(1, "10:00", Available) }, new[] { earlier }, new[] { Department() }, Day.AddHours(9).AddMinutes(55), LookAhead, CatchUp);

			items.Single().Superseded.Should().BeFalse();
			items.Single().DueUtc.Should().Be(Day.AddHours(10));
		}
	}
}
