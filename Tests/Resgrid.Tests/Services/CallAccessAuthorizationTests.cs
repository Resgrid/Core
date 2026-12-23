using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// The call checks ask about the department that owns the call, whichever department is the member's active one, and the
	/// call lists' delete and close answers are the single-call checks' answers.
	/// </summary>
	[TestFixture]
	public class CallAccessAuthorizationTests
	{
		private const int DepartmentId = 3;
		private const int ActiveDepartmentId = 4;
		private const int DispatchedGroupId = 5;
		private const int OtherGroupId = 6;
		private const int RoleId = 21;

		private Mock<IDepartmentsService> _departments;
		private Mock<ICallsService> _calls;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IPermissionsService> _permissions;
		private Mock<IDispatchScopeService> _scope;
		private AuthorizationService _service;
		private List<Call> _rows;

		[SetUp]
		public void SetUp()
		{
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department
			{
				DepartmentId = DepartmentId,
				ManagingUserId = "owner",
				Members = new[] { "admin", "group-admin", "on-call", "off-call", "no-group" }
					.Select(id => new DepartmentMember { DepartmentId = DepartmentId, UserId = id, IsAdmin = id == "admin" }).ToList()
			});
			// Every member also belongs to another department, and that one is active.
			_departments.Setup(x => x.GetDepartmentByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = ActiveDepartmentId });
			_departments.Setup(x => x.GetDepartmentMemberAsync(It.IsAny<string>(), DepartmentId, It.IsAny<bool>())).ReturnsAsync((string userId, int _, bool __) =>
				userId == "stranger" || userId == "owner" ? null : new DepartmentMember { DepartmentId = DepartmentId, UserId = userId, IsDisabled = userId == "disabled" });

			_groups = new Mock<IDepartmentGroupsService>();
			_groups.Setup(x => x.GetGroupForUserAsync(It.IsAny<string>(), DepartmentId)).ReturnsAsync((string userId, int _) => userId switch
			{
				"on-call" => Group(DispatchedGroupId, userId, false),
				"group-admin" => Group(DispatchedGroupId, userId, true),
				"off-call" => Group(OtherGroupId, userId, false),
				_ => null
			});
			_roles = new Mock<IPersonnelRolesService>();
			_roles.Setup(x => x.GetRolesForUserAsync(It.IsAny<string>(), DepartmentId)).ReturnsAsync((string userId, int _) =>
				userId == "on-call" ? new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = RoleId } } : new List<PersonnelRole>());

			var rule = new PermissionsService(Mock.Of<IPermissionsRepository>(), Mock.Of<IUsersService>(), Mock.Of<IDepartmentGroupsService>());
			_permissions = new Mock<IPermissionsService>();
			_permissions.Setup(x => x.IsUserAllowed(It.IsAny<Permission>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<List<PersonnelRole>>()))
				.Returns((Permission p, int d, int? s, int? u, bool a, bool g, List<PersonnelRole> r) => rule.IsUserAllowed(p, d, s, u, a, g, r));

			_rows = new List<Call>
			{
				new Call { CallId = 1, DepartmentId = DepartmentId },
				new Call { CallId = 2, DepartmentId = DepartmentId },
				new Call { CallId = 3, DepartmentId = DepartmentId },
				new Call { CallId = 4, DepartmentId = ActiveDepartmentId }
			};
			_calls = new Mock<ICallsService>();
			_calls.Setup(x => x.GetCallByIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((int id, bool _) => _rows.FirstOrDefault(x => x.CallId == id));
			_calls.Setup(x => x.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), true, It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call c, bool _, bool __, bool ___, bool ____, bool _____, bool ______, bool _______, bool ________, bool _________, bool __________) =>
				{
					// The group the call went to; the second call went to nobody's group.
					c.GroupDispatches = c.CallId == 2 ? new List<CallDispatchGroup>() : new List<CallDispatchGroup> { new CallDispatchGroup { DepartmentGroupId = DispatchedGroupId } };
					return c;
				});

			// The third call is outside the area of everyone but the department admins.
			static bool InScope(string userId, Call call) => call.CallId != 3 || userId == "admin" || userId == "owner";
			_scope = new Mock<IDispatchScopeService>();
			_scope.Setup(x => x.CanUserAccessCallAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<Call>())).ReturnsAsync((int _, string userId, Call call) => InScope(userId, call));
			_scope.Setup(x => x.FilterCallsForUserAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<List<Call>>()))
				.ReturnsAsync((int _, string userId, List<Call> calls) => calls.Where(c => InScope(userId, c)).ToList());

			_service = new AuthorizationService(_departments.Object, Mock.Of<IInvitesService>(), _calls.Object, Mock.Of<IMessageService>(),
				Mock.Of<IWorkLogsService>(), Mock.Of<ISubscriptionsService>(), _groups.Object, _roles.Object, Mock.Of<IUnitsService>(),
				_permissions.Object, Mock.Of<ICalendarService>(), Mock.Of<IProtocolsService>(), Mock.Of<IShiftsService>(), Mock.Of<ICustomStateService>(),
				Mock.Of<ICertificationService>(), Mock.Of<IDocumentsService>(), Mock.Of<INotesService>(), Mock.Of<ICacheProvider>(), Mock.Of<IContactsService>(),
				Mock.Of<IEventAggregator>(), _scope.Object);
		}

		private static DepartmentGroup Group(int id, string userId, bool isAdmin) => new DepartmentGroup
		{
			DepartmentGroupId = id, DepartmentId = DepartmentId, Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = userId, IsAdmin = isAdmin } }
		};

		[TestCase("on-call", true)]
		[TestCase("owner", true)]
		[TestCase("disabled", false)]
		[TestCase("stranger", false)]
		public async Task A_call_is_viewable_by_members_of_its_own_department_whichever_department_is_active(string userId, bool expected)
		{
			(await _service.CanUserViewCallAsync(userId, 1)).Should().Be(expected);
		}

		[Test]
		public async Task A_call_outside_the_members_area_is_not_viewable()
		{
			(await _service.CanUserViewCallAsync("on-call", 3)).Should().BeFalse();
			(await _service.CanUserViewCallAsync("admin", 3)).Should().BeTrue();
		}

		[Test]
		public async Task An_admin_edits_a_call_of_a_department_that_is_not_the_active_one()
		{
			(await _service.CanUserEditCallAsync("admin", 1)).Should().BeTrue();
			(await _service.CanUserEditCallAsync("stranger", 1)).Should().BeFalse();
		}

		[Test]
		public async Task The_list_answers_delete_and_close_exactly_as_the_single_call_checks_do(
			[Values("owner", "admin", "group-admin", "on-call", "off-call", "no-group", "stranger")] string userId,
			[Values(PermissionActions.DepartmentAdminsOnly, PermissionActions.DepartmentAndGroupAdmins, PermissionActions.DepartmentAdminsAndSelectRoles, PermissionActions.Everyone)] PermissionActions deleteAction,
			[Values(true, false)] bool lockDelete,
			[Values(true, false)] bool lockClose)
		{
			_permissions.Setup(x => x.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.DeleteCall))
				.ReturnsAsync(new Permission { Action = (int)deleteAction, LockToGroup = lockDelete, Data = RoleId.ToString() });
			_permissions.Setup(x => x.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.CloseCall))
				.ReturnsAsync(new Permission { Action = (int)PermissionActions.Everyone, LockToGroup = lockClose });

			var rights = await _service.GetCallDeleteAndCloseRightsAsync(userId, DepartmentId, _rows);

			foreach (var callId in new[] { 1, 2, 3 })
			{
				var answer = rights.GetValueOrDefault(callId);
				answer.CanDelete.Should().Be(await _service.CanUserDeleteCallAsync(userId, callId, DepartmentId), $"delete, call {callId}");
				answer.CanClose.Should().Be(await _service.CanUserCloseCallAsync(userId, callId, DepartmentId), $"close, call {callId}");
			}

			rights.Should().NotContainKey(4, "it belongs to another department");
		}

		[Test]
		public async Task The_list_reads_the_member_and_the_permissions_once()
		{
			var rights = await _service.GetCallDeleteAndCloseRightsAsync("on-call", DepartmentId, _rows);

			rights.Keys.Should().BeEquivalentTo(new[] { 1, 2 });
			_groups.Verify(x => x.GetGroupForUserAsync("on-call", DepartmentId), Times.Once);
			_roles.Verify(x => x.GetRolesForUserAsync("on-call", DepartmentId), Times.Once);
			_permissions.Verify(x => x.GetPermissionByDepartmentTypeAsync(DepartmentId, It.IsAny<PermissionTypes>()), Times.Exactly(2));
			_calls.Verify(x => x.GetCallByIdAsync(It.IsAny<int>(), It.IsAny<bool>()), Times.Never);
		}
	}
}
