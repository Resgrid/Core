using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review (fork BC2): the standing seat holders of a shift are read past the workforce store's page (ended holds stay as history,
	/// oldest first), so a current holder behind thousands of ended rows still takes their seat.
	/// </summary>
	[TestFixture]
	public class ShiftPositionsSeatHoldersPr602BC2Tests
	{
		private const int Dept = 7;
		private const int ShiftId = 10;
		private const int ShiftDayId = 55;
		private const int Station1 = 100;
		private const int Firefighter = 4;
		private const int Page = 5000;

		[Test]
		public async Task A_current_holder_past_the_first_page_still_takes_the_seat()
		{
			var startsOnUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(7), DateTimeKind.Utc);
			var day = startsOnUtc.Date;
			var positions = new Mock<IShiftPositionsRepository>();
			positions.Setup(p => p.GetForShiftAsync(Dept, ShiftId)).ReturnsAsync(new List<ShiftPosition>
			{
				new ShiftPosition { ShiftPositionId = 31, DepartmentId = Dept, ShiftId = ShiftId, Name = "Firefighter", RequiredRoleId = Firefighter, MinimumCount = 1, IsRequired = true }
			});
			var overrides = new Mock<IShiftSeatOverridesRepository>();
			overrides.Setup(o => o.GetForDayAsync(Dept, It.IsAny<int>())).ReturnsAsync(new List<ShiftSeatOverride>());
			var rotations = new Mock<IShiftRotationService>();
			rotations.Setup(r => r.IsEnabledAsync(Dept)).ReturnsAsync(true);
			var roster = new Mock<IRosterService>();
			roster.Setup(r => r.GetScheduleForDayAsync(ShiftDayId, It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => new ShiftDaySchedule
			{
				Day = new ShiftDay { ShiftDayId = ShiftDayId, ShiftId = ShiftId, Day = day },
				Shift = new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift" },
				Roster = new List<ShiftDayRosterEntry>
				{
					new ShiftDayRosterEntry { UserId = "ff1", DepartmentGroupId = Station1 },
					new ShiftDayRosterEntry { UserId = "ff2", DepartmentGroupId = Station1 }
				},
				StartsOnUtc = startsOnUtc,
				EndsOnUtc = startsOnUtc.AddDays(1)
			});
			roster.Setup(r => r.GetPolicyAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new ShiftRosterPolicy());
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, List<PersonnelRole>>
			{
				["ff1"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } },
				["ff2"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter } }
			});
			roles.Setup(r => r.GetRolesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Firefighter, DepartmentId = Dept } });
			var coverages = new Mock<IPersonnelRoleCoveragesRepository>();
			coverages.Setup(c => c.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRoleCoverage>());

			// A full first page of ended holds (ff1 held the seat long ago), then the current holder (ff2) on the second page.
			var ended = Enumerable.Range(0, Page).Select(i => new WorkforcePositionHolder
			{
				Id = "ended-" + i, DepartmentId = Dept, ShiftId = ShiftId, ShiftPositionId = 31, UserId = "ff1", EffectiveFrom = day.AddDays(-400),
				EffectiveTo = day.AddDays(-30)
			}).ToList();
			var current = new List<WorkforcePositionHolder>
			{
				new WorkforcePositionHolder { Id = "current", DepartmentId = Dept, ShiftId = ShiftId, ShiftPositionId = 31, UserId = "ff2", EffectiveFrom = day.AddDays(-7) }
			};
			var workforce = new Mock<IWorkforceRowRepository>();
			workforce.Setup(w => w.ListAsync<WorkforcePositionHolder>(Dept, It.IsAny<object>(), 0, Page, false)).ReturnsAsync(ended);
			workforce.Setup(w => w.ListAsync<WorkforcePositionHolder>(Dept, It.IsAny<object>(), Page, Page, false)).ReturnsAsync(current);

			var service = new ShiftPositionsService(positions.Object, coverages.Object, overrides.Object, rotations.Object, new Mock<IShiftsService>().Object,
				roles.Object, new Mock<IUnitsService>().Object, new Lazy<IRosterService>(() => roster.Object),
				new Lazy<ICertificationService>(() => new Mock<ICertificationService>().Object), new Mock<IEventAggregator>().Object, new Mock<IDepartmentsService>().Object,
				new Mock<IDepartmentGroupsService>().Object, new Mock<IMemberLeaveService>().Object,
				new Lazy<IMemberAvailabilityService>(() => new Mock<IMemberAvailabilityService>().Object), workforce.Object);

			var result = await service.EvaluateDayAsync(Dept, ShiftDayId);

			var fill = result.Positions.Should().ContainSingle().Subject;
			fill.Seats.Should().ContainSingle(s => s.UserId == "ff2" && s.Holder, "the current holder sits in the seat they hold");
			workforce.Verify(w => w.ListAsync<WorkforcePositionHolder>(Dept, It.IsAny<object>(), Page, Page, false), Times.Once);
		}
	}
}
