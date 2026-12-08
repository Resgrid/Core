using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Shifts SM3 crew audiences on checklist schedules: Crew (5) is a crew label's members and OnDutyCrew (6) those on duty (a label, or "*"
	/// for every crew), both resolved through the rotation service at the moment of use and limited to current members.
	/// </summary>
	[TestFixture]
	public class ChecklistCrewAssignmentTests
	{
		private const int Department = 77;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 14, 30, 0, DateTimeKind.Utc);

		private sealed class Clock : TimeProvider
		{
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Now);
		}

		private Mock<IDepartmentsService> _departments;
		private Mock<IShiftRotationService> _rotations;
		private List<DepartmentMember> _members;

		[SetUp]
		public void SetUp()
		{
			_members = new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = Department, UserId = "a-member" },
				new DepartmentMember { DepartmentId = Department, UserId = "b-member" },
				new DepartmentMember { DepartmentId = Department, UserId = "disabled", IsDisabled = true },
				new DepartmentMember { DepartmentId = Department, UserId = "deleted", IsDeleted = true }
			};
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetAllMembersForDepartmentUnlimitedAsync(Department, true)).ReturnsAsync(_members);
			_rotations = new Mock<IShiftRotationService>();
			_rotations.Setup(r => r.GetCrewsAsync(Department, Now)).ReturnsAsync(new List<CrewSummary>
			{
				new CrewSummary { Crew = "B platoon", ShiftId = 2 },
				new CrewSummary { Crew = "A platoon", ShiftId = 1 },
				new CrewSummary { Crew = "a platoon", ShiftId = 3 } // the same label on a second shift (another pattern)
			});
			_rotations.Setup(r => r.ResolveCrewAsync(Department, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<DateTime>())).ReturnsAsync(new List<string>());
		}

		private ChecklistAssignmentService Service(bool withRotations = true)
		{
			var roles = new Mock<IPersonnelRolesService>(); roles.Setup(r => r.GetRolesForDepartmentUnlimitedAsync(Department)).ReturnsAsync(new List<PersonnelRole>());
			var groups = new Mock<IDepartmentGroupsService>(); groups.Setup(g => g.GetAllGroupsForDepartmentUnlimitedThinAsync(Department)).ReturnsAsync(new List<DepartmentGroup>());
			var units = new Mock<IUnitsService>(); units.Setup(u => u.GetUnitsForDepartmentAsync(Department)).ReturnsAsync(new List<Unit>());
			return new ChecklistAssignmentService(_departments.Object, groups.Object, units.Object, roles.Object,
				withRotations ? new Lazy<IShiftRotationService>(() => _rotations.Object) : null, new Clock());
		}

		[Test]
		public async Task A_crew_label_must_name_a_crew_and_the_any_crew_token_is_on_duty_only()
		{
			var service = Service();
			await service.ValidateAsync(Department, (int)ChecklistAssignmentType.Crew, "A platoon");
			await service.ValidateAsync(Department, (int)ChecklistAssignmentType.Crew, "a PLATOON");
			await service.ValidateAsync(Department, (int)ChecklistAssignmentType.OnDutyCrew, "B platoon");
			await service.ValidateAsync(Department, (int)ChecklistAssignmentType.OnDutyCrew, CrewAudience.OnDutyCrew);

			foreach (var (type, id) in new[] { (5, "C platoon"), (5, "*"), (6, "C platoon"), (5, ""), (6, " "), (7, "A platoon"), (5, new string('A', 129)) })
				await FluentActions.Awaiting(() => service.ValidateAsync(Department, type, id)).Should().ThrowAsync<ChecklistException>(type + ":" + id);
		}

		[Test]
		public async Task Crew_assignments_are_refused_while_there_are_no_crews_or_no_rotation_service()
		{
			_rotations.Setup(r => r.GetCrewsAsync(Department, Now)).ReturnsAsync(new List<CrewSummary>()); // Shifts.Rotations off
			await FluentActions.Awaiting(() => Service().ValidateAsync(Department, 6, "*")).Should().ThrowAsync<ChecklistException>();
			await FluentActions.Awaiting(() => Service().ValidateAsync(Department, 5, "A platoon")).Should().ThrowAsync<ChecklistException>();
			await FluentActions.Awaiting(() => Service(withRotations: false).ValidateAsync(Department, 5, "A platoon")).Should().ThrowAsync<ChecklistException>();
			(await Service(withRotations: false).MembersAsync(Department, 6, "*")).Should().BeEmpty();
		}

		[Test]
		public async Task Members_resolve_at_the_moment_of_use_and_are_current_members_only()
		{
			_rotations.Setup(r => r.ResolveCrewAsync(Department, "A platoon", false, Now)).ReturnsAsync(new List<string> { "a-member", "disabled", "deleted", "foreign" });
			_rotations.Setup(r => r.ResolveCrewAsync(Department, "A platoon", true, Now)).ReturnsAsync(new List<string> { "A-MEMBER" });
			_rotations.Setup(r => r.ResolveCrewAsync(Department, null, true, Now)).ReturnsAsync(new List<string> { "a-member", "b-member" });
			var service = Service();

			(await service.MembersAsync(Department, (int)ChecklistAssignmentType.Crew, "A platoon")).Should().BeEquivalentTo(new[] { "a-member" });
			(await service.MembersAsync(Department, (int)ChecklistAssignmentType.OnDutyCrew, "A platoon")).Should().BeEquivalentTo(new[] { "a-member" },
				"ids are matched without case and come back as the department spells them");
			(await service.MembersAsync(Department, (int)ChecklistAssignmentType.OnDutyCrew, "*")).Should().BeEquivalentTo(new[] { "a-member", "b-member" });
			(await service.MembersAsync(Department, (int)ChecklistAssignmentType.Crew, "*")).Should().BeEmpty("the any-crew token is an on-duty audience only");
			_rotations.Verify(r => r.ResolveCrewAsync(Department, It.IsAny<string>(), false, It.IsAny<DateTime>()), Times.Once);
		}

		[Test]
		public async Task Can_perform_follows_who_is_on_duty_now()
		{
			_rotations.Setup(r => r.ResolveCrewAsync(Department, null, true, Now)).ReturnsAsync(new List<string> { "a-member" });
			var schedule = new ChecklistSchedule { DepartmentId = Department, AssignmentType = (int)ChecklistAssignmentType.OnDutyCrew, AssignmentId = "*" };
			var service = Service();

			(await service.CanPerformAsync(new ChecklistActor { DepartmentId = Department, UserId = "a-member" }, schedule)).Should().BeTrue();
			(await service.CanPerformAsync(new ChecklistActor { DepartmentId = Department, UserId = "b-member" }, schedule)).Should().BeFalse();
		}

		[Test]
		public async Task Choices_offer_one_crew_and_one_on_duty_choice_per_label_and_the_on_duty_crew_of_any_crew()
		{
			var choices = (await Service().ChoicesAsync(new ChecklistActor { DepartmentId = Department, UserId = "a-member" }))
				.Where(c => c.Type >= (int)ChecklistAssignmentType.Crew).Select(c => (c.Type, c.Id)).ToList();

			choices.Should().Equal((5, "A platoon"), (5, "B platoon"), (6, "*"), (6, "A platoon"), (6, "B platoon"));
		}

		[Test]
		public async Task Choices_offer_no_crews_while_rotations_are_off_or_the_crews_cannot_be_read()
		{
			var actor = new ChecklistActor { DepartmentId = Department, UserId = "a-member" };
			_rotations.Setup(r => r.GetCrewsAsync(Department, Now)).ReturnsAsync(new List<CrewSummary>());
			(await Service().ChoicesAsync(actor)).Should().NotContain(c => c.Type >= 5);

			_rotations.Setup(r => r.GetCrewsAsync(Department, Now)).ThrowsAsync(new InvalidOperationException("database unavailable"));
			var choices = await Service().ChoicesAsync(actor);
			choices.Should().NotContain(c => c.Type >= 5);
			choices.Should().Contain(c => c.Type == 1 && c.Id == "a-member", "the other assignment choices are still offered");
		}
	}
}
