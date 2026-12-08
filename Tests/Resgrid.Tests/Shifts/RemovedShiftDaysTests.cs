using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// The "removed or refused" rule shared by the classic Your shifts page and the workspace My schedule (<see cref="RemovedShiftDays"/>,
	/// shifts plan §5.3): a denied row of the member that is not a waitlist row, on a day of the department whose roster no longer lists the
	/// member; the latest decision per day; the window a week back to 90 days ahead. Plus a guard that both pages call the one rule.
	/// </summary>
	[TestFixture]
	public class RemovedShiftDaysTests
	{
		private const int DepartmentId = 61;
		private const int OtherDepartmentId = 62;
		private const string Me = "me-1";
		private const string Other = "member-2";
		private const int StationOne = 3;

		private static Shift MakeShift(int departmentId = DepartmentId, int shiftId = 40) => new Shift
		{
			ShiftId = shiftId,
			DepartmentId = departmentId,
			Name = "Night medic",
			StartTime = "19:00",
			EndTime = "07:00"
		};

		private static int _nextDayId = 900;

		private static ShiftDaySchedule Schedule(DateTime day, List<ShiftSignup> signups, List<ShiftDayRosterEntry> roster = null, Shift shift = null)
		{
			shift ??= MakeShift();
			return new ShiftDaySchedule
			{
				Shift = shift,
				Day = new ShiftDay { ShiftDayId = ++_nextDayId, ShiftId = shift.ShiftId, Shift = shift, Day = day },
				Roster = roster ?? new List<ShiftDayRosterEntry>(),
				Signups = signups
			};
		}

		private static ShiftSignup Denied(int id, string userId, ShiftSignupKinds kind, DateTime? reviewedOn = null, string note = null) => new ShiftSignup
		{
			ShiftSignupId = id,
			UserId = userId,
			DepartmentGroupId = StationOne,
			Denied = true,
			Kind = (int)kind,
			ReviewedOn = reviewedOn,
			ReviewNote = note
		};

		[Test]
		public void a_removal_and_a_refused_request_are_listed_and_told_apart()
		{
			var removal = Schedule(new DateTime(2026, 12, 10), new List<ShiftSignup> { Denied(1, Me, ShiftSignupKinds.Removal, note: "Covered by B shift") });
			var refused = Schedule(new DateTime(2026, 12, 8), new List<ShiftSignup> { Denied(2, Me, ShiftSignupKinds.Signup) });

			var result = RemovedShiftDays.ForMember(new[] { removal, refused }, Me, DepartmentId);

			result.Select(x => x.Signup.ShiftSignupId).Should().Equal(new[] { 2, 1 }, "day order");
			result[0].Removed.Should().BeFalse("a turned-down request is a refusal");
			result[1].Removed.Should().BeTrue();
			result[1].Signup.ReviewNote.Should().Be("Covered by B shift");
			result[1].Schedule.Should().BeSameAs(removal);
		}

		[Test]
		public void a_waitlist_row_is_stored_denied_but_is_never_listed()
		{
			var waitlisted = Schedule(new DateTime(2026, 12, 10), new List<ShiftSignup> { Denied(3, Me, ShiftSignupKinds.Waitlist) });

			RemovedShiftDays.ForMember(new[] { waitlisted }, Me, DepartmentId).Should().BeEmpty();
		}

		[Test]
		public void a_member_back_on_the_roster_is_not_listed()
		{
			// Removed, then put back by a supervisor (or signed up again): the resolved roster lists them, whatever the old row says.
			var back = Schedule(new DateTime(2026, 12, 10), new List<ShiftSignup> { Denied(4, Me, ShiftSignupKinds.Removal) },
				new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = "ME-1", DepartmentGroupId = StationOne, Source = ShiftRosterSources.SupervisorAssigned } });
			var pending = Schedule(new DateTime(2026, 12, 11), new List<ShiftSignup> { Denied(5, Me, ShiftSignupKinds.Signup) },
				new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = Me, Source = ShiftRosterSources.Signup, ApprovalPending = true } });

			RemovedShiftDays.ForMember(new[] { back, pending }, Me, DepartmentId).Should().BeEmpty();
		}

		[Test]
		public void another_department_and_another_member_are_not_listed()
		{
			var otherDepartment = Schedule(new DateTime(2026, 12, 10), new List<ShiftSignup> { Denied(6, Me, ShiftSignupKinds.Removal) }, shift: MakeShift(OtherDepartmentId, 41));
			var otherMember = Schedule(new DateTime(2026, 12, 11), new List<ShiftSignup> { Denied(7, Other, ShiftSignupKinds.Removal) });

			RemovedShiftDays.ForMember(new[] { otherDepartment, otherMember }, Me, DepartmentId).Should().BeEmpty();
			RemovedShiftDays.ForMember(new[] { otherDepartment }, Me, OtherDepartmentId).Should().ContainSingle();
		}

		[Test]
		public void the_latest_decision_of_the_day_is_the_one_listed_and_user_ids_compare_without_case()
		{
			var day = Schedule(new DateTime(2026, 12, 10), new List<ShiftSignup>
			{
				Denied(8, "ME-1", ShiftSignupKinds.Signup, new DateTime(2026, 12, 1, 9, 0, 0)),
				Denied(9, Me, ShiftSignupKinds.Removal, new DateTime(2026, 12, 3, 9, 0, 0)),
				new ShiftSignup { ShiftSignupId = 10, UserId = Me, Kind = (int)ShiftSignupKinds.Signup, Denied = false }
			});

			var result = RemovedShiftDays.ForMember(new[] { day }, Me, DepartmentId);

			result.Should().ContainSingle().Which.Signup.ShiftSignupId.Should().Be(9);
			result[0].Removed.Should().BeTrue();
		}

		[Test]
		public void nothing_is_listed_without_a_member_or_schedules()
		{
			var day = Schedule(new DateTime(2026, 12, 10), new List<ShiftSignup> { Denied(11, Me, ShiftSignupKinds.Removal) });

			RemovedShiftDays.ForMember(new[] { day }, null, DepartmentId).Should().BeEmpty();
			RemovedShiftDays.ForMember(null, Me, DepartmentId).Should().BeEmpty();
			RemovedShiftDays.ForMember(new ShiftDaySchedule[] { null, new ShiftDaySchedule() }, Me, DepartmentId).Should().BeEmpty();
		}

		[Test]
		public void the_window_is_a_week_back_to_ninety_days_ahead_of_the_department_today()
		{
			RemovedShiftDays.Window(new DateTime(2026, 12, 8, 23, 30, 0)).Should().Be((new DateTime(2026, 12, 1), new DateTime(2027, 3, 8)));
		}

		[Test]
		public void your_shifts_and_my_schedule_both_use_the_one_rule()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();

			var controllers = Path.Combine(directory!.FullName, "Web", "Resgrid.Web", "Areas", "User", "Controllers");
			var classic = System.IO.File.ReadAllText(Path.Combine(controllers, "ShiftsController.cs"));
			var start = classic.IndexOf("public async Task<IActionResult> YourShifts()", StringComparison.Ordinal);
			start.Should().BeGreaterThan(0);
			var yourShifts = classic.Substring(start, classic.IndexOf("return View(model);", start, StringComparison.Ordinal) - start);
			yourShifts.Should().Contain("RemovedShiftDays.Window(").And.Contain("RemovedShiftDays.ForMember(");
			yourShifts.Should().NotContain("ShiftSignupKinds.Waitlist", "the rule lives in RemovedShiftDays, not a copy in the action");

			var workspace = System.IO.File.ReadAllText(Path.Combine(controllers, "ShiftScheduleController.cs"));
			workspace.Should().Contain("RemovedShiftDays.Window(").And.Contain("RemovedShiftDays.ForMember(");
		}
	}
}
