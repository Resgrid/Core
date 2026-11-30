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
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM12 activity digest: each source's count equals that module's own list for the window and the group's targets (fakes
	/// return a mix of in-scope and out-of-scope rows), references and counts only, a failing source is "unavailable" without failing the
	/// digest, and a module whose gate is off at compute time is left out.
	/// </summary>
	[TestFixture]
	public partial class ShiftLogDigestServiceTests
	{
		private const int Dept = 31;
		private const int GroupId = 4;
		private const int OtherGroup = 9;
		private static readonly DateTime Start = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
		private static readonly DateTime End = Start.AddHours(24);

		private ShiftLogRows _rows;
		private Mock<IWorkforceProAccessService> _workforcePro;
		private Mock<IFeatureToggleService> _flags;
		private Mock<ICallsService> _calls;
		private Mock<IUnitsService> _units;
		private Mock<IUnitStatesService> _states;
		private Mock<IDepartmentsService> _departments;
		private Mock<IChecklistRepository> _checklists;
		private Mock<IWorkOrderRepository> _orders;
		private Mock<IReadinessAccessService> _readiness;
		private Mock<ILmsAccessService> _lms;
		private Mock<ILmsClassService> _classes;
		private Mock<IInventoryService> _inventory;
		private ShiftLogStore _store;
		private Mock<IDepartmentTasksService> _tasks;
		private ShiftLogDigestService _sut;
		private ShiftLogLink _link;

		private sealed class Clock : TimeProvider
		{
			public DateTimeOffset Now = new DateTimeOffset(Start.AddHours(30));
			public override DateTimeOffset GetUtcNow() => Now;
		}

		[SetUp]
		public void SetUp()
		{
			_rows = new ShiftLogRows();
			_link = new ShiftLogLink
			{
				Id = "log-1", DepartmentId = Dept, RecordId = "rec-1", AnchorId = "anchor-1", GroupId = GroupId, WindowStartUtc = Start, WindowEndUtc = End,
				RosterUserIdsJson = ShiftLogRules.WriteIds(new[] { "crew-a", "crew-b" }), UpdatedOn = Start
			};
			_rows.All.Add(_link);

			_workforcePro = new Mock<IWorkforceProAccessService>();
			_workforcePro.Setup(w => w.GetAccessAsync(Dept)).ReturnsAsync(new WorkforceProAccess { DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active });
			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTasks, Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceShiftLog, Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
			_units = new Mock<IUnitsService>();
			_units.Setup(u => u.GetAllUnitsForGroupAsync(GroupId)).ReturnsAsync(new List<Unit>
			{
				new Unit { UnitId = 1, DepartmentId = Dept, Name = "Engine 1", StationGroupId = GroupId }, new Unit { UnitId = 2, DepartmentId = Dept, Name = "Ladder 2", StationGroupId = GroupId },
				new Unit { UnitId = 3, DepartmentId = Dept, Name = "Old", StationGroupId = GroupId, IsDeleted = true }
			});
			_units.Setup(u => u.GetUnitsForDepartmentAsync(Dept)).ReturnsAsync(new List<Unit> { new Unit { UnitId = 1, DepartmentId = Dept, Name = "Engine 1" }, new Unit { UnitId = 2, DepartmentId = Dept, Name = "Ladder 2" } });

			_calls = new Mock<ICallsService>();
			var calls = new List<Call>
			{
				new Call { CallId = 11, DepartmentId = Dept, LoggedOn = Start.AddHours(1), UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { UnitId = 1 } }, GroupDispatches = new List<CallDispatchGroup>() },
				new Call { CallId = 12, DepartmentId = Dept, LoggedOn = Start.AddHours(2), UnitDispatches = new List<CallDispatchUnit>(), GroupDispatches = new List<CallDispatchGroup> { new CallDispatchGroup { DepartmentGroupId = GroupId } } },
				new Call { CallId = 13, DepartmentId = Dept, LoggedOn = Start.AddHours(3), UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { UnitId = 77 } }, GroupDispatches = new List<CallDispatchGroup> { new CallDispatchGroup { DepartmentGroupId = OtherGroup } } },
				new Call { CallId = 14, DepartmentId = Dept, LoggedOn = Start.AddHours(4), IsDeleted = true, UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { UnitId = 1 } } },
				new Call { CallId = 15, DepartmentId = Dept, LoggedOn = End.AddMinutes(1), UnitDispatches = new List<CallDispatchUnit> { new CallDispatchUnit { UnitId = 1 } } }
			};
			_calls.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, Start, End)).ReturnsAsync(calls);

			_states = new Mock<IUnitStatesService>();
			_states.Setup(s => s.GetAllStatesForUnitInDateRangeAsync(1, Start, End)).ReturnsAsync(new List<UnitState>
			{
				new UnitState { UnitStateId = 501, UnitId = 1, State = (int)UnitStateTypes.Responding, Timestamp = Start.AddHours(1) },
				new UnitState { UnitStateId = 502, UnitId = 1, State = (int)UnitStateTypes.OutOfService, Timestamp = Start.AddHours(5) },
				new UnitState { UnitStateId = 503, UnitId = 1, State = (int)UnitStateTypes.Available, Timestamp = Start.AddHours(6) }
			});
			_states.Setup(s => s.GetAllStatesForUnitInDateRangeAsync(2, Start, End)).ReturnsAsync(new List<UnitState> { new UnitState { UnitStateId = 601, UnitId = 2, State = (int)UnitStateTypes.Available, Timestamp = Start.AddHours(2) } });

			_checklists = new Mock<IChecklistRepository>();
			_checklists.Setup(c => c.ReportOccurrencesAsync(Dept, Start, End, 0, It.IsAny<CancellationToken>())).ReturnsAsync(new List<ChecklistOccurrence>
			{
				new ChecklistOccurrence { Id = "o1", DepartmentId = Dept, TargetType = (int)ChecklistTargetType.Unit, TargetId = "1", State = (int)ChecklistOccurrenceState.Submitted, CompletionId = "c1", PeriodStartUtc = Start.AddHours(1) },
				new ChecklistOccurrence { Id = "o2", DepartmentId = Dept, TargetType = (int)ChecklistTargetType.Group, TargetId = GroupId.ToString(), State = (int)ChecklistOccurrenceState.Missed, MissedOn = Start.AddHours(3) },
				new ChecklistOccurrence { Id = "o3", DepartmentId = Dept, TargetType = (int)ChecklistTargetType.Personnel, TargetId = "crew-b", State = (int)ChecklistOccurrenceState.Submitted },
				new ChecklistOccurrence { Id = "o4", DepartmentId = Dept, TargetType = (int)ChecklistTargetType.Unit, TargetId = "77", State = (int)ChecklistOccurrenceState.Submitted },
				new ChecklistOccurrence { Id = "o5", DepartmentId = Dept, TargetType = (int)ChecklistTargetType.Unit, TargetId = "2", State = (int)ChecklistOccurrenceState.Scheduled }
			});

			_orders = new Mock<IWorkOrderRepository>();
			_orders.Setup(o => o.ReportOrdersAsync(Dept, It.Is<WorkOrderReadScope>(s => s.All && !string.IsNullOrWhiteSpace(s.UserId)), It.Is<WorkOrderReportQuery>(q => q.GroupId == GroupId), 500, null))
				.ReturnsAsync(new List<WorkOrder> { new WorkOrder { Id = "w1", DepartmentId = Dept, CreatedOn = Start.AddHours(2), TargetGroupId = GroupId } });
			_orders.Setup(o => o.ReportOrdersAsync(Dept, It.Is<WorkOrderReadScope>(s => s.All && !string.IsNullOrWhiteSpace(s.UserId)), It.Is<WorkOrderReportQuery>(q => q.UnitId == 1), 500, null))
				.ReturnsAsync(new List<WorkOrder> { new WorkOrder { Id = "w1", DepartmentId = Dept, CreatedOn = Start.AddHours(2) }, new WorkOrder { Id = "w2", DepartmentId = Dept, CreatedOn = Start.AddHours(4), TargetUnitId = 1 } });
			_orders.Setup(o => o.ReportOrdersAsync(Dept, It.Is<WorkOrderReadScope>(s => s.All && !string.IsNullOrWhiteSpace(s.UserId)), It.Is<WorkOrderReportQuery>(q => q.UnitId == 2), 500, null)).ReturnsAsync(new List<WorkOrder>());
			// Closed work orders come from the shift log store's closed-in-window read (ordered by closing time), not the number-ordered list.
			_store = new ShiftLogStore(_rows);
			_store.WorkOrders.Add(new WorkOrder { Id = "w9", DepartmentId = Dept, Status = (int)WorkOrderStatus.Closed, ClosedOn = Start.AddHours(8), UpdatedOn = Start.AddHours(8), TargetGroupId = GroupId });
			_store.WorkOrders.Add(new WorkOrder { Id = "w8", DepartmentId = Dept, Status = (int)WorkOrderStatus.Closed, ClosedOn = Start.AddHours(-30), UpdatedOn = Start.AddHours(-30), TargetGroupId = GroupId });
			_tasks = new Mock<IDepartmentTasksService>();

			_readiness = new Mock<IReadinessAccessService>();
			_readiness.Setup(r => r.CanUseChecklistsAsync(Dept)).ReturnsAsync(true);
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(true);
			_lms = new Mock<ILmsAccessService>();
			_lms.Setup(l => l.IsFlagEnabledAsync(Dept)).ReturnsAsync(true);
			_classes = new Mock<ILmsClassService>();
			_classes.Setup(c => c.GetSessionsAsync(Dept, Start, End)).ReturnsAsync(new List<LmsClassSession>
			{
				new LmsClassSession { LmsClassSessionId = 70, DepartmentId = Dept, StartsOn = Start.AddHours(2), EndsOn = Start.AddHours(4) },
				new LmsClassSession { LmsClassSessionId = 71, DepartmentId = Dept, StartsOn = Start.AddHours(5), EndsOn = Start.AddHours(6) },
				new LmsClassSession { LmsClassSessionId = 72, DepartmentId = Dept, StartsOn = Start.AddHours(2), EndsOn = Start.AddHours(3), Status = (int)LmsClassSessionStatuses.Cancelled }
			});
			_classes.Setup(c => c.GetEnrollmentsAsync(Dept, It.IsAny<IEnumerable<int>>())).ReturnsAsync(new List<LmsClassEnrollment>
			{
				new LmsClassEnrollment { LmsClassSessionId = 70, UserId = "CREW-A" }, new LmsClassEnrollment { LmsClassSessionId = 71, UserId = "someone-else" }
			});
			_inventory = new Mock<IInventoryService>();
			_inventory.Setup(i => i.GetAllTransactionsForDepartmentAsync(Dept)).ReturnsAsync(new List<Inventory>
			{
				new Inventory { InventoryId = 801, DepartmentId = Dept, GroupId = GroupId, Amount = -2, TimeStamp = Start.AddHours(1) },
				new Inventory { InventoryId = 802, DepartmentId = Dept, GroupId = OtherGroup, UnitId = 2, Amount = -1, TimeStamp = Start.AddHours(2) },
				new Inventory { InventoryId = 803, DepartmentId = Dept, GroupId = GroupId, Amount = 5, TimeStamp = Start.AddHours(3) },
				new Inventory { InventoryId = 804, DepartmentId = Dept, GroupId = OtherGroup, Amount = -1, TimeStamp = Start.AddHours(3) }
			});
			_departments = new Mock<IDepartmentsService>();

			// SM10 tasks: crew-a's task done in the window, one done before it, a group task overdue, a unit task open (not due), another group's task.
			_rows.All.Add(new DepartmentTask { Id = "t1", DepartmentId = Dept, AudienceKind = 1, AudienceId = "crew-a", State = (int)DepartmentTaskStates.Done, CompletedOn = Start.AddHours(3), CreatedOn = Start });
			_rows.All.Add(new DepartmentTask { Id = "t2", DepartmentId = Dept, AudienceKind = 1, AudienceId = "crew-a", State = (int)DepartmentTaskStates.Verified, CompletedOn = Start.AddHours(-3), CreatedOn = Start });
			_rows.All.Add(new DepartmentTask { Id = "t3", DepartmentId = Dept, AudienceKind = 3, AudienceId = GroupId.ToString(), State = (int)DepartmentTaskStates.Open, DueOn = Start.AddHours(4), CreatedOn = Start });
			_rows.All.Add(new DepartmentTask { Id = "t4", DepartmentId = Dept, AudienceKind = 4, AudienceId = "2", State = (int)DepartmentTaskStates.InProgress, DueOn = End.AddDays(2), CreatedOn = Start });
			_rows.All.Add(new DepartmentTask { Id = "t5", DepartmentId = Dept, AudienceKind = 3, AudienceId = OtherGroup.ToString(), State = (int)DepartmentTaskStates.Open, DueOn = Start, CreatedOn = Start });
			_rows.All.Add(new DepartmentTask { Id = "t6", DepartmentId = Dept, AudienceKind = 2, AudienceId = "7", ClaimedByUserId = "crew-b", State = (int)DepartmentTaskStates.Done, CompletedOn = Start.AddHours(5), CreatedOn = Start });

			Build();
		}

		private void Build() => _sut = new ShiftLogDigestService(_rows, _workforcePro.Object, _flags.Object, _calls.Object, _units.Object, _states.Object, _departments.Object,
			_checklists.Object, _orders.Object, _readiness.Object, _lms.Object, new Lazy<IShiftLogTrainingSource>(() => new LmsShiftLogTrainingSource(_classes.Object)), _inventory.Object,
			_store, new Lazy<IDepartmentTasksService>(() => _tasks.Object), new Clock());

		private static IEnumerable<string> Ids(ShiftLogDigest digest, string source) => digest.Source(source).References.Select(r => r.Id);

		[Test]
		public async Task Each_count_equals_the_modules_own_list_for_the_window_and_the_groups_targets()
		{
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);

			Ids(digest, ShiftLogDigestSources.Calls).Should().BeEquivalentTo(new[] { "11", "12" }, "dispatched to the group's units or the station, logged in the window, not deleted");
			Ids(digest, ShiftLogDigestSources.UnitStatusChanges).Should().BeEquivalentTo(new[] { "501", "502", "503", "601" });
			Ids(digest, ShiftLogDigestSources.UnitsOutOfService).Should().Equal("1");
			Ids(digest, ShiftLogDigestSources.ChecklistsDone).Should().BeEquivalentTo(new[] { "o1", "o3" }, "the group's units, the station and the crew");
			Ids(digest, ShiftLogDigestSources.ChecklistsMissed).Should().Equal("o2");
			Ids(digest, ShiftLogDigestSources.TasksDone).Should().BeEquivalentTo(new[] { "t1", "t6" }, "done in the window by the crew's audiences or a crew claimer");
			Ids(digest, ShiftLogDigestSources.TasksOverdue).Should().Equal("t3");
			Ids(digest, ShiftLogDigestSources.TrainingSessions).Should().Equal(new[] { "70" }, "crew enrolled, not cancelled");
			Ids(digest, ShiftLogDigestSources.InventoryUsage).Should().BeEquivalentTo(new[] { "801", "802" }, "used (negative) by the group or its units");
			Ids(digest, ShiftLogDigestSources.WorkOrdersOpened).Should().BeEquivalentTo(new[] { "w1", "w2" });
			Ids(digest, ShiftLogDigestSources.WorkOrdersClosed).Should().Equal("w9");
			digest.Sources.Should().OnlyContain(s => s.Count == s.References.Count && !s.Unavailable);
			ShiftLogDigest.Serialize(digest).Should().NotContain("Engine 1", "references and counts only, never module text");
		}

		[Test]
		public async Task Open_tasks_carried_over_are_the_crews_open_work()
		{
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.OpenTasks);
			Ids(digest, ShiftLogDigestSources.TasksOpen).Should().BeEquivalentTo(new[] { "t3", "t4" });
		}

		[Test]
		public async Task A_failing_source_is_unavailable_and_the_rest_still_count()
		{
			_calls.Setup(c => c.GetAllCallsByDepartmentDateRangeAsync(Dept, Start, End)).ThrowsAsync(new InvalidOperationException("calls down"));
			_inventory.Setup(i => i.GetAllTransactionsForDepartmentAsync(Dept)).ThrowsAsync(new TimeoutException());
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			digest.Source(ShiftLogDigestSources.Calls).Unavailable.Should().BeTrue();
			digest.Source(ShiftLogDigestSources.InventoryUsage).Unavailable.Should().BeTrue();
			digest.CountOf(ShiftLogDigestSources.UnitStatusChanges).Should().Be(4);
			ShiftLogDigest.Display(digest, null).Should().Contain("Calls: unavailable");
		}

		[Test]
		public async Task A_module_whose_gate_is_off_is_left_out()
		{
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(false);
			_readiness.Setup(r => r.CanUseChecklistsAsync(Dept)).ThrowsAsync(new Exception("gate down"));
			_lms.Setup(l => l.IsFlagEnabledAsync(Dept)).ReturnsAsync(false);
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTasks, Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			digest.Sources.Select(s => s.Key).Should().BeEquivalentTo(new[] { ShiftLogDigestSources.Calls, ShiftLogDigestSources.UnitStatusChanges, ShiftLogDigestSources.UnitsOutOfService, ShiftLogDigestSources.InventoryUsage });
			_orders.Verify(o => o.ReportOrdersAsync(It.IsAny<int>(), It.IsAny<WorkOrderReadScope>(), It.IsAny<WorkOrderReportQuery>(), It.IsAny<int>(), It.IsAny<string[]>()), Times.Never(), "work orders are Readiness Pro only");
		}

		[Test]
		public async Task The_records_seam_answers_only_for_a_shift_log_of_an_offered_department()
		{
			(await _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Crew)).Should().Contain("crew-a");
			(await _sut.ComputeAsync(Dept, "not-a-log", ShiftLogDigestKinds.Activity)).Should().BeNull();
			(await _sut.ComputeAsync(Dept, "rec-1", "something-else")).Should().BeNull();
			_workforcePro.Setup(w => w.GetAccessAsync(Dept)).ReturnsAsync(WorkforceProAccess.NotOffered(Dept));
			(await _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity)).Should().BeNull();
		}

		[Test]
		public async Task A_page_gets_live_labels_and_paths_to_the_live_items()
		{
			_calls.Setup(c => c.GetCallByIdAsync(11, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 11, DepartmentId = Dept, Number = "26-0011" });
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			var view = await _sut.ViewAsync(Dept, "rec-1", digest, false);
			var calls = view.Sections.Single(s => s.Source == ShiftLogDigestSources.Calls);
			calls.Lines.Single(l => l.Id == "11").Label.Should().Be("26-0011");
			calls.Lines.Single(l => l.Id == "11").Path.Should().Be("/User/Dispatch/ViewCall?callId=11");
			view.Sections.Single(s => s.Source == ShiftLogDigestSources.UnitsOutOfService).Lines.Single().Label.Should().Be("Engine 1");
			view.Sections.Single(s => s.Source == ShiftLogDigestSources.WorkOrdersClosed).Lines.Single().Path.Should().Be("/User/WorkOrders/Detail/w9");
			view.Fingerprint.Should().Be(ShiftLogDigest.Fingerprint(ShiftLogDigest.Serialize(digest)));
		}

		[Test]
		public async Task Checklist_lines_show_the_checklist_name_and_unit_not_the_run_id()
		{
			_checklists.Setup(c => c.GetAsync<ChecklistOccurrence>(Dept, "o1", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChecklistOccurrence { Id = "o1", DepartmentId = Dept, VersionId = "v1", TargetType = (int)ChecklistTargetType.Unit, TargetId = "1" });
			_checklists.Setup(c => c.GetAsync<ChecklistOccurrence>(Dept, "o2", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChecklistOccurrence { Id = "o2", DepartmentId = Dept, VersionId = "v2", TargetType = (int)ChecklistTargetType.Group, TargetId = GroupId.ToString() });
			_checklists.Setup(c => c.GetAsync<ChecklistDefinitionVersion>(Dept, "v1", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChecklistDefinitionVersion { Id = "v1", DepartmentId = Dept, Content = "{\"Name\":\"Engine daily check\"}" });
			_checklists.Setup(c => c.GetAsync<ChecklistDefinitionVersion>(Dept, "v2", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChecklistDefinitionVersion { Id = "v2", DepartmentId = Dept, Content = "{\"Name\":\"Station walk-through\"}" });

			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			var view = await _sut.ViewAsync(Dept, "rec-1", digest, false);

			view.Sections.Single(s => s.Source == ShiftLogDigestSources.ChecklistsDone).Lines.Single(l => l.Id == "o1").Label.Should().Be("Engine daily check — Engine 1");
			view.Sections.Single(s => s.Source == ShiftLogDigestSources.ChecklistsMissed).Lines.Single(l => l.Id == "o2").Label.Should().Be("Station walk-through");
		}

		[Test]
		public async Task Work_order_lines_read_with_a_reader_id_so_the_repository_accepts_the_scope()
		{
			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			digest.Sources.Single(s => s.Key == ShiftLogDigestSources.WorkOrdersOpened).Unavailable.Should().BeFalse();
			digest.Sources.Single(s => s.Key == ShiftLogDigestSources.WorkOrdersClosed).Unavailable.Should().BeFalse();
			_orders.Verify(o => o.ReportOrdersAsync(Dept, It.Is<WorkOrderReadScope>(s => s.All && s.UserId == ShiftLogDigestService.DigestReaderUserId),
				It.IsAny<WorkOrderReportQuery>(), 500, null), Times.AtLeastOnce());
		}
	}
}
