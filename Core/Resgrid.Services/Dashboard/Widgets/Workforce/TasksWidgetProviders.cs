using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Dashboard;
using Resgrid.Model.Dashboard.Widgets.Workforce;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;

namespace Resgrid.Services.Dashboard.Widgets.Workforce
{
	/// <summary>
	/// tasks.mine (Workforce Pro SM10, shifts plan §11.4): IDepartmentTasksService.GetMyOpenTasksAsync for the viewer, overdue first.
	/// Two service calls (the module access, cached per scope, and the list); operational fields only, so no protected-data grant.
	/// </summary>
	[DashboardWidget("tasks.mine")]
	public class TasksMineWidgetProvider : IDashboardWidgetDataProvider
	{
		public const int Take = 10;
		private static readonly Regex HexColor = new Regex("^#[0-9a-fA-F]{6}$", RegexOptions.CultureInvariant);
		private readonly IDepartmentTasksService _tasks;

		public TasksMineWidgetProvider(IDepartmentTasksService tasks) { _tasks = tasks; }

		public async Task<object> GetDataAsync(DashboardWidgetContext context, CancellationToken cancellationToken)
		{
			var actor = TasksWidgetSupport.Actor(context);
			try
			{
				var access = await _tasks.GetAccessAsync(actor);
				if (access == null || !access.Offered)
					return new TasksMineWidgetData();

				var rows = (await _tasks.GetMyOpenTasksAsync(actor, Take) ?? new List<DepartmentTaskSummary>()).Where(t => t != null).ToList();
				var items = rows
					.OrderByDescending(t => t.Overdue)
					.ThenBy(t => t.DueOn.HasValue ? 0 : 1).ThenBy(t => t.DueOn)
					.ThenByDescending(t => t.Priority)
					.Select(t => new TasksMineItem
					{
						Id = t.Id, Number = t.DisplayNumber, Title = t.Title, State = t.State, Priority = t.Priority, DueOn = t.DueOn, Overdue = t.Overdue,
						Unclaimed = string.IsNullOrWhiteSpace(t.ClaimedByUserId) && t.AudienceKind != (int)DepartmentTaskAudienceKinds.Person,
						CategoryName = t.CategoryName, CategoryColor = t.CategoryColor != null && HexColor.IsMatch(t.CategoryColor) ? t.CategoryColor : null
					}).ToList();
				return new TasksMineWidgetData
				{
					Open = items.Count, Overdue = items.Count(i => i.Overdue), HasMore = rows.Count >= Take, ReadOnly = access.ReadOnly, Items = items
				};
			}
			catch (DepartmentTaskException)
			{
				return new TasksMineWidgetData();
			}
		}
	}

	/// <summary>
	/// tasks.overdue (Workforce Pro SM10, managers): IDepartmentTasksService.GetBoardCountsAsync when the viewer may open the board (Manage tasks,
	/// a seat of their own, licensed); otherwise the flags the widget explains itself with. At most two service calls.
	/// </summary>
	[DashboardWidget("tasks.overdue")]
	public class TasksOverdueWidgetProvider : IDashboardWidgetDataProvider
	{
		private readonly IDepartmentTasksService _tasks;

		public TasksOverdueWidgetProvider(IDepartmentTasksService tasks) { _tasks = tasks; }

		public async Task<object> GetDataAsync(DashboardWidgetContext context, CancellationToken cancellationToken)
		{
			var actor = TasksWidgetSupport.Actor(context);
			try
			{
				var access = await _tasks.GetAccessAsync(actor);
				if (access == null || !access.Offered)
					return new TasksOverdueWidgetData();

				var data = new TasksOverdueWidgetData
				{
					CanManage = access.CanManage, ReadOnly = access.ReadOnly, SeatMissing = access.Writable && access.HasManagePermission && !access.HoldsSeat
				};
				if (!access.CanManage)
					return data;

				var counts = await _tasks.GetBoardCountsAsync(actor) ?? new DepartmentTaskBoardCounts();
				data.Open = counts.Open; data.Overdue = counts.Overdue; data.Blocked = counts.Blocked; data.NeedsOwner = counts.NeedsOwner;
				data.AwaitingVerification = counts.AwaitingVerification;
				return data;
			}
			catch (DepartmentTaskException)
			{
				return new TasksOverdueWidgetData();
			}
		}
	}

	internal static class TasksWidgetSupport
	{
		/// <summary>The viewer as a task actor. Widgets show operational fields only, so no grant travels (plan §9A.4 keeps it for protected reads).</summary>
		public static DepartmentTaskActor Actor(DashboardWidgetContext context) =>
			new DepartmentTaskActor { DepartmentId = context.DepartmentId, UserId = context.UserId };
	}
}
