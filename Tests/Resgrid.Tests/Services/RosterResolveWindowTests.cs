using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// <see cref="RosterService"/> windows and reads (PR #600 review): which days a window reaches (a stored day still running after its shift
	/// was shortened, the next day's early relief, the overnight day before a day view), the exclusive window end, the cached on-duty bucket
	/// (leave later in a segment's hours, the roster policy in the key), and the checks' strict mode and cancellation.
	/// </summary>
	[TestFixture]
	public class RosterResolveWindowTests
	{
		private const int DepartmentId = 1;
		private static readonly DateTime D = new DateTime(2026, 6, 10, 0, 0, 0, DateTimeKind.Utc);

		private Mock<IRosterReadRepository> _reads;
		private Mock<IMemberLeaveService> _leave;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<ICacheProvider> _cache;
		private Mock<IShiftSegmentAdjustmentsRepository> _adjustments;
		private Mock<IFeatureToggleService> _toggles;
		private Mock<IDeploymentPersonnelRepository> _deploymentSeats;
		private Mock<ICalendarService> _calendar;
		private Mock<IRosterTrainingBookings> _bookings;
		private Mock<ICertificationService> _certifications;
		private List<Shift> _shifts;
		private List<ShiftDay> _days;
		private List<MemberLeavePeriod> _periods;
		private List<ShiftSegmentAdjustment> _adjustmentRows;
		private ShiftRosterPolicy _policy;
		private bool _cacheWas;

		[SetUp]
		public void SetUp()
		{
			_cacheWas = Resgrid.Config.SystemBehaviorConfig.CacheEnabled;
			_shifts = new List<Shift>();
			_days = new List<ShiftDay>();
			_periods = new List<MemberLeavePeriod>();
			_adjustmentRows = new List<ShiftSegmentAdjustment>();
			_policy = new ShiftRosterPolicy();

			_reads = new Mock<IRosterReadRepository>();
			_reads.Setup(x => x.GetShiftDefinitionsAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(() => _shifts);
			// The stores answer like the real reads: days by local date, stored days by their end, leave and adjustments by overlap.
			_reads.Setup(x => x.GetShiftDaysInRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, CancellationToken _) => _days.Where(d => d.Day.Date >= from.Date && d.Day.Date <= to.Date).ToList());
			_reads.Setup(x => x.GetShiftDaysEndingAfterAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime from, DateTime to, DateTime endsAfter, CancellationToken _) =>
					_days.Where(d => d.Day.Date >= from.Date && d.Day.Date <= to.Date && d.EndsOnUtc.HasValue && d.EndsOnUtc.Value > endsAfter).ToList());

			_leave = new Mock<IMemberLeaveService>();
			_leave.Setup(x => x.GetOffDutyOverlappingAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int _, DateTime from, DateTime to) => _periods.Where(p => p.StartsOn < to && p.EndsOn > from).ToList());

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			_departments.Setup(x => x.GetAllMembersForDepartmentIncludingDeletedAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = DepartmentId, UserId = "a" }, new DepartmentMember { DepartmentId = DepartmentId, UserId = "b" }
			});

			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(x => x.GetShiftRosterPolicyAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _policy);

			_cache = new Mock<ICacheProvider>();
			_cache.Setup(x => x.GetOrAddStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync("v1");
			_cache.Setup(x => x.GetStringAsync(It.IsAny<string>())).ReturnsAsync((string)null);
			_cache.Setup(x => x.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);

			_adjustments = new Mock<IShiftSegmentAdjustmentsRepository>();
			_adjustments.Setup(x => x.GetForShiftDaysAsync(DepartmentId, It.IsAny<IEnumerable<int>>()))
				.ReturnsAsync((int _, IEnumerable<int> ids) => _adjustmentRows.Where(a => ids.Contains(a.ShiftDayId)).ToList());
			_toggles = new Mock<IFeatureToggleService>();
			_toggles.Setup(x => x.IsEnabledAsync(FeatureFlagKeys.ShiftsAvailability, DepartmentId, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);

			_deploymentSeats = new Mock<IDeploymentPersonnelRepository>();
			_calendar = new Mock<ICalendarService>();
			_bookings = new Mock<IRosterTrainingBookings>();
			_certifications = new Mock<ICertificationService>();
		}

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.CacheEnabled = _cacheWas;

		private RosterService Service() => new RosterService(_reads.Object, new Mock<IShiftsRepository>().Object, new Mock<IShiftDaysRepository>().Object,
			new Mock<IShiftSignupRepository>().Object, new Mock<IShiftSignupTradeRepository>().Object, _departments.Object,
			new Mock<IPersonnelRolesService>().Object, new Mock<IDepartmentGroupsService>().Object, _settings.Object, _leave.Object, _cache.Object,
			_deploymentSeats.Object, new Mock<IDeploymentRepository>().Object, new Lazy<IShiftStaffingService>(() => new Mock<IShiftStaffingService>().Object),
			new Lazy<IShiftDispatchersService>(() => new Mock<IShiftDispatchersService>().Object), new Lazy<ICertificationService>(() => _certifications.Object),
			new Lazy<ICalendarService>(() => _calendar.Object), new Lazy<IRosterTrainingBookings>(() => _bookings.Object), _adjustments.Object,
			new Lazy<IFeatureToggleService>(() => _toggles.Object));

		private Shift AddShift(int shiftId, int startMinute, int durationMinutes, params string[] standing)
		{
			var shift = new Shift
			{
				ShiftId = shiftId, DepartmentId = DepartmentId, Name = $"Shift {shiftId}", StartMinuteOfDay = startMinute, DurationMinutes = durationMinutes,
				Personnel = standing.Select(x => new ShiftPerson { ShiftId = shiftId, UserId = x }).ToList(), Groups = new List<ShiftGroup>()
			};
			_shifts.Add(shift);
			return shift;
		}

		private ShiftDay AddDay(int shiftDayId, int shiftId, DateTime day, DateTime? startsOnUtc = null, DateTime? endsOnUtc = null)
		{
			var row = new ShiftDay { ShiftDayId = shiftDayId, ShiftId = shiftId, Day = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified), StartsOnUtc = startsOnUtc, EndsOnUtc = endsOnUtc };
			_days.Add(row);
			return row;
		}

		[Test]
		public async Task A_stored_day_that_outlasts_its_shortened_shift_is_still_on_duty()
		{
			// The day was stamped as four days long; the shift has since been cut to twelve hours (a look-back of two days).
			AddShift(1, 480, 720, "a");
			AddDay(7, 1, D.AddDays(-3), D.AddDays(-3).AddHours(8), D.AddDays(1).AddHours(8));

			var window = await Service().ResolveAsync(DepartmentId, D.AddHours(10), D.AddHours(10), new RosterResolveOptions { IncludeStatic = false, NowUtc = D.AddHours(10) });

			window.Segments.Should().ContainSingle(x => x.UserId == "a" && x.ShiftDayId == 7 && x.IsOnDuty);
			_reads.Verify(x => x.GetShiftDaysInRangeAsync(DepartmentId, D.AddDays(-3), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_window_does_not_take_a_day_that_starts_at_its_exclusive_end_but_an_instant_takes_one_starting_at_it()
		{
			AddShift(1, 480, 720, "a");
			AddDay(7, 1, D);

			var range = await Service().ResolveAsync(DepartmentId, D, D.AddHours(8), new RosterResolveOptions { IncludeStatic = false, NowUtc = D });
			var instant = await Service().ResolveAsync(DepartmentId, D.AddHours(8), D.AddHours(8), new RosterResolveOptions { IncludeStatic = false, NowUtc = D.AddHours(8) });

			range.Segments.Should().BeEmpty("[00:00, 08:00) ends where the day starts");
			range.Schedules.Should().BeEmpty();
			instant.Segments.Should().ContainSingle(x => x.UserId == "a");
		}

		[Test]
		public async Task An_early_relief_before_midnight_comes_from_the_next_days_roster_without_the_day_itself()
		{
			AddShift(1, 420, 720, "a");
			AddDay(7, 1, D);
			AddDay(8, 1, D.AddDays(1));
			_adjustmentRows.Add(new ShiftSegmentAdjustment
			{
				ShiftSegmentAdjustmentId = 3, DepartmentId = DepartmentId, ShiftId = 1, ShiftDayId = 8, UserId = "a", Kind = (int)ShiftSegmentAdjustmentKinds.EarlyRelief,
				StartsOnUtc = D.AddHours(23), EndsOnUtc = D.AddDays(1).AddHours(7)
			});

			var window = await Service().ResolveAsync(DepartmentId, D.AddHours(23).AddMinutes(30), D.AddHours(23).AddMinutes(30),
				new RosterResolveOptions { IncludeStatic = false, NowUtc = D.AddHours(23).AddMinutes(30) });

			var relief = window.Segments.Should().ContainSingle().Subject;
			relief.Source.Should().Be(RosterSegmentSources.EarlyRelief);
			relief.ShiftDayId.Should().Be(8);
			relief.ShiftName.Should().Be("Shift 1", "it is copied from the member's own segment on that day");
			window.Schedules.Should().BeEmpty("neither day runs at 23:30");
		}

		[Test]
		public async Task A_day_view_sees_the_overnight_day_from_the_date_before()
		{
			AddShift(1, 1140, 720, "a"); // nights, 19:00 to 07:00
			AddShift(2, 360, 720, "a");  // days, 06:00 to 18:00
			AddDay(7, 1, D.AddDays(-1));
			AddDay(8, 2, D);

			var schedules = await Service().GetSchedulesForLocalDatesAsync(DepartmentId, D, D, 2, RosterChecks.Conflicts);

			var day = schedules.Should().ContainSingle().Subject;
			day.Day.ShiftDayId.Should().Be(8);
			day.Shift.Days.Select(x => x.ShiftDayId).Should().Equal(8);
			var conflict = day.Roster.Single(x => x.UserId == "a").Conflicts.Should().ContainSingle().Subject;
			conflict.Kind.Should().Be(RosterConflictKinds.Segment);
			conflict.SubjectId.Should().Be("7");
		}

		[Test]
		public async Task A_failed_check_source_fails_a_strict_read_and_is_skipped_otherwise()
		{
			AddShift(2, 360, 720, "a");
			AddDay(8, 2, D);
			_calendar.Setup(x => x.GetAllCalendarItemsForDepartmentInRangeAsync(DepartmentId, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ThrowsAsync(new TimeoutException("calendar"));

			var advisory = await Service().GetSchedulesForLocalDatesAsync(DepartmentId, D, D, null, RosterChecks.Conflicts);

			advisory.Should().ContainSingle();
			Assert.ThrowsAsync<RosterUnavailableException>(() => Service().GetSchedulesForLocalDatesAsync(DepartmentId, D, D, null, RosterChecks.Conflicts | RosterChecks.Strict));
		}

		[Test]
		public void A_caller_that_cancels_stops_the_overlap_reads()
		{
			AddShift(2, 360, 720, "a");
			AddDay(8, 2, D);
			using var cancellation = new CancellationTokenSource();
			_deploymentSeats.Setup(x => x.GetActiveAssignmentsForUsersAsync(DepartmentId, It.IsAny<IEnumerable<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), null))
				.Callback(() => cancellation.Cancel())
				.ReturnsAsync((IEnumerable<DeploymentPersonnel>)new List<DeploymentPersonnel>());

			Assert.CatchAsync<OperationCanceledException>(() => Service().GetSchedulesForLocalDatesAsync(DepartmentId, D, D, null, RosterChecks.Conflicts, cancellation.Token));
			_calendar.Verify(x => x.GetAllCalendarItemsForDepartmentInRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);
		}

		/// <summary>A day for <paramref name="userId"/> starting at <paramref name="startUtc"/> (UTC department) for ten hours.</summary>
		private void WithDayStartingAt(DateTime startUtc, params string[] userIds)
		{
			AddShift(1, (int)startUtc.TimeOfDay.TotalMinutes, 600, userIds);
			AddDay(7, 1, startUtc.Date);
		}

		private static DateTime BucketOf(DateTime utc) => new DateTime(utc.Ticks - utc.Ticks % RosterService.OnDutyBucket.Ticks, DateTimeKind.Utc);

		[Test]
		public async Task A_cached_bucket_keeps_a_member_whose_leave_starts_later_in_a_day_starting_inside_it()
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
			var bucket = BucketOf(DateTime.UtcNow);
			var start = bucket.AddMinutes(2);
			WithDayStartingAt(start, "a");
			_periods.Add(new MemberLeavePeriod { UserId = "a", OffDuty = true, StartsOn = start.AddHours(5), EndsOn = start.AddDays(2) });
			_policy = new ShiftRosterPolicy { StaticCrewsOnDuty = false };

			var onDuty = await Service().GetOnDutyAtAsync(DepartmentId, start.AddMinutes(1));

			onDuty.Select(x => x.UserId).Should().Equal(new[] { "a" }, "an uncached read at 1 minute in sees the day running and the leave hours away");
			_cache.Verify(x => x.SetStringAsync(It.IsAny<string>(), It.Is<string>(v => v.Contains("\"UserId\":\"a\"")), It.IsAny<TimeSpan>()), Times.Once);
		}

		[Test]
		public async Task A_cached_bucket_still_drops_a_member_on_leave_when_the_day_starts()
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
			var bucket = BucketOf(DateTime.UtcNow);
			var start = bucket.AddMinutes(2);
			WithDayStartingAt(start, "a");
			_periods.Add(new MemberLeavePeriod { UserId = "a", OffDuty = true, StartsOn = start.AddHours(-1), EndsOn = start.AddDays(2) });
			_policy = new ShiftRosterPolicy { StaticCrewsOnDuty = false };

			var onDuty = await Service().GetOnDutyAtAsync(DepartmentId, start.AddMinutes(1));

			onDuty.Should().BeEmpty();
		}

		[Test]
		public async Task The_roster_policy_is_part_of_the_cached_on_duty_key()
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
			var keys = new List<string>();
			_cache.Setup(x => x.GetStringAsync(It.IsAny<string>())).Callback((string key) => keys.Add(key)).ReturnsAsync((string)null);
			var at = DateTime.UtcNow;

			_policy = new ShiftRosterPolicy { StaticCrewsOnDuty = true };
			await Service().GetOnDutyAtAsync(DepartmentId, at);
			_policy = new ShiftRosterPolicy { StaticCrewsOnDuty = false };
			await Service().GetOnDutyAtAsync(DepartmentId, at);

			keys.Should().HaveCount(2);
			keys[0].Should().NotBe(keys[1], "a saved policy never reads a bucket filled under the old one, even when the version bump failed");
		}
	}
}
