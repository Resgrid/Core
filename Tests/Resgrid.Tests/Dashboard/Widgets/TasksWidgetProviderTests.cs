using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.AiDispatch;
using Resgrid.Model.Dashboard;
using Resgrid.Model.Dashboard.Widgets.Workforce;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services.Dashboard;
using Resgrid.Services.Dashboard.Widgets.Workforce;

namespace Resgrid.Tests.Dashboard.Widgets
{
	/// <summary>
	/// Workforce Pro SM10 dashboard widgets: tasks.mine lists the member's open tasks overdue first; tasks.overdue counts the board only for a
	/// seated manager; both are gated by WorkforceTasksUsable (Workforce.Pro offered + Workforce.Tasks) with the Workforce Pro locked card.
	/// </summary>
	[TestFixture]
	public class TasksWidgetProviderTests
	{
		private const int DepartmentId = 12;
		private Mock<IDepartmentTasksService> _tasks;
		private DepartmentTaskModuleAccess _access;

		[SetUp]
		public void SetUp()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true };
			_tasks = new Mock<IDepartmentTasksService>();
			_tasks.Setup(t => t.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(() => _access);
		}

		private static DashboardWidgetContext Context() => new DashboardWidgetContext { DepartmentId = DepartmentId, UserId = "me", Size = DashboardWidgetSizes.M };

		[Test]
		public async Task Mine_lists_overdue_first_and_flags_unclaimed_audience_tasks()
		{
			_tasks.Setup(t => t.GetMyOpenTasksAsync(It.IsAny<DepartmentTaskActor>(), TasksMineWidgetProvider.Take)).ReturnsAsync(new List<DepartmentTaskSummary>
			{
				new DepartmentTaskSummary { Id = "later", Title = "Later", State = 1, AudienceKind = (int)DepartmentTaskAudienceKinds.Person, ClaimedByUserId = "me", DueOn = DateTime.UtcNow.AddDays(2), CategoryColor = "#1ab394" },
				new DepartmentTaskSummary { Id = "late", Title = "Late", State = 2, AudienceKind = (int)DepartmentTaskAudienceKinds.Person, ClaimedByUserId = "me", DueOn = DateTime.UtcNow.AddHours(-1), Overdue = true },
				new DepartmentTaskSummary { Id = "role", Title = "Role", State = 1, AudienceKind = (int)DepartmentTaskAudienceKinds.Role, AudienceId = "4", CategoryColor = "javascript:alert(1)" }
			});

			var data = (TasksMineWidgetData)await new TasksMineWidgetProvider(_tasks.Object).GetDataAsync(Context(), CancellationToken.None);

			data.Open.Should().Be(3);
			data.Overdue.Should().Be(1);
			data.Items[0].Id.Should().Be("late");
			data.Items.Should().ContainSingle(i => i.Unclaimed).Which.Id.Should().Be("role");
			data.Items.Should().ContainSingle(i => i.Id == "role").Which.CategoryColor.Should().BeNull("only #rrggbb reaches the client");
			data.HasMore.Should().BeFalse();
		}

		[Test]
		public async Task Mine_is_empty_when_tasks_are_not_offered_or_refused()
		{
			_access = new DepartmentTaskModuleAccess { Offered = false };
			var data = (TasksMineWidgetData)await new TasksMineWidgetProvider(_tasks.Object).GetDataAsync(Context(), CancellationToken.None);
			data.Items.Should().BeEmpty();
			_tasks.Verify(t => t.GetMyOpenTasksAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>()), Times.Never);

			_tasks.Setup(t => t.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ThrowsAsync(new DepartmentTaskException(403, "MembershipRequired"));
			data = (TasksMineWidgetData)await new TasksMineWidgetProvider(_tasks.Object).GetDataAsync(Context(), CancellationToken.None);
			data.Open.Should().Be(0);
		}

		[Test]
		public async Task Overdue_counts_only_for_a_seated_manager()
		{
			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HasManagePermission = true, HoldsSeat = false };
			var data = (TasksOverdueWidgetData)await new TasksOverdueWidgetProvider(_tasks.Object).GetDataAsync(Context(), CancellationToken.None);
			data.CanManage.Should().BeFalse();
			data.SeatMissing.Should().BeTrue();
			_tasks.Verify(t => t.GetBoardCountsAsync(It.IsAny<DepartmentTaskActor>()), Times.Never);

			_access = new DepartmentTaskModuleAccess { Offered = true, Writable = true, HasManagePermission = true, HoldsSeat = true };
			_tasks.Setup(t => t.GetBoardCountsAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(new DepartmentTaskBoardCounts { Open = 9, Overdue = 2, Blocked = 1, NeedsOwner = 1, AwaitingVerification = 3 });
			data = (TasksOverdueWidgetData)await new TasksOverdueWidgetProvider(_tasks.Object).GetDataAsync(Context(), CancellationToken.None);
			data.CanManage.Should().BeTrue();
			data.Overdue.Should().Be(2);
			data.AwaitingVerification.Should().Be(3);
		}

