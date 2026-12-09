using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Shifts;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	[TestFixture, NonParallelizable]
	public class ShiftsControllerTests
	{
		private const int DepartmentId = 42;
		private const string Me = "11111111-1111-1111-1111-111111111111";
		private const string Colleague = "22222222-2222-2222-2222-222222222222";
		private const string Other = "33333333-3333-3333-3333-333333333333";

		private IHttpContextAccessor _previousAccessor;
		private DefaultHttpContext _http;
		private Mock<IShiftsService> _shifts;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IEventAggregator> _events;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<Resgrid.Model.Services.IAuthorizationService> _authorization;
		private Mock<IWorkShiftsService> _workshifts;
		private Mock<IShiftStaffingService> _staffing;
		private Mock<IUnitsService> _units;
		private Mock<IShiftDispatchersService> _dispatchers;
		private Mock<IDispatchAccessService> _dispatchAccess;
		private Mock<IDispatcherPresenceService> _presence;
		private Mock<IDispatcherDeskConfigService> _deskConfig;
		private ShiftManagementScope _scope;
		private ShiftsController _controller;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			_http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Me),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "Test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			_shifts = new Mock<IShiftsService>();
			_departments = new Mock<IDepartmentsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_events = new Mock<IEventAggregator>(MockBehavior.Strict);
			_settings = new Mock<IDepartmentSettingsService>();
			_authorization = new Mock<Resgrid.Model.Services.IAuthorizationService>();
			_workshifts = new Mock<IWorkShiftsService>();
			_staffing = new Mock<IShiftStaffingService>();
			_units = new Mock<IUnitsService>();
			_dispatchers = new Mock<IShiftDispatchersService>();
			_dispatchAccess = new Mock<IDispatchAccessService>();
			_presence = new Mock<IDispatcherPresenceService>();
			_deskConfig = new Mock<IDispatcherDeskConfigService>();

			_scope = new ShiftManagementScope { AllGroups = true };
			_authorization.Setup(x => x.GetShiftManagementScopeAsync(Me, DepartmentId)).ReturnsAsync(() => _scope);

			_departments.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = Me, FirstName = "Me", LastName = "Myself" },
				new PersonName { UserId = Colleague, FirstName = "Col", LastName = "League" },
				new PersonName { UserId = Other, FirstName = "Oth", LastName = "Er" }
			});

			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.Shifts>>();
			strings.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			var deskStrings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.DispatcherDesk.DispatcherDesk>>();
			deskStrings.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			_controller = new ShiftsController(_shifts.Object, _groups.Object, _departments.Object, _roles.Object, _events.Object,
				_settings.Object, _authorization.Object, _workshifts.Object, _staffing.Object, _units.Object, strings.Object,
				_dispatchers.Object, _dispatchAccess.Object, _presence.Object, _deskConfig.Object, deskStrings.Object, Mock.Of<ILaborRulesService>())
			{
				ControllerContext = new ControllerContext { HttpContext = _http },
				TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>())
			};
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private static IFormCollection Form(Dictionary<string, StringValues> values) => new FormCollection(values);

		private static void AssertUnauthorized(IActionResult result) =>
			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");

		private string Message => _controller.TempData["ShiftsMessage"] as string;

		private Shift SetupShift(int shiftId = 5, int departmentId = DepartmentId, params int[] groupIds)
		{
			var shift = new Shift
			{
				ShiftId = shiftId,
				DepartmentId = departmentId,
				Name = "A Shift",
				StartTime = "19:00",
				EndTime = "07:00",
				Groups = groupIds.Select(x => new ShiftGroup { ShiftGroupId = 900 + x, DepartmentGroupId = x, Roles = new List<ShiftGroupRole>() }).ToList(),
				Personnel = new List<ShiftPerson>(),
				Days = new List<ShiftDay> { new ShiftDay { ShiftDayId = 70, ShiftId = shiftId, Day = new DateTime(2026, 10, 1) } }
			};

			_shifts.Setup(x => x.GetShiftByIdAsync(shiftId)).ReturnsAsync(shift);

			return shift;
		}

		#region Shift definitions

		[Test]
		public async Task EditShiftGroups_keeps_existing_group_ids_and_reads_each_roles_own_count()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			List<ShiftGroup> saved = null;
			_shifts.Setup(x => x.UpdateShiftGroupsAsync(shift, It.IsAny<List<ShiftGroup>>(), It.IsAny<CancellationToken>()))
				.Callback((Shift _, List<ShiftGroup> groups, CancellationToken __) => saved = groups)
				.ReturnsAsync(true);

			var form = Form(new Dictionary<string, StringValues>
			{
				{ "groupSelection_1", "10" },
				{ "roleSelection_1_a", "100" }, { "groupRole_1_a", "3" },
				{ "roleSelection_1_b", "200" }, { "groupRole_1_b", "1" },
				{ "groupSelection_2", "11" },
				{ "roleSelection_2_c", "100" }, { "groupRole_2_c", "2" }
			});

			var result = await _controller.EditShiftGroups(new EditShiftView { Shift = new Shift { ShiftId = 5 } }, form, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			saved.Should().HaveCount(2);
			saved[0].ShiftGroupId.Should().Be(910, "the loaded shift's own group keeps its id");
			saved[0].Roles.Should().BeEquivalentTo(new[] { new { PersonnelRoleId = 100, Required = 3 }, new { PersonnelRoleId = 200, Required = 1 } });
			saved[1].DepartmentGroupId.Should().Be(11);
			saved[1].Roles.Single().Required.Should().Be(2);
			_shifts.Verify(x => x.GetShiftGroupsByGroupIdAsync(It.IsAny<int>()), Times.Never, "a shift id is not a department group id");
		}

		[Test]
		public async Task EditShiftGroups_group_supervisor_cannot_add_a_group_they_do_not_manage()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			SetupShift(5, DepartmentId, 10);

			var form = Form(new Dictionary<string, StringValues> { { "groupSelection_1", "10" }, { "groupSelection_2", "99" } });
			var result = await _controller.EditShiftGroups(new EditShiftView { Shift = new Shift { ShiftId = 5 } }, form, CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			_shifts.Verify(x => x.UpdateShiftGroupsAsync(It.IsAny<Shift>(), It.IsAny<List<ShiftGroup>>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task EditShiftGroups_requires_managing_the_whole_shift()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			SetupShift(5, DepartmentId, 10, 11);

			AssertUnauthorized(await _controller.EditShiftGroups(5));
			AssertUnauthorized(await _controller.EditShiftGroups(new EditShiftView { Shift = new Shift { ShiftId = 5 } }, Form(new Dictionary<string, StringValues>()), CancellationToken.None));
		}

		[Test]
		public async Task NewShift_gives_each_role_its_own_count_and_saves_the_approval_flag()
		{
			Shift saved = null;
			_shifts.Setup(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()))
				.Callback((Shift shift, CancellationToken _) => saved = shift)
				.ReturnsAsync((Shift shift, CancellationToken _) => shift);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftCreatedEvent>()));

			var form = Form(new Dictionary<string, StringValues>
			{
				{ "Shift_Name", "Nights" }, { "Shift_Code", "N" }, { "Shift_StartTime", "19:00" }, { "Shift_EndTime", "07:00" },
				{ "groupSelection_1", "10" },
				{ "roleSelection_1_7", "100" }, { "groupRole_1_7", "4" },
				{ "roleSelection_1_8", "200" }, { "groupRole_1_8", "2" }
			});

			var model = new NewShiftView { Shift = new Shift(), AssignmentType = ShiftAssignmentTypes.Signup, RequireApproval = true };
			var result = await _controller.NewShift(model, form, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			saved.RequireApproval.Should().BeTrue();
			var roles = saved.Groups.Single().Roles;
			roles.Single(x => x.PersonnelRoleId == 100).Required.Should().Be(4);
			roles.Single(x => x.PersonnelRoleId == 200).Required.Should().Be(2, "each role reads the count posted beside it, not the group's first count");
		}

		[Test]
		public async Task NewShift_group_supervisor_can_only_use_their_own_groups()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };

			var form = Form(new Dictionary<string, StringValues> { { "Shift_Name", "Nights" }, { "groupSelection_1", "11" } });
			var result = await _controller.NewShift(new NewShiftView { Shift = new Shift() }, form, CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			_shifts.Verify(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task NewShift_a_signup_only_creator_cannot_create_an_assigned_shift()
		{
			// D21 (SF-12): Create Shift set to "Everyone" lets members create sign-up shifts only.
			_scope = new ShiftManagementScope { CanCreateSignupShifts = true };

			var form = Form(new Dictionary<string, StringValues>
			{
				{ "Shift_Name", "Nights" }, { "Shift_StartTime", "19:00" }, { "Shift_EndTime", "07:00" }, { "groupSelection_1", "10" }
			});
			var result = await _controller.NewShift(new NewShiftView { Shift = new Shift(), AssignmentType = ShiftAssignmentTypes.Assigned }, form,
				CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			_shifts.Verify(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task NewShift_a_signup_only_creator_can_create_a_signup_shift_for_a_department_group()
		{
			_scope = new ShiftManagementScope { CanCreateSignupShifts = true };
			_groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 10, Name = "Station 1" } });
			Shift saved = null;
			_shifts.Setup(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()))
				.Callback((Shift shift, CancellationToken _) => saved = shift)
				.ReturnsAsync((Shift shift, CancellationToken _) => shift);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftCreatedEvent>()));

			var form = Form(new Dictionary<string, StringValues>
			{
				{ "Shift_Name", "Nights" }, { "Shift_StartTime", "19:00" }, { "Shift_EndTime", "07:00" }, { "groupSelection_1", "10" }
			});
			var result = await _controller.NewShift(new NewShiftView { Shift = new Shift(), AssignmentType = ShiftAssignmentTypes.Signup }, form,
				CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			saved.Should().NotBeNull();
			saved.AssignmentType.Should().Be((int)ShiftAssignmentTypes.Signup);
			saved.Groups.Should().ContainSingle(x => x.DepartmentGroupId == 10);
		}

		[Test]
		public async Task EditShiftDetails_updates_only_the_shift_row_and_leaves_a_signup_shifts_personnel_alone()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Signup;
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>()));

			// The form never posts AssignmentType, so the model's default (Assigned) must not be trusted.
			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, Name = "Renamed", StartTime = "19:00", EndTime = "07:00" }, RequireApproval = true };
			var form = Form(new Dictionary<string, StringValues> { { "PersonnelLoaded", "true" } });

			(await _controller.EditShiftDetails(model, form, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			shift.Name.Should().Be("Renamed");
			shift.RequireApproval.Should().BeTrue();
			_shifts.Verify(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>()), Times.Once);
			_shifts.Verify(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);
			_shifts.Verify(x => x.UpdateShiftPersonnel(It.IsAny<Shift>(), It.IsAny<List<ShiftPerson>>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task EditShiftDetails_does_not_wipe_personnel_before_the_pickers_loaded()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Assigned;
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>()));

			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, StartTime = "19:00", EndTime = "07:00" } };

			await _controller.EditShiftDetails(model, Form(new Dictionary<string, StringValues> { { "PersonnelLoaded", "false" } }), CancellationToken.None);
			Message.Should().Be("PersonnelNotSaved");
			_controller.TempData["ShiftsMessageType"].Should().Be("warning");
			_shifts.Verify(x => x.UpdateShiftPersonnel(It.IsAny<Shift>(), It.IsAny<List<ShiftPerson>>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()), Times.Never);

			List<ShiftPerson> personnel = null;
			_shifts.Setup(x => x.UpdateShiftPersonnel(shift, It.IsAny<List<ShiftPerson>>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()))
				.Callback((Shift _, List<ShiftPerson> people, ShiftManagementScope scope, CancellationToken __) => personnel = people)
				.ReturnsAsync(true);

			await _controller.EditShiftDetails(model, Form(new Dictionary<string, StringValues>
			{
				{ "PersonnelLoaded", "true" }, { "shiftPersonnel", Colleague }, { "groupPersonnel_10", new StringValues(new[] { Other, Colleague }) }
			}), CancellationToken.None);

			personnel.Should().BeEquivalentTo(new[] { new { UserId = Colleague, GroupId = (int?)null }, new { UserId = Other, GroupId = (int?)10 }, new { UserId = Colleague, GroupId = (int?)10 } });
		}

		[Test]
		public async Task EditShiftDetails_warns_about_refused_personnel_and_announces_the_saved_details()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Assigned;
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>()));
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			_shifts.Setup(x => x.UpdateShiftPersonnel(shift, It.IsAny<List<ShiftPerson>>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(false);
			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, Name = "Renamed", StartTime = "19:00", EndTime = "07:00" } };
			var form = Form(new Dictionary<string, StringValues> { { "PersonnelLoaded", "true" }, { "groupPersonnel_10", Colleague } });

			(await _controller.EditShiftDetails(model, form, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			Message.Should().Be("ShiftPersonnelRefusedAfterSave");
			_controller.TempData["ShiftsMessageType"].Should().Be("warning");
			_events.Verify(x => x.SendMessage(It.Is<ShiftUpdatedEvent>(e => e.Item.Name == "Renamed")), Times.Once);
		}

		[Test]
		public async Task DeleteShift_requires_managing_the_shift()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			var shift = SetupShift(5, DepartmentId, 10, 11);

			AssertUnauthorized(await _controller.DeleteShift(5, CancellationToken.None));
			_shifts.Verify(x => x.DeleteShift(It.IsAny<Shift>(), It.IsAny<CancellationToken>()), Times.Never);

			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10, 11 } };
			(await _controller.DeleteShift(5, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();
			_shifts.Verify(x => x.DeleteShift(shift, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Index_shows_edit_buttons_for_shifts_the_caller_manages()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			_shifts.Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift>
			{
				new Shift { ShiftId = 1, DepartmentId = DepartmentId, Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = 10 } } },
				new Shift { ShiftId = 2, DepartmentId = DepartmentId, Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = 10 }, new ShiftGroup { DepartmentGroupId = 11 } } }
			});

			var model = (await _controller.Index()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ShiftsIndexModel>().Subject;

			model.ManageableShiftIds.Should().BeEquivalentTo(new[] { 1 });
			model.IsUserAdminOrGroupAdmin.Should().BeTrue();
		}

		#endregion Shift definitions

		#region Day roster and approvals

		[Test]
		public async Task AssignToShiftDay_needs_the_group_in_scope()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			SetupShift(5, DepartmentId, 10, 11);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5 });

			AssertUnauthorized(await _controller.AssignToShiftDay(70, Colleague, 11, CancellationToken.None));
			AssertUnauthorized(await _controller.AssignToShiftDay(70, Colleague, null, CancellationToken.None));

			_shifts.Setup(x => x.AssignUserToShiftDayAsync(70, Colleague, 10, Me, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup()));

			(await _controller.AssignToShiftDay(70, Colleague, 10, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(70, Colleague, 10, Me, It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task RemoveFromShiftDay_needs_every_slot_the_person_holds_in_scope()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			var shift = SetupShift(5, DepartmentId, 10, 11);
			_shifts.Setup(x => x.GetShiftDayScheduleAsync(70)).ReturnsAsync(new ShiftDaySchedule
			{
				Shift = shift,
				Day = shift.Days.First(),
				Roster = new List<ShiftDayRosterEntry>
				{
					new ShiftDayRosterEntry { UserId = Colleague, DepartmentGroupId = 10 },
					new ShiftDayRosterEntry { UserId = Colleague, DepartmentGroupId = 11 }
				}
			});

			AssertUnauthorized(await _controller.RemoveFromShiftDay(70, Colleague, "sick", CancellationToken.None));
			_shifts.Verify(x => x.RemoveUserFromShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task ReviewSignup_checks_department_and_scope_before_reviewing()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			SetupShift(5, DepartmentId, 10, 11);
			_shifts.Setup(x => x.GetShiftSignupByIdAsync(300)).ReturnsAsync(new ShiftSignup { ShiftSignupId = 300, ShiftId = 5, DepartmentGroupId = 11, UserId = Colleague });

			AssertUnauthorized(await _controller.ReviewSignup(300, true, null, null, CancellationToken.None));

			_shifts.Setup(x => x.GetShiftSignupByIdAsync(301)).ReturnsAsync(new ShiftSignup { ShiftSignupId = 301, ShiftId = 5, DepartmentGroupId = 10, UserId = Colleague });
			_shifts.Setup(x => x.ReviewShiftSignupAsync(301, false, Me, "no cover", It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup()));

			var result = await _controller.ReviewSignup(301, false, "no cover", 70, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("ViewShift");
			_shifts.Verify(x => x.ReviewShiftSignupAsync(300, It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			_shifts.Verify(x => x.ReviewShiftSignupAsync(301, false, Me, "no cover", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Approvals_lists_only_what_the_caller_supervises()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			var shift = new Shift { ShiftId = 5, DepartmentId = DepartmentId, Name = "A", Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = 10 }, new ShiftGroup { DepartmentGroupId = 11 } } };
			_shifts.Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift> { shift });
			_shifts.Setup(x => x.GetPendingShiftSignupsAsync(DepartmentId)).ReturnsAsync(new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 1, ShiftId = 5, DepartmentGroupId = 10, UserId = Colleague, ShiftDay = new DateTime(2026, 10, 1) },
				new ShiftSignup { ShiftSignupId = 2, ShiftId = 5, DepartmentGroupId = 11, UserId = Other, ShiftDay = new DateTime(2026, 10, 1) },
				new ShiftSignup { ShiftSignupId = 3, ShiftId = 5, DepartmentGroupId = null, UserId = Other, ShiftDay = new DateTime(2026, 10, 1) }
			});
			_shifts.Setup(x => x.GetPendingTradesAsync(DepartmentId)).ReturnsAsync(new List<ShiftSignupTrade>
			{
				new ShiftSignupTrade { ShiftSignupTradeId = 8, SourceShiftSignup = new ShiftSignup { ShiftId = 5, DepartmentGroupId = 10, UserId = Colleague, ShiftDay = new DateTime(2026, 10, 1) }, UserId = Other, ApprovalPending = true },
				new ShiftSignupTrade { ShiftSignupTradeId = 9, SourceShiftSignup = new ShiftSignup { ShiftId = 5, DepartmentGroupId = 11, UserId = Colleague, ShiftDay = new DateTime(2026, 10, 1) }, UserId = Other, ApprovalPending = true }
			});

			var model = (await _controller.Approvals()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ApprovalsView>().Subject;

			model.Signups.Select(x => x.ShiftSignupId).Should().BeEquivalentTo(new[] { 1 }, "a slot with no group needs the whole shift");
			model.Trades.Select(x => x.ShiftSignupTradeId).Should().BeEquivalentTo(new[] { 8 });
		}

		[Test]
		public async Task Approvals_is_for_supervisors_and_trade_approvers_only()
		{
			_scope = ShiftManagementScope.None();

			AssertUnauthorized(await _controller.Approvals());
		}

		[Test]
		public async Task Approvals_lets_a_trade_approver_role_pick_applicants_without_supervising()
		{
			_scope = ShiftManagementScope.None();
			_settings.Setup(x => x.GetShiftTradeApproverSettingsAsync(DepartmentId)).ReturnsAsync(new ShiftTradeApproverSettings { RoleIds = new List<int> { 300 } });
			_roles.Setup(x => x.GetRolesForUserAsync(Me, DepartmentId)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 300 } });
			var shift = new Shift { ShiftId = 5, DepartmentId = DepartmentId, Name = "A", Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = 10 } } };
			_shifts.Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift> { shift });
			_shifts.Setup(x => x.GetOpenTradesAsync(DepartmentId)).ReturnsAsync(new List<ShiftSignupTrade>
			{
				new ShiftSignupTrade
				{
					ShiftSignupTradeId = 8, IsOpen = true,
					SourceShiftSignup = new ShiftSignup { ShiftId = 5, DepartmentGroupId = 10, UserId = Colleague, ShiftDay = new DateTime(2030, 1, 10) },
					Users = new List<ShiftSignupTradeUser> { new ShiftSignupTradeUser { UserId = Other, Offered = true } }
				},
				new ShiftSignupTrade
				{
					ShiftSignupTradeId = 9, IsOpen = true,
					SourceShiftSignup = new ShiftSignup { ShiftId = 5, DepartmentGroupId = 10, UserId = Colleague, ShiftDay = new DateTime(2030, 1, 11) },
					Users = new List<ShiftSignupTradeUser>()
				}
			});

			var model = (await _controller.Approvals()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ApprovalsView>().Subject;

			var row = model.OpenTrades.Should().ContainSingle("a request nobody applied for has nothing to pick").Subject;
			row.ShiftSignupTradeId.Should().Be(8);
			row.CanPick.Should().BeTrue();
			row.CanCancel.Should().BeFalse("withdrawing a request is for supervisors");
		}

		[Test]
		public async Task ShiftDaySignup_reports_the_service_error()
		{
			SetupShift(5, DepartmentId, 10);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5 });
			_shifts.Setup(x => x.SignupUserForShiftDayAsync(70, 10, Me, It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Fail(ShiftActionErrors.AlreadySignedUp));

			var result = await _controller.ShiftDaySignup(70, 10, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("ViewShift");
			Message.Should().Be("ShiftErrorAlreadySignedUp");
		}

		[Test]
		public async Task ShiftDaySignup_refuses_another_departments_day()
		{
			SetupShift(5, DepartmentId + 1, 10);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5 });

			AssertUnauthorized(await _controller.ShiftDaySignup(70, 10, CancellationToken.None));
			_shifts.Verify(x => x.SignupUserForShiftDayAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task DeclineShiftDay_refuses_a_signup_whose_trade_took_effect_or_awaits_approval()
		{
			SetupShift(5, DepartmentId, 10);
			_authorization.Setup(x => x.CanUserDeleteShiftSignupAsync(Me, DepartmentId, It.IsAny<int>())).ReturnsAsync(true);
			_shifts.Setup(x => x.GetShiftSignupByIdAsync(400)).ReturnsAsync(new ShiftSignup
			{
				ShiftSignupId = 400, ShiftId = 5, UserId = Me,
				Trade = new ShiftSignupTrade { SourceShiftSignupId = 400, UserId = Colleague }
			});
			_shifts.Setup(x => x.GetShiftSignupByIdAsync(401)).ReturnsAsync(new ShiftSignup
			{
				ShiftSignupId = 401, ShiftId = 5, UserId = Me,
				Trade = new ShiftSignupTrade { SourceShiftSignupId = 401, UserId = Colleague, ApprovalPending = true }
			});

			await _controller.DeclineShiftDay(400, CancellationToken.None);
			await _controller.DeleteShiftDaySignup(401, 70, CancellationToken.None);

			_shifts.Verify(x => x.DeleteShiftSignupAsync(It.IsAny<ShiftSignup>(), It.IsAny<CancellationToken>()), Times.Never);
			Message.Should().Be("SignupTradeLocked");
		}

		[Test]
		public async Task ViewShift_builds_the_roster_needs_and_supervisor_options()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			var shift = SetupShift(5, DepartmentId, 10, 11);
			shift.Groups.First().Roles = new List<ShiftGroupRole> { new ShiftGroupRole { PersonnelRoleId = 100, Required = 2 } };
			var day = shift.Days.First();
			day.Day = DateTime.UtcNow.Date.AddDays(3);
			day.Shift = shift;

			_shifts.Setup(x => x.GetShiftDayScheduleWithChecksAsync(70)).ReturnsAsync(new ShiftDaySchedule
			{
				Shift = shift,
				Day = day,
				Roster = new List<ShiftDayRosterEntry>
				{
					new ShiftDayRosterEntry { UserId = Colleague, DepartmentGroupId = 10, Source = ShiftRosterSources.Signup, ShiftSignupId = 1, ApprovalPending = true },
					new ShiftDayRosterEntry { UserId = Me, DepartmentGroupId = 11, Source = ShiftRosterSources.Signup, ShiftSignupId = 2 }
				},
				Needs = new Dictionary<int, Dictionary<int, int>> { { 10, new Dictionary<int, int> { { 100, 2 } } }, { 11, new Dictionary<int, int>() } }
			});
			_departments.Setup(x => x.GetSelectablePersonnelNamesAsync(DepartmentId)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = Me }, new PersonName { UserId = Colleague }, new PersonName { UserId = Other }
			});
			_departments.Setup(x => x.GetAllMembersForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentMember>
			{
				new DepartmentMember { UserId = Me }, new DepartmentMember { UserId = Colleague }, new DepartmentMember { UserId = Other }
			});

			var model = (await _controller.ViewShift(70)).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ShiftDayView>().Subject;

			var managed = model.Groups.Single(x => x.DepartmentGroupId == 10);
			managed.Needs.Single().Remaining.Should().Be(2, "a pending signup does not fill a need");
			managed.Roster.Single().CanReview.Should().BeTrue();
			model.Groups.Single(x => x.DepartmentGroupId == 11).Roster.Single().CanManage.Should().BeFalse();
			model.Groups.Single(x => x.DepartmentGroupId == 11).Roster.Single().CanWithdraw.Should().BeTrue();
			model.MyStatus.Should().Be(ShiftDayUserStatus.OnDuty);
			model.AddPersonnelOptions.Select(x => x.Value).Should().BeEquivalentTo(new[] { Other });
			model.AddGroupOptions.Select(x => x.Value).Should().BeEquivalentTo(new[] { "10" }, "a group supervisor adds people to their own groups only");
		}

		#endregion Day roster and approvals

		#region Trades

		private ShiftSignupTrade SetupTrade(int tradeId, int departmentId, params string[] invited)
		{
			var trade = new ShiftSignupTrade
			{
				ShiftSignupTradeId = tradeId,
				SourceShiftSignupId = 500,
				SourceShiftSignup = new ShiftSignup
				{
					ShiftSignupId = 500, ShiftId = 5, UserId = Colleague, ShiftDay = new DateTime(2030, 1, 10),
					Shift = new Shift { ShiftId = 5, DepartmentId = departmentId, Name = "A" }
				},
				Users = invited.Select(x => new ShiftSignupTradeUser { UserId = x }).ToList()
			};

			_shifts.Setup(x => x.GetShiftTradeByIdAsync(tradeId)).ReturnsAsync(trade);

			return trade;
		}

		[Test]
		public async Task ProcessTrade_is_only_for_people_the_trade_was_offered_to()
		{
			SetupTrade(60, DepartmentId, Other);
			SetupTrade(61, DepartmentId + 1, Me);

			AssertUnauthorized(await _controller.ProcessTrade(60));
			AssertUnauthorized(await _controller.ProcessTrade(61));
			AssertUnauthorized(await _controller.RejectTrade(60, "no", CancellationToken.None));
		}

		[Test]
		public async Task RejectTrade_declines_through_the_service_without_sending_its_own_event()
		{
			SetupTrade(60, DepartmentId, Me);
			_shifts.Setup(x => x.RespondToTradeAsync(60, Me, false, "busy", null, It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignupTrade>.Ok(new ShiftSignupTrade()));

			(await _controller.RejectTrade(60, "busy", CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			_shifts.Verify(x => x.RespondToTradeAsync(60, Me, false, "busy", null, It.IsAny<CancellationToken>()), Times.Once);
			_events.VerifyNoOtherCalls();
		}

		[Test]
		public async Task ProcessTrade_accepts_with_the_offered_days()
		{
			SetupTrade(60, DepartmentId, Me);
			_shifts.Setup(x => x.RespondToTradeAsync(60, Me, true, "happy to", It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignupTrade>.Ok(new ShiftSignupTrade()));

			var form = Form(new Dictionary<string, StringValues> { { "dates", new StringValues(new[] { "7", "8", "x" }) }, { "note", "happy to" } });
			var result = await _controller.ProcessTrade(new ProcessTradeView { Trade = new ShiftSignupTrade { ShiftSignupTradeId = 60 } }, form, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			_shifts.Verify(x => x.RespondToTradeAsync(60, Me, true, "happy to", It.Is<List<int>>(l => l.SequenceEqual(new[] { 7, 8 })), It.IsAny<CancellationToken>()), Times.Once);
			_events.VerifyNoOtherCalls();
		}

		[Test]
		public async Task FinishTrade_passes_the_pick_to_the_service_and_reports_pending_approval()
		{
			_scope = ShiftManagementScope.None();
			var trade = SetupTrade(60, DepartmentId, Other);
			trade.SourceShiftSignup.UserId = Me;
			_shifts.Setup(x => x.PickTradeOfferAsync(60, Me, false, null, 77, It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignupTrade>.Ok(new ShiftSignupTrade { ApprovalPending = true }));

			var result = await _controller.FinishTrade(new FinishTradeView { Trade = new ShiftSignupTrade { ShiftSignupTradeId = 60 } }, Other, 77, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("YourShifts");
			Message.Should().Be("TradeWaitingForApproval");
			_events.VerifyNoOtherCalls();
		}

		[Test]
		public async Task FinishTrade_lets_a_group_admin_pick_as_the_approver_when_requesters_do_not_decide()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			_settings.Setup(x => x.GetShiftTradeApproverSettingsAsync(DepartmentId)).ReturnsAsync(new ShiftTradeApproverSettings { Requester = false });
			SetupShift(5, DepartmentId, 10);
			var trade = SetupTrade(60, DepartmentId, Other);
			trade.SourceShiftSignup.DepartmentGroupId = 10;
			_shifts.Setup(x => x.PickTradeOfferAsync(60, Me, true, Other, null, It.IsAny<CancellationToken>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignupTrade>.Ok(new ShiftSignupTrade()));

			(await _controller.FinishTrade(60)).Should().BeOfType<ViewResult>();
			var result = await _controller.FinishTrade(new FinishTradeView { Trade = new ShiftSignupTrade { ShiftSignupTradeId = 60 } }, Other, null, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Approvals");
			Message.Should().Be("TradeCompleted");
		}

		[Test]
		public async Task FinishTrade_refuses_the_requester_when_only_approvers_decide()
		{
			_scope = ShiftManagementScope.None();
			_settings.Setup(x => x.GetShiftTradeApproverSettingsAsync(DepartmentId)).ReturnsAsync(new ShiftTradeApproverSettings { Requester = false });
			var trade = SetupTrade(60, DepartmentId, Other);
			trade.SourceShiftSignup.UserId = Me;

			AssertUnauthorized(await _controller.FinishTrade(60));
			AssertUnauthorized(await _controller.FinishTrade(new FinishTradeView { Trade = new ShiftSignupTrade { ShiftSignupTradeId = 60 } }, Other, null, CancellationToken.None));
			_shifts.Verify(x => x.PickTradeOfferAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task FinishTrade_refuses_someone_who_neither_asked_nor_approves()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 11 } };
			SetupShift(5, DepartmentId, 10, 11);
			var trade = SetupTrade(60, DepartmentId, Other);
			trade.SourceShiftSignup.DepartmentGroupId = 10;

			AssertUnauthorized(await _controller.FinishTrade(60));
		}

		[Test]
		public async Task GetShiftDaysUserIsOn_offers_only_the_callers_own_upcoming_approved_days()
		{
			SetupTrade(60, DepartmentId, Me);
			var shift = new Shift { ShiftId = 6, DepartmentId = DepartmentId, Name = "B", StartTime = "08:00", EndTime = "16:00" };
			var otherDepartment = new Shift { ShiftId = 7, DepartmentId = DepartmentId + 1, Name = "C" };
			_shifts.Setup(x => x.GetShiftSignupsForUserAsync(Me)).ReturnsAsync(new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 1, UserId = Me, Shift = shift, ShiftDay = new DateTime(2030, 1, 12) },
				new ShiftSignup { ShiftSignupId = 2, UserId = Me, Shift = shift, ShiftDay = new DateTime(2030, 1, 10) },
				new ShiftSignup { ShiftSignupId = 3, UserId = Me, Shift = shift, ShiftDay = new DateTime(2030, 1, 13), ApprovalPending = true },
				new ShiftSignup { ShiftSignupId = 4, UserId = Colleague, Shift = shift, ShiftDay = new DateTime(2030, 1, 14) },
				new ShiftSignup { ShiftSignupId = 5, UserId = Me, Shift = shift, ShiftDay = new DateTime(2020, 1, 14) },
				new ShiftSignup { ShiftSignupId = 6, UserId = Me, Shift = otherDepartment, ShiftDay = new DateTime(2030, 1, 15) },
				new ShiftSignup { ShiftSignupId = 7, UserId = Me, Shift = shift, ShiftDay = new DateTime(2030, 1, 16), Trade = new ShiftSignupTrade { SourceShiftSignupId = 7, UserId = Other } }
			});

			var result = (await _controller.GetShiftDaysUserIsOn(60)).Should().BeOfType<JsonResult>().Subject;

			((List<ShiftDayJson>)result.Value).Select(x => x.ShiftSignupId).Should().BeEquivalentTo(new[] { 1 });
		}

		[Test]
		public async Task GetShiftDaysUserIsOn_offers_a_day_still_running_on_its_stored_window()
		{
			SetupTrade(60, DepartmentId, Me);
			_departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			var now = DateTime.UtcNow;
			var yesterday = now.Date.AddDays(-1);
			// The shift's times now say a day lasts one minute from midnight; yesterday's day kept a window that runs another hour (SF-18).
			var shift = new Shift { ShiftId = 6, DepartmentId = DepartmentId, Name = "B", StartMinuteOfDay = 0, DurationMinutes = 1 };
			_shifts.Setup(x => x.GetShiftSignupsForUserAsync(Me)).ReturnsAsync(new List<ShiftSignup>
			{
				new ShiftSignup { ShiftSignupId = 1, ShiftId = 6, UserId = Me, Shift = shift, ShiftDay = yesterday },
				new ShiftSignup { ShiftSignupId = 2, ShiftId = 6, UserId = Me, Shift = shift, ShiftDay = yesterday.AddDays(-1) }
			});
			_shifts.Setup(x => x.GetShiftDayForSignupAsync(1)).ReturnsAsync(new ShiftDay
			{
				ShiftDayId = 80, ShiftId = 6, Day = yesterday, StartsOnUtc = now.AddHours(-20), EndsOnUtc = now.AddHours(1)
			});
			_shifts.Setup(x => x.GetShiftDayForSignupAsync(2)).ReturnsAsync(new ShiftDay { ShiftDayId = 81, ShiftId = 6, Day = yesterday.AddDays(-1) });

			var result = (await _controller.GetShiftDaysUserIsOn(60)).Should().BeOfType<JsonResult>().Subject;

			((List<ShiftDayJson>)result.Value).Select(x => x.ShiftSignupId).Should().BeEquivalentTo(new[] { 1 });
		}

		[Test]
		public async Task EditShiftDetails_publishes_the_shift_with_its_saved_times()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Signup;
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			var saved = new Shift
			{
				ShiftId = 5, DepartmentId = DepartmentId, Name = "A Shift", StartTime = "7:00 AM", EndTime = "7:00 PM", StartMinuteOfDay = 420, DurationMinutes = 720,
				AssignmentType = shift.AssignmentType, Groups = shift.Groups, Personnel = new List<ShiftPerson>()
			};
			// The service saves the times on its own copy of the shift; the controller reads it back before publishing.
			_shifts.Setup(x => x.ChangeShiftTimesAsync(5, 420, 720, false, It.IsAny<CancellationToken>()))
				.Callback(() => _shifts.Setup(x => x.GetShiftByIdAsync(5)).ReturnsAsync(saved))
				.ReturnsAsync(Resgrid.Model.Roster.ShiftTimeErrors.None);
			ShiftUpdatedEvent published = null;
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>())).Callback<ShiftUpdatedEvent>(e => published = e);
			_events.Setup(x => x.SendMessage(It.IsAny<AuditEvent>()));

			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, Name = "A Shift", StartTime = "07:00", EndTime = "19:00" } };
			(await _controller.EditShiftDetails(model, Form(new Dictionary<string, StringValues>()), CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			published.Should().NotBeNull();
			published.Item.Should().BeSameAs(saved);
			published.Item.StartMinuteOfDay.Should().Be(420);
		}

		[Test]
		public async Task EditShiftDetails_saving_with_nothing_changed_tells_nobody_and_a_rename_does()
		{
			// Shifts SM1 (SF-19): members hear about a change only when something changed.
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Signup;
			var published = new List<ShiftUpdatedEvent>();
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>())).Callback<ShiftUpdatedEvent>(e => published.Add(e));
			_events.Setup(x => x.SendMessage(It.IsAny<AuditEvent>()));

			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, Name = "A Shift", StartTime = "19:00", EndTime = "07:00" } };
			(await _controller.EditShiftDetails(model, Form(new Dictionary<string, StringValues>()), CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			published.Should().BeEmpty();
			_shifts.Verify(x => x.ChangeShiftTimesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

			model = new EditShiftView { Shift = new Shift { ShiftId = 5, Name = "Renamed", StartTime = "19:00", EndTime = "07:00" } };
			(await _controller.EditShiftDetails(model, Form(new Dictionary<string, StringValues>()), CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			published.Should().ContainSingle().Which.Item.Name.Should().Be("Renamed");
		}

		[Test]
		public async Task EditShiftDays_saving_the_same_dates_tells_nobody_and_an_added_date_does()
		{
			var upcoming = DateTime.UtcNow.Date.AddDays(10);
			var shift = SetupShift(5, DepartmentId, 10);
			shift.Days = new List<ShiftDay> { new ShiftDay { ShiftDayId = 71, ShiftId = 5, Day = upcoming } };
			_departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "UTC" });
			var published = new List<ShiftDaysAddedEvent>();
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftDaysAddedEvent>())).Callback<ShiftDaysAddedEvent>(e => published.Add(e));
			string Kendo(DateTime d) => $"{d.Month}/{d.Day}/{d.Year}";

			var same = new EditShiftView { Shift = new Shift { ShiftId = 5 }, Dates = Kendo(upcoming), LoadedDates = Kendo(upcoming) };
			(await _controller.EditShiftDays(same, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();
			published.Should().BeEmpty();

			var added = new EditShiftView { Shift = new Shift { ShiftId = 5 }, Dates = Kendo(upcoming) + "," + Kendo(upcoming.AddDays(1)), LoadedDates = Kendo(upcoming) };
			(await _controller.EditShiftDays(added, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();
			published.Should().ContainSingle();
		}

		[Test]
		public void A_posted_length_too_large_for_minutes_is_refused_as_out_of_range_not_an_overflow()
		{
			var method = typeof(ShiftsController).GetMethod("LengthMinutes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
			int? Minutes(decimal? hours) => (int?)method.Invoke(null, new object[] { hours });

			Minutes(null).Should().BeNull();
			Minutes(12.5m).Should().Be(750);
			Minutes(decimal.MaxValue).Should().Be(-1);
			Minutes(-2m).Should().Be(-1);
			Resgrid.Model.Roster.ShiftTimes.TryNormalize("07:00", null, Minutes(decimal.MaxValue), out _, out _)
				.Should().Be(Resgrid.Model.Roster.ShiftTimeErrors.DurationOutOfRange);
		}

		#endregion Trades

		#region Staffing and calendar

		[Test]
		public async Task ShiftStaffing_approves_the_picked_people_for_the_day_and_returns_to_it()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			SetupShift(5, DepartmentId, 10);
			List<ShiftDayStaffingPerson> posted = null;
			_staffing.Setup(x => x.SetShiftDayStaffingAsync(DepartmentId, 70, It.IsAny<List<ShiftDayStaffingPerson>>(), "Short a medic", Me, _scope, It.IsAny<CancellationToken>()))
				.Callback((int _, int __, List<ShiftDayStaffingPerson> people, string ___, string ____, ShiftManagementScope _____, CancellationToken ______) => posted = people)
				.ReturnsAsync(ShiftActionResult<ShiftStaffingSaveResult>.Ok(new ShiftStaffingSaveResult { RosterAdded = 1, RosterRemoved = 2 }));

			var form = Form(new Dictionary<string, StringValues>
			{
				{ "shiftDayPicker", "10/01/2026" },
				{ "groupPersonnel_10", new StringValues(new[] { Colleague, Other }) }
			});

			var result = await _controller.ShiftStaffing(new ShiftStaffingView { ShiftId = 5, Note = "Short a medic" }, form, CancellationToken.None);

			var redirect = result.Should().BeOfType<RedirectToActionResult>().Subject;
			redirect.ActionName.Should().Be("ShiftStaffing");
			redirect.RouteValues["shiftId"].Should().Be(5);
			redirect.RouteValues["day"].Should().Be("10/01/2026");
			posted.Select(x => (x.UserId, x.DepartmentGroupId)).Should().BeEquivalentTo(new[] { (Colleague, (int?)10), (Other, (int?)10) });
			Message.Should().Be("StaffingSavedFormat");
			// The page no longer writes the roster itself; the staffing service does, in line with the approved staffing.
			_shifts.Verify(x => x.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task ShiftStaffing_for_a_static_shift_needs_a_department_wide_supervisor()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			var form = Form(new Dictionary<string, StringValues> { { "shiftDayPicker", "10/01/2026" }, { "unitPersonnel_3", Other } });

			AssertUnauthorized(await _controller.ShiftStaffing(new ShiftStaffingView { StaffingKind = ShiftStaffingView.WorkshiftKind, WorkshiftId = "ws" }, form, CancellationToken.None));

			_staffing.Verify(x => x.SetWorkshiftDayStaffingAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<List<ShiftDayStaffingPerson>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task ShiftStaffing_for_a_static_shift_posts_the_unit_crews_for_the_picked_day()
		{
			var workshift = new Workshift
			{
				WorkshiftId = "ws",
				DepartmentId = DepartmentId,
				Name = "Engine Week",
				Days = new List<WorkshiftDay>
				{
					new WorkshiftDay { WorkshiftDayId = "d1", WorkshiftId = "ws", Day = new DateTime(2026, 10, 1, 7, 0, 0) },
					new WorkshiftDay { WorkshiftDayId = "d2", WorkshiftId = "ws", Day = new DateTime(2026, 10, 2, 7, 0, 0) }
				}
			};
			_workshifts.Setup(x => x.GetWorkshiftByIdAsync("ws")).ReturnsAsync(workshift);
			List<ShiftDayStaffingPerson> posted = null;
			_staffing.Setup(x => x.SetWorkshiftDayStaffingAsync(DepartmentId, "d2", It.IsAny<List<ShiftDayStaffingPerson>>(), Me, It.IsAny<CancellationToken>()))
				.Callback((int _, string __, List<ShiftDayStaffingPerson> people, string ___, CancellationToken ____) => posted = people)
				.ReturnsAsync(ShiftActionResult<int>.Ok(2));

			var form = Form(new Dictionary<string, StringValues>
			{
				{ "shiftDayPicker", "10/02/2026" },
				{ "unitPersonnel_3", new StringValues(new[] { Colleague, Other }) },
				{ "unitPersonnel_bad", Me }
			});

			var result = await _controller.ShiftStaffing(new ShiftStaffingView { StaffingKind = ShiftStaffingView.WorkshiftKind, WorkshiftId = "ws" }, form, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.RouteValues["workshiftId"].Should().Be("ws");
			posted.Select(x => (x.UserId, x.UnitId)).Should().BeEquivalentTo(new[] { (Colleague, (int?)3), (Other, (int?)3) });
		}

		[Test]
		public async Task ClearShiftStaffing_needs_the_whole_shift()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			SetupShift(6, DepartmentId, 10, 11);

			AssertUnauthorized(await _controller.ClearShiftStaffing(ShiftStaffingView.ShiftKind, 6, null, "10/01/2026", CancellationToken.None));

			_staffing.Verify(x => x.ClearShiftDayStaffingAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task ClearShiftStaffing_reverts_the_day_to_automatic()
		{
			SetupShift(5, DepartmentId, 10);
			_staffing.Setup(x => x.ClearShiftDayStaffingAsync(DepartmentId, 70, _scope, It.IsAny<CancellationToken>())).ReturnsAsync(ShiftActionResult<bool>.Ok(true));

			var result = await _controller.ClearShiftStaffing(ShiftStaffingView.ShiftKind, 5, null, "10/01/2026", CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("ShiftStaffing");
			Message.Should().Be("StaffingCleared");
		}

		[Test]
		public async Task ShiftStaffing_refuses_another_departments_shift_and_groups_outside_scope()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			SetupShift(5, DepartmentId + 1, 10);
			SetupShift(6, DepartmentId, 10, 11);

			AssertUnauthorized(await _controller.ShiftStaffing(new ShiftStaffingView { ShiftId = 5 }, Form(new Dictionary<string, StringValues> { { "shiftDayPicker", "10/01/2026" } }), CancellationToken.None));
			AssertUnauthorized(await _controller.ShiftStaffing(new ShiftStaffingView { ShiftId = 6 }, Form(new Dictionary<string, StringValues>
			{
				{ "shiftDayPicker", "10/01/2026" }, { "groupPersonnel_11", Other }
			}), CancellationToken.None));

			_staffing.Verify(x => x.SetShiftDayStaffingAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<List<ShiftDayStaffingPerson>>(), It.IsAny<string>(),
				It.IsAny<string>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task ShiftStaffing_page_does_not_fail_for_a_group_supervisor_or_groupless_shifts()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			_shifts.Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift>
			{
				new Shift { ShiftId = 1, Groups = null },
				new Shift { ShiftId = 2, Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = 10 } } }
			});

			var model = (await _controller.ShiftStaffing()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ShiftStaffingView>().Subject;

			model.Shifts.Select(x => x.ShiftId).Should().BeEquivalentTo(new[] { 2 });
		}

		[Test]
		public async Task Calendar_items_come_from_one_range_load_with_overnight_times_and_the_roster()
		{
			var shift = new Shift { ShiftId = 5, DepartmentId = DepartmentId, Name = "Nights", StartTime = "19:00", EndTime = "07:00", Color = "#ff0000" };
			var day = new ShiftDay { ShiftDayId = 70, ShiftId = 5, Day = new DateTime(2026, 10, 1), Shift = shift };
			_shifts.Setup(x => x.GetShiftDaySchedulesForDateRangeAsync(DepartmentId, new DateTime(2026, 9, 27), new DateTime(2026, 11, 8), 5))
				.ReturnsAsync(new List<ShiftDaySchedule>
				{
					new ShiftDaySchedule
					{
						Shift = shift, Day = day,
						Roster = new List<ShiftDayRosterEntry>
						{
							new ShiftDayRosterEntry { UserId = Colleague, Source = ShiftRosterSources.Signup },
							new ShiftDayRosterEntry { UserId = Me, ApprovalPending = true }
						}
					}
				});

			var result = (await _controller.GetShiftCalendarItemsForShift(5, "2026-09-27T00:00:00-07:00", "2026-11-08T00:00:00-08:00")).Should().BeOfType<JsonResult>().Subject;
			var item = ((List<ShiftCalendarItemJson>)result.Value).Single();

			item.Start.Should().Be(new DateTime(2026, 10, 1, 19, 0, 0));
			item.End.Should().Be(new DateTime(2026, 10, 2, 7, 0, 0), "a night shift ends the next morning");
			item.UserSignedUp.Should().BeTrue("a pending signup counts as signed up");
			item.Users.Select(x => x.UserId).Should().BeEquivalentTo(new[] { Colleague }, "pending people are not working the day");
			item.Color.Should().Be("#ff0000");
			_shifts.Verify(x => x.GetShiftDayNeedsAsync(It.IsAny<int>()), Times.Never);
			_shifts.Verify(x => x.IsShiftDayFilledAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task Calendar_item_types_skip_shifts_without_a_colour()
		{
			_shifts.Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift>
			{
				new Shift { ShiftId = 1, Name = "No colour", Color = null },
				new Shift { ShiftId = 2, Name = "Red", Color = "#FF0000" }
			});

			var result = (await _controller.GetShiftCalendarItemTypes()).Should().BeOfType<JsonResult>().Subject;

			((IEnumerable<Resgrid.Web.Areas.User.Models.Calendar.CalendarItemTypeJson>)result.Value).Select(x => x.Name).Should().BeEquivalentTo(new[] { "Red" });
		}

		[Test]
		public async Task Shift_groups_json_survives_a_missing_department_group()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			shift.Groups.First().DepartmentGroup = null;
			_groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup> { new DepartmentGroup { DepartmentGroupId = 10, Name = "Station 1" } });

			var result = (await _controller.GetShiftGroups(5)).Should().BeOfType<JsonResult>().Subject;

			result.Value.Should().NotBeNull();
		}

		#endregion Staffing and calendar

		#region Dispatchers on duty

		private static IFormCollection DispatchForm(params (string Key, StringValues Value)[] extra)
		{
			var values = new Dictionary<string, StringValues> { { "DispatchSectionPosted", "true" } };

			foreach (var (key, value) in extra)
				values[key] = value;

			return new FormCollection(values);
		}

		/// <summary>Copies what reaches SaveSettingsAsync (the controller reuses the loaded row, so the instance is not enough).</summary>
		private ShiftDispatchSetting CaptureSavedSettings()
		{
			var holder = new ShiftDispatchSetting();
			_dispatchers.Setup(x => x.SaveSettingsAsync(DepartmentId, It.IsAny<ShiftDispatchSetting>(), Me, It.IsAny<CancellationToken>()))
				.Callback((int _, ShiftDispatchSetting s, string __, CancellationToken ___) =>
				{
					holder.ShiftDispatchSettingId = s.ShiftDispatchSettingId;
					holder.ShiftId = s.ShiftId;
					holder.DepartmentId = s.DepartmentId;
					holder.IsEnabled = s.IsEnabled;
					holder.IsDispatchOnly = s.IsDispatchOnly;
					holder.RequiredDispatchers = s.RequiredDispatchers;
					holder.MinimumOnDesk = s.MinimumOnDesk;
					holder.AllowSelfScheduledBreaks = s.AllowSelfScheduledBreaks;
					holder.BreakPlanJson = s.BreakPlanJson;
				})
				.ReturnsAsync((int _, ShiftDispatchSetting s, string __, CancellationToken ___) => DispatcherDeskResult<ShiftDispatchSetting>.Ok(s));

			return holder;
		}

		[Test]
		public async Task EditShiftDetails_saves_the_dispatch_settings_break_plan_and_standing_roster()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Assigned;
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			_shifts.Setup(x => x.UpdateShiftPersonnel(shift, It.IsAny<List<ShiftPerson>>(), It.IsAny<ShiftManagementScope>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>()));
			var saved = CaptureSavedSettings();
			List<(string UserId, bool IsSupervisor)> roster = null;
			_dispatchers.Setup(x => x.SetStandingRosterAsync(DepartmentId, 5, It.IsAny<IEnumerable<(string UserId, bool IsSupervisor)>>(), Me, It.IsAny<CancellationToken>()))
				.Callback((int _, int __, IEnumerable<(string UserId, bool IsSupervisor)> people, string ___, CancellationToken ____) => roster = people.ToList())
				.ReturnsAsync(DispatcherDeskResult<List<ShiftDispatcher>>.Ok(new List<ShiftDispatcher>()));

			var model = new EditShiftView
			{
				Shift = new Shift { ShiftId = 5, StartTime = "19:00", EndTime = "07:00" },
				Dispatch = new ShiftDispatchSectionView { IsEnabled = true, IsDispatchOnly = true, RequiredDispatchers = 2, MinimumOnDesk = 1, AllowSelfScheduledBreaks = true }
			};
			var form = DispatchForm(
				("PersonnelLoaded", "true"),
				("breakPlanType_1", "2"), ("breakPlanMinutes_1", "30"), ("breakPlanOffset_1", "240"),
				("breakPlanType_0", "1"), ("breakPlanMinutes_0", "15"), ("breakPlanOffset_0", ""),
				("breakPlanType_2", "9"), ("breakPlanMinutes_2", "0"),
				("dispatchRoster", new StringValues(new[] { Colleague, Other })), ("dispatchSupervisor", Other));

			(await _controller.EditShiftDetails(model, form, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			saved.ShiftId.Should().Be(5);
			saved.DepartmentId.Should().Be(DepartmentId);
			saved.IsEnabled.Should().BeTrue();
			saved.IsDispatchOnly.Should().BeTrue();
			saved.RequiredDispatchers.Should().Be(2);
			saved.MinimumOnDesk.Should().Be(1);
			saved.AllowSelfScheduledBreaks.Should().BeTrue();
			saved.GetBreakPlan().Should().BeEquivalentTo(new[]
			{
				new DispatcherBreakPlanEntry { BreakType = (int)DispatcherBreakTypes.Break, DurationMinutes = 15, TargetOffsetMinutes = null },
				new DispatcherBreakPlanEntry { BreakType = (int)DispatcherBreakTypes.Meal, DurationMinutes = 30, TargetOffsetMinutes = 240 }
			}, o => o.WithStrictOrdering(), "rows keep their order and a row with no length is dropped");
			roster.Should().BeEquivalentTo(new[] { (Colleague, false), (Other, true) });
			Message.Should().BeNull();
		}

		[Test]
		public async Task EditShiftDetails_leaves_dispatch_alone_without_the_section_or_for_a_shift_that_never_took_dispatchers()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>()));

			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, StartTime = "19:00", EndTime = "07:00" }, Dispatch = new ShiftDispatchSectionView { IsEnabled = true } };
			await _controller.EditShiftDetails(model, Form(new Dictionary<string, StringValues> { { "dispatchRoster", Colleague } }), CancellationToken.None);

			model.Dispatch = new ShiftDispatchSectionView { IsEnabled = false };
			await _controller.EditShiftDetails(model, DispatchForm(), CancellationToken.None);

			_dispatchers.Verify(x => x.SaveSettingsAsync(It.IsAny<int>(), It.IsAny<ShiftDispatchSetting>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			_dispatchers.Verify(x => x.SetStandingRosterAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IEnumerable<(string, bool)>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task EditShiftDetails_turning_dispatchers_off_keeps_the_roster_and_a_signup_shift_has_none()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Assigned;
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>()));
			_dispatchers.Setup(x => x.GetSettingsForShiftAsync(5)).ReturnsAsync(new ShiftDispatchSetting { ShiftDispatchSettingId = "s1", ShiftId = 5, DepartmentId = DepartmentId, IsEnabled = true });
			var saved = CaptureSavedSettings();

			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, StartTime = "19:00", EndTime = "07:00" }, Dispatch = new ShiftDispatchSectionView { IsEnabled = false } };
			await _controller.EditShiftDetails(model, DispatchForm(("dispatchRoster", Colleague)), CancellationToken.None);

			saved.ShiftDispatchSettingId.Should().Be("s1", "the shift's settings row is updated, not duplicated");
			saved.IsEnabled.Should().BeFalse();

			shift.AssignmentType = (int)ShiftAssignmentTypes.Signup;
			model.Dispatch = new ShiftDispatchSectionView { IsEnabled = true };
			await _controller.EditShiftDetails(model, DispatchForm(("dispatchRoster", Colleague)), CancellationToken.None);

			saved.IsEnabled.Should().BeTrue();
			_dispatchers.Verify(x => x.SetStandingRosterAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IEnumerable<(string, bool)>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
				"only an Assigned shift with dispatchers on has a standing roster");
		}

		[Test]
		public async Task EditShiftDetails_reports_both_a_refused_dispatch_roster_and_unloaded_personnel()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Assigned;
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>()));
			CaptureSavedSettings();
			_dispatchers.Setup(x => x.SetStandingRosterAsync(DepartmentId, 5, It.IsAny<IEnumerable<(string UserId, bool IsSupervisor)>>(), Me, It.IsAny<CancellationToken>()))
				.ReturnsAsync(DispatcherDeskResult<List<ShiftDispatcher>>.Fail(DispatcherDeskErrors.NotADispatcher));

			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, StartTime = "19:00", EndTime = "07:00" }, Dispatch = new ShiftDispatchSectionView { IsEnabled = true } };
			await _controller.EditShiftDetails(model, DispatchForm(("dispatchRoster", Other)), CancellationToken.None);

			Message.Should().Be("Error.NotADispatcher PersonnelNotSaved");
			_controller.TempData["ShiftsMessageType"].Should().Be("danger");
		}

		[Test]
		public async Task NewShift_saves_the_dispatch_settings_against_the_new_shift()
		{
			_shifts.Setup(x => x.SaveShiftAsync(It.IsAny<Shift>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Shift shift, CancellationToken _) =>
				{
					shift.ShiftId = 77;
					return shift;
				});
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftCreatedEvent>()));
			var saved = CaptureSavedSettings();
			_dispatchers.Setup(x => x.SetStandingRosterAsync(DepartmentId, 77, It.IsAny<IEnumerable<(string UserId, bool IsSupervisor)>>(), Me, It.IsAny<CancellationToken>()))
				.ReturnsAsync(DispatcherDeskResult<List<ShiftDispatcher>>.Ok(new List<ShiftDispatcher>()));

			var model = new NewShiftView
			{
				Shift = new Shift(),
				AssignmentType = ShiftAssignmentTypes.Assigned,
				Dispatch = new ShiftDispatchSectionView { IsEnabled = true, RequiredDispatchers = 500 }
			};
			var form = DispatchForm(("Shift_Name", "Dispatch A"), ("Shift_Code", "DA"), ("Shift_StartTime", "07:00"), ("Shift_EndTime", "19:00"), ("dispatchSupervisor", Colleague));

			(await _controller.NewShift(model, form, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			saved.ShiftId.Should().Be(77);
			saved.RequiredDispatchers.Should().Be(100, "the posted count is bounded");
			_dispatchers.Verify(x => x.SetStandingRosterAsync(DepartmentId, 77,
				It.Is<IEnumerable<(string UserId, bool IsSupervisor)>>(r => r.Single().UserId == Colleague && r.Single().IsSupervisor), Me, It.IsAny<CancellationToken>()), Times.Once,
				"ticking only the supervisor box puts the person on the roster");
		}

		[Test]
		public async Task Dispatcher_day_roster_tools_need_the_whole_shift()
		{
			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10 } };
			SetupShift(5, DepartmentId, 10, 11);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5 });

			AssertUnauthorized(await _controller.DispatcherAssign(70, Colleague, false, CancellationToken.None));
			AssertUnauthorized(await _controller.DispatcherRemove(70, Colleague, null, CancellationToken.None));
			AssertUnauthorized(await _controller.DispatcherReview(70, "sd1", true, null, CancellationToken.None));

			_dispatchers.Verify(x => x.AssignToDayAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			_dispatchers.Verify(x => x.RemoveFromDayAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			_dispatchers.Verify(x => x.ReviewSignupAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

			_scope = new ShiftManagementScope { GroupIds = new HashSet<int> { 10, 11 } };
			_dispatchers.Setup(x => x.AssignToDayAsync(DepartmentId, 70, Colleague, true, Me, It.IsAny<CancellationToken>()))
				.ReturnsAsync(DispatcherDeskResult<ShiftDispatcher>.Ok(new ShiftDispatcher()));

			(await _controller.DispatcherAssign(70, Colleague, true, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("ViewShift");
			Message.Should().Be("DispatcherAddedToDay");
		}

		[Test]
		public async Task Dispatcher_day_actions_refuse_another_departments_day()
		{
			SetupShift(5, 999, 10);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5 });

			AssertUnauthorized(await _controller.DispatcherSignup(70, CancellationToken.None));
			AssertUnauthorized(await _controller.DispatcherWithdraw(70, CancellationToken.None));
			AssertUnauthorized(await _controller.DispatcherAssign(70, Colleague, false, CancellationToken.None));
			_dispatchers.Verify(x => x.SignupForDayAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task DispatcherReview_only_reviews_a_pending_signup_on_that_day()
		{
			SetupShift(5, DepartmentId, 10);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5 });
			_dispatchers.Setup(x => x.GetDayRosterAsync(DepartmentId, 70)).ReturnsAsync(new List<DispatcherDutyWindow>
			{
				new DispatcherDutyWindow { UserId = Colleague, ShiftDispatcherId = "sd1", IsPending = true },
				new DispatcherDutyWindow { UserId = Other, ShiftDispatcherId = "sd2", IsPending = false }
			});
			_dispatchers.Setup(x => x.ReviewSignupAsync(DepartmentId, "sd1", false, Me, "no cover", It.IsAny<CancellationToken>()))
				.ReturnsAsync(DispatcherDeskResult<ShiftDispatcher>.Ok(new ShiftDispatcher()));

			await _controller.DispatcherReview(70, "sd2", true, null, CancellationToken.None);
			Message.Should().Be("Error.ItemNotFound", "an approved row is not a sign-up to review");
			await _controller.DispatcherReview(70, "elsewhere", true, null, CancellationToken.None);

			await _controller.DispatcherReview(70, "sd1", false, "no cover", CancellationToken.None);
			Message.Should().Be("DispatcherSignupDenied");

			_dispatchers.Verify(x => x.ReviewSignupAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task DispatcherWithdraw_takes_back_only_your_own_signup()
		{
			SetupShift(5, DepartmentId, 10);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5 });
			var roster = new List<DispatcherDutyWindow> { new DispatcherDutyWindow { UserId = Me, Source = (int)ShiftDispatcherSources.Assigned } };
			_dispatchers.Setup(x => x.GetDayRosterAsync(DepartmentId, 70)).ReturnsAsync(() => roster);
			_dispatchers.Setup(x => x.RemoveFromDayAsync(DepartmentId, 70, Me, Me, null, (int)ShiftDispatcherSources.Signup, It.IsAny<CancellationToken>()))
				.ReturnsAsync(DispatcherDeskResult<bool>.Ok(true));

			await _controller.DispatcherWithdraw(70, CancellationToken.None);
			Message.Should().Be("Error.NotPermitted", "a standing roster member is taken off a day by a shift manager");

			roster = new List<DispatcherDutyWindow> { new DispatcherDutyWindow { UserId = Me, Source = (int)ShiftDispatcherSources.Signup } };
			await _controller.DispatcherWithdraw(70, CancellationToken.None);

			Message.Should().Be("DispatcherWithdrawn");
			_dispatchers.Verify(x => x.RemoveFromDayAsync(DepartmentId, 70, Me, Me, null, (int)ShiftDispatcherSources.Signup, It.IsAny<CancellationToken>()), Times.Once,
				"the withdrawal asks the service to recheck that the row is still a sign-up");
		}

		[Test]
		public async Task DispatcherSignup_reports_a_pending_signup()
		{
			SetupShift(5, DepartmentId, 10);
			_shifts.Setup(x => x.GetShiftDayByIdAsync(70)).ReturnsAsync(new ShiftDay { ShiftDayId = 70, ShiftId = 5 });
			_dispatchers.Setup(x => x.SignupForDayAsync(DepartmentId, 70, Me, It.IsAny<CancellationToken>()))
				.ReturnsAsync(DispatcherDeskResult<ShiftDispatcher>.Ok(new ShiftDispatcher { Status = (int)ShiftDispatcherStatuses.PendingApproval }));

			await _controller.DispatcherSignup(70, CancellationToken.None);

			Message.Should().Be("DispatcherSignupPending");
		}

		[Test]
		public async Task ViewShift_shows_the_day_dispatch_roster_and_offers_signup_to_an_eligible_dispatcher()
		{
			_scope = ShiftManagementScope.None();
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Signup;
			var day = shift.Days.First();
			day.Day = DateTime.UtcNow.Date.AddDays(3);
			day.Shift = shift;
			_shifts.Setup(x => x.GetShiftDayScheduleWithChecksAsync(70)).ReturnsAsync(new ShiftDaySchedule { Shift = shift, Day = day });
			_dispatchers.Setup(x => x.GetSettingsForShiftAsync(5)).ReturnsAsync(new ShiftDispatchSetting { ShiftId = 5, IsEnabled = true, RequiredDispatchers = 2 });
			_dispatchers.Setup(x => x.GetDayRosterAsync(DepartmentId, 70)).ReturnsAsync(new List<DispatcherDutyWindow>
			{
				new DispatcherDutyWindow { UserId = Other, ShiftDispatcherId = "sd2", IsPending = true, Source = (int)ShiftDispatcherSources.Signup },
				new DispatcherDutyWindow { UserId = Colleague, ShiftDispatcherId = "sd1", IsSupervisor = true }
			});
			_dispatchers.Setup(x => x.IsEligibleDispatcherAsync(DepartmentId, Me)).ReturnsAsync(true);

			var model = (await _controller.ViewShift(70)).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ShiftDayView>().Subject;

			model.Dispatch.Should().NotBeNull();
			model.Dispatch.Rows.Select(x => x.ShiftDispatcherId).Should().Equal(new[] { "sd1", "sd2" }, "approved dispatchers first");
			model.Dispatch.OpenPositions.Should().Be(1, "a pending sign-up does not fill a position");
			model.Dispatch.CanSignup.Should().BeTrue();
			model.Dispatch.CanManage.Should().BeFalse();
			model.Dispatch.Rows.Should().OnlyContain(x => !x.CanReview && !x.CanRemove);
		}

		[Test]
		public async Task ViewShift_has_no_dispatch_block_for_a_shift_without_dispatchers()
		{
			var shift = SetupShift(5, DepartmentId, 10);
			var day = shift.Days.First();
			day.Shift = shift;
			_shifts.Setup(x => x.GetShiftDayScheduleWithChecksAsync(70)).ReturnsAsync(new ShiftDaySchedule { Shift = shift, Day = day });
			_dispatchers.Setup(x => x.GetSettingsForShiftAsync(5)).ReturnsAsync(new ShiftDispatchSetting { ShiftId = 5, IsEnabled = false });

			var model = (await _controller.ViewShift(70)).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ShiftDayView>().Subject;

			model.Dispatch.Should().BeNull();
			_dispatchers.Verify(x => x.GetDayRosterAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
		}

		[Test]
		public async Task OnDuty_lists_the_desk_with_break_countdowns()
		{
			var now = DateTime.UtcNow;
			_presence.Setup(x => x.GetDeskAsync(DepartmentId, It.IsAny<DateTime>())).ReturnsAsync(new DispatcherDeskSnapshot
			{
				Enabled = true,
				MinimumAvailable = 2,
				AvailableCount = 1,
				Members = new List<DispatcherDeskMember>
				{
					new DispatcherDeskMember { UserId = Colleague, Name = "Col League", DisplayState = DispatcherDisplayStates.Available, IsOnDuty = true, ActiveItemCount = 1 },
					new DispatcherDeskMember
					{
						UserId = Other, Name = "Oth Er", DisplayState = DispatcherDisplayStates.OnBreak, IsOnDuty = true,
						ActiveBreak = new DispatcherBreak { BreakType = (int)DispatcherBreakTypes.Meal, DurationMinutes = 30, StartedOn = now.AddMinutes(-20), ExpectedReturnOn = now.AddMinutes(10) }
					}
				},
				Queue = new List<DispatcherQueueItem> { new DispatcherQueueItem { State = (int)DispatcherQueueItemStates.Queued } }
			});

			var model = (await _controller.OnDuty()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<OnDutyView>().Subject;

			model.Dispatch.Should().NotBeNull();
			model.Dispatch.BelowMinimum.Should().BeTrue();
			model.Dispatch.QueueCount.Should().Be(1);
			var onBreak = model.Dispatch.Dispatchers.Single(x => x.UserId == Other);
			onBreak.BreakType.Should().Be((int)DispatcherBreakTypes.Meal);
			onBreak.BreakMinutesLeft.Should().BeInRange(9, 10);
			model.Dispatch.Dispatchers.Single(x => x.UserId == Colleague).HeldItems.Should().Be(1);
		}

		[Test]
		public async Task OnDuty_still_shows_the_shifts_when_the_desk_cannot_be_read()
		{
			_presence.Setup(x => x.GetDeskAsync(DepartmentId, It.IsAny<DateTime>())).ThrowsAsync(new InvalidOperationException("desk down"));

			var model = (await _controller.OnDuty()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<OnDutyView>().Subject;

			model.Dispatch.Should().BeNull();
		}

		[Test]
		public async Task OnDuty_shows_waiting_work_when_nobody_is_on_the_desk()
		{
			// PR 589: the block used to vanish with no members, hiding the "waiting in queue" label exactly when it matters.
			_presence.Setup(x => x.GetDeskAsync(DepartmentId, It.IsAny<DateTime>())).ReturnsAsync(new DispatcherDeskSnapshot
			{
				Enabled = true,
				Members = new List<DispatcherDeskMember>(),
				Queue = new List<DispatcherQueueItem> { new DispatcherQueueItem { State = (int)DispatcherQueueItemStates.Queued } }
			});

			var model = (await _controller.OnDuty()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<OnDutyView>().Subject;

			model.Dispatch.Should().NotBeNull();
			model.Dispatch.QueueCount.Should().Be(1);
			model.Dispatch.Dispatchers.Should().BeEmpty();
		}

		[Test]
		public async Task OnDuty_leaves_the_desk_block_out_with_no_dispatchers_and_no_work()
		{
			_presence.Setup(x => x.GetDeskAsync(DepartmentId, It.IsAny<DateTime>())).ReturnsAsync(new DispatcherDeskSnapshot
			{
				Enabled = true,
				Members = new List<DispatcherDeskMember>(),
				Queue = new List<DispatcherQueueItem>()
			});

			var model = (await _controller.OnDuty()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<OnDutyView>().Subject;

			model.Dispatch.Should().BeNull();
		}

		[Test]
		public async Task Index_shows_the_desk_menu_and_activity_to_an_on_duty_desk_supervisor_without_the_dispatch_login()
		{
			// PR 589: the Activity action admits CanSuperviseAsync callers; the menu hid it behind the Dispatch login.
			_scope = ShiftManagementScope.None();
			_shifts.Setup(x => x.GetAllShiftsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Shift>());
			_dispatchAccess.Setup(x => x.CanUseDispatchAsync(DepartmentId, Me)).ReturnsAsync(false);
			_presence.Setup(x => x.CanSuperviseAsync(DepartmentId, Me)).ReturnsAsync(true);

			var model = (await _controller.Index()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ShiftsIndexModel>().Subject;

			model.ShowDispatcherActivity.Should().BeTrue();
			model.ShowDispatcherDesk.Should().BeTrue("the board and the planner admit desk supervisors too");
			model.ShowDispatcherDeskSettings.Should().BeFalse();
		}

		[Test]
		public async Task EditShiftDetails_applies_only_the_editors_roster_changes()
		{
			// PR 589: a form opened before another manager added someone must not take them off by submitting its old roster.
			var shift = SetupShift(5, DepartmentId, 10);
			shift.AssignmentType = (int)ShiftAssignmentTypes.Assigned;
			_shifts.Setup(x => x.UpdateShiftAsync(shift, It.IsAny<CancellationToken>())).ReturnsAsync(shift);
			_events.Setup(x => x.SendMessage(It.IsAny<ShiftUpdatedEvent>()));
			CaptureSavedSettings();
			List<(string UserId, bool IsSupervisor)> previous = null, wanted = null;
			_dispatchers.Setup(x => x.UpdateStandingRosterAsync(DepartmentId, 5, It.IsAny<IEnumerable<(string UserId, bool IsSupervisor)>>(),
					It.IsAny<IEnumerable<(string UserId, bool IsSupervisor)>>(), Me, It.IsAny<CancellationToken>()))
				.Callback((int _, int __, IEnumerable<(string UserId, bool IsSupervisor)> before, IEnumerable<(string UserId, bool IsSupervisor)> after, string ___, CancellationToken ____) =>
				{
					previous = before.ToList();
					wanted = after.ToList();
				})
				.ReturnsAsync(DispatcherDeskResult<List<ShiftDispatcher>>.Ok(new List<ShiftDispatcher>()));

			var model = new EditShiftView { Shift = new Shift { ShiftId = 5, StartTime = "19:00", EndTime = "07:00" }, Dispatch = new ShiftDispatchSectionView { IsEnabled = true } };
			var form = DispatchForm(("dispatchRosterEdit", "1"), ("dispatchRosterWas", new StringValues(new[] { Colleague, Other })), ("dispatchSupervisorWas", Other),
				("dispatchRoster", Colleague), ("dispatchSupervisor", Colleague));

			(await _controller.EditShiftDetails(model, form, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			previous.Should().BeEquivalentTo(new[] { (Colleague, false), (Other, true) });
			wanted.Should().BeEquivalentTo(new[] { (Colleague, true) });
			_dispatchers.Verify(x => x.SetStandingRosterAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IEnumerable<(string, bool)>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		#endregion Dispatchers on duty
	}
}
