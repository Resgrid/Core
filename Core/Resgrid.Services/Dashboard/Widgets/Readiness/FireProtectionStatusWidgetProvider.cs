using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Dashboard;
using Resgrid.Model.Dashboard.Widgets.Readiness;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;

namespace Resgrid.Services.Dashboard.Widgets.Readiness
{
	/// <summary>fireProtection.status (Industrial ERT G11 MR1): IFireProtectionService.BoardAsync counts for the viewer (every member reads the board).</summary>
	[DashboardWidget("fireProtection.status")]
	public class FireProtectionStatusWidgetProvider : IDashboardWidgetDataProvider
	{
		private readonly IFireProtectionService _fire;
		public FireProtectionStatusWidgetProvider(IFireProtectionService fire) { _fire = fire; }

		public async Task<object> GetDataAsync(DashboardWidgetContext context, CancellationToken cancellationToken)
		{
			var actor = new FireProtectionActor { DepartmentId = context.DepartmentId, UserId = context.UserId };
			// A viewer who cannot read the board sees the widget's forbidden / not-found state, never a board with nothing on it; any other
			// failure reaches the dashboard's error state.
			var board = await ReadinessWidgetSupport.FireProtectionAsync(() => _fire.BoardAsync(actor));
			return new FireProtectionStatusWidgetData
			{
				ActiveImpairments = board.Impairments.Count(i => i.Impairment.State == (int)FireImpairmentState.Active),
				ImpairedSystems = board.ImpairedSystems, NeedsMeasure = board.Impairments.Count(i => i.NeedsMeasure), OverThreshold = board.OverThreshold,
				ActiveWatches = board.Watches.Count, OverdueWatches = board.OverdueWatches, WatchesWithoutWatcher = board.WatchesWithoutWatcher,
				MyWatches = board.Watches.Count(w => w.Mine || w.PendingForMe)
			};
		}
	}

	/// <summary>equipment.due (Industrial ERT G11 MR1): IAssetLifecycleService.DueAsync counts under the viewer's inventory rights.</summary>
	[DashboardWidget("equipment.due")]
	public class EquipmentDueWidgetProvider : IDashboardWidgetDataProvider
	{
		private readonly IAssetLifecycleService _lifecycle;
		public EquipmentDueWidgetProvider(IAssetLifecycleService lifecycle) { _lifecycle = lifecycle; }

		public async Task<object> GetDataAsync(DashboardWidgetContext context, CancellationToken cancellationToken)
		{
			var actor = ReadinessWidgetSupport.ChecklistActor(context);
			// A refusal becomes the widget's forbidden / not-found / protected state and any other failure (an inventory read) its error state,
			// never an empty "no classes" result.
			var classes = await ReadinessWidgetSupport.WorkOrdersAsync(() => _lifecycle.ClassesAsync(actor));
			var due = await ReadinessWidgetSupport.WorkOrdersAsync(() => _lifecycle.DueAsync(actor));
			return new EquipmentDueWidgetData
			{
				Classes = classes.Count, DueSoon = due.Count(d => d.Status == Resgrid.Model.Readiness.AssetDueStatus.DueSoon),
				Overdue = due.Count(d => d.Status == Resgrid.Model.Readiness.AssetDueStatus.Overdue), Failed = due.Count(d => d.Status == Resgrid.Model.Readiness.AssetDueStatus.Failed)
			};
		}
	}
}
