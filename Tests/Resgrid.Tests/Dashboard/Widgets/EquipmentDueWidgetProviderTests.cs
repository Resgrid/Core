using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Checklists;
using Resgrid.Model.Dashboard;
using Resgrid.Model.Dashboard.Widgets.Readiness;
using Resgrid.Model.Readiness;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services.Dashboard.Widgets.Readiness;
using static Resgrid.Tests.Dashboard.Widgets.ReadinessRecordsWidgetTestSupport;

namespace Resgrid.Tests.Dashboard.Widgets
{
	/// <summary>
	/// equipment.due: a failed read is a widget state or error, never an empty "no classes" result, and counts over part of the inventory are
	/// never shown as totals (PR #595 review).
	/// </summary>
	[TestFixture]
	public class EquipmentDueWidgetProviderTests
	{
		private static Mock<IAssetLifecycleService> Lifecycle(int classes)
		{
			var lifecycle = new Mock<IAssetLifecycleService>();
			var list = new List<AssetClass>();
			for (var i = 0; i < classes; i++) list.Add(new AssetClass());
			lifecycle.Setup(l => l.ClassesAsync(It.IsAny<ChecklistActor>())).ReturnsAsync(list);
			return lifecycle;
		}

		[Test]
		public async Task Counts_the_due_list_by_status()
		{
			var lifecycle = Lifecycle(2);
			lifecycle.Setup(l => l.DueReportAsync(It.IsAny<ChecklistActor>())).ReturnsAsync((new List<AssetDueRow>
			{
				new AssetDueRow { Status = AssetDueStatus.DueSoon }, new AssetDueRow { Status = AssetDueStatus.Overdue }, new AssetDueRow { Status = AssetDueStatus.Overdue }
			}, true));
			var data = (EquipmentDueWidgetData)await new EquipmentDueWidgetProvider(lifecycle.Object).GetDataAsync(Context("equipment.due"), CancellationToken.None);
			data.Classes.Should().Be(2); data.DueSoon.Should().Be(1); data.Overdue.Should().Be(2); data.Failed.Should().Be(0);
		}

		[Test]
		public async Task Counts_over_part_of_the_inventory_are_a_widget_state_not_totals()
		{
			var lifecycle = Lifecycle(1);
			lifecycle.Setup(l => l.DueReportAsync(It.IsAny<ChecklistActor>())).ReturnsAsync((new List<AssetDueRow> { new AssetDueRow { Status = AssetDueStatus.DueSoon } }, false));
			var state = await StateAsync(() => new EquipmentDueWidgetProvider(lifecycle.Object).GetDataAsync(Context("equipment.due"), CancellationToken.None));
			state.Code.Should().Be(DashboardWidgetErrorCodes.Failed);
			state.MessageKey.Should().Be("W.equipment.due.Incomplete");
		}

		[Test]
		public async Task A_permission_refusal_is_the_forbidden_state()
		{
			var lifecycle = Lifecycle(0);
			lifecycle.Setup(l => l.DueReportAsync(It.IsAny<ChecklistActor>())).ThrowsAsync(new WorkOrderException(403, "InventoryPermissionRequired"));
			var state = await StateAsync(() => new EquipmentDueWidgetProvider(lifecycle.Object).GetDataAsync(Context("equipment.due"), CancellationToken.None));
			state.Code.Should().Be(DashboardWidgetErrorCodes.Forbidden);
		}

		[Test]
		public async Task An_inventory_read_failure_is_not_reported_as_an_empty_configuration()
		{
			var lifecycle = Lifecycle(1);
			lifecycle.Setup(l => l.DueReportAsync(It.IsAny<ChecklistActor>())).ThrowsAsync(new WorkOrderException(500, "InventoryOperationFailed"));
			await FluentActions.Awaiting(() => new EquipmentDueWidgetProvider(lifecycle.Object).GetDataAsync(Context("equipment.due"), CancellationToken.None))
				.Should().ThrowAsync<WorkOrderException>("DashboardWidgetDataService turns it into the widget's error state");
		}
	}
}
