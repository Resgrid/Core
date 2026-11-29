using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #595 round 5: the watch start re-checks its type under the lock and keeps the permit's operator, an empty final page group is
	/// retried, a round request id is one performer's, a resent accept or offer is acknowledged after the watch ended, the sweep keeps its
	/// counters when a department page read fails, the export register reads stably, and a failed flag lookup is not "module off".
	/// </summary>
	public partial class FireProtectionServiceTests
	{
		/// <summary>The first department page is a full one (so the sweep asks for the next), and the next read fails.</summary>
		private sealed class FailingDepartmentPageRows : IReadinessRowRepository
		{
			private readonly InMemoryReadinessRows _inner;
			private readonly List<int> _first;
			public int Reads;
			public FailingDepartmentPageRows(InMemoryReadinessRows inner, List<int> first) { _inner = inner; _first = first; }
			public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow => _inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow => _inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : ReadinessRow => _inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow => _inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) => _inner.LockDepartmentAsync(departmentId);
			public Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500)
			{
				Reads++;
				if (Reads == 1) return Task.FromResult(_first);
				throw new InvalidOperationException("department page read failed");
			}
			public Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => _inner.AssetDueDepartmentsAsync(horizon, afterDepartmentId, take);
			public Task<ReadinessLabel> LabelByCodeAsync(string code) => _inner.LabelByCodeAsync(code);
		}

		private FireWatchType StoredType(string id) => _rows.Rows.OfType<FireWatchType>().Single(t => t.Id == id);

		[Test]
		public async Task A_start_builds_its_watch_from_the_type_as_it_is_under_the_lock()
		{
			var hook = new LockHookRows(_rows);
			var service = Service(hook);
			var type = await TypeAsync(service);
			FireWatchStartInput Start(List<string> names = null) => new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher }, CheckpointNames = names };

			// Deactivated between the first read and the lock.
			hook.OnLock = () => StoredType(type.Id).IsActive = false;
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), Start())).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("WatchTypeNotFound");

			// Require scan turned on between the first read and the lock: a named checkpoint could only ever be ticked by hand.
			StoredType(type.Id).IsActive = true;
			hook.OnLock = () => StoredType(type.Id).RequireScan = true;
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), Start(new List<string> { "Gas valve" }))).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ScanCheckpointRequired");
			_rows.Rows.OfType<FireWatch>().Should().BeEmpty();

			// An edit committed before the lock is the one the watch carries.
			StoredType(type.Id).RequireScan = false;
			hook.OnLock = () => StoredType(type.Id).RoundIntervalMinutes = 20;
			await service.StartWatchAsync(As(Admin), Start());
			_rows.Rows.OfType<FireWatch>().Single().RoundIntervalMinutes.Should().Be(20);
		}

		[Test]
		public async Task A_permit_watch_keeps_the_permits_operator_so_later_assignments_still_exclude_them()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var permit = Permit();
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", OperatorUserId = Member, WatcherUserIds = new List<string> { Watcher } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("OperatorNotOnPermit");

			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = permit.RmsPermitId, Title = "Post hot work", OperatorUserId = Operator, WatcherUserIds = new List<string> { Watcher } });
			_rows.Rows.OfType<FireWatch>().Single().OperatorUserId.Should().Be(Operator);
			(await FluentActions.Awaiting(() => service.AssignWatcherAsync(As(Admin), watchId, Operator)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("OperatorCannotWatch");
			(await FluentActions.Awaiting(() => service.HandOverAsync(As(Admin), watchId, Operator)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("OperatorCannotWatch");

			// The operator is recorded on the permit after the first read chose an explicit one: the start is stale and writes nothing.
			var id = Guid.NewGuid().ToString("D");
			_permits.SetupSequence(p => p.GetByIdForDepartmentAsync(Department, id))
				.ReturnsAsync(new RmsPermit { RmsPermitId = id, DepartmentId = Department, PermitNumber = "PRM-3" })
				.ReturnsAsync(new RmsPermit { RmsPermitId = id, DepartmentId = Department, PermitNumber = "PRM-3", OperatorUserId = Supervisor });
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Source = FireWatchSource.Permit, RmsPermitId = id, Title = "Post hot work", OperatorUserId = Member, WatcherUserIds = new List<string> { Watcher } }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("ChangedSinceLoaded");
			_rows.Rows.OfType<FireWatch>().Should().ContainSingle();
		}

		private FireWatch OverdueUnstaffedWatch(int? pageGroupId)
		{
			var watch = new FireWatch
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = UtcNow.AddHours(-2), State = (int)FireWatchState.Active, StartedOn = UtcNow.AddHours(-2),
				RoundIntervalMinutes = 15, GraceMinutes = 5, StepMinutes = 5, Title = "Unstaffed", PageGroupId = pageGroupId, NextRoundDueOn = UtcNow.AddMinutes(-30)
			};
			_rows.Rows.Add(watch);
			return watch;
		}

		[Test]
		public async Task A_final_page_group_with_nobody_active_is_retried_until_someone_can_be_paged()
		{
			_groups.Setup(g => g.GetGroupByIdAsync(9, false)).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 9, DepartmentId = Department, Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "removed-user" } } });
			OverdueUnstaffedWatch(9);
			var first = await Service().SweepAsync(UtcNow);
			first.EscalationsSent.Should().Be(0); first.Failures.Should().Be(1, "the final step reached nobody");
			_rows.Rows.OfType<FireWatch>().Single().EscalationStep.Should().Be(3, "the watch goes back a step so a later sweep pages the group again");

			_groups.Setup(g => g.GetGroupByIdAsync(9, false)).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 9, DepartmentId = Department, Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = Member } } });
			Advance(TimeSpan.FromMinutes(5));
			(await Service().SweepAsync(UtcNow)).EscalationsSent.Should().Be(1);
			_rows.Rows.OfType<FireWatch>().Single().EscalationStep.Should().Be(4);
			_rows.Rows.OfType<FireWatch>().Single().MissedRounds.Should().Be(1, "retrying the page does not count the miss again");
		}

		[Test]
		public async Task A_ladder_with_no_page_group_configured_simply_ends()
		{
			OverdueUnstaffedWatch(null);
			var result = await Service().SweepAsync(UtcNow);
			result.Failures.Should().Be(0);
			_rows.Rows.OfType<FireWatch>().Single().EscalationStep.Should().Be(4);
		}

		[Test]
		public async Task A_round_request_id_is_one_performers_round()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher, Member } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			await service.AcceptWatchAsync(As(Member), watchId);
			var request = Guid.NewGuid().ToString("D");
			var stored = await service.RecordRoundAsync(As(Watcher), new FireWatchRoundInput { WatchId = watchId, RequestId = request });

			(await FluentActions.Awaiting(() => service.RecordRoundAsync(As(Member), new FireWatchRoundInput { WatchId = watchId, RequestId = request, Observation = FireWatchObservation.IssueFound }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("InvalidInput", "another member's round is never returned as this member's success");
			(await service.RecordRoundAsync(As(Watcher), new FireWatchRoundInput { WatchId = watchId, RequestId = request })).Id.Should().Be(stored.Id, "the same performer's resend is the stored round");
			_rows.Rows.OfType<FireWatchRound>().Should().ContainSingle();
		}

		[Test]
		public async Task A_resent_accept_or_offer_is_acknowledged_after_the_watch_ended()
		{
			var service = Service();
			var type = await TypeAsync(service);
			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			await service.AcceptWatchAsync(As(Watcher), watchId);
			await service.HandOverAsync(As(Watcher), watchId, Member);
			await service.CancelWatchAsync(As(Admin), watchId, _rows.Rows.OfType<FireWatch>().Single().Revision);

			await service.AcceptWatchAsync(As(Watcher), watchId);
			await service.HandOverAsync(As(Watcher), watchId, Member);
			(await FluentActions.Awaiting(() => service.AcceptWatchAsync(As(Member), watchId)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("WatchClosed", "an offer never accepted is not acknowledged");
			(await FluentActions.Awaiting(() => service.HandOverAsync(As(Watcher), watchId, Supervisor)).Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("WatchClosed");
		}

		[Test]
		public async Task A_failed_department_page_read_keeps_the_sweeps_counts()
		{
			var started = UtcNow.AddHours(-11);
			var impairment = new FireImpairment { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = started, State = (int)FireImpairmentState.Active, ThresholdMinutes = 600, Title = "Zone 1" };
			_rows.Rows.Add(impairment);
			_rows.Rows.Add(new FireImpairmentInterval { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = started, FireImpairmentId = impairment.Id, StartedOn = started });
			var page = new[] { Department }.Concat(Enumerable.Range(1001, 199)).ToList();
			var rows = new FailingDepartmentPageRows(_rows, page);

			var result = await FireProtectionLogic.Process(Service(rows), UtcNow);

			rows.Reads.Should().Be(2);
			result.Departments.Should().Be(200); result.ThresholdAlerts.Should().Be(1); result.Failures.Should().Be(1);
		}

		[Test]
		public async Task The_export_register_is_every_impairment_newest_first_and_open_only_on_request()
		{
			string Seed(int hoursAgo, FireImpairmentState state)
			{
				var row = new FireImpairment { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = UtcNow.AddHours(-hoursAgo), State = (int)state, ThresholdMinutes = 600, Title = "Zone " + hoursAgo };
				_rows.Rows.Add(row);
				return row.Id;
			}
			var oldest = Seed(3, FireImpairmentState.Active); var restored = Seed(2, FireImpairmentState.Restored); var newest = Seed(1, FireImpairmentState.Suspended);
			var service = Service();
			(await service.ImpairmentRegisterAsync(As(Member), true)).Select(s => s.Impairment.Id).Should().Equal(newest, restored, oldest);
			(await service.ImpairmentRegisterAsync(As(Member), false)).Select(s => s.Impairment.Id).Should().Equal(newest, oldest);
		}

		[Test]
		public async Task A_failed_flag_lookup_refuses_the_board_as_unavailable_not_as_switched_off()
		{
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, It.IsAny<int>())).ThrowsAsync(new InvalidOperationException("flag store down"));
			(await FluentActions.Awaiting(() => Service().BoardAsync(As(Member))).Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(503);
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, It.IsAny<int>())).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = false });
			(await FluentActions.Awaiting(() => Service().BoardAsync(As(Member))).Should().ThrowAsync<FireProtectionException>()).Which.StatusCode.Should().Be(404);
		}
	}
}
