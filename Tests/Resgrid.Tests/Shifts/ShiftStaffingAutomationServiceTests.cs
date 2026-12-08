using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// The service around the planner (shifts plan §13.6): a start is claimed by its insert before staffing is written, a claim another
	/// pass holds writes nothing, a failed write is left pending with the attempt counted and never stops the next member, and an off
	/// department with nothing open reads nothing.
	/// </summary>
	[TestFixture]
	public class ShiftStaffingAutomationServiceTests
	{
		private const int DepartmentId = 1;
		private const int OnShift = 4;
		private const int OffDuty = 5;

		// Monday 2026-12-07 07:00 in New York (EST, UTC-5).
		private static readonly DateTime Monday0700 = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IShiftDutyStaffingChangesRepository> _changes;
		private Mock<IShiftsService> _shifts;
		private Mock<IDepartmentsService> _departments;
		private Mock<IUserStateService> _userStates;
		private Mock<IActionLogsService> _actionLogs;
		private Mock<ICustomStateService> _customStates;
		private Mock<IScheduledTasksService> _scheduledTasks;
		private Mock<IMemberLeaveService> _leave;
		private Mock<IDepartmentLockService> _locks;
		private Mock<IRosterService> _roster;
		private List<RosterSegment> _adjustedSegments;
		private List<MemberLeavePeriod> _leavePeriods;
		private ShiftStaffingAutomationConfig _config;
		private List<ShiftDutyStaffingChange> _rows;
		private List<ShiftDaySchedule> _schedules;
		private int _nextRowId;

		private ShiftStaffingAutomationService Service() => new ShiftStaffingAutomationService(_settings.Object, _changes.Object, _shifts.Object,
			_departments.Object, _userStates.Object, _actionLogs.Object, _customStates.Object, _scheduledTasks.Object, _leave.Object, _locks.Object,
			new Lazy<IRosterService>(() => _roster.Object));

		/// <summary>The resolver's window over <see cref="_schedules"/>: their segments plus any adjusted ones a test adds.</summary>
		private RosterWindow Resolved()
		{
			var department = new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time" };
			var segments = new List<RosterSegment>();
			foreach (var schedule in _schedules)
			{
				schedule.Day.Shift ??= schedule.Shift;
				if (schedule.EndsOnUtc <= schedule.StartsOnUtc)
					(schedule.StartsOnUtc, schedule.EndsOnUtc) = ShiftTimes.UtcWindow(schedule.Day, schedule.Shift, department);
				segments.AddRange(RosterResolver.SegmentsOf(schedule, DepartmentId));
			}

			return new RosterWindow { DepartmentId = DepartmentId, Schedules = _schedules.ToList(), Segments = segments.Concat(_adjustedSegments).ToList() };
		}

		[SetUp]
		public void SetUp()
		{
			_config = new ShiftStaffingAutomationConfig { Enabled = true };
			_rows = new List<ShiftDutyStaffingChange>();
			_nextRowId = 40;

			var shift = new Shift { ShiftId = 1, DepartmentId = DepartmentId, Name = "A Shift", StartTime = "07:00", EndTime = "19:00" };
			_schedules = new List<ShiftDaySchedule>
			{
				new ShiftDaySchedule
				{
					Shift = shift, Day = new ShiftDay { ShiftDayId = 9, ShiftId = 1, Day = new DateTime(2026, 12, 7) },
					Roster = new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = "a" }, new ShiftDayRosterEntry { UserId = "b" } }
				}
			};

			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(x => x.GetShiftStaffingAutomationConfigAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _config);

			_changes = new Mock<IShiftDutyStaffingChangesRepository>();
			_changes.Setup(x => x.GetOpenAndRecentAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _rows.ToList());
			_changes.Setup(x => x.TryInsertAsync(It.IsAny<ShiftDutyStaffingChange>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ShiftDutyStaffingChange row, CancellationToken _) => { row.ShiftDutyStaffingChangeId = _nextRowId++; return row; });
			_changes.Setup(x => x.GetWrittenUserStateIdsAsync(DepartmentId, It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<int>());
			_changes.Setup(x => x.TryClaimEndAsync(DepartmentId, It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_changes.Setup(x => x.UpdateStartAsync(DepartmentId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_changes.Setup(x => x.CompleteEndAsync(DepartmentId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<int?>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_changes.Setup(x => x.CloseAsync(DepartmentId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			_shifts = new Mock<IShiftsService>();
			_adjustedSegments = new List<RosterSegment>();
			_roster = new Mock<IRosterService>();
			_roster.Setup(x => x.ResolveAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => Resolved());

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "Eastern Standard Time", ManagingUserId = "owner" });
			_departments.Setup(x => x.GetActiveMemberUserIdsAsync(DepartmentId)).ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a", "b" });

			_userStates = new Mock<IUserStateService>();
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 10, UserId = "a", DepartmentId = DepartmentId, State = 0, Timestamp = Monday0700.AddDays(-1) },
				new UserState { UserStateId = 11, UserId = "b", DepartmentId = DepartmentId, State = 0, Timestamp = Monday0700.AddDays(-1) }
			});
			_userStates.Setup(x => x.CreateUserState(It.IsAny<string>(), DepartmentId, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((string userId, int _, int state, string _, CancellationToken _, bool _) => new UserState { UserStateId = 100, UserId = userId, State = state });

			_actionLogs = new Mock<IActionLogsService>();
			_actionLogs.Setup(x => x.GetLastActionLogsForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<ActionLog>());

			_customStates = new Mock<ICustomStateService>();
			_customStates.Setup(x => x.ResolveStaffingResetAsync(DepartmentId, ShiftStaffingAutomationConfig.DefaultStartTarget)).ReturnsAsync(OnShift);
			_customStates.Setup(x => x.ResolveStaffingResetAsync(DepartmentId, ShiftStaffingAutomationConfig.DefaultEndTarget)).ReturnsAsync(OffDuty);
			_customStates.Setup(x => x.GetAllCustomStatesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CustomState>());

			_scheduledTasks = new Mock<IScheduledTasksService>();

			_leavePeriods = new List<MemberLeavePeriod>();
			_leave = new Mock<IMemberLeaveService>();
			_leave.Setup(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime to) => _leavePeriods.Where(l => l.OffDuty && l.StartsOn < to && l.EndsOn > from).ToList());

			_locks = new Mock<IDepartmentLockService>();
		}

		[Test]
		public async Task A_member_on_leave_is_recorded_on_leave_and_not_staffed()
		{
			// Approved time off (shared leave record, D45) covering Monday for "a"; "b" works.
			_leavePeriods.Add(new MemberLeavePeriod { DepartmentId = DepartmentId, UserId = "A", StartsOn = Monday0700.AddHours(-7), EndsOn = Monday0700.AddHours(17),
				Source = (int)MemberLeaveSources.TimeOff, TimeOffRequestId = 3, OffDuty = true, PausesTraining = false });

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(1);
			result.Skipped.Should().Be(1);
			_changes.Verify(x => x.TryInsertAsync(It.Is<ShiftDutyStaffingChange>(r => r.UserId == "a" && r.StartOutcome == (int)ShiftDutyStaffingOutcomes.OnLeave),
				It.IsAny<CancellationToken>()), Times.Once);
			VerifyStartWrites("a", Times.Never());
			VerifyStartWrites("b", Times.Once());
		}

		[Test]
		public async Task Light_duty_leave_does_not_stop_the_start()
		{
			_leavePeriods.Add(new MemberLeavePeriod { DepartmentId = DepartmentId, UserId = "a", StartsOn = Monday0700.AddDays(-1), EndsOn = Monday0700.AddDays(10),
				Kind = (int)MemberLeaveKinds.LightDuty, OffDuty = false, PausesTraining = true });

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(2);
			VerifyStartWrites("a", Times.Once());
		}

		private void VerifyStartWrites(string userId, Times times) =>
			_userStates.Verify(x => x.CreateUserState(userId, DepartmentId, OnShift, "Shift start: A Shift", It.IsAny<CancellationToken>(), true), times);

		[Test]
		public async Task A_start_is_claimed_then_written_as_an_automated_change()
		{
			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(2);
			result.Failed.Should().Be(0);
			_changes.Verify(x => x.TryInsertAsync(It.Is<ShiftDutyStaffingChange>(r => r.UserId == "a" && r.StartOutcome == (int)ShiftDutyStaffingOutcomes.Pending
				&& r.StartedOnUtc == null && r.SourceId == 9 && r.ShiftId == 1 && r.WindowStartsOnUtc == Monday0700 && r.WindowEndsOnUtc == Monday0700.AddHours(12)),
				It.IsAny<CancellationToken>()), Times.Once);
			VerifyStartWrites("a", Times.Once());
			VerifyStartWrites("b", Times.Once());
			_changes.Verify(x => x.UpdateStartAsync(DepartmentId, It.IsAny<int>(), (int)ShiftDutyStaffingOutcomes.Applied, Monday0700, 100, 0, Monday0700,
				It.IsAny<CancellationToken>()), Times.Exactly(2));
		}

		[Test]
		public async Task A_window_another_pass_claimed_writes_nothing()
		{
			_changes.Setup(x => x.TryInsertAsync(It.IsAny<ShiftDutyStaffingChange>(), It.IsAny<CancellationToken>())).ReturnsAsync((ShiftDutyStaffingChange)null);

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(0);
			_userStates.Verify(x => x.CreateUserState(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
				It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_failed_write_is_left_pending_and_the_next_member_still_changes()
		{
			_userStates.Setup(x => x.CreateUserState("a", DepartmentId, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("write failed"));

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Failed.Should().Be(1);
			result.Applied.Should().Be(1);
			_changes.Verify(x => x.UpdateStartAsync(DepartmentId, 40, (int)ShiftDutyStaffingOutcomes.Pending, null, null, 1, Monday0700, It.IsAny<CancellationToken>()),
				Times.Once, "the claim stays pending with the attempt counted");
			VerifyStartWrites("b", Times.Once());
		}

		[Test]
		public async Task A_decided_skip_is_recorded_in_one_insert()
		{
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 10, UserId = "a", DepartmentId = DepartmentId, State = OnShift, Timestamp = Monday0700.AddHours(-1) },
				new UserState { UserStateId = 11, UserId = "b", DepartmentId = DepartmentId, State = 0, Timestamp = Monday0700.AddDays(-1) }
			});

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Skipped.Should().Be(1);
			result.Applied.Should().Be(1);
			_changes.Verify(x => x.TryInsertAsync(It.Is<ShiftDutyStaffingChange>(r => r.UserId == "a" && r.StartOutcome == (int)ShiftDutyStaffingOutcomes.AlreadyAtTarget
				&& r.StartedOnUtc == Monday0700), It.IsAny<CancellationToken>()), Times.Once);
			VerifyStartWrites("a", Times.Never());
		}

		[Test]
		public async Task An_off_department_with_nothing_open_reads_nothing_else()
		{
			_config = new ShiftStaffingAutomationConfig { Enabled = false };

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(0);
			_departments.Verify(x => x.GetDepartmentByIdAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
			_roster.Verify(x => x.ResolveAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Switching_off_closes_open_windows_without_reading_the_roster()
		{
			_config = new ShiftStaffingAutomationConfig { Enabled = false };
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 7, DepartmentId = DepartmentId, SourceKind = 1, SourceId = 9, ShiftId = 1, UserId = "a", WindowStartsOnUtc = Monday0700,
				WindowEndsOnUtc = Monday0700.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied, UpdatedOnUtc = Monday0700
			});

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700.AddHours(2));

			result.Skipped.Should().Be(1);
			_changes.Verify(x => x.CloseAsync(DepartmentId, 7, (int)ShiftDutyStaffingOutcomes.Disabled, Monday0700.AddHours(2), It.IsAny<CancellationToken>()), Times.Once);
			_roster.Verify(x => x.ResolveAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()), Times.Never);
			_userStates.Verify(x => x.CreateUserState(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
				It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task An_end_is_claimed_before_it_is_written_and_a_lost_claim_writes_nothing()
		{
			_schedules.Clear();
			var row = new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 7, DepartmentId = DepartmentId, SourceKind = 1, SourceId = 9, ShiftId = 1, UserId = "a", WindowStartsOnUtc = Monday0700,
				WindowEndsOnUtc = Monday0700.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied, StartUserStateId = 10, UpdatedOnUtc = Monday0700
			};
			_rows.Add(row);
			_changes.Setup(x => x.GetWrittenUserStateIdsAsync(DepartmentId, It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { 10 });
			var end = Monday0700.AddHours(12);

			var result = await Service().RunDepartmentAsync(DepartmentId, end);

			result.Applied.Should().Be(1);
			_changes.Verify(x => x.TryClaimEndAsync(DepartmentId, 7, end, end, end - ShiftDutyStaffingPlanner.PendingRetryAfter, It.IsAny<CancellationToken>()), Times.Once);
			_userStates.Verify(x => x.CreateUserState("a", DepartmentId, OffDuty, "Shift end: #1", It.IsAny<CancellationToken>(), true), Times.Once);
			_changes.Verify(x => x.CompleteEndAsync(DepartmentId, 7, (int)ShiftDutyStaffingOutcomes.Applied, end, 100, end, It.IsAny<CancellationToken>()), Times.Once);

			_userStates.Invocations.Clear();
			_changes.Setup(x => x.TryClaimEndAsync(DepartmentId, 7, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(false);

			(await Service().RunDepartmentAsync(DepartmentId, end)).Applied.Should().Be(0);
			_userStates.Verify(x => x.CreateUserState(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
				It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_failed_end_write_releases_the_claim_with_the_attempt_counted()
		{
			_schedules.Clear();
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 7, DepartmentId = DepartmentId, SourceKind = 1, SourceId = 9, ShiftId = 1, UserId = "a", WindowStartsOnUtc = Monday0700,
				WindowEndsOnUtc = Monday0700.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied, Attempts = 2, UpdatedOnUtc = Monday0700
			});
			_userStates.Setup(x => x.CreateUserState("a", DepartmentId, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("write failed"));
			var end = Monday0700.AddHours(12);

			var result = await Service().RunDepartmentAsync(DepartmentId, end);

			result.Failed.Should().Be(1);
			_changes.Verify(x => x.ReleaseEndAsync(DepartmentId, 7, 3, end, It.IsAny<CancellationToken>()), Times.Once);
			_changes.Verify(x => x.CompleteEndAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), It.IsAny<int?>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Staffing_the_automation_wrote_is_recognised_by_its_row()
		{
			// The member's latest staffing (row 10) is one this automation wrote, so a protected Unavailable meaning does not hold the start.
			_config.ProtectedMeanings = new List<int> { (int)StaffingBaseTypes.Unavailable };
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 10, UserId = "a", DepartmentId = DepartmentId, State = 2, Timestamp = Monday0700.AddHours(-1) }
			});
			_changes.Setup(x => x.GetWrittenUserStateIdsAsync(DepartmentId, It.Is<IEnumerable<int>>(ids => ids.Contains(10)), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<int> { 10 });

			await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			VerifyStartWrites("a", Times.Once());
		}

		[Test]
		public async Task A_members_own_protected_staffing_is_kept()
		{
			_config.ProtectedMeanings = new List<int> { (int)StaffingBaseTypes.Unavailable };
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 10, UserId = "a", DepartmentId = DepartmentId, State = 2, Timestamp = Monday0700.AddHours(-1) }
			});

			await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			VerifyStartWrites("a", Times.Never());
			_changes.Verify(x => x.TryInsertAsync(It.Is<ShiftDutyStaffingChange>(r => r.UserId == "a" && r.StartOutcome == (int)ShiftDutyStaffingOutcomes.Protected),
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Conflicts_count_an_active_staffing_reset_and_members_staffing_schedules()
		{
			_scheduledTasks.Setup(x => x.GetScheduledTasksByUserTypeAsync("owner", (int)TaskTypes.DepartmentStaffingReset))
				.ReturnsAsync(new List<ScheduledTask> { new ScheduledTask { Active = true } });
			_scheduledTasks.Setup(x => x.GetAllScheduledTasksAsync(It.IsAny<bool>())).ReturnsAsync(new List<ScheduledTask>
			{
				new ScheduledTask { DepartmentId = DepartmentId, TaskType = (int)TaskTypes.UserStaffingLevel, Active = true },
				new ScheduledTask { DepartmentId = DepartmentId, TaskType = (int)TaskTypes.UserStaffingLevel, Active = false },
				new ScheduledTask { DepartmentId = 2, TaskType = (int)TaskTypes.UserStaffingLevel, Active = true },
				new ScheduledTask { DepartmentId = DepartmentId, TaskType = (int)TaskTypes.DepartmentStaffingReset, Active = true }
			});

			var conflicts = await Service().GetConflictsAsync(DepartmentId);

			conflicts.DepartmentStaffingResetOn.Should().BeTrue();
			conflicts.MemberStaffingSchedules.Should().Be(1);
		}

		[Test]
		public async Task Preview_lists_the_days_coming_changes_in_order()
		{
			_shifts.Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>())).ReturnsAsync(() => _schedules);

			var items = await Service().PreviewAsync(DepartmentId, Monday0700.AddHours(-1), TimeSpan.FromDays(1));

			items.Select(x => (x.UserId, x.IsStart, x.ExpectedOutcome)).Should().Equal(
				("a", true, ShiftDutyStaffingOutcomes.Applied), ("b", true, ShiftDutyStaffingOutcomes.Applied),
				("a", false, ShiftDutyStaffingOutcomes.Applied), ("b", false, ShiftDutyStaffingOutcomes.Applied));
			items[0].DueUtc.Should().Be(Monday0700);
			items[2].DueUtc.Should().Be(Monday0700.AddHours(12));
		}

		[Test]
		public async Task Preview_ends_are_decided_from_each_members_staffing_and_status_now()
		{
			_config.HoldoverMaxMinutes = 120;
			_shifts.Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>())).ReturnsAsync(() => _schedules);
			// a already set the end staffing; b got the start staffing from the pass and has been responding to a call since 17:00.
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 10, UserId = "a", DepartmentId = DepartmentId, State = OffDuty, Timestamp = Monday0700.AddHours(9) },
				new UserState { UserStateId = 11, UserId = "b", DepartmentId = DepartmentId, State = OnShift, Timestamp = Monday0700 }
			});
			_changes.Setup(x => x.GetWrittenUserStateIdsAsync(DepartmentId, It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { 11 });
			_actionLogs.Setup(x => x.GetLastActionLogsForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync(new List<ActionLog>
			{
				new ActionLog { UserId = "b", DepartmentId = DepartmentId, ActionTypeId = (int)ActionTypes.Responding, Timestamp = Monday0700.AddHours(10) }
			});

			var items = await Service().PreviewAsync(DepartmentId, Monday0700.AddHours(11), TimeSpan.FromDays(1));

			items.Where(x => !x.IsStart).Select(x => (x.UserId, x.ExpectedOutcome)).Should().Equal(
				("a", ShiftDutyStaffingOutcomes.AlreadyAtTarget), ("b", ShiftDutyStaffingOutcomes.Deferred));
		}

		[Test]
		public async Task Preview_carries_tonights_expected_end_into_tomorrows_start()
		{
			_schedules.Add(new ShiftDaySchedule
			{
				Shift = _schedules[0].Shift, Day = new ShiftDay { ShiftDayId = 10, ShiftId = 1, Day = new DateTime(2026, 12, 8) },
				Roster = new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = "a" } }
			});
			_shifts.Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>())).ReturnsAsync(() => _schedules);
			// Both got Monday's start from the pass, so they are On Shift now.
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 10, UserId = "a", DepartmentId = DepartmentId, State = OnShift, Timestamp = Monday0700 },
				new UserState { UserStateId = 11, UserId = "b", DepartmentId = DepartmentId, State = OnShift, Timestamp = Monday0700 }
			});
			_changes.Setup(x => x.GetWrittenUserStateIdsAsync(DepartmentId, It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { 10, 11 });

			var items = await Service().PreviewAsync(DepartmentId, Monday0700.AddHours(11), TimeSpan.FromDays(1));

			items.Where(x => x.UserId == "a").Select(x => (x.IsStart, x.DueUtc, x.ExpectedOutcome)).Should().Equal(
				(false, Monday0700.AddHours(12), ShiftDutyStaffingOutcomes.Applied), (true, Monday0700.AddDays(1), ShiftDutyStaffingOutcomes.Applied));
		}

		[Test]
		public async Task The_roster_is_read_for_every_moment_of_the_look_ahead()
		{
			await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			// Not just now and now + 30 minutes: a day that starts and ends between the two is on duty too. Shift days only, judged at now.
			_roster.Verify(x => x.ResolveAsync(DepartmentId, Monday0700, Monday0700.AddMinutes(30),
				It.Is<RosterResolveOptions>(o => o.IncludeStatic == false && !o.IncludeDispatchers && o.NowUtc == Monday0700), It.IsAny<CancellationToken>()), Times.Once);
		}

		private void AddStaticCrew(string userId, string workshiftDayId)
		{
			_departments.Setup(x => x.GetActiveMemberUserIdsAsync(DepartmentId)).ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a", "b", userId });
			_adjustedSegments.Add(new RosterSegment
			{
				DepartmentId = DepartmentId, UserId = userId, WorkshiftId = "ws", WorkshiftDayId = workshiftDayId, ShiftName = "Engine 1 crew",
				Source = RosterSegmentSources.Static, State = RosterSegmentStates.Confirmed, StartsOnUtc = Monday0700, EndsOnUtc = Monday0700.AddHours(12)
			});
		}

		[Test]
		public async Task Static_crews_are_read_and_staffed_when_the_department_includes_them()
		{
			_config.IncludeStaticShifts = true;
			AddStaticCrew("crew", "wsd-1");

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(3);
			_roster.Verify(x => x.ResolveAsync(DepartmentId, Monday0700, Monday0700.AddMinutes(30), It.Is<RosterResolveOptions>(o => o.IncludeStatic == true),
				It.IsAny<CancellationToken>()), Times.Once);
			_changes.Verify(x => x.TryInsertAsync(It.Is<ShiftDutyStaffingChange>(r => r.UserId == "crew" && r.SourceKind == (int)DutyWindowSourceKinds.StaticShiftDay &&
				r.SourceId == 0 && r.SourceKey == "wsd-1" && r.ShiftId == 0 && r.WindowStartsOnUtc == Monday0700), It.IsAny<CancellationToken>()), Times.Once);
			_userStates.Verify(x => x.CreateUserState("crew", DepartmentId, OnShift, "Shift start: Engine 1 crew", It.IsAny<CancellationToken>(), true), Times.Once);
		}

		[Test]
		public async Task Static_crews_are_left_alone_when_the_department_leaves_them_out()
		{
			// Even if a static crew reached the pass, a department that did not include static shifts never staffs it.
			AddStaticCrew("crew", "wsd-1");

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(2);
			_changes.Verify(x => x.TryInsertAsync(It.Is<ShiftDutyStaffingChange>(r => r.UserId == "crew"), It.IsAny<CancellationToken>()), Times.Never);
			_userStates.Verify(x => x.CreateUserState("crew", DepartmentId, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task Leave_later_in_the_hours_does_not_stop_the_start()
		{
			// The roster marks an upcoming day off when leave covers any part of it; the pass judges leave at the start instead, and the
			// window then ends when the leave begins.
			_schedules[0].Roster[0].OnLeave = true;
			_leavePeriods.Add(new MemberLeavePeriod { DepartmentId = DepartmentId, UserId = "a", StartsOn = Monday0700.AddHours(8), EndsOn = Monday0700.AddDays(2),
				Kind = (int)MemberLeaveKinds.Medical, OffDuty = true, PausesTraining = true });

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(2);
			VerifyStartWrites("a", Times.Once());
		}

		[Test]
		public async Task A_holdover_moves_the_end_to_the_end_of_the_holdover()
		{
			// a's shift day ends at 19:00 with a two-hour holdover recorded by a supervisor: no end is written at 19:00.
			_adjustedSegments.Add(new RosterSegment
			{
				DepartmentId = DepartmentId, UserId = "a", ShiftId = 1, ShiftDayId = 9, ShiftName = "A Shift", Source = RosterSegmentSources.Holdover,
				State = RosterSegmentStates.Confirmed, StartsOnUtc = Monday0700.AddHours(12), EndsOnUtc = Monday0700.AddHours(14)
			});
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 7, DepartmentId = DepartmentId, SourceKind = (int)DutyWindowSourceKinds.ShiftDay, SourceId = 9, ShiftId = 1, UserId = "a",
				WindowStartsOnUtc = Monday0700, WindowEndsOnUtc = Monday0700.AddHours(12), StartDueOnUtc = Monday0700, StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied,
				StartedOnUtc = Monday0700, UpdatedOnUtc = Monday0700
			});

			await Service().RunDepartmentAsync(DepartmentId, Monday0700.AddHours(12).AddMinutes(5));

			_changes.Verify(x => x.TryClaimEndAsync(DepartmentId, 7, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
			_userStates.Verify(x => x.CreateUserState("a", DepartmentId, OffDuty, It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Never);
		}

		[Test]
		public async Task A_lock_taken_during_the_pass_stops_it_before_the_next_write()
		{
			_locks.SetupSequence(x => x.IsDepartmentLockedAsync(DepartmentId)).ReturnsAsync(false).ReturnsAsync(true);

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Locked.Should().BeTrue();
			result.Applied.Should().Be(1);
			VerifyStartWrites("a", Times.Once());
			VerifyStartWrites("b", Times.Never());
			_changes.Verify(x => x.TryInsertAsync(It.Is<ShiftDutyStaffingChange>(r => r.UserId == "b"), It.IsAny<CancellationToken>()), Times.Never,
				"nothing is claimed for the member the lock stopped");
		}

		[Test]
		public async Task A_failed_write_holds_the_members_other_changes_until_the_next_pass()
		{
			// "a" is also on a second shift starting at 07:00: planned as already at the target because the first start was to set it.
			_schedules.Add(new ShiftDaySchedule
			{
				Shift = new Shift { ShiftId = 2, DepartmentId = DepartmentId, Name = "B Shift", StartTime = "07:00", EndTime = "11:00" },
				Day = new ShiftDay { ShiftDayId = 12, ShiftId = 2, Day = new DateTime(2026, 12, 7) },
				Roster = new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = "a" } }
			});
			_userStates.Setup(x => x.CreateUserState("a", DepartmentId, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("write failed"));

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Failed.Should().Be(1);
			result.Applied.Should().Be(1);
			_changes.Verify(x => x.TryInsertAsync(It.Is<ShiftDutyStaffingChange>(r => r.UserId == "a" && r.ShiftId == 2), It.IsAny<CancellationToken>()), Times.Never,
				"the second start is decided again on the next pass, not settled on a write that failed");
			VerifyStartWrites("b", Times.Once());
		}

		[Test]
		public async Task Staffing_changed_since_the_pass_read_it_is_decided_again_on_the_next_pass()
		{
			// "a" set their own staffing (row 12) after the pass read row 10; "b"'s newest row is in another department.
			_userStates.Setup(x => x.GetLastUserStateByUserIdAsync("a"))
				.ReturnsAsync(new UserState { UserStateId = 12, UserId = "a", DepartmentId = DepartmentId, State = 2, Timestamp = Monday0700 });
			_userStates.Setup(x => x.GetLastUserStateByUserIdAsync("b"))
				.ReturnsAsync(new UserState { UserStateId = 99, UserId = "b", DepartmentId = 2, State = 2, Timestamp = Monday0700 });

			var result = await Service().RunDepartmentAsync(DepartmentId, Monday0700);

			result.Applied.Should().Be(1);
			VerifyStartWrites("a", Times.Never());
			VerifyStartWrites("b", Times.Once());
			_changes.Verify(x => x.UpdateStartAsync(DepartmentId, 40, (int)ShiftDutyStaffingOutcomes.Pending, null, null, 0, Monday0700, It.IsAny<CancellationToken>()),
				Times.Once, "left pending without counting an attempt");
		}

		[Test]
		public async Task A_stale_end_is_given_back_without_counting_an_attempt()
		{
			_schedules.Clear();
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 7, DepartmentId = DepartmentId, SourceKind = 1, SourceId = 9, ShiftId = 1, UserId = "a", WindowStartsOnUtc = Monday0700,
				WindowEndsOnUtc = Monday0700.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied, Attempts = 1, UpdatedOnUtc = Monday0700
			});
			_userStates.Setup(x => x.GetLastUserStateByUserIdAsync("a"))
				.ReturnsAsync(new UserState { UserStateId = 30, UserId = "a", DepartmentId = DepartmentId, State = 2, Timestamp = Monday0700.AddHours(12) });
			var end = Monday0700.AddHours(12);

			await Service().RunDepartmentAsync(DepartmentId, end);

			_changes.Verify(x => x.ReleaseEndAsync(DepartmentId, 7, 1, end, It.IsAny<CancellationToken>()), Times.Once);
			_userStates.Verify(x => x.CreateUserState(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
				It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_start_a_stopped_pass_wrote_is_linked_not_written_again()
		{
			// The pass that claimed "a"'s start wrote On Shift (row 50) and stopped before recording it.
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 8, DepartmentId = DepartmentId, SourceKind = (int)DutyWindowSourceKinds.ShiftDay, SourceId = 9, ShiftId = 1, UserId = "a",
				WindowStartsOnUtc = Monday0700, WindowEndsOnUtc = Monday0700.AddHours(12), StartDueOnUtc = Monday0700,
				StartOutcome = (int)ShiftDutyStaffingOutcomes.Pending, UpdatedOnUtc = Monday0700
			});
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 50, UserId = "a", DepartmentId = DepartmentId, State = OnShift, Timestamp = Monday0700.AddSeconds(2), Note = "Shift start: A Shift" },
				new UserState { UserStateId = 11, UserId = "b", DepartmentId = DepartmentId, State = 0, Timestamp = Monday0700.AddDays(-1) }
			});
			var now = Monday0700.AddMinutes(10);

			var result = await Service().RunDepartmentAsync(DepartmentId, now);

			result.Applied.Should().Be(2);
			VerifyStartWrites("a", Times.Never());
			_changes.Verify(x => x.UpdateStartAsync(DepartmentId, 8, (int)ShiftDutyStaffingOutcomes.Applied, Monday0700.AddSeconds(2), 50, 0, now,
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task An_end_a_stopped_pass_wrote_is_linked_not_written_again()
		{
			_schedules.Clear();
			var end = Monday0700.AddHours(12);
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 7, DepartmentId = DepartmentId, SourceKind = 1, SourceId = 9, ShiftId = 1, UserId = "a", WindowStartsOnUtc = Monday0700,
				WindowEndsOnUtc = end, StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied, StartUserStateId = 10,
				EndOutcome = (int)ShiftDutyStaffingOutcomes.Pending, EndDueOnUtc = end, UpdatedOnUtc = end
			});
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 60, UserId = "a", DepartmentId = DepartmentId, State = OffDuty, Timestamp = end.AddSeconds(3), Note = "Shift end: #1" }
			});
			var now = end.AddMinutes(10);

			var result = await Service().RunDepartmentAsync(DepartmentId, now);

			result.Applied.Should().Be(1);
			_userStates.Verify(x => x.CreateUserState(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>(),
				It.IsAny<bool>()), Times.Never);
			_changes.Verify(x => x.CompleteEndAsync(DepartmentId, 7, (int)ShiftDutyStaffingOutcomes.Applied, end.AddSeconds(3), 60, now, It.IsAny<CancellationToken>()),
				Times.Once);
		}

		[Test]
		public async Task A_supervisors_staffing_after_a_stopped_end_is_never_recorded_as_the_automations()
		{
			// The pass claimed "a"'s end and stopped before writing; a supervisor then set Off Duty (row 61) themselves.
			_schedules.Clear();
			var end = Monday0700.AddHours(12);
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 7, DepartmentId = DepartmentId, SourceKind = 1, SourceId = 9, ShiftId = 1, UserId = "a", WindowStartsOnUtc = Monday0700,
				WindowEndsOnUtc = end, StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied, StartUserStateId = 10,
				EndOutcome = (int)ShiftDutyStaffingOutcomes.Pending, EndDueOnUtc = end, UpdatedOnUtc = end
			});
			_userStates.Setup(x => x.GetLatestStatesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<UserState>
			{
				new UserState { UserStateId = 61, UserId = "a", DepartmentId = DepartmentId, State = OffDuty, Timestamp = end.AddSeconds(3), Note = "Sick, sent home" }
			});
			var now = end.AddMinutes(10);

			var result = await Service().RunDepartmentAsync(DepartmentId, now);

			result.Applied.Should().Be(0);
			_changes.Verify(x => x.CompleteEndAsync(DepartmentId, 7, (int)ShiftDutyStaffingOutcomes.AlreadyAtTarget, now, null, now, It.IsAny<CancellationToken>()),
				Times.Once);
			_changes.Verify(x => x.CompleteEndAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime?>(), 61, It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Pruning_deletes_batches_until_one_comes_back_short()
		{
			_changes.SetupSequence(x => x.DeleteClosedBeforeAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(5000).ReturnsAsync(5000).ReturnsAsync(12);

			var pruned = await Service().PruneAsync(Monday0700);

			pruned.Should().Be(10012);
			_changes.Verify(x => x.DeleteClosedBeforeAsync(Monday0700.AddDays(-ShiftStaffingAutomationService.RetentionDays), 5000, It.IsAny<CancellationToken>()),
				Times.Exactly(3));
		}

		[Test]
		public async Task Saving_is_refused_when_the_setting_changed_since_it_was_read()
		{
			var stored = new ShiftStaffingAutomationConfig { Enabled = true, SelectedShiftsOnly = true, ShiftIds = new List<int> { 2 } };
			ShiftStaffingAutomationConfig written = null;
			_settings.Setup(x => x.UpdateShiftStaffingAutomationConfigAsync(DepartmentId, It.IsAny<Func<ShiftStaffingAutomationConfig, string, ShiftStaffingAutomationConfig>>(),
					It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, Func<ShiftStaffingAutomationConfig, string, ShiftStaffingAutomationConfig> change, CancellationToken _) =>
				{
					written = change(stored, "rev-2");
					return written ?? stored;
				});

			(await Service().SaveConfigAsync(DepartmentId, new ShiftStaffingAutomationConfig { Enabled = false }, "rev-1")).Should().BeNull();
			written.Should().BeNull("the newer setting is kept");

			var saved = await Service().SaveConfigAsync(DepartmentId, new ShiftStaffingAutomationConfig { Enabled = false }, "rev-2");
			saved.Should().NotBeNull();
			written.Enabled.Should().BeFalse();
		}

		[Test]
		public async Task Preview_reads_through_the_date_a_start_lead_reaches_past_the_horizon()
		{
			_config.StartLeadMinutes = 120;
			_shifts.Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>())).ReturnsAsync(() => _schedules);

			// 23:00 Monday in New York; the preview ends 23:00 Tuesday, and a 01:00 Wednesday start is due inside it.
			await Service().PreviewAsync(DepartmentId, Monday0700.AddHours(16), TimeSpan.FromDays(1));

			_shifts.Verify(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), new DateTime(2026, 12, 9), It.IsAny<int?>()), Times.Once);
		}

		[Test]
		public async Task Preview_ends_follow_the_start_the_pass_recorded()
		{
			_shifts.Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>())).ReturnsAsync(() => _schedules);
			// "a"'s start was recorded on leave (leave since cancelled); "b"'s window was already closed.
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 7, DepartmentId = DepartmentId, SourceKind = (int)DutyWindowSourceKinds.ShiftDay, SourceId = 9, ShiftId = 1, UserId = "a",
				WindowStartsOnUtc = Monday0700, WindowEndsOnUtc = Monday0700.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.OnLeave, UpdatedOnUtc = Monday0700
			});
			_rows.Add(new ShiftDutyStaffingChange
			{
				ShiftDutyStaffingChangeId = 8, DepartmentId = DepartmentId, SourceKind = (int)DutyWindowSourceKinds.ShiftDay, SourceId = 9, ShiftId = 1, UserId = "b",
				WindowStartsOnUtc = Monday0700, WindowEndsOnUtc = Monday0700.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Applied,
				EndOutcome = (int)ShiftDutyStaffingOutcomes.Applied, UpdatedOnUtc = Monday0700.AddHours(3)
			});

			var items = await Service().PreviewAsync(DepartmentId, Monday0700.AddHours(4), TimeSpan.FromHours(12));

			items.Where(x => !x.IsStart).Select(x => (x.UserId, x.ExpectedOutcome)).Should().Equal(("a", ShiftDutyStaffingOutcomes.OnLeave));
		}
	}
}