		[Test]
		public void Both_widgets_are_gated_by_workforce_tasks_with_the_workforce_pro_locked_card()
		{
			foreach (var key in new[] { "tasks.mine", "tasks.overdue" })
			{
				var definition = DashboardWidgetCatalog.Find(key);
				definition.Should().NotBeNull(key);
				definition.Gates.Access.Should().Contain(DashboardAccessChecks.WorkforceTasksUsable);
				definition.Gates.Addon.Should().Be(PlanAddonTypes.WorkforcePro);
			}
			var overdue = DashboardWidgetCatalog.Find("tasks.overdue").Gates;
			overdue.Permissions.Should().Equal(new[] { PermissionTypes.ManageTasks }, "the board widget is for holders of Manage tasks (SM10b gate fix)");
			overdue.Role.Should().Be(DashboardRoles.None, "the role stand-in is gone now that the permission lookup knows the Workforce Pro catalog");
			DashboardWidgetCatalog.ReferencedPermissions.Should().Contain(PermissionTypes.ManageTasks);
		}

		/// <summary>RecordsAuthorizationService.HasPermissionAsync evaluates Manage tasks through WorkforceProPermissionCatalog: no row means
		/// department and group admins; a row's action and roles are honoured; Records descriptors are unchanged.</summary>
		[TestCase(null, true, false, true)]
		[TestCase(null, false, false, false)]
		[TestCase((int)PermissionActions.DepartmentAdminsOnly, true, false, false)]
		[TestCase((int)PermissionActions.DepartmentAdminsAndSelectRoles, false, true, true)]
		public async Task Manage_tasks_resolves_through_the_workforce_pro_catalog(int? action, bool groupAdmin, bool inRole, bool expected)
		{
			const string user = "officer";
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentMemberAsync(user, DepartmentId, It.IsAny<bool>())).ReturnsAsync(new DepartmentMember { UserId = user, DepartmentId = DepartmentId });
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, ManagingUserId = "owner" });
			var permissions = new Mock<IPermissionsService>();
			permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.ManageTasks))
				.ReturnsAsync(action.HasValue ? new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.ManageTasks, Action = action.Value, Data = "9" } : null);
			var groups = new Mock<IDepartmentGroupsService>();
			var group = new DepartmentGroup { DepartmentGroupId = 3, DepartmentId = DepartmentId, Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = user, IsAdmin = groupAdmin, DepartmentGroupId = 3 } } };
			groups.Setup(g => g.GetGroupForUserAsync(user, DepartmentId)).ReturnsAsync(group);
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetRolesForUserAsync(user, DepartmentId)).ReturnsAsync(inRole ? new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 9, DepartmentId = DepartmentId } } : new List<PersonnelRole>());

			var service = (IRecordsAuthorizationService)Activator.CreateInstance(typeof(Resgrid.Services.Records.RecordsAuthorizationService),
				typeof(Resgrid.Services.Records.RecordsAuthorizationService).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First().GetParameters().Select(p =>
					p.ParameterType == typeof(IDepartmentsService) ? departments.Object
					: p.ParameterType == typeof(IPermissionsService) ? permissions.Object
					: p.ParameterType == typeof(IDepartmentGroupsService) ? groups.Object
					: p.ParameterType == typeof(IPersonnelRolesService) ? roles.Object
					: p.ParameterType.IsInterface ? ((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType))).Object
					: p.ParameterType.IsGenericType && p.ParameterType.GetGenericTypeDefinition() == typeof(Lazy<>)
						? Activator.CreateInstance(p.ParameterType, ((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType.GetGenericArguments()[0]))).Object)
						: p.HasDefaultValue ? p.DefaultValue : null).ToArray());

			(await service.HasPermissionAsync(user, DepartmentId, PermissionTypes.ManageTasks)).Should().Be(expected);
		}

		[TestCase(true, true, true)]
		[TestCase(true, false, false)]
		[TestCase(false, true, false)]
		public async Task WorkforceTasksUsable_needs_workforce_pro_offered_and_the_tasks_flag(bool offered, bool tasksFlag, bool expected)
		{
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.WorkforceTasks, DepartmentId, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(tasksFlag);
			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(s => s.GetDepartmentModuleSettingsAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings());
			var workforcePro = new Mock<IWorkforceProAccessService>();
			workforcePro.Setup(w => w.IsOfferedAsync(DepartmentId)).ReturnsAsync(offered);
			var service = new DashboardEntitlementService(flags.Object, settings.Object, Mock.Of<IReadinessAccessService>(), Mock.Of<IRecordsCutoverService>(),
				Mock.Of<IBusinessOperationsAccessService>(), Mock.Of<IIncidentBackOfficeAccessService>(), Mock.Of<IEnhancedAiAccessService>(), Mock.Of<IVoiceService>(),
				Mock.Of<IAiDispatchAdminService>(), Mock.Of<INerisProfileService>(), Mock.Of<IRecordsAuthorizationService>(), Mock.Of<IPermissionsService>(),
				Mock.Of<IPersonnelRolesService>(), Mock.Of<IDepartmentDataProtectionService>(), Mock.Of<IDedicatedNumberAccessService>(), workforcePro.Object);
			var viewer = new DashboardViewer { DepartmentId = DepartmentId, UserId = "me" };

			await service.CompleteViewerForWidgetAsync(viewer, DashboardWidgetCatalog.Find("tasks.mine"));

			viewer.Access[DashboardAccessChecks.WorkforceTasksUsable].Should().Be(expected);
			service.IsVisible(DashboardWidgetCatalog.Find("tasks.mine"), viewer).Should().Be(expected);
		}
	}
}
