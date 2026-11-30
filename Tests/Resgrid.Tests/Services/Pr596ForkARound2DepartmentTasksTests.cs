using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review round 2, fork A (Workforce Pro tasks): a replay recognized by the source identity its create resolved (a call by its id,
	/// a Records row by the spelling the request used), notices re-checked against the audience they are meant for, the "needs an owner" list
	/// counted and paged like its tile, a resumed promotion that keeps its order linked and its note consistent, a restored occurrence's
	/// label, the evidence's category read stopping with its request, and the sweep reading the owner under the lock.
	/// </summary>
	public partial class DepartmentTasksServiceTests
	{
		private sealed partial class Rows
		{
			/// <summary>The (row type, token) of every token-carrying list read, and a hook run as one starts.</summary>
			public readonly List<(Type Type, CancellationToken Token)> ListTokens = new List<(Type Type, CancellationToken Token)>();
			public Action<Type> OnListWithToken;

			public Task<List<T>> ListAsync<T>(int departmentId, object filter, int skip, int take, bool newestFirst, CancellationToken cancellationToken) where T : WorkforceRow
			{
				ListTokens.Add((typeof(T), cancellationToken)); OnListWithToken?.Invoke(typeof(T));
				cancellationToken.ThrowIfCancellationRequested();
				return ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			}
		}

		// ---------------------------------------------------------------- IN4735336920: the replay's source identity

		private DepartmentTaskInput ForkA2Call(string requestId, string sourceRef, int? callId = null)
		{
			var input = For(Member, title: "Follow-up for call 26-0042");
			input.SourceKind = (int)DepartmentTaskSourceKinds.Call; input.SourceRef = sourceRef; input.CallId = callId; input.RequestId = requestId;
			return input;
		}

		[Test]
		public async Task ForkA2_a_resent_call_create_is_compared_by_the_call_id_its_create_resolved()
		{
			var call = new Call { CallId = 42, DepartmentId = Dept, Number = "26-0042", Name = "Alarm" };
			_calls.Setup(c => c.GetCallByIdAsync(42, It.IsAny<bool>())).ReturnsAsync(() => call);
			var service = Full();

			// A reference read as a call id ("0042" is call 42), and a CallId sent with the call's number as its reference (the id wins).
			var padded = await service.CreateAsync(As(Member), ForkA2Call("omni-0042", "0042"));
			var numbered = await service.CreateAsync(As(Member), ForkA2Call("omni-num", "26-0042", 42));
			Stored(padded.Id).SourceRef.Should().Be("42");
			Stored(padded.Id).CallId.Should().Be(42);

			call.IsDeleted = true; // the replay is recognized without the call
			(await service.CreateAsync(As(Member), ForkA2Call("omni-0042", "0042"))).Id.Should().Be(padded.Id);
			(await service.CreateAsync(As(Member), ForkA2Call("omni-num", "26-0042", 42))).Id.Should().Be(numbered.Id);
			(await service.CreateAsync(As(Member), ForkA2Call("omni-0042", "42"))).Id.Should().Be(padded.Id, "the same call however its id is spelled");

			// Another call under the same request id is another source.
			(await Refused(() => service.CreateAsync(As(Member), ForkA2Call("omni-0042", "0043")))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 409 && e.Code == "Conflict");
			(await Refused(() => service.CreateAsync(As(Member), ForkA2Call("omni-num", "26-0042", 43)))).StatusCode.Should().Be(409);
			_rows.Of<DepartmentTask>().Should().HaveCount(2);
		}

		[Test]
		public async Task ForkA2_a_resent_records_row_create_named_by_its_group_id_returns_the_stored_task_after_the_record_is_gone()
		{
			Records(CorrectiveActions());
			var byGroup = DepartmentTaskRules.RecordRowSourceRef(RecordId, "actions", "g-1");
			DepartmentTaskInput Row(string sourceRef) => new DepartmentTaskInput
			{
				Title = "Replace the cracked guard", AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = Member, SourceKind = (int)DepartmentTaskSourceKinds.RecordRow,
				SourceRef = sourceRef, RequestId = "row-req-1"
			};
			var created = await Sm10c().CreateAsync(As(Manager), Row(byGroup));
			Stored(created.Id).SourceRef.Should().Be(RowRef, "stored by the RowKey the Records page looks up");
			Stored(created.Id).RequestSourceRef.Should().Be(byGroup, "the request's own spelling is kept with its id");

			Records(CorrectiveActions(), canView: false); // the record can no longer be read
			(await Sm10c().CreateAsync(As(Manager), Row(byGroup))).Id.Should().Be(created.Id);
			(await Sm10c().CreateAsync(As(Manager), Row(RowRef))).Id.Should().Be(created.Id, "the canonical spelling names the same row");
			(await Refused(() => Sm10c().CreateAsync(As(Manager), Row(DepartmentTaskRules.RecordRowSourceRef(RecordId, "actions", "g-2"))))).StatusCode.Should().Be(409);
			_rows.Of<DepartmentTask>().Should().ContainSingle();
		}

		[Test]
		public async Task ForkA2_a_create_whose_reference_is_already_canonical_keeps_no_request_spelling()
		{
			var create = For(Member); create.SourceKind = (int)DepartmentTaskSourceKinds.ChecklistItem; create.SourceRef = "c-1:i-1"; create.RequestId = "chk-1";
			var created = await Service().CreateAsync(As(Member), create);
			Stored(created.Id).RequestSourceRef.Should().BeNull();
			var plain = await Service().CreateAsync(As(Member), For(Member));
			Stored(plain.Id).RequestSourceRef.Should().BeNull("no request id, nothing to recognize");
		}

		// ---------------------------------------------------------------- IN4735336931: the notice's audience at the handoff

		private HashSet<string> ForkA2Members(int kind, string id, params string[] members)
		{
			var current = new HashSet<string>(members, StringComparer.OrdinalIgnoreCase);
			_audiences.Setup(a => a.MembersAsync(Dept, kind, id)).ReturnsAsync(() => new HashSet<string>(current));
			return current;
		}

		[Test]
		public async Task ForkA2_a_member_who_leaves_the_role_before_the_notice_goes_out_is_not_sent_its_title()
		{
			var role = ForkA2Members((int)DepartmentTaskAudienceKinds.Role, RoleId.ToString(), Member, Member2);
			// The workflow event goes out first after commit; Member2 moves out of the role between it and the notice (still a member).
			_events.Setup(e => e.SendMessage(It.IsAny<DepartmentTaskWorkflowEvent>())).Callback<DepartmentTaskWorkflowEvent>(e => { _published.Add(e); role.Remove(Member2); });

			await Service().CreateAsync(As(Manager), ForRole("Check hydrant 12"));

			_sent.Select(s => s.User).Should().Contain(Member).And.NotContain(Member2, "the title goes only to the audience the task is for now");
		}

		[Test]
		public async Task ForkA2_sweep_notices_go_only_to_members_still_in_the_audience_they_are_meant_for()
		{
			var role = ForkA2Members((int)DepartmentTaskAudienceKinds.Role, RoleId.ToString(), Member, Member2);
			var group = ForkA2Members((int)DepartmentTaskAudienceKinds.Group, GroupId.ToString(), Manager, Officer, Member);
			var ladder = JsonConvert.SerializeObject(new[] { new DepartmentTaskEscalationStep { AfterMinutes = 0, TargetKind = (int)DepartmentTaskAudienceKinds.Group, TargetId = GroupId.ToString() } });
			var escalating = SeedCategory("Escalating"); escalating.EscalationJson = ladder;
			var shared = Seed("Shared due soon", due: Now.AddMinutes(30), kind: DepartmentTaskAudienceKinds.Role, audienceId: RoleId.ToString());
			var overdue = Seed("Overdue pump test", due: Now.AddMinutes(-5), audienceId: Member, category: escalating.Id);
			// Each leaves right after the write that chose them commits, before its notices go out (the events of that write are in the store).
			_uow.Setup(u => u.CommitChanges()).Callback(() =>
			{
				_commits++;
				var events = _rows.Of<DepartmentTaskEvent>().ToList();
				if (events.Any(e => e.TaskId == shared.Id && e.Kind == (int)DepartmentTaskEventKinds.ReminderSent)) role.Remove(Member2);
				if (events.Any(e => e.TaskId == overdue.Id && e.Kind == (int)DepartmentTaskEventKinds.Escalated)) group.Remove(Officer);
			});
			_sent.Clear();

			await Service().SweepDepartmentAsync(Dept);

			_sent.Where(s => s.Title == Title(DepartmentTasksService.NotifyDueSoonKey, shared.Title)).Select(s => s.User).Should().BeEquivalentTo(new[] { Member });
			_sent.Where(s => s.Title == Title(DepartmentTasksService.NotifyEscalatedKey, overdue.Title)).Select(s => s.User).Should().BeEquivalentTo(new[] { Manager, Member });
			_rows.Of<DepartmentTaskEvent>().Single(e => e.TaskId == shared.Id && e.Kind == (int)DepartmentTaskEventKinds.ReminderSent).Recipients.Should().Be(2,
				"the event records whom the write chose; the handoff only narrows it");
		}

		// ---------------------------------------------------------------- IN4735336938: "needs an owner", list and tile

		[Test]
		public async Task ForkA2_the_needs_an_owner_list_holds_what_its_tile_counts_beyond_the_first_five_hundred_open_tasks()
		{
			for (var i = 0; i < 600; i++) Seed("Owned " + i, due: Now.AddHours(1).AddMinutes(i), audienceId: Member);
			var person = Seed("Left with a leaver", due: Now.AddDays(3), audienceId: Member2);
			var claimed = Seed("Claimed by a leaver", DepartmentTaskStates.InProgress, Now.AddDays(4), DepartmentTaskAudienceKinds.Role, RoleId.ToString(), claimedBy: Member2);
			Seed("Unclaimed shared", due: Now.AddDays(5), kind: DepartmentTaskAudienceKinds.Role, audienceId: RoleId.ToString());
			Seed("Done for a leaver", DepartmentTaskStates.Done, Now.AddDays(6), audienceId: Member2);
			_inactive.Add(Member2);
			var service = Service();

			var counts = await service.GetBoardCountsAsync(As(Manager));
			var page = await service.ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, OwnerInactiveOnly = true, Take = 25 });

			counts.NeedsOwner.Should().Be(2);
			page.Total.Should().Be(counts.NeedsOwner, "the list is the tile's set");
			page.Items.Select(t => t.Id).Should().Equal(person.Id, claimed.Id);
			page.Items.Should().OnlyContain(t => t.OwnerInactive);
			(await service.ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, OwnerInactiveOnly = true, Skip = 1, Take = 1 }))
				.Items.Single().Id.Should().Be(claimed.Id, "paged in the store, after the predicate");

			_inactive.Clear();
			(await service.ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board, OwnerInactiveOnly = true })).Total.Should().Be(0);
		}

		// ---------------------------------------------------------------- IN4735336946, R2-3, R2-4: resuming a promotion

		/// <summary>An earlier attempt reserved the task (closed as Promoted, no order linked, optionally with its note) and stopped.</summary>
		private DepartmentTask ForkA2Reserved(string taskId, string note = null)
		{
			var row = _rows.All.OfType<DepartmentTask>().Single(t => t.Id == taskId);
			row.State = (int)DepartmentTaskStates.Cancelled; row.CancelKind = (int)DepartmentTaskCancelKinds.Promoted; row.CancelledOn = Now; row.CancelledByUserId = Manager;
			if (note != null) row.Content = JsonConvert.SerializeObject(new DepartmentTaskContent { CancelNote = note });
			row.Revision += 1;
			return row;
		}

		private string ForkA2PromotedNote(string taskId)
		{
			var promoted = _rows.Of<DepartmentTaskEvent>().Single(e => e.TaskId == taskId && e.Kind == (int)DepartmentTaskEventKinds.Promoted);
			return promoted.Content == null ? null : JsonConvert.DeserializeObject<DepartmentTaskEventContent>(promoted.Content)?.Note;
		}

		private string ForkA2TaskNote(string taskId) =>
			Stored(taskId).Content == null ? null : JsonConvert.DeserializeObject<DepartmentTaskContent>(Stored(taskId).Content)?.CancelNote;

		[Test]
		public async Task ForkA2_a_resumed_promotion_links_its_order_when_the_first_attempt_fails_after_the_resume()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member, title: "Pump panel gauge cracked"));
			ForkAMaintenance();
			var firstOrder = new TaskCompletionSource<WorkOrderDetail>();
			var resumedOrder = new TaskCompletionSource<WorkOrderDetail>();
			_workOrders.SetupSequence(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>())).Returns(firstOrder.Task).Returns(resumedOrder.Task);

			// The first attempt reserves the task and waits on its order; a second manager resumes the reservation and waits on the same order.
			var first = service.PromoteAsync(As(Manager), task.Id, task.Revision, "Needs the shop");
			var reserved = Stored(task.Id);
			reserved.CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Promoted);
			var resumed = service.PromoteAsync(As(Admin), task.Id, reserved.Revision, null);
			first.IsCompleted.Should().BeFalse(); resumed.IsCompleted.Should().BeFalse();

			// The first attempt's order call fails first: it must not put the task back while the resumed attempt is still at work.
			firstOrder.SetException(new TimeoutException("The work order service timed out."));
			await FluentActions.Awaiting(() => first).Should().ThrowAsync<TimeoutException>();
			Stored(task.Id).State.Should().Be((int)DepartmentTaskStates.Cancelled, "the resumed attempt holds the reservation");

			resumedOrder.SetResult(ForkAOrder());
			var result = await resumed;

			result.WorkOrderId.Should().Be("wo-1");
			var stored = Stored(task.Id);
			stored.State.Should().Be((int)DepartmentTaskStates.Cancelled);
			stored.CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Promoted);
			stored.PromotedWorkOrderId.Should().Be("wo-1", "the order the promotion created is linked");
			ForkA2PromotedNote(task.Id).Should().Be("Needs the shop").And.Be(ForkA2TaskNote(task.Id), "the reservation's note, in both places");
			_published.Should().ContainSingle(e => e.TaskId == task.Id && e.WorkOrderId == "wo-1");
		}

		[Test]
		public async Task ForkA2_an_attempt_whose_reservation_was_taken_over_still_links_the_order_and_the_resumed_one_is_answered_as_promoted()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member));
			ForkAMaintenance();
			var firstOrder = new TaskCompletionSource<WorkOrderDetail>();
			var resumedOrder = new TaskCompletionSource<WorkOrderDetail>();
			_workOrders.SetupSequence(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>())).Returns(firstOrder.Task).Returns(resumedOrder.Task);

			var first = service.PromoteAsync(As(Manager), task.Id, task.Revision, "First note");
			var resumed = service.PromoteAsync(As(Admin), task.Id, Stored(task.Id).Revision, "Second note");

			firstOrder.SetResult(ForkAOrder());
			(await first).WorkOrderId.Should().Be("wo-1", "the reservation is the task's whichever attempt holds it");
			resumedOrder.SetResult(ForkAOrder());
			(await resumed).WorkOrderId.Should().Be("wo-1");

			Stored(task.Id).PromotedWorkOrderId.Should().Be("wo-1");
			ForkA2PromotedNote(task.Id).Should().Be("Second note").And.Be(ForkA2TaskNote(task.Id), "the note the resumed attempt saved");
			_published.Should().ContainSingle(e => e.TaskId == task.Id && e.WorkOrderId == "wo-1", "linked once");
		}

		[Test]
		public async Task ForkA2_a_resumed_promotion_records_the_note_the_task_keeps()
		{
			var service = Full();
			var kept = await service.CreateAsync(As(Manager), For(Member, title: "Kept note"));
			var replaced = await service.CreateAsync(As(Manager), For(Member, title: "Replaced note"));
			ForkAMaintenance();
			_workOrders.Setup(w => w.OrderIdForRequestAsync(It.IsAny<ChecklistActor>(), It.IsAny<string>())).ReturnsAsync("wo-1");
			var keptRow = ForkA2Reserved(kept.Id, "Note A");
			var replacedRow = ForkA2Reserved(replaced.Id, "Note A");

			await service.PromoteAsync(As(Manager), kept.Id, keptRow.Revision, null);
			await service.PromoteAsync(As(Manager), replaced.Id, replacedRow.Revision, "Note B");

			ForkA2TaskNote(kept.Id).Should().Be("Note A");
			ForkA2PromotedNote(kept.Id).Should().Be("Note A", "a resume without a note records the reservation's");
			ForkA2TaskNote(replaced.Id).Should().Be("Note B");
			ForkA2PromotedNote(replaced.Id).Should().Be("Note B", "a resume's own note is saved with the event");
		}

		[Test]
		public async Task ForkA2_a_failed_number_read_never_stops_a_resumed_promotion_from_linking_its_order()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member));
			ForkAMaintenance();
			var row = ForkA2Reserved(task.Id);
			_workOrders.Setup(w => w.OrderIdForRequestAsync(It.IsAny<ChecklistActor>(), DepartmentTasksService.PromoteRequestId(task.Id))).ReturnsAsync("wo-1");
			_workOrders.Setup(w => w.GetAsync(It.IsAny<ChecklistActor>(), "wo-1")).ThrowsAsync(new InvalidOperationException("Invalid operation. The connection is closed."));

			var result = await service.PromoteAsync(As(Manager), task.Id, row.Revision, null);

			result.WorkOrderId.Should().Be("wo-1");
			result.WorkOrderNumber.Should().BeNull();
			Stored(task.Id).PromotedWorkOrderId.Should().Be("wo-1");
		}

		[Test]
		public async Task ForkA2_a_reserved_promotion_offers_promote_again()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member));
			ForkAMaintenance();
			ForkA2Reserved(task.Id);
			(await service.GetAsync(As(Manager), task.Id)).Can.CanPromote.Should().BeTrue("the manager can resume it from the task page");
		}

		// ---------------------------------------------------------------- R2-5: a restored occurrence's label

		[Test]
		public async Task ForkA2_a_restored_occurrence_takes_the_renamed_recurrence_title_as_its_source_label()
		{
			var service = Full();
			var saved = await service.SaveRecurrenceAsync(As(Manager), null, Daily(Member));
			var id = saved.Recurrence.Id;
			var week = Occurrences(id);
			await service.SkipOccurrenceAsync(As(Manager), week[6].Id, week[6].Revision, null);

			var off = await service.SetRecurrenceActiveAsync(As(Manager), id, saved.Recurrence.Revision, false);
			var rename = Daily(Member); rename.Title = "Engine check"; rename.IsActive = false; rename.Revision = off.Recurrence.Revision;
			var renamed = await service.SaveRecurrenceAsync(As(Manager), id, rename);
			await service.SetRecurrenceActiveAsync(As(Manager), id, renamed.Recurrence.Revision, true);

			var restored = Occurrences(id).Where(t => t.State == (int)DepartmentTaskStates.Open && week.Any(w => w.Id == t.Id)).ToList();
			restored.Should().NotBeEmpty();
			restored.Should().OnlyContain(t => t.Title == "Engine check" && t.SourceLabel == "Engine check");
			Stored(week[6].Id).SourceLabel.Should().Be("Daily SCBA check", "a skipped occurrence stays as it was");
			Stored(week[6].Id).CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Skipped);
		}

		[Test]
		public async Task ForkA2_an_edited_title_moves_the_source_label_of_untouched_occurrences()
		{
			var service = Full();
			var saved = await service.SaveRecurrenceAsync(As(Manager), null, Daily(Member));
			var edit = Daily(Member); edit.Title = "Engine check"; edit.Revision = saved.Recurrence.Revision;
			await service.SaveRecurrenceAsync(As(Manager), saved.Recurrence.Id, edit);
			Occurrences(saved.Recurrence.Id).Where(t => t.State == (int)DepartmentTaskStates.Open).Should().OnlyContain(t => t.Title == "Engine check" && t.SourceLabel == "Engine check");
		}

		// ---------------------------------------------------------------- R2-6: the evidence's category read

		[Test]
		public async Task ForkA2_the_evidence_category_read_takes_the_request_token_and_stops_between_pages()
		{
			for (var i = 0; i < 501; i++) SeedCategory("Category " + i, createdOn: Now.AddDays(-10).AddMinutes(i));
			var used = _rows.Of<DepartmentTaskCategory>().First();
			Seed("From a failed item", category: used.Id, source: DepartmentTaskSourceKinds.ChecklistItem);
			var service = Full();

			using var request = new CancellationTokenSource();
			(await service.GetAssistEvidenceAsync(As(Admin), request.Token)).CorrectiveCategoriesWithoutVerification.Should().Be(1);
			_rows.ListTokens.Where(t => t.Type == typeof(DepartmentTaskCategory)).Should().HaveCount(2).And.OnlyContain(t => t.Token == request.Token);

			_rows.ListTokens.Clear();
			using var cancelled = new CancellationTokenSource();
			_rows.OnListWithToken = type => { if (type == typeof(DepartmentTaskCategory)) cancelled.Cancel(); };
			await FluentActions.Awaiting(() => service.GetAssistEvidenceAsync(As(Admin), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
			_rows.ListTokens.Count(t => t.Type == typeof(DepartmentTaskCategory)).Should().Be(1, "the second page is never read for a cancelled request");
		}

		// ---------------------------------------------------------------- K4735477536: the calendar past a thousand tasks

		[Test]
		public async Task ForkA2_the_calendar_lists_every_open_task_due_in_the_range_past_the_first_thousand()
		{
			for (var i = 0; i < 1500; i++) Seed("Due " + i, due: Now.AddMinutes(10 + i), audienceId: Member);
			var claimed = Seed("Claimed role task", DepartmentTaskStates.InProgress, Now.AddDays(2), DepartmentTaskAudienceKinds.Role, RoleId.ToString(), claimedBy: Member);
			Seed("Due after the range", due: Now.AddDays(40), audienceId: Member);

			var entries = await Service().GetCalendarAsync(As(Member), Now, Now.AddDays(30));

			entries.Should().HaveCount(1501);
			entries.Select(e => e.TaskId).Should().OnlyHaveUniqueItems().And.Contain(claimed.Id);
			entries.Select(e => e.DueUtc).Should().BeInAscendingOrder();
		}

		[Test]
		public async Task ForkA2_a_calendar_read_past_its_cap_ends_before_the_due_time_it_stopped_at()
		{
			var seeded = Enumerable.Range(0, DepartmentTasksService.CalendarReadCap + 300).Select(i => Seed("Due " + i, due: Now.AddMinutes(1 + i), audienceId: Member)).ToList();

			var entries = await Service().GetCalendarAsync(As(Member), Now, Now.AddDays(30));

			// The read stopped at the cap's last task: every task due before it is there, none after it (no gap in what is shown).
			entries.Select(e => e.TaskId).Should().Equal(seeded.Take(DepartmentTasksService.CalendarReadCap - 1).Select(t => t.Id));
		}

		// ---------------------------------------------------------------- R2-7: the owner's membership under the lock

		[Test]
		public async Task ForkA2_the_sweep_reads_the_owner_under_the_lock_even_when_its_snapshot_lists_them_active()
		{
			var task = Seed("Owner left during the run", due: Now.AddMinutes(30), audienceId: Member2);
			// The run's snapshot still lists Member2; they are deactivated before the write takes the lock.
			_rows.OnLock = () => _inactive.Add(Member2);
			_sent.Clear();

			var result = await Service().SweepDepartmentAsync(Dept);

			result.OwnersInactive.Should().Be(1);
			_rows.Of<DepartmentTaskEvent>().Should().ContainSingle(e => e.TaskId == task.Id && e.Kind == (int)DepartmentTaskEventKinds.OwnerInactive);
			_rows.Of<DepartmentTaskEvent>().Single(e => e.TaskId == task.Id && e.Kind == (int)DepartmentTaskEventKinds.ReminderSent).Recipients.Should().Be(0);
			_sent.Should().Contain(s => s.User == Manager && s.Title == Title(DepartmentTasksService.NotifyOwnerInactiveKey, task.Title), "the creator is told");
			_sent.Should().NotContain(s => s.User == Member2);
		}
	}
}
