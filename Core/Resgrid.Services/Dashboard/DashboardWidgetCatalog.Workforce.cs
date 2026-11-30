using System.Collections.Generic;
using Resgrid.Model;
using Resgrid.Model.Dashboard;

namespace Resgrid.Services.Dashboard
{
	public static partial class DashboardWidgetCatalog
	{
		/// <summary>
		/// Workforce Pro widgets (shifts-scheduling-modernization-plan.md §11.4). The catalog's categories are fixed, so they sit in
		/// Planning beside the shift widgets. Gated like the Tasks navigation (Workforce.Pro offered + Workforce.Tasks); a department
		/// administrator whose department is offered Workforce Pro without holding it sees the locked card.
		/// </summary>
		private static IEnumerable<DashboardWidgetDefinition> WorkforceWidgets()
		{
			yield return new DashboardWidgetDefinition
			{
				Key = "tasks.mine",
				Category = DashboardWidgetCategories.Planning,
				Icon = "fa-check-square",
				ModuleUrl = "/User/Tasks",
				AllowedSizes = Sizes(DashboardWidgetSizes.S, DashboardWidgetSizes.M, DashboardWidgetSizes.L),
				DefaultSize = DashboardWidgetSizes.M,
				DefaultRefreshSeconds = 120,
				Settings = System.Array.Empty<DashboardWidgetSetting>(),
				Gates = new DashboardWidgetGates { Access = new[] { DashboardAccessChecks.WorkforceTasksUsable }, Addon = PlanAddonTypes.WorkforcePro }
			};

			// Managers: the board's counts, offered to holders of Manage tasks (RecordsAuthorizationService.HasPermissionAsync evaluates the
			// WorkforceProPermissionCatalog descriptor: the department's row, or department and group admins without one). The provider asks the
			// service for the rest (the viewer's own seat D33, the licence) and says which is missing instead of showing zeros.
			yield return new DashboardWidgetDefinition
			{
				Key = "tasks.overdue",
				Category = DashboardWidgetCategories.Planning,
				Icon = "fa-tasks",
				ModuleUrl = "/User/Tasks/Board",
				AllowedSizes = Sizes(DashboardWidgetSizes.S, DashboardWidgetSizes.M),
				DefaultSize = DashboardWidgetSizes.S,
				DefaultRefreshSeconds = 300,
				Settings = System.Array.Empty<DashboardWidgetSetting>(),
				Gates = new DashboardWidgetGates
				{
					Access = new[] { DashboardAccessChecks.WorkforceTasksUsable },
					Permissions = new[] { PermissionTypes.ManageTasks },
					Addon = PlanAddonTypes.WorkforcePro
				}
			};
		}
	}
}
