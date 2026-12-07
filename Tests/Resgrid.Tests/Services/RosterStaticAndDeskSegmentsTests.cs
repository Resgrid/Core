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

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Static (unit) crew and dispatcher desk segments in <see cref="RosterService.ResolveAsync"/>, which are built outside the shift days:
	/// leave is widened to cover every static window (static workshift days come from unit staffing, not the shift definitions the leave
	/// read is sized by; an upcoming day is off when leave covers any part of it, <see cref="MemberLeaveRules.IsOffDutyForWindow"/>), and
	/// member states are read for them even when the roster has no shift days (deleted and disabled members removed, hidden ones flagged).
	/// </summary>
	[TestFixture]
	public class RosterStaticAndDeskSegmentsTests
	{
		private const int DepartmentId = 1;
		private static readonly DateTime D = new DateTime(2026, 6, 10);

		private Mock<IRosterReadRepository> _reads;
		private Mock<IMemberLeaveService> _leave;
		private Mock<IShiftStaffingService> _staffing;
		private Mock<IShiftDispatchersService> _dispatchers;
		private Mock<IDepartmentsService> _departments;
		private List<MemberLeavePeriod> _periods;
		private RosterService _service;

		[SetUp]
		public void SetUp()
		{
			_periods = new List<MemberLeavePeriod>();
			_reads = new Mock<IRosterReadRepository>();
			_leave = new Mock<IMemberLeaveService>();
			// The leave store answers like the real read: periods overlapping the asked range.
			_leave.Setup(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime to) => _periods.Where(p => p.StartsOn < to && p.EndsOn > from).ToList());
			_staffing = new Mock<IShiftStaffingService>();
			_dispatchers = new Mock<IShiftDispatchersService>();

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });

			_service = new RosterService(_reads.Object, new Mock<IShiftsRepository>().Object, new Mock<IShiftDaysRepository>().Object,
				new Mock<IShiftSignupRepository>().Object, new Mock<IShiftSignupTradeRepository>().Object, _departments.Object,
				new Mock<IPersonnelRolesService>().Object, new Mock<IDepartmentGroupsService>().Object, new Mock<IDepartmentSettingsService>().Object,
				_leave.Object, null, new Mock<IDeploymentPersonnelRepository>().Object, new Mock<IDeploymentRepository>().Object,
				new Lazy<IShiftStaffingService>(() => _staffing.Object), new Lazy<IShiftDispatchersService>(() => _dispatchers.Object), null, null, null);
		}

		private void WithMembers(params DepartmentMember[] members) =>
			_departments.Setup(x => x.GetAllMembersForDepartmentIncludingDeletedAsync(DepartmentId)).ReturnsAsync(members.ToList());

		private static DepartmentMember Member(string userId, bool deleted = false, bool disabled = false, bool hidden = false) =>
			new DepartmentMember { DepartmentId = DepartmentId, UserId = userId, IsDeleted = deleted, IsDisabled = disabled, IsHidden = hidden };

		private void WithNoShiftDefinitions() =>
			_reads.Setup(x => x.GetShiftDefinitionsAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Shift>());

		private void WithStaticCrew(params string[] userIds) =>
			_staffing.Setup(x => x.GetStaffingForRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, true))
				.ReturnsAsync(new List<ShiftDayStaffing>
				{
					new ShiftDayStaffing
					{
						ShiftType = StaffedShiftTypes.Workshift, WorkshiftId = "w1", WorkshiftDayId = "wd1", Name = "Engine 1", Start = D.AddHours(8), End = D.AddHours(20),
						Personnel = userIds.Select(x => new ShiftDayStaffingPerson { UserId = x, UnitId = 5 }).ToList()
					}
				});

		[Test]
		public async Task A_static_only_roster_removes_deleted_and_disabled_crew_and_flags_hidden_ones()
		{
			WithNoShiftDefinitions();
			WithStaticCrew("crew", "gone", "off", "quiet");
			WithMembers(Member("crew"), Member("gone", deleted: true), Member("off", disabled: true), Member("quiet", hidden: true));

			var window = await _service.ResolveAsync(DepartmentId, D.AddHours(9), D.AddHours(11), new RosterResolveOptions { IncludeStatic = true, NowUtc = D.AddHours(10) });

			var crew = window.Segments.Where(x => x.Source == RosterSegmentSources.Static).ToList();
			crew.Select(x => x.UserId).Should().BeEquivalentTo(new[] { "crew", "quiet" });
			crew.Single(x => x.UserId == "quiet").IsHiddenMember.Should().BeTrue();
		}

		[Test]
		public async Task A_desk_only_roster_removes_deleted_dispatchers()
		{
			WithNoShiftDefinitions();
			_dispatchers.Setup(x => x.GetDutyWindowsAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<DispatcherDutyWindow>
			{
				new DispatcherDutyWindow { UserId = "desk", StartUtc = D.AddHours(8), EndUtc = D.AddHours(20) },
				new DispatcherDutyWindow { UserId = "gone", StartUtc = D.AddHours(8), EndUtc = D.AddHours(20) }
			});
			WithMembers(Member("desk"), Member("gone", deleted: true));

			var window = await _service.ResolveAsync(DepartmentId, D.AddHours(9), D.AddHours(11),
				new RosterResolveOptions { IncludeStatic = false, IncludeDispatchers = true, NowUtc = D.AddHours(10) });

			window.Segments.Select(x => x.UserId).Should().Equal("desk");
		}

		[Test]
		public async Task Member_states_are_read_once_when_shift_days_and_static_crews_both_need_them()
		{
			WithTwelveHourShiftDay();
			WithStaticCrew("crew", "gone");
			WithMembers(Member("crew"), Member("gone", deleted: true));

			var window = await _service.ResolveAsync(DepartmentId, D.AddHours(7), D.AddHours(9), new RosterResolveOptions { IncludeStatic = true, NowUtc = D.AddHours(8) });

			window.Segments.Where(x => x.Source == RosterSegmentSources.Static).Select(x => x.UserId).Should().Equal("crew");
			_departments.Verify(x => x.GetAllMembersForDepartmentIncludingDeletedAsync(DepartmentId), Times.Once);
		}

		[Test]
		public async Task A_roster_with_no_static_crews_or_desk_rows_reads_no_member_states_for_them()
		{
			WithNoShiftDefinitions();
			_staffing.Setup(x => x.GetStaffingForRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, true))
				.ReturnsAsync(new List<ShiftDayStaffing>());

			var window = await _service.ResolveAsync(DepartmentId, D.AddHours(9), D.AddHours(11), new RosterResolveOptions { IncludeStatic = true, NowUtc = D.AddHours(10) });

			window.Segments.Should().BeEmpty();
			_departments.Verify(x => x.GetAllMembersForDepartmentIncludingDeletedAsync(It.IsAny<int>()), Times.Never);
		}

		/// <summary>A 12-hour shift definition with a day on <see cref="D"/>: the leave read is sized by it (two days of look-ahead).</summary>
		private void WithTwelveHourShiftDay()
		{
			var shift = new Shift
			{
				ShiftId = 10, DepartmentId = DepartmentId, Name = "A Shift", StartMinuteOfDay = 480, DurationMinutes = 720,
				Personnel = new List<ShiftPerson>(), Groups = new List<ShiftGroup>()
			};
			_reads.Setup(x => x.GetShiftDefinitionsAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Shift> { shift });
			_reads.Setup(x => x.GetShiftDaysInRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<ShiftDay> { new ShiftDay { ShiftDayId = 55, ShiftId = 10, Day = D } });
		}

		private void WithStaticDay(DateTime start, DateTime end)
		{
			_staffing.Setup(x => x.GetStaffingForRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, true))
				.ReturnsAsync(new List<ShiftDayStaffing>
				{
					new ShiftDayStaffing
					{
						ShiftType = StaffedShiftTypes.Workshift, WorkshiftId = "w1", WorkshiftDayId = "wd1", Name = "Engine 1", Start = start, End = end,
						Personnel = new List<ShiftDayStaffingPerson> { new ShiftDayStaffingPerson { UserId = "crew", UnitId = 5 } }
					}
				});
		}

		private async Task<RosterSegment> CrewAsync(DateTime fromUtc, DateTime toUtc, DateTime nowUtc)
		{
			var window = await _service.ResolveAsync(DepartmentId, fromUtc, toUtc, new RosterResolveOptions { IncludeStatic = true, NowUtc = nowUtc });
			return window.Segments.Single(x => x.Source == RosterSegmentSources.Static && x.UserId == "crew");
		}

		[Test]
		public async Task An_upcoming_static_day_longer_than_every_shift_definition_reads_leave_through_its_end()
		{
			WithTwelveHourShiftDay();
			WithStaticDay(D.AddHours(8), D.AddDays(4).AddHours(8)); // 96 hours: past the two days the shift definitions size the read to
			_periods.Add(new MemberLeavePeriod { UserId = "crew", OffDuty = true, StartsOn = D.AddDays(3).AddHours(10), EndsOn = D.AddDays(3).AddHours(18) });

			var crew = await CrewAsync(D.AddHours(7), D.AddHours(9), D.AddDays(-1).AddHours(12));

			crew.OnLeave.Should().BeTrue("leave on the day's fourth day still takes him off a day that has not started");
			_leave.Verify(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.Is<DateTime>(t => t >= D.AddDays(4).AddHours(8))), Times.Once);
		}

		[Test]
		public async Task A_static_only_roster_still_reads_leave_for_its_crews()
		{
			// No shift definitions, so no shift days and no leave read for them.
			_reads.Setup(x => x.GetShiftDefinitionsAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Shift>());
			WithStaticDay(D.AddHours(8), D.AddHours(20));
			_periods.Add(new MemberLeavePeriod { UserId = "crew", OffDuty = true, StartsOn = D.AddHours(9), EndsOn = D.AddDays(1) });

			var crew = await CrewAsync(D.AddHours(9), D.AddHours(11), D.AddHours(10));

			crew.OnLeave.Should().BeTrue("he went on leave at 09:00 and the day is running");
			crew.IsOnDuty.Should().BeFalse();
		}

		[Test]
		public async Task Static_days_inside_the_leave_already_read_need_no_second_read()
		{
			WithTwelveHourShiftDay();
			WithStaticDay(D.AddHours(8), D.AddHours(20));
			_periods.Add(new MemberLeavePeriod { UserId = "crew", OffDuty = true, StartsOn = D.AddHours(14), EndsOn = D.AddDays(1) });

			var crew = await CrewAsync(D.AddHours(7), D.AddHours(9), D.AddDays(-1).AddHours(12));

			crew.OnLeave.Should().BeTrue();
			_leave.Verify(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Once);
		}

		[Test]
		public async Task A_failed_widened_read_keeps_the_crews_marked_by_the_leave_already_read()
		{
			WithTwelveHourShiftDay();
			WithStaticDay(D.AddHours(8), D.AddDays(4).AddHours(8));
			var leave = new List<MemberLeavePeriod> { new MemberLeavePeriod { UserId = "crew", OffDuty = true, StartsOn = D.AddHours(10), EndsOn = D.AddHours(12) } };
			_leave.SetupSequence(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(leave)
				.ThrowsAsync(new TimeoutException("leave"));

			var crew = await CrewAsync(D.AddHours(7), D.AddHours(9), D.AddDays(-1).AddHours(12));

			crew.OnLeave.Should().BeTrue("the first read already shows leave inside the upcoming day");
			_leave.Verify(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Exactly(2));
		}
	}
}
