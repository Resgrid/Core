using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review, fork B (the Tasks read, query and sweep path): every list, tile, report, evidence count and sweep covers the whole matching set
	/// (predicates in the repository query, not on a capped page in memory), the calendar's start bound, identity comparison in scope checks, the
	/// newest timeline page, the owner re-check and cancellation at the sweep's write, and one canonical Records row reference.
	/// </summary>
	public partial class DepartmentTasksServiceTests
	{
		private sealed partial class Rows
		{
			/// <summary>The tokens the department lock was taken with, and a hook run as it is taken.</summary>
			public readonly List<CancellationToken> LockTokens = new List<CancellationToken>();
			public Action OnLock;

			public Task LockDepartmentAsync(int departmentId, CancellationToken cancellationToken)
			{
				Locks++; LockTokens.Add(cancellationToken); OnLock?.Invoke();
				cancellationToken.ThrowIfCancellationRequested();
				return Task.CompletedTask;
			}

			private static bool SameId(string a, string b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

			/// <summary>The repository's extended task filters, with its case-insensitive member and audience ids.</summary>
			private IEnumerable<DepartmentTask> Matching(int departmentId, DepartmentTaskRowQuery q)
			{
				q ??= new DepartmentTaskRowQuery();
				var wanted = q.States ?? ListStates;
				const int person = (int)DepartmentTaskAudienceKinds.Person;
				var verifying = new HashSet<string>(Of<DepartmentTaskCategory>().Where(c => c.DepartmentId == departmentId && c.RequiresVerification).Select(c => c.Id), StringComparer.Ordinal);
				return Of<DepartmentTask>().Where(t => t.DepartmentId == departmentId && wanted.Contains(t.State)
					&& (q.Audiences == null || q.Audiences.Any(a => a.Kind == t.AudienceKind && SameId(a.Id, t.AudienceId)))
					&& (q.ClaimedBy == null || SameId(t.ClaimedByUserId, q.ClaimedBy)) && (q.CreatedBy == null || SameId(t.CreatedBy, q.CreatedBy))
					&& (q.MineOf == null || t.AudienceKind == person && SameId(t.AudienceId, q.MineOf) || SameId(t.ClaimedByUserId, q.MineOf))
					&& (!q.UnclaimedOnly || t.ClaimedByUserId == null && t.AudienceKind != person)
					&& (!q.ExcludeSelfTasks || !(t.AudienceKind == person && SameId(t.AudienceId, t.CreatedBy)))
					&& (q.CategoryId == null || t.CategoryId == q.CategoryId)
					&& (q.DueFrom == null || t.DueOn != null && t.DueOn >= q.DueFrom) && (q.DueBefore == null || t.DueOn != null && t.DueOn <= q.DueBefore)
					&& (!q.DoneAwaitingVerificationOnly || t.State != (int)DepartmentTaskStates.Done || t.CategoryId != null && verifying.Contains(t.CategoryId))
					&& (q.CompletedFrom == null || t.CompletedOn != null && t.CompletedOn >= q.CompletedFrom) && (q.CompletedBefore == null || t.CompletedOn != null && t.CompletedOn < q.CompletedBefore)
					&& (q.OwnerIn == null || q.OwnerIn.Any(o => SameId(o, !string.IsNullOrEmpty(t.ClaimedByUserId) ? t.ClaimedByUserId : t.AudienceKind == person ? t.AudienceId : null))));
			}

			public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, DepartmentTaskRowQuery query, int skip, int take, CancellationToken cancellationToken = default)
			{
				if (skip < 0 || take <= 0 || take > 5000) throw new ArgumentException("page");
				var rows = Matching(departmentId, query).ToList();
				rows.Sort(Order);
				return Task.FromResult((rows.Skip(skip).Take(take).Select(Copy).ToList(), rows.Count));
			}

			public Task<List<DepartmentTaskOwnerCount>> TaskOwnerCountsAsync(int departmentId, DepartmentTaskRowQuery query, CancellationToken cancellationToken = default) =>
				Task.FromResult(Matching(departmentId, query)
					.GroupBy(t => (Owner: !string.IsNullOrEmpty(t.ClaimedByUserId) ? t.ClaimedByUserId.ToLowerInvariant()
						: t.AudienceKind == (int)DepartmentTaskAudienceKinds.Person ? t.AudienceId?.ToLowerInvariant() : null, Shared: t.AudienceKind != (int)DepartmentTaskAudienceKinds.Person))
					.Select(g => new DepartmentTaskOwnerCount { OwnerUserId = g.Key.Owner, Shared = g.Key.Shared, Count = g.Count() }).ToList());

			public Task<List<string>> TaskCategoryIdsAsync(int departmentId, IReadOnlyCollection<int> sourceKinds, CancellationToken cancellationToken = default) =>
				Task.FromResult(Of<DepartmentTask>().Where(t => t.DepartmentId == departmentId && t.CategoryId != null && sourceKinds.Contains(t.SourceKind))
					.Select(t => t.CategoryId).Distinct().ToList());

			public Task<List<DepartmentTask>> DueTasksPageAsync(int departmentId, DateTime horizon, DateTime? afterDueOn, string afterId, int take, CancellationToken cancellationToken = default) =>
				Task.FromResult(Of<DepartmentTask>().Where(t => t.DepartmentId == departmentId && t.State is 1 or 2 or 3 && t.DueOn != null && t.DueOn <= horizon
						&& (afterDueOn == null || afterId == null || t.DueOn > afterDueOn || t.DueOn == afterDueOn && string.CompareOrdinal(t.Id, afterId) > 0))
					.OrderBy(t => t.DueOn).ThenBy(t => t.Id, StringComparer.Ordinal).Take(take).Select(Copy).ToList());
		}

		private int _seeded;

		/// <summary>A task row written straight into the store (bulk fixtures; no events or audit).</summary>
		private DepartmentTask Seed(string title, DepartmentTaskStates state = DepartmentTaskStates.Open, DateTime? due = null, DepartmentTaskAudienceKinds kind = DepartmentTaskAudienceKinds.Person,
			string audienceId = Member, string createdBy = Manager, string claimedBy = null, string category = null, DepartmentTaskSourceKinds source = DepartmentTaskSourceKinds.Manual,
			DateTime? createdOn = null, DateTime? overdueRaisedOn = null)
		{
			var number = ++_seeded;
			var task = new DepartmentTask
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Title = title, State = (int)state, DueOn = due, AudienceKind = (int)kind, AudienceId = audienceId,
				CreatedBy = createdBy, ClaimedByUserId = claimedBy, CategoryId = category, SourceKind = (int)source, SourceRef = source == DepartmentTaskSourceKinds.Manual ? null : "src-" + number,
				CreatedOn = createdOn ?? Now, UpdatedOn = createdOn ?? Now, Revision = 1, NumberYear = 2026, NumberSequence = 5000 + number, DisplayNumber = "TSK-2026-" + (5000 + number).ToString("000000"),
				Priority = (int)DepartmentTaskPriorities.Normal, OverdueRaisedOn = overdueRaisedOn
			};
			_rows.All.Add(task);
			return task;
		}

		private DepartmentTaskCategory SeedCategory(string name, bool verifying = false, bool archived = false, DateTime? createdOn = null)
		{
			var category = new DepartmentTaskCategory
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Name = name, RequiresVerification = verifying, IsArchived = archived, CreatedOn = createdOn ?? Now, UpdatedOn = createdOn ?? Now,
				Revision = 1, DueSoonMinutes = 60
			};
			_rows.All.Add(category);
			return category;
		}

		private void LockToGroup() =>
			_rule = new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ManageTasks, Action = (int)PermissionActions.DepartmentAndGroupAdmins, LockToGroup = true };

		// ---------------------------------------------------------------- CR4, CR60: Done eligibility before the count and the page

		[Test]
		public async Task Pr596_a_default_list_leaves_out_final_done_tasks_before_it_pages()
		{
			// Two final Done tasks sort ahead of the open one; a page of two must still hold the open task.
			Seed("Done first", DepartmentTaskStates.Done, Now.AddHours(1));
			Seed("Done second", DepartmentTaskStates.Done, Now.AddHours(2));
			var open = Seed("Still open", DepartmentTaskStates.Open, Now.AddHours(3));

			var page = await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, Take = 2 });
			page.Total.Should().Be(1);
			page.Items.Select(i => i.Id).Should().Equal(open.Id);

			// An explicit Done filter still returns final Done tasks.
			(await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, States = new List<int> { (int)DepartmentTaskStates.Done } })).Total.Should().Be(2);
		}

		[Test]
		public async Task Pr596_the_awaiting_verification_list_matches_the_board_tile()
		{
			var verifying = SeedCategory("Corrective", verifying: true);
			var plain = SeedCategory("Plain");
			var awaiting = Seed("Awaiting a verifier", DepartmentTaskStates.Done, Now.AddHours(2), category: verifying.Id);
			Seed("Final", DepartmentTaskStates.Done, Now.AddHours(1), category: plain.Id);
			Seed("Uncategorized final", DepartmentTaskStates.Done, Now.AddHours(1));
			Seed("Open in the verifying category", DepartmentTaskStates.Open, Now.AddHours(1), category: verifying.Id);

			var counts = await Service().GetBoardCountsAsync(As(Manager));
			var list = await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, AwaitingVerificationOnly = true, Take = 1 });
			counts.AwaitingVerification.Should().Be(1);
			list.Total.Should().Be(counts.AwaitingVerification);
			list.Items.Select(i => i.Id).Should().Equal(awaiting.Id);
			list.Items.Single().AwaitingVerification.Should().BeTrue();

			// With a Done state named alongside, the flag still keeps only the ones awaiting verification; with no Done state it is empty.
			(await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, AwaitingVerificationOnly = true, States = new List<int> { 4 } })).Total.Should().Be(1);
			(await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, AwaitingVerificationOnly = true, States = new List<int> { 1 } })).Total.Should().Be(0);
		}

		// ---------------------------------------------------------------- CR5: Created by me and Mine page the whole set

		[Test]
		public async Task Pr596_created_by_me_counts_and_pages_past_the_memory_cap()
		{
			// More self tasks than the old in-memory cap sort ahead of the one task the manager made for someone else.
			for (var i = 0; i < DepartmentTasksService.MemoryCap; i++) Seed("Self " + i, due: Now.AddMinutes(i + 1), audienceId: Manager, createdBy: Manager);
			var forMember = Seed("For the member", due: Now.AddDays(30), audienceId: Member, createdBy: Manager);

			var page = await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.CreatedByMe });
			page.Total.Should().Be(1);
			page.Items.Select(i => i.Id).Should().Equal(forMember.Id);
		}

		[Test]
		public async Task Pr596_mine_counts_and_pages_past_the_memory_cap()
		{
			// More Person tasks than one capped read held, then a claimed shared task due last.
			for (var i = 0; i <= DepartmentTasksService.MemoryCap; i++) Seed("Mine " + i, due: Now.AddMinutes(i + 1), audienceId: Member);
			var claimed = Seed("Claimed role task", DepartmentTaskStates.InProgress, Now.AddDays(30), DepartmentTaskAudienceKinds.Role, RoleId.ToString(), claimedBy: Member);

			var first = await Service().ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Mine, Take = 10 });
			first.Total.Should().Be(DepartmentTasksService.MemoryCap + 2);
			var last = await Service().ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Mine, Skip = DepartmentTasksService.MemoryCap + 1, Take = 10 });
			last.Items.Select(i => i.Id).Should().Equal(claimed.Id);

			// A filter on one audience keeps the Mine predicate (the member's own or claimed work in that audience).
			var role = await Service().ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Mine, AudienceKind = (int)DepartmentTaskAudienceKinds.Role, AudienceId = RoleId.ToString() });
			role.Items.Select(i => i.Id).Should().Equal(claimed.Id);
		}

		// ---------------------------------------------------------------- CR51, CR1: tiles and evidence count the whole set

		[Test]
		public async Task Pr596_needs_an_owner_counts_an_inactive_owner_past_the_memory_cap()
		{
			for (var i = 0; i < DepartmentTasksService.MemoryCap; i++) Seed("Owned " + i, due: Now.AddMinutes(i + 1), audienceId: Member);
			Seed("Owner left", due: Now.AddDays(30), audienceId: Member2);
			_inactive.Add(Member2);

			var counts = await Service().GetBoardCountsAsync(As(Manager));
			counts.Open.Should().Be(DepartmentTasksService.MemoryCap + 1);
			counts.NeedsOwner.Should().Be(1);
		}

		[Test]
		public async Task Pr596_assist_evidence_counts_past_the_caps()
		{
			// 1,000 overdue tasks with an active owner sort ahead of the one overdue task nobody owns.
			for (var i = 0; i < DepartmentTasksService.MemoryCap; i++) Seed("Owned " + i, due: Now.AddDays(-30).AddMinutes(i), audienceId: Member);
			Seed("Unclaimed role task", due: Now.AddMinutes(-5), kind: DepartmentTaskAudienceKinds.Role, audienceId: RoleId.ToString());
			// 500 older categories fill the first category page; the corrective category without verification is after them, and its only task is the
			// oldest of more than 1,000 corrective tasks.
			for (var i = 0; i < 500; i++) SeedCategory("Old " + i, archived: true, createdOn: Now.AddDays(-400).AddMinutes(i));
			var verifying = SeedCategory("Corrective, verified", verifying: true);
			var unverified = SeedCategory("Corrective, unverified");
			Seed("Oldest violation", DepartmentTaskStates.Done, category: unverified.Id, source: DepartmentTaskSourceKinds.InspectionViolation, createdOn: Now.AddDays(-200));
			for (var i = 0; i < DepartmentTasksService.MemoryCap; i++)
				Seed("Failed item " + i, DepartmentTaskStates.Done, category: verifying.Id, source: DepartmentTaskSourceKinds.ChecklistItem, createdOn: Now.AddDays(-100).AddMinutes(i));

			var evidence = await Full().GetAssistEvidenceAsync(As(Admin));
			evidence.OverdueWithoutOwner.Should().Be(1);
			evidence.CorrectiveCategoriesWithoutVerification.Should().Be(1);
		}

		[Test]
		public async Task Pr596_assist_evidence_stops_when_the_caller_cancels()
		{
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();
			await FluentActions.Awaiting(() => Full().GetAssistEvidenceAsync(As(Admin), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
		}

		// ---------------------------------------------------------------- CR50: every category page

		[Test]
		public async Task Pr596_categories_past_the_first_page_are_listed()
		{
			for (var i = 0; i < 500; i++) SeedCategory("Archived " + i, archived: true, createdOn: Now.AddDays(-10).AddMinutes(i));
			var active = SeedCategory("New active");

			(await Service().GetCategoriesAsync(As(Member))).Select(c => c.Id).Should().Equal(active.Id);
			(await Service().GetCategoriesAsync(As(Member), includeArchived: true)).Should().HaveCount(501);
			_rows.Of<DepartmentTaskCategory>().Should().HaveCount(501, "presets are copied only into an empty inventory");
		}

		// ---------------------------------------------------------------- CR52: identity comparison in scope checks

		[Test]
		public async Task Pr596_a_locked_board_filter_matches_a_member_id_in_any_case()
		{
			LockToGroup();
			var task = Seed("For the member", due: Now.AddHours(1), audienceId: Member);
			Seed("Outside the group", due: Now.AddHours(1), audienceId: Member2);

			var page = await Service().ListAsync(As(Manager), new DepartmentTaskQuery
			{
				Lane = DepartmentTaskLanes.Board, AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = Member.ToUpperInvariant()
			});
			page.Items.Select(i => i.Id).Should().Equal(task.Id);
			(await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = Member2 }))
				.Items.Should().BeEmpty("a member outside the manager's group stays out of reach");
		}

		// ---------------------------------------------------------------- CR8: the report's scope before its cap

		[Test]
		public async Task Pr596_a_locked_report_applies_the_group_before_the_cap()
		{
			LockToGroup();
			// The report cap's worth of other groups' tasks come first; the manager's group has one task after them.
			for (var i = 0; i < DepartmentTasksService.ReportCap; i++)
				_rows.All.Add(new DepartmentTask
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Title = "Elsewhere", State = (int)DepartmentTaskStates.Open, AudienceKind = (int)DepartmentTaskAudienceKinds.Person,
					AudienceId = Member2, CreatedBy = Admin, CreatedOn = Now.AddMinutes(-60), UpdatedOn = Now, Revision = 1
				});
			Seed("In the group", audienceId: Member, createdOn: Now.AddMinutes(-30));

			var report = await Full().GetReportAsync(As(Manager), new DepartmentTaskReportQuery
			{
				FromUtc = Now.AddDays(-1), UntilUtc = Now.AddDays(1), GroupBy = (int)DepartmentTaskReportGroupings.Owner
			});
			report.Total.Created.Should().Be(1);
			report.Truncated.Should().BeFalse("other groups' tasks never mark the manager's report truncated");
		}

		// ---------------------------------------------------------------- CR14: the calendar's start bound

		[Test]
		public async Task Pr596_the_calendar_reads_past_tasks_due_before_its_range()
		{
			for (var i = 0; i < DepartmentTasksService.MemoryCap; i++) Seed("Long overdue " + i, due: Now.AddDays(-60).AddMinutes(i), audienceId: Member);
			var inRange = Seed("Due this week", due: Now.AddDays(3), audienceId: Member);

			var entries = await Sm10c().GetCalendarAsync(As(Member), Now, Now.AddDays(30));
			entries.Select(e => e.TaskId).Should().Equal(inRange.Id);
		}

		// ---------------------------------------------------------------- CR53: the newest timeline page

		[Test]
		public async Task Pr596_a_new_comment_shows_after_the_first_thousand_events()
		{
			var task = await Service().CreateAsync(As(Member), For(Member));
			for (var i = 0; i < DepartmentTasksService.MaxTimeline; i++)
				_rows.All.Add(new DepartmentTaskEvent
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, TaskId = task.Id, Kind = (int)DepartmentTaskEventKinds.Commented, CreatedBy = Member, CreatedOn = Now.AddDays(-1).AddSeconds(i)
				});
			await Service().CommentAsync(As(Member), task.Id, "The newest note");

			var detail = await Service().GetAsync(As(Member), task.Id);
			detail.Timeline.Should().HaveCount(DepartmentTasksService.MaxTimeline);
			detail.Timeline.Last().Note.Should().Be("The newest note");
			detail.Timeline.Select(e => e.On).Should().BeInAscendingOrder();
			detail.TimelineTruncated.Should().BeTrue();
			(await Service().GetAsync(As(Member), (await Service().CreateAsync(As(Member), For(Member))).Id)).TimelineTruncated.Should().BeFalse();
		}

		// ---------------------------------------------------------------- CR6, CR56, CR57: the sweep

		[Test]
		public async Task Pr596_the_sweep_reaches_due_tasks_past_its_first_page()
		{
			// A thousand overdue tasks need nothing more (their Due reminder and overdue step are recorded) and sort ahead of a task due soon.
			for (var i = 0; i < 1000; i++)
			{
				var done = Seed("Handled " + i, due: Now.AddDays(-2).AddMinutes(i), audienceId: Member, overdueRaisedOn: Now.AddDays(-1));
				_rows.All.Add(new DepartmentTaskEvent
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, TaskId = done.Id, Kind = (int)DepartmentTaskEventKinds.ReminderSent, Step = (int)DepartmentTaskReminderSteps.Due,
					CreatedOn = Now.AddDays(-1)
				});
			}
			Seed("Due soon", due: Now.AddMinutes(30), audienceId: Member);
			_sent.Clear();

			var result = await Service().SweepDepartmentAsync(Dept);
			result.RemindersSent.Should().Be(1);
			_sent.Should().ContainSingle(s => s.User == Member && s.Title == Title(DepartmentTasksService.NotifyDueSoonKey, "Due soon"));
		}

		[Test]
		public async Task Pr596_the_sweep_re_reads_an_owner_its_snapshot_calls_inactive()
		{
			var task = Seed("Owner came back", due: Now.AddMinutes(30), audienceId: Member2);
			// The run's snapshot (the first read) still lists the owner as inactive; the member came back after it, so the member row read
			// fresh at the write and the notice handoff's own membership re-read (fork A, CR48) both see them active again.
			var membershipReads = 0;
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(() => ++membershipReads == 1
				? new HashSet<string>(new[] { Admin, Manager, Officer, SeatedMember, Member, Outsider }, StringComparer.OrdinalIgnoreCase)
				: new HashSet<string>(new[] { Admin, Manager, Officer, SeatedMember, Member, Member2, Outsider }, StringComparer.OrdinalIgnoreCase));
			_sent.Clear();

			var result = await Service().SweepDepartmentAsync(Dept);
			result.OwnersInactive.Should().Be(0);
			_rows.Of<DepartmentTaskEvent>().Should().NotContain(e => e.TaskId == task.Id && e.Kind == (int)DepartmentTaskEventKinds.OwnerInactive);
			_sent.Should().NotContain(s => s.Title == Title(DepartmentTasksService.NotifyOwnerInactiveKey, "Owner came back"));
			_sent.Should().Contain(s => s.User == Member2, "the owner is active at the write, so the reminder is theirs");
		}

		[Test]
		public async Task Pr596_the_sweep_token_reaches_the_department_lock_and_a_cancelled_write_commits_nothing()
		{
			Seed("Due soon", due: Now.AddMinutes(30), audienceId: Member);
			using var run = new CancellationTokenSource();
			await Service().SweepDepartmentAsync(Dept, run.Token);
			_rows.LockTokens.Should().Contain(run.Token);

			Seed("Also due soon", due: Now.AddMinutes(40), audienceId: Member);
			var commits = _commits;
			_sent.Clear();
			using var stopping = new CancellationTokenSource();
			_rows.OnLock = () => stopping.Cancel();
			await FluentActions.Awaiting(() => Service().SweepDepartmentAsync(Dept, stopping.Token)).Should().ThrowAsync<OperationCanceledException>();
			_commits.Should().Be(commits, "the cancelled lock wait discards the transaction");
			_sent.Should().BeEmpty("nothing after a cancelled write runs");
		}

		// ---------------------------------------------------------------- CR58: one canonical Records row reference

		[Test]
		public async Task Pr596_a_row_task_stores_the_row_reference_the_records_page_looks_up()
		{
			Records(CorrectiveActions());
			// The caller names the row by its GroupId; the stored reference is the RowKey form the Records page queries with.
			var byGroup = DepartmentTaskRules.RecordRowSourceRef(RecordId, "actions", "g-1");
			(await Sm10c().GetSourceDraftAsync(As(Manager), (int)DepartmentTaskSourceKinds.RecordRow, byGroup)).SourceRef.Should().Be(RowRef);
			var created = await Sm10c().CreateAsync(As(Manager), new DepartmentTaskInput
			{
				Title = "Replace the cracked guard", AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = Member, SourceKind = (int)DepartmentTaskSourceKinds.RecordRow, SourceRef = byGroup
			});
			Stored(created.Id).SourceRef.Should().Be(RowRef);
			(await Sm10c().GetLinkedTasksAsync(As(Manager), (int)DepartmentTaskSourceKinds.RecordRow, new[] { RowRef })).Items.Select(t => t.Id).Should().Equal(created.Id);
		}
	}
}
