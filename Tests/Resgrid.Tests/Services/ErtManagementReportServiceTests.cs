using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Checklists;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Providers;
using Resgrid.Model.Readiness;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>The ERT management report's figures (G11 MR2): the checklist and equipment counts follow their sources (PR #595 review).</summary>
	[TestFixture]
	public class ErtManagementReportServiceTests
	{
		private const int Department = 31;
		private static readonly DateTime From = new DateTime(2026, 10, 29, 0, 0, 0, DateTimeKind.Utc);
		private static readonly DateTime Until = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);

		private static ChecklistReportEntry Entry(bool completed, bool onTime) => new ChecklistReportEntry
		{
			Expected = true, Completed = completed, OnTime = onTime, Missed = !onTime, DueUtc = Until.AddDays(-3)
		};

		private static (ErtManagementReportService Service, Mock<IAssetLifecycleService> Lifecycle) Build(ChecklistComplianceSummary compliance)
		{
			var access = new Mock<IReadinessAccessService>();
			access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(true);
			var checklists = new Mock<IChecklistsService>();
			checklists.Setup(c => c.GetComplianceSummaryAsync(It.IsAny<ChecklistActor>(), It.IsAny<ChecklistReportQuery>())).ReturnsAsync(compliance);
			var orders = new Mock<IWorkOrderReportingService>();
			orders.Setup(o => o.GetWorkOrderStatsAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderReportQuery>())).ReturnsAsync(new WorkOrderStats { Open = 4, Overdue = 1 });
			var fire = new Mock<IFireProtectionService>();
			fire.Setup(f => f.IsAvailableAsync(Department)).ReturnsAsync(false);
			var lifecycle = new Mock<IAssetLifecycleService>();
			var service = new ErtManagementReportService(access.Object, checklists.Object, orders.Object, fire.Object, lifecycle.Object, Mock.Of<IScheduledTasksService>(),
				Mock.Of<IUsersService>(), Mock.Of<IUserProfileService>(), Mock.Of<IDepartmentsService>(), Mock.Of<IPdfProvider>());
			return (service, lifecycle);
		}

		private static ChecklistActor Actor => new ChecklistActor { DepartmentId = Department, UserId = "manager" };

		[Test]
		public async Task A_late_check_counts_as_done_and_as_missed_like_the_compliance_report()
		{
			var compliance = new ChecklistComplianceSummary { Entries = new List<ChecklistReportEntry> { Entry(true, true), Entry(true, false), Entry(false, false) } };
			var (service, lifecycle) = Build(compliance);
			lifecycle.Setup(l => l.DueReportAsync(It.IsAny<ChecklistActor>())).ReturnsAsync((new List<AssetDueRow>(), true));
			var report = await service.BuildAsync(Actor, From, Until);
			report.ChecksExpected.Should().Be(3);
			report.ChecksDone.Should().Be(2);
			report.ChecksMissed.Should().Be(2, "the late check and the undone one are both missed");
		}

		[Test]
		public async Task Checklist_figures_are_unavailable_when_the_summary_left_restricted_checks_out()
		{
			var compliance = new ChecklistComplianceSummary
			{
				Entries = new List<ChecklistReportEntry> { Entry(true, true) }, UnavailableSources = new List<string> { "RestrictedChecklistResults" }
			};
			var (service, lifecycle) = Build(compliance);
			lifecycle.Setup(l => l.DueReportAsync(It.IsAny<ChecklistActor>())).ReturnsAsync((new List<AssetDueRow>(), true));
			var report = await service.BuildAsync(Actor, From, Until);
			report.ChecksExpected.Should().BeNull("the visible checks are not the whole picture");
			report.ChecksDone.Should().BeNull();
			report.ChecksMissed.Should().BeNull("a restricted missed check would otherwise read as zero missed");
		}

		[Test]
		public async Task Equipment_figures_are_unavailable_when_a_class_holds_more_assets_than_the_report_reads()
		{
			var (service, lifecycle) = Build(new ChecklistComplianceSummary());
			var due = new List<AssetDueRow> { new AssetDueRow { Status = AssetDueStatus.Overdue }, new AssetDueRow { Status = AssetDueStatus.Failed } };
			lifecycle.Setup(l => l.DueReportAsync(It.IsAny<ChecklistActor>())).ReturnsAsync((due, false));
			var partial = await service.BuildAsync(Actor, From, Until);
			partial.EquipmentOverdue.Should().BeNull("a partial count would understate overdue and failed equipment");
			partial.EquipmentFailed.Should().BeNull();
			lifecycle.Setup(l => l.DueReportAsync(It.IsAny<ChecklistActor>())).ReturnsAsync((due, true));
			var complete = await service.BuildAsync(Actor, From, Until);
			complete.EquipmentOverdue.Should().Be(1);
			complete.EquipmentFailed.Should().Be(1);
			complete.EquipmentDueSoon.Should().Be(0);
		}
	}
}
