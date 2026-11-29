using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #595 round 6: shifted evidence pages are read once, a round counts only real scans as scanned, the lead group falls back to its
	/// active members, a closed-watch handover is acknowledged only for an offer, the sweeps stop between candidates when cancelled, a
	/// missed-round alert is not sent for a miss a round already cleared, and a write no longer reads the flag twice.
	/// </summary>
	public partial class FireProtectionServiceTests
	{
		/// <summary>Two newest-first event pages that shifted between the reads: the second repeats the last row of the first.</summary>
		private sealed class ShiftedEventPagesRows : IReadinessRowRepository
		{
			private readonly InMemoryReadinessRows _inner;
			private readonly List<FireWatchEvent> _first;
			private readonly List<FireWatchEvent> _second;
			public ShiftedEventPagesRows(InMemoryReadinessRows inner, List<FireWatchEvent> first, List<FireWatchEvent> second) { _inner = inner; _first = first; _second = second; }
			public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow
			{
				if (typeof(T) == typeof(FireWatchEvent)) return Task.FromResult((skip == 0 ? _first : skip == take ? _second : new List<FireWatchEvent>()).Cast<T>().ToList());
				return _inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			}
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow => _inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : ReadinessRow => _inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow => _inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) => _inner.LockDepartmentAsync(departmentId);
			public Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500) => _inner.OpenFireProtectionDepartmentsAsync(afterDepartmentId, take);
			public Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => _inner.AssetDueDepartmentsAsync(horizon, afterDepartmentId, take);
			public Task<ReadinessLabel> LabelByCodeAsync(string code) => _inner.LabelByCodeAsync(code);
		}

		/// <summary>Runs a callback on the Nth read of a fire watch row (the escalation's re-read before its send is the second).</summary>
		private sealed class WatchReadHookRows : IReadinessRowRepository
		{
			private readonly InMemoryReadinessRows _inner;
			private readonly int _onRead;
			private readonly Action _hook;
			private int _reads;
			public WatchReadHookRows(InMemoryReadinessRows inner, int onRead, Action hook) { _inner = inner; _onRead = onRead; _hook = hook; }
			public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow
			{
				if (typeof(T) == typeof(FireWatch) && ++_reads == _onRead) _hook();
				return _inner.GetAsync<T>(departmentId, id);
			}
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow => _inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow => _inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : ReadinessRow => _inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow => _inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) => _inner.LockDepartmentAsync(departmentId);
			public Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500) => _inner.OpenFireProtectionDepartmentsAsync(afterDepartmentId, take);
			public Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => _inner.AssetDueDepartmentsAsync(horizon, afterDepartmentId, take);
			public Task<ReadinessLabel> LabelByCodeAsync(string code) => _inner.LabelByCodeAsync(code);
		}

		/// <summary>An active watch whose round is overdue, nobody watching it, escalating to the given supervisor and/or lead group.</summary>
		private FireWatch OverdueWatch(string title, DateTime createdOn, string supervisor = null, int? leadGroupId = null)
		{
			var watch = new FireWatch
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = createdOn, State = (int)FireWatchState.Active, StartedOn = UtcNow.AddHours(-2),
				RoundIntervalMinutes = 15, GraceMinutes = 5, StepMinutes = 5, Title = title, SupervisorUserId = supervisor, LeadGroupId = leadGroupId, NextRoundDueOn = UtcNow.AddMinutes(-30)
			};
			_rows.Rows.Add(watch);
			return watch;
		}

		[Test]
		public async Task Evidence_pages_that_shifted_while_they_were_read_list_each_event_once()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Admin } });
			FireWatchEvent Event(int i) => new FireWatchEvent { Id = "event-" + i, DepartmentId = Department, CreatedOn = UtcNow.AddSeconds(-i), FireWatchId = watchId, Kind = (int)FireWatchEventKind.Escalated };
			var first = Enumerable.Range(1, 5000).Select(Event).ToList();
			// An event committed between the two reads pushed the first page's last row onto the second page.
			var second = new List<FireWatchEvent> { first.Last(), Event(5001) };

			var view = await Service(new ShiftedEventPagesRows(_rows, first, second)).WatchAsync(As(Admin), watchId);

			view.Events.Should().HaveCount(5001);
			view.Events.Select(e => e.Id).Should().OnlyHaveUniqueItems();
		}

		[Test]
		public async Task A_manual_confirmation_covers_a_checkpoint_without_counting_as_a_scan()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Admin }, CheckpointNames = new List<string> { "Gas valve" } });
			var checkpoint = _rows.Rows.OfType<FireWatchCheckpoint>().Single().Id;

			var round = await service.RecordRoundAsync(As(Admin), new FireWatchRoundInput { WatchId = watchId, RequestId = Guid.NewGuid().ToString("D"), Method = FireWatchRoundMethod.Attestation, CheckpointIds = new List<string> { checkpoint } });

			round.CheckpointsScanned.Should().Be(0, "nothing was scanned");
			FireWatchRoundEvidence.Covered(round).Should().Be(1, "the round log and exports still show the checkpoint as covered");
			FireWatchRoundEvidence.Covered(new FireWatchRound { CheckpointsScanned = 2 }).Should().Be(2, "a round without an id list falls back to its stored count");
		}

		[Test]
		public async Task The_lead_group_falls_back_to_its_active_members_when_its_admins_have_left()
		{
			_groups.Setup(g => g.GetGroupByIdAsync(9, false)).ReturnsAsync(new DepartmentGroup
			{
				DepartmentGroupId = 9, DepartmentId = Department,
				Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "removed-user", IsAdmin = true }, new DepartmentGroupMember { UserId = Member, IsAdmin = false } }
			});
			OverdueWatch("Control room watch", UtcNow.AddHours(-2), leadGroupId: 9);

			var result = await Service().SweepAsync(UtcNow);

			result.EscalationsSent.Should().Be(1);
			_sent.Select(s => s.User).Should().Equal(Member);
			_rows.Rows.OfType<FireWatch>().Single().EscalationStep.Should().Be(3, "the lead step reached the group's active member");
		}

		[Test]
		public async Task A_closed_watch_acknowledges_a_resent_offer_but_not_a_handover_never_offered()
		{
			var service = Service();
			var type = await TypeAsync(service);

			// A normal assignment by the manager, then the watch ends: a first-time handover to the same member is not a retry.
			var assigned = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Bay A", WatcherUserIds = new List<string> { Watcher } });
			await service.AssignWatcherAsync(As(Admin), assigned, Member);
			await service.CancelWatchAsync(As(Admin), assigned, _rows.Rows.OfType<FireWatch>().Single(w => w.Id == assigned).Revision);
			(await FluentActions.Awaiting(() => service.HandOverAsync(As(Admin), assigned, Member)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("WatchClosed");

			// A manager's offer (no giver) committed before the watch ended: its resend is acknowledged.
			var offered = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Bay B", WatcherUserIds = new List<string> { Watcher } });
			await service.HandOverAsync(As(Admin), offered, Member);
			await service.CancelWatchAsync(As(Admin), offered, _rows.Rows.OfType<FireWatch>().Single(w => w.Id == offered).Revision);
			await service.HandOverAsync(As(Admin), offered, Member);
		}

		[Test]
		public async Task A_cancelled_sweep_starts_no_further_watch()
		{
			OverdueWatch("First", UtcNow.AddHours(-3), supervisor: Supervisor);
			var second = OverdueWatch("Second", UtcNow.AddHours(-2), supervisor: Supervisor);
			using var cancellation = new CancellationTokenSource();
			_communication.Setup(c => c.SendNotificationDeliveredAsync(It.IsAny<string>(), Department, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(), It.IsAny<UserProfile>(), false, It.IsAny<string>()))
				.Callback(() => cancellation.Cancel()).ReturnsAsync(true);

			await FluentActions.Awaiting(() => Service().SweepAsync(UtcNow, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();

			_rows.Rows.OfType<FireWatch>().Single(w => w.Id == second.Id).EscalationStep.Should().Be(0, "the worker stopped before the next watch");
		}

		[Test]
		public async Task A_missed_round_alert_is_not_sent_once_a_round_has_cleared_the_miss()
		{
			var watch = OverdueWatch("Weld bay", UtcNow.AddHours(-2), supervisor: Supervisor);
			// The escalation reads the watch under the lock (read 1) and commits; a round lands before the alert's re-read (read 2).
			var rows = new WatchReadHookRows(_rows, 2, () =>
			{
				var stored = _rows.Rows.OfType<FireWatch>().Single(w => w.Id == watch.Id);
				stored.MissedSince = null; stored.EscalationStep = 0; stored.Revision++;
			});

			var result = await Service(rows).SweepAsync(UtcNow);

			_sent.Should().BeEmpty("the round already cleared the miss the alert would report");
			result.EscalationsSent.Should().Be(0);
			result.Failures.Should().Be(0);
		}

		[Test]
		public async Task A_write_checks_only_the_entitlement_after_the_read_gate_has_read_the_flag()
		{
			// The read gate's flag lookup succeeds; the old second flag lookup (inside CanUseFireProtectionAsync) is what failed here.
			_access.Setup(a => a.CanUseFireProtectionAsync(Department)).ReturnsAsync(false);
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(true);

			(await Service().SaveImpairmentAsync(As(Admin), Impairment())).Should().NotBeNullOrEmpty();

			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(false);
			(await FluentActions.Awaiting(() => Service().SaveImpairmentAsync(As(Admin), Impairment())).Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(402);
		}

		[Test]
		public async Task The_access_gate_refuses_like_a_read_without_loading_the_board()
		{
			await Service().RequireAccessAsync(As(Member));
			(await FluentActions.Awaiting(() => Service().RequireAccessAsync(As("removed-user"))).Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(403);
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, Department)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			(await FluentActions.Awaiting(() => Service().RequireAccessAsync(As(Member))).Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(404);
		}

		[Test]
		public void A_list_never_advertises_a_page_past_the_last_one_it_accepts()
		{
			Resgrid.Services.FireProtectionService.HasNextPage(Resgrid.Services.FireProtectionService.PageSize + 1, 0).Should().BeTrue();
			Resgrid.Services.FireProtectionService.HasNextPage(Resgrid.Services.FireProtectionService.PageSize, 0).Should().BeFalse();
			Resgrid.Services.FireProtectionService.HasNextPage(Resgrid.Services.FireProtectionService.PageSize + 1, Resgrid.Services.FireProtectionService.MaxPage).Should().BeFalse();
		}
	}
}
