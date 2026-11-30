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
using Resgrid.Model.WorkOrders;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review round 2 (fork C), on the ShiftLogDigestServiceTests harness: a cancellation during a gate read is a cancellation, never a
	/// gate decision; a failing checklist label lookup leaves the other sections labelled; a scan that reads exactly its cap is complete while
	/// one with more rows is unavailable (checklists, work orders opened, training sessions, work orders closed); the closed-order read gets the
	/// digest's token.
	/// </summary>
	public partial class ShiftLogDigestServiceTests
	{
		// ---------------------------------------------------------------- R2-15 cancellation around the gates

		[Test]
		public async Task Pr596R2_a_records_read_cancelled_during_its_flag_read_is_cancelled_not_a_hidden_digest()
		{
			using var cancellation = new CancellationTokenSource();
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceShiftLog, Dept)).ReturnsAsync(() => { cancellation.Cancel(); return new FeatureFlagEvaluation { IsEnabled = false }; });

			await FluentActions.Awaiting(() => _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
			(await _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity)).Should().BeNull("an uncancelled read with the flag off still omits the digest");
		}

		[Test]
		public async Task Pr596R2_a_records_read_cancelled_during_its_offer_read_is_cancelled()
		{
			using var cancellation = new CancellationTokenSource();
			_workforcePro.Setup(w => w.GetAccessAsync(Dept)).ReturnsAsync(() => { cancellation.Cancel(); return new WorkforceProAccess { DepartmentId = Dept, Offered = false }; });

			await FluentActions.Awaiting(() => _sut.ComputeAsync(Dept, "rec-1", ShiftLogDigestKinds.Activity, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
		}

		[Test]
		public async Task Pr596R2_an_open_tasks_digest_cancelled_during_its_gate_read_is_cancelled_whatever_the_gate_says()
		{
			foreach (var tasksOn in new[] { false, true })
			{
				using var cancellation = new CancellationTokenSource();
				_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTasks, Dept)).ReturnsAsync(() => { cancellation.Cancel(); return new FeatureFlagEvaluation { IsEnabled = tasksOn }; });
				await FluentActions.Awaiting(() => _sut.ComputeAsync(_link, ShiftLogDigestKinds.OpenTasks, cancellation.Token)).Should()
					.ThrowAsync<OperationCanceledException>("Workforce.Tasks " + (tasksOn ? "on" : "off"));
			}
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTasks, Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.OpenTasks)).Sources.Should().BeEmpty("an uncancelled read with the gate off omits the section");
		}

		// ---------------------------------------------------------------- R2-16 labels fail per section

		[Test]
		public async Task Pr596R2_a_failing_checklist_label_lookup_leaves_the_other_sections_labelled()
		{
			_checklists.Setup(c => c.GetAsync<ChecklistOccurrence>(Dept, It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("checklists down"));
			_orders.Setup(o => o.GetAsync<WorkOrder>(Dept, It.IsAny<string>(), false)).ReturnsAsync((int _, string id, bool _) => new WorkOrder { Id = id, DepartmentId = Dept, DisplayNumber = "WO-" + id });

			var digest = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			var view = await _sut.ViewAsync(Dept, "rec-1", digest, false);

			view.Sections.Single(s => s.Source == ShiftLogDigestSources.ChecklistsDone).Lines.Select(l => l.Label).Should().Contain("o1", "the checklist lines keep their ids");
			view.Sections.Single(s => s.Source == ShiftLogDigestSources.WorkOrdersClosed).Lines.Single().Label.Should().Be("WO-w9", "work orders resolve their own labels");
			view.Sections.Single(s => s.Source == ShiftLogDigestSources.WorkOrdersOpened).Lines.Select(l => l.Label).Should().Contain("WO-w2");
			view.Sections.Single(s => s.Source == ShiftLogDigestSources.UnitsOutOfService).Lines.Single().Label.Should().Be("Engine 1");
		}

		// ---------------------------------------------------------------- R2-17 a full last page is not a truncated scan

		private void ChecklistOccurrences(int total) =>
			_checklists.Setup(c => c.ReportOccurrencesAsync(Dept, Start, End, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DateTime _, DateTime _, int skip, CancellationToken _) => Enumerable.Range(skip, Math.Max(0, Math.Min(500, total - skip)))
					.Select(i => new ChecklistOccurrence { Id = "x" + i, DepartmentId = Dept, TargetType = (int)ChecklistTargetType.Group, TargetId = GroupId.ToString(), State = (int)ChecklistOccurrenceState.Submitted }).ToList());

		[Test]
		public async Task Pr596R2_a_checklist_scan_of_exactly_its_cap_is_complete_and_one_more_is_unavailable()
		{
			ChecklistOccurrences(ShiftLogDigestService.DepartmentScanCap);
			var exact = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			SourceOf(exact, ShiftLogDigestSources.ChecklistsDone).Unavailable.Should().BeFalse("every row was read");
			SourceOf(exact, ShiftLogDigestSources.ChecklistsDone).Count.Should().Be(ShiftLogDigestService.DepartmentScanCap);

			ChecklistOccurrences(ShiftLogDigestService.DepartmentScanCap + 1);
			var over = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			SourceOf(over, ShiftLogDigestSources.ChecklistsDone).Unavailable.Should().BeTrue();
			SourceOf(over, ShiftLogDigestSources.ChecklistsMissed).Unavailable.Should().BeTrue();
		}

		private void GroupOrdersOpened(int total)
		{
			var all = Enumerable.Range(0, total).Select(i => new WorkOrder { Id = "g" + i.ToString("D5"), DepartmentId = Dept, CreatedOn = Start.AddMinutes(1), TargetGroupId = GroupId }).ToList();
			_orders.Setup(o => o.ReportOrdersAsync(Dept, It.Is<WorkOrderReadScope>(s => s.All && !string.IsNullOrWhiteSpace(s.UserId)), It.Is<WorkOrderReportQuery>(q => q.GroupId == GroupId), It.IsAny<int>(), null))
				.ReturnsAsync((int _, WorkOrderReadScope _, WorkOrderReportQuery query, int take, string[] _) =>
					all.Where(o => query.AfterId == null || string.CompareOrdinal(o.Id, query.AfterId) > 0).Take(take).ToList());
		}

		[Test]
		public async Task Pr596R2_work_orders_opened_of_exactly_the_cap_are_complete_and_one_more_is_unavailable()
		{
			GroupOrdersOpened(ShiftLogDigestService.SourceCap);
			var exact = await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity);
			SourceOf(exact, ShiftLogDigestSources.WorkOrdersOpened).Unavailable.Should().BeFalse("every order was read");
			SourceOf(exact, ShiftLogDigestSources.WorkOrdersOpened).Count.Should().Be(ShiftLogDigestService.SourceCap + 2, "the group's orders and the unit's w1 and w2");

			GroupOrdersOpened(ShiftLogDigestService.SourceCap + 1);
			SourceOf(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity), ShiftLogDigestSources.WorkOrdersOpened).Unavailable.Should().BeTrue();
		}

		// ---------------------------------------------------------------- R2-18 training sessions beyond the cap

		private void CrewSessions(int total)
		{
			_classes.Setup(c => c.GetSessionsAsync(Dept, Start, End)).ReturnsAsync(Enumerable.Range(1, total)
				.Select(i => new LmsClassSession { LmsClassSessionId = i, DepartmentId = Dept, StartsOn = Start.AddMinutes(1), EndsOn = Start.AddHours(1) }).ToList());
			_classes.Setup(c => c.GetEnrollmentsAsync(Dept, It.IsAny<IEnumerable<int>>())).ReturnsAsync((int _, IEnumerable<int> ids) =>
				ids.Select(id => new LmsClassEnrollment { LmsClassSessionId = id, UserId = "crew-a" }).ToList());
		}

		[Test]
		public async Task Pr596R2_more_crew_sessions_than_the_cap_are_unavailable_and_exactly_the_cap_is_complete()
		{
			CrewSessions(ShiftLogDigestService.SourceCap);
			var exact = SourceOf(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity), ShiftLogDigestSources.TrainingSessions);
			exact.Unavailable.Should().BeFalse();
			exact.Count.Should().Be(ShiftLogDigestService.SourceCap);

			CrewSessions(ShiftLogDigestService.SourceCap + 1);
			var over = SourceOf(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity), ShiftLogDigestSources.TrainingSessions);
			over.Unavailable.Should().BeTrue("the limit is not the count");
			over.Count.Should().Be(0);
		}

		// ---------------------------------------------------------------- R2-1 / R2-2 work orders closed

		private void ClosedOrders(int total)
		{
			_store.WorkOrders.Clear();
			_store.WorkOrders.AddRange(Enumerable.Range(0, total).Select(i => new WorkOrder
			{
				Id = "c" + i.ToString("D5"), DepartmentId = Dept, Status = (int)WorkOrderStatus.Closed, ClosedOn = Start.AddMinutes(1 + i % 600), TargetGroupId = GroupId
			}));
		}

		[Test]
		public async Task Pr596R2_closed_work_orders_read_with_the_digests_token_and_one_more_than_the_cap_is_unavailable()
		{
			using var cancellation = new CancellationTokenSource();
			ClosedOrders(ShiftLogDigestService.SourceCap);
			var exact = SourceOf(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity, cancellation.Token), ShiftLogDigestSources.WorkOrdersClosed);
			exact.Unavailable.Should().BeFalse();
			exact.Count.Should().Be(ShiftLogDigestService.SourceCap);
			_store.ClosedWorkOrderTokens.Should().ContainSingle().Which.Should().Be(cancellation.Token);

			ClosedOrders(ShiftLogDigestService.SourceCap + 1);
			SourceOf(await _sut.ComputeAsync(_link, ShiftLogDigestKinds.Activity), ShiftLogDigestSources.WorkOrdersClosed).Unavailable.Should().BeTrue();
		}
	}
}
