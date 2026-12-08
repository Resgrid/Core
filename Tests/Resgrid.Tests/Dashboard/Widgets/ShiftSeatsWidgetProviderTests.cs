using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Coverage;
using Resgrid.Model.Dashboard.Widgets.Planning;
using Resgrid.Model.Services;
using Resgrid.Services.Dashboard.Widgets.Planning;
using static Resgrid.Tests.Dashboard.Widgets.CommsPlanningWidgetContexts;

namespace Resgrid.Tests.Dashboard.Widgets
{
	[TestFixture]
	public class ShiftSeatsWidgetProviderTests
	{
		private static readonly DateTime Today = new DateTime(2026, 10, 31);

		private Mock<IShiftCoverageService> _coverage;
		private Mock<IShiftRotationService> _rotations;

		private ShiftSeatsWidgetProvider Provider(bool coverageOn = true, bool rotationsOn = true, ShiftCoverageLookAhead lookAhead = null)
		{
			_coverage = new Mock<IShiftCoverageService>(MockBehavior.Strict);
			_coverage.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(coverageOn);
			_coverage.Setup(x => x.GetOpenAlertsForUserAsync(DepartmentId, UserId, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(lookAhead);
			_rotations = new Mock<IShiftRotationService>(MockBehavior.Strict);
			_rotations.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(rotationsOn);
			return new ShiftSeatsWidgetProvider(_coverage.Object, _rotations.Object);
		}

		private static ShiftCoverageAlert Alert(int id, ShiftCoverageAlertKinds kind, int dayOffset, int startHour, int required, int filled,
			int shiftDayId = 0, int? positionId = null, int? groupId = null, int departmentId = DepartmentId)
		{
			var day = Today.AddDays(dayOffset);
			return new ShiftCoverageAlert
			{
				ShiftCoverageAlertId = id,
				DepartmentId = departmentId,
				ShiftId = 5,
				ShiftDayId = shiftDayId == 0 ? 100 + dayOffset : shiftDayId,
				Day = day,
				StartsOnUtc = day.AddHours(startHour + 7),
				EndsOnUtc = day.AddHours(startHour + 19),
				Kind = (int)kind,
				DepartmentGroupId = groupId,
				RoleId = kind == ShiftCoverageAlertKinds.GroupRole ? 3 : (int?)null,
				ShiftPositionId = kind == ShiftCoverageAlertKinds.GroupRole ? null : positionId ?? 900 + id,
				Required = required,
				Filled = filled,
				Fingerprint = $"{id}"
			};
		}

		private static ShiftCoverageLookAhead LookAhead(params ShiftCoverageAlert[] alerts) => new ShiftCoverageLookAhead
		{
			FromLocal = Today,
			ToLocal = Today.AddDays(6),
			OpenAlerts = alerts.ToList(),
			ShiftNames = new Dictionary<int, string> { [5] = "A Platoon" },
			GroupNames = new Dictionary<int, string> { [10] = "Station 1" },
			PositionNames = new Dictionary<int, string> { [901] = "Officer", [902] = "Driver", [903] = "Interior crew", [904] = "FF1" }
		};

		[Test]
		public async Task Coverage_off_reads_no_alerts()
		{
			var provider = Provider(coverageOn: false);

			var data = (ShiftSeatsWidgetData)await provider.GetDataAsync(For("shifts.seats"), CancellationToken.None);

			data.Enabled.Should().BeFalse();
			data.CanView.Should().BeFalse();
			_coverage.Verify(x => x.GetOpenAlertsForUserAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Rotations_off_reads_no_alerts()
		{
			// Seats exist only with Shifts.Rotations: without it there is nothing seat-level to show.
			var provider = Provider(rotationsOn: false);

			var data = (ShiftSeatsWidgetData)await provider.GetDataAsync(For("shifts.seats"), CancellationToken.None);

			data.Enabled.Should().BeFalse();
			_coverage.Verify(x => x.GetOpenAlertsForUserAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_member_without_coverage_access_gets_the_access_message()
		{
			var provider = Provider(lookAhead: null);

			var data = (ShiftSeatsWidgetData)await provider.GetDataAsync(For("shifts.seats"), CancellationToken.None);

			data.Enabled.Should().BeTrue();
			data.CanView.Should().BeFalse();
			data.Items.Should().BeEmpty();
		}

		[Test]
		public async Task Reads_today_through_the_last_day_of_the_range()
		{
			var provider = Provider(lookAhead: LookAhead());

			var data = (ShiftSeatsWidgetData)await provider.GetDataAsync(For("shifts.seats", Settings(("days", 3))), CancellationToken.None);

			data.CanView.Should().BeTrue();
			data.Days.Should().Be(3);
			data.AlertsUrl.Should().Be("/User/ShiftCoverage/Alerts");
			_coverage.Verify(x => x.GetOpenAlertsForUserAsync(DepartmentId, UserId, 2, It.IsAny<CancellationToken>()), Times.Once,
				"three days are today, tomorrow and the day after (the Alerts page's DefaultDays - 1 convention)");
		}

		[Test]
		public async Task Lists_seat_alerts_only_soonest_day_first_and_counts_before_the_limit()
		{
			var lookAhead = LookAhead(
				Alert(1, ShiftCoverageAlertKinds.Position, dayOffset: 2, startHour: 7, required: 1, filled: 0),
				Alert(2, ShiftCoverageAlertKinds.Position, dayOffset: 0, startHour: 19, required: 2, filled: 1, groupId: 10),
				Alert(3, ShiftCoverageAlertKinds.Complement, dayOffset: 0, startHour: 7, required: 4, filled: 1),
				Alert(4, ShiftCoverageAlertKinds.Position, dayOffset: 1, startHour: 7, required: 1, filled: 0),
				// Not seats, not short, not this department: never listed or counted.
				Alert(5, ShiftCoverageAlertKinds.GroupRole, dayOffset: 0, startHour: 0, required: 5, filled: 0),
				Alert(6, ShiftCoverageAlertKinds.Position, dayOffset: 0, startHour: 0, required: 1, filled: 1),
				Alert(7, ShiftCoverageAlertKinds.Position, dayOffset: 0, startHour: 0, required: 3, filled: 0, departmentId: OtherDepartmentId));
			var provider = Provider(lookAhead: lookAhead);

			var data = (ShiftSeatsWidgetData)await provider.GetDataAsync(For("shifts.seats", Settings(("maxItems", 3))), CancellationToken.None);

			data.Items.Select(i => i.AlertId).Should().Equal(new[] { 3, 2, 4 }, "ordered by day, then start, and capped at maxItems");
			data.AlertCount.Should().Be(4);
			data.SeatsShort.Should().Be(1 + 1 + 3 + 1);
			data.ShiftDayCount.Should().Be(3, "alerts 2 and 3 are on the same shift day");

			data.Items[0].Should().BeEquivalentTo(new
			{
				Kind = "complement",
				SeatName = "Interior crew",
				ShiftName = "A Platoon",
				Day = "2026-10-31",
				ShiftDayId = 100,
				Required = 4,
				Filled = 1,
				Shortfall = 3,
				Url = "/User/ShiftRotations/Day/100"
			}, o => o.ExcludingMissingMembers());
			data.Items[0].StartUtc.Kind.Should().Be(DateTimeKind.Utc);
			data.Items[1].Should().BeEquivalentTo(new { Kind = "position", SeatName = "Driver", GroupName = "Station 1", Shortfall = 1 },
				o => o.ExcludingMissingMembers());
			data.Items[2].Day.Should().Be("2026-11-01");
		}

		[Test]
		public void Unknown_names_are_left_null_for_the_client_to_label()
		{
			var data = new ShiftSeatsWidgetData();
			var lookAhead = LookAhead(Alert(1, ShiftCoverageAlertKinds.Position, 0, 7, 1, 0, positionId: 777));
			lookAhead.ShiftNames.Clear();

			ShiftSeatsWidgetProvider.Shape(data, lookAhead, DepartmentId, 5);

			data.Items.Should().ContainSingle();
			data.Items[0].SeatName.Should().BeNull();
			data.Items[0].ShiftName.Should().BeNull();
			data.Items[0].GroupName.Should().BeNull();
		}

		[Test]
		public void Only_positions_and_minimum_complements_are_seats()
		{
			ShiftSeatsWidgetProvider.IsSeat((int)ShiftCoverageAlertKinds.Position).Should().BeTrue();
			ShiftSeatsWidgetProvider.IsSeat((int)ShiftCoverageAlertKinds.Complement).Should().BeTrue();
			ShiftSeatsWidgetProvider.IsSeat((int)ShiftCoverageAlertKinds.GroupRole).Should().BeFalse();
		}
	}
}
