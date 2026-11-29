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
	/// <summary>equipment.due: a failed read is a widget state or error, never an empty "no classes" result (PR #595 review).</summary>
	[TestFixture]
	public class EquipmentDueWidgetProviderTests
	{
		[Test]
		public async Task Counts_the_due_list_by_status()
		{
			var lifecycle = new Mock<IAssetLifecycleService>();
			lifecycle.Setup(l => l.ClassesAsync(It.IsAny<ChecklistActor>())).ReturnsAsync(new List<AssetClass> { new AssetClass(), new AssetClass() });
			lifecycle.Setup(l => l.DueAsync(It.IsAny<ChecklistActor>(), null, false)).ReturnsAsync(new List<AssetDueRow>
			{
				new AssetDueRow { Status = AssetDueStatus.DueSoon }, new AssetDueRow { Status = AssetDueStatus.Overdue }, new AssetDueRow { Status = AssetDueStatus.Overdue }
			});
			var data = (EquipmentDueWidgetData)await new EquipmentDueWidgetProvider(lifecycle.Object).GetDataAsync(Context("equipment.due"), CancellationToken.None);
			data.Classes.Should().Be(2); data.DueSoon.Should().Be(1); data.Overdue.Should().Be(2); data.Failed.Should().Be(0);
		}

		[Test]
		public async Task A_permission_refusal_is_the_forbidden_state()
		{
			var lifecycle = new Mock<IAssetLifecycleService>();
			lifecycle.Setup(l => l.ClassesAsync(It.IsAny<ChecklistActor>())).ReturnsAsync(new List<AssetClass>());
			lifecycle.Setup(l => l.DueAsync(It.IsAny<ChecklistActor>(), null, false)).ThrowsAsync(new WorkOrderException(403, "InventoryPermissionRequired"));
			var state = await StateAsync(() => new EquipmentDueWidgetProvider(lifecycle.Object).GetDataAsync(Context("equipment.due"), CancellationToken.None));
			state.Code.Should().Be(DashboardWidgetErrorCodes.Forbidden);
		}

		[Test]
		public async Task An_inventory_read_failure_is_not_reported_as_an_empty_configuration()
		{
			var lifecycle = new Mock<IAssetLifecycleService>();
			lifecycle.Setup(l => l.ClassesAsync(It.IsAny<ChecklistActor>())).ReturnsAsync(new List<AssetClass> { new AssetClass() });
			lifecycle.Setup(l => l.DueAsync(It.IsAny<ChecklistActor>(), null, false)).ThrowsAsync(new WorkOrderException(500, "InventoryOperationFailed"));
			await FluentActions.Awaiting(() => new EquipmentDueWidgetProvider(lifecycle.Object).GetDataAsync(Context("equipment.due"), CancellationToken.None))
				.Should().ThrowAsync<WorkOrderException>("DashboardWidgetDataService turns it into the widget's error state");
		}
	}
}
