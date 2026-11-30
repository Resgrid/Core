using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Lms;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review (fork E), on the ShiftLogDigestServiceTests harness: no capped read reports a short count as complete (calls, closed work
	/// orders, training), a failed unit lookup is "unavailable" rather than zero, cancellation propagates, inventory lines open the transaction,
	/// task labels follow the viewer's Tasks read policy, and the Records seam computes nothing for a draft read while Workforce.ShiftLog is off.
	/// </summary>
	public partial class ShiftLogDigestServiceTests
	{
		private static ShiftLogDigestSource SourceOf(ShiftLogDigest digest, string key) => digest.Sources.Single(s => s.Key == key);

		// ---------------------------------------------------------------- CR72 calls

		[Test]
		public async Task Pr596_a_group_call_after_the_first_two_thousand_calls_of_the_window_still_counts()
		{
			var calls = Enumerable.Range(0, ShiftLogDigestService.SourceCap).Select(i => new Call
			{
				CallId = 10000 + i, DepartmentId = Dept, LoggedOn = Start.AddMinutes(1), UnitDispatches = new List<CallDispatchUnit>(),
				GroupDispatches = new List<CallDispatchGroup> { new CallDispatchGroup { DepartmentGroupId = OtherGroup } }
			}).ToList();
			calls.Add(new Call { CallId = 99, DepartmentId = Dept, LoggedOn = Start.AddHours(2), UnitDispatches = new List<CallDispatchUnit>(), GroupDispatches = new List<CallDispatchGroup> { new CallDispatchGroup { DepartmentGroupId = GroupId } } });
			_calls.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, Start, End)).ReturnsAsync(calls);

			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			var source = SourceOf(digest, ShiftLogDigestSources.Calls);
			source.Unavailable.Should().BeFalse();
			source.Count.Should().Be(1);
			source.References.Single().Id.Should().Be("99");
		}

		// ---------------------------------------------------------------- CR74 unit lookup failure

		[Test]
		public async Task Pr596_a_failed_unit_lookup_reports_the_unit_scoped_sources_unavailable_not_zero()
		{
			_units.Setup(u => u.GetAllUnitsForGroupAsync(GroupId)).ThrowsAsync(new TimeoutException("units down"));
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);

			foreach (var key in new[]
			{
				ShiftLogDigestSources.Calls, ShiftLogDigestSources.UnitStatusChanges, ShiftLogDigestSources.UnitsOutOfService, ShiftLogDigestSources.ChecklistsDone,
				ShiftLogDigestSources.ChecklistsMissed, ShiftLogDigestSources.TasksDone, ShiftLogDigestSources.TasksOverdue, ShiftLogDigestSources.InventoryUsage,
				ShiftLogDigestSources.WorkOrdersOpened, ShiftLogDigestSources.WorkOrdersClosed
			})
				SourceOf(digest, key).Unavailable.Should().BeTrue(key + " is scoped by the group's units");
			SourceOf(digest, ShiftLogDigestSources.TrainingSessions).Unavailable.Should().BeFalse("training is the crew's, not the units'");
			(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.OpenTasks)).Sources.Single().Unavailable.Should().BeTrue();
		}

		[Test]
		public async Task Pr596_a_group_without_units_is_an_empty_lookup_not_a_failed_one()
		{
			_units.Setup(u => u.GetAllUnitsForGroupAsync(GroupId)).ReturnsAsync(new List<Unit>());
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			SourceOf(digest, ShiftLogDigestSources.UnitStatusChanges).Should().Match<ShiftLogDigestSource>(s => !s.Unavailable && s.Count == 0);
			SourceOf(digest, ShiftLogDigestSources.Calls).Should().Match<ShiftLogDigestSource>(s => !s.Unavailable && s.Count == 1, "call 12 was dispatched to the station");
		}

		// ---------------------------------------------------------------- CR75 cancellation

		[Test]
		public async Task Pr596_an_already_cancelled_request_reads_nothing_and_is_cancelled()
		{
			using var cts = new CancellationTokenSource();
			cts.Cancel();
			await FluentActions.Awaiting(() => _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
			await FluentActions.Awaiting(() => _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
			_units.Verify(u => u.GetAllUnitsForGroupAsync(It.IsAny<int>()), Times.Never());
			_calls.Verify(c => c.GetAllCallsByDepartmentDateRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never());
		}

		[Test]
		public async Task Pr596_a_cancellation_during_a_source_propagates_instead_of_an_unavailable_section()
		{
			using var cts = new CancellationTokenSource();
			_calls.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, Start, End)).Returns(() => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });
			await FluentActions.Awaiting(() => _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity, cts.Token)).Should().ThrowAsync<OperationCanceledException>();
			_states.Verify(s => s.GetAllStatesForUnitInDateRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never(), "nothing after the cancellation");
		}

		// ---------------------------------------------------------------- CR76 closed work orders

		[Test]
		public async Task Pr596_a_work_order_closed_in_the_window_counts_whatever_its_number_order()
		{
			// An old, low-numbered order closed during the window; newer orders closed long before it. The number-ordered list is never read.
			_store.WorkOrders.Add(new WorkOrder { Id = "w-old", DepartmentId = Dept, Status = (int)WorkOrderStatus.Closed, ClosedOn = Start.AddHours(3), TargetUnitId = 1, NumberYear = 2020, NumberSequence = 1 });
			_store.WorkOrders.Add(new WorkOrder { Id = "w-other-group", DepartmentId = Dept, Status = (int)WorkOrderStatus.Closed, ClosedOn = Start.AddHours(3), TargetGroupId = OtherGroup });
			_store.WorkOrders.Add(new WorkOrder { Id = "w-deleted", DepartmentId = Dept, Status = (int)WorkOrderStatus.Closed, ClosedOn = Start.AddHours(3), TargetGroupId = GroupId, IsDeleted = true });
			_store.WorkOrders.Add(new WorkOrder { Id = "w-open", DepartmentId = Dept, Status = (int)WorkOrderStatus.InProgress, ClosedOn = Start.AddHours(3), TargetGroupId = GroupId });

			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			var closed = SourceOf(digest, ShiftLogDigestSources.WorkOrdersClosed);
			closed.Unavailable.Should().BeFalse();
			closed.References.Select(r => r.Id).Should().BeEquivalentTo(new[] { "w9", "w-old" });
			_orders.Verify(o => o.ListAsync(It.IsAny<int>(), It.IsAny<WorkOrderReadScope>(), It.IsAny<WorkOrderFilter>()), Times.Never());
		}

		// ---------------------------------------------------------------- CR73 inventory path

		[Test]
		public void Pr596_inventory_lines_open_the_transaction_not_the_module_index()
		{
			ShiftLogDigestService.PathFor(ShiftLogDigestSources.InventoryUsage, new ShiftLogDigestReference { Id = "801" }).Should().Be("/User/Inventory/ViewEntry?inventoryId=801");
		}

		// ---------------------------------------------------------------- CR41 task labels

		[Test]
		public async Task Pr596_task_numbers_and_titles_show_only_for_tasks_the_viewer_may_read()
		{
			_rows.All.OfType<DepartmentTask>().Single(t => t.Id == "t1").Title = "Pump check";
			_rows.All.OfType<DepartmentTask>().Single(t => t.Id == "t6").Title = "Chief's private task";
			var viewer = new DepartmentTaskActor { DepartmentId = Dept, UserId = "crew-a" };
			_tasks.Setup(t => t.GetTasksByIdAsync(It.Is<DepartmentTaskActor>(a => a.UserId == "crew-a"), It.IsAny<IReadOnlyCollection<string>>()))
				.ReturnsAsync(new DepartmentTaskLinkedTasks { Offered = true, Items = { new DepartmentTaskSummary { Id = "t1", DisplayNumber = "T26-0001", Title = "Pump check" } } });

			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			var view = await _sut.ViewAsync(Dept, "rec-1", digest, false, viewer);
			var done = view.Sections.Single(s => s.Source == ShiftLogDigestSources.TasksDone);
			done.Lines.Single(l => l.Id == "t1").Label.Should().Be("T26-0001 Pump check");
			done.Lines.Single(l => l.Id == "t6").Label.Should().NotContain("private");
			view.Sections.SelectMany(s => s.Lines).Should().NotContain(l => l.Label.Contains("Chief's private task"));

			var anonymous = await _sut.ViewAsync(Dept, "rec-1", digest, false);
			anonymous.Sections.SelectMany(s => s.Lines).Should().NotContain(l => l.Label.Contains("Pump check"), "no viewer, no task titles");
		}

		// ---------------------------------------------------------------- CR77 training

		[Test]
		public async Task Pr596_a_crew_session_after_the_first_two_thousand_department_sessions_still_counts()
		{
			var sessions = Enumerable.Range(1, ShiftLogDigestService.SourceCap).Select(i => new LmsClassSession { LmsClassSessionId = 1000 + i, DepartmentId = Dept, StartsOn = Start.AddMinutes(1), EndsOn = Start.AddHours(1) }).ToList();
			sessions.Add(new LmsClassSession { LmsClassSessionId = 9999, DepartmentId = Dept, StartsOn = Start.AddHours(3), EndsOn = Start.AddHours(4) });
			_classes.Setup(c => c.GetSessionsAsync(Dept, Start, End)).ReturnsAsync(sessions);
			_classes.Setup(c => c.GetEnrollmentsAsync(Dept, It.IsAny<IEnumerable<int>>())).ReturnsAsync((int _, IEnumerable<int> ids) =>
				ids.Contains(9999) ? new List<LmsClassEnrollment> { new LmsClassEnrollment { LmsClassSessionId = 9999, UserId = "crew-b" } } : new List<LmsClassEnrollment>());

			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			Ids(digest, ShiftLogDigestSources.TrainingSessions).Should().Equal("9999");
		}

		// ---------------------------------------------------------------- capped department-wide scans

		[Test]
		public async Task Pr596_a_checklist_scan_that_stops_at_its_cap_is_unavailable_not_a_short_count()
		{
			_checklists.Setup(c => c.ReportOccurrencesAsync(Dept, Start, End, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime _, DateTime _, int skip, CancellationToken _) => Enumerable.Range(0, 500)
					.Select(i => new ChecklistOccurrence { Id = "x" + skip + "-" + i, DepartmentId = Dept, TargetType = (int)ChecklistTargetType.Group, TargetId = OtherGroup.ToString(), State = (int)ChecklistOccurrenceState.Submitted }).ToList());
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			SourceOf(digest, ShiftLogDigestSources.ChecklistsDone).Unavailable.Should().BeTrue();
			SourceOf(digest, ShiftLogDigestSources.ChecklistsMissed).Unavailable.Should().BeTrue();
		}

		// ---------------------------------------------------------------- CR80 Workforce.ShiftLog on the Records seam

		[Test]
		public async Task Pr596_the_records_seam_computes_nothing_for_a_draft_read_while_Workforce_ShiftLog_is_off_but_finalize_still_freezes()
		{
			(await _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity)).Should().NotBeNull();
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceShiftLog, Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			(await _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity)).Should().BeNull("a draft read shows no new module activity while the module is hidden");
			_calls.Verify(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, Start, End), Times.Once(), "nothing read from the modules for the hidden read");
			(await _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity, default, freezing: true)).Should().Contain("\"Key\":\"calls\"", "finalize stores the window's references");
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceShiftLog, Dept)).ThrowsAsync(new Exception("flags down"));
			(await _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity)).Should().BeNull("a flag that cannot be read is off");
		}
	}
}
