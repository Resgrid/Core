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
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review, fork A (the Workforce Pro task write path): the create's request identity (its own column, every source, answered
	/// before mutable inputs, never across sources), cancellation before the write, bulk items isolated from store faults, promotion reserved
	/// before its work order exists, completion signed under the lock at the category's current level and inside the step's transaction,
	/// recurrence paging and the restore of withdrawn occurrences, the notice handoff's membership re-check and the category labels of a page.
	/// </summary>
	public partial class DepartmentTasksServiceTests
	{
		// ---------------------------------------------------------------- CR0 / CR2 / CR3: the create's request identity

		private DepartmentTaskInput ForkACallInput(string requestId)
		{
			var input = For(Member, title: "Follow-up for call 26-1144");
			input.SourceKind = (int)DepartmentTaskSourceKinds.Call; input.SourceRef = "501"; input.RequestId = requestId;
			return input;
		}

		[Test]
		public async Task ForkA_a_resent_sourced_create_returns_the_stored_task_and_another_request_id_creates_another()
		{
			_calls.Setup(c => c.GetCallByIdAsync(501, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 501, DepartmentId = Dept, Number = "26-1144", Name = "Structure fire" });
			var service = Full();

			var first = await service.CreateAsync(As(Member), ForkACallInput("call-req-1"));
			var again = await service.CreateAsync(As(Member), ForkACallInput("call-req-1"));
			var other = await service.CreateAsync(As(Member), ForkACallInput("call-req-2"));

			again.Id.Should().Be(first.Id, "a resent create from a call is stored once");
			other.Id.Should().NotBe(first.Id, "a different request for the same call is a different task");
			_rows.Of<DepartmentTask>().Should().HaveCount(2);
			Stored(first.Id).SourceRef.Should().Be("501", "SourceRef keeps naming the call");
			Stored(first.Id).RequestId.Should().Be("call-req-1");
		}

		[Test]
		public async Task ForkA_a_replay_is_answered_before_an_archived_category_or_an_inactive_audience_can_refuse_it()
		{
			var category = await CategoryAsync(c => { });
			var input = For(Member2, category: category); input.RequestId = "omni-77";
			var first = await Service().CreateAsync(As(Manager), input);

			_rows.All.OfType<DepartmentTaskCategory>().Single(c => c.Id == category).IsArchived = true;
			_inactive.Add(Member2);
			var again = await Service().CreateAsync(As(Manager), input);

			again.Id.Should().Be(first.Id, "the accepted create is returned as stored");
			_rows.Of<DepartmentTask>().Should().ContainSingle();
			var fresh = For(Member2, category: category); fresh.RequestId = "omni-78";
			(await Refused(() => Service().CreateAsync(As(Manager), fresh))).Code.Should().BeOneOf("AudienceNotFound", "CategoryNotFound");
		}

		[Test]
		public async Task ForkA_a_request_id_never_answers_a_create_from_another_source()
		{
			var manual = For(Member); manual.RequestId = "r1";
			var stored = await Service().CreateAsync(As(Member), manual);
			var checklist = For(Member);
			checklist.SourceKind = (int)DepartmentTaskSourceKinds.ChecklistItem; checklist.SourceRef = "req:r1"; checklist.RequestId = "r1";

			(await Refused(() => Service().CreateAsync(As(Member), checklist))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 409 && e.Code == "Conflict");
			_rows.Of<DepartmentTask>().Should().ContainSingle();

			checklist.RequestId = "r2";
			var created = await Service().CreateAsync(As(Member), checklist);
			created.Id.Should().NotBe(stored.Id);
			Stored(created.Id).SourceKind.Should().Be((int)DepartmentTaskSourceKinds.ChecklistItem);
			Stored(created.Id).SourceRef.Should().Be("req:r1", "a checklist reference is the checklist's, whatever it looks like");
		}

		[Test]
		public async Task ForkA_request_ids_are_scoped_to_their_creator()
		{
			var mine = For(Member); mine.RequestId = "shared-1";
			var theirs = For(Member2); theirs.RequestId = "shared-1";
			var first = await Service().CreateAsync(As(Member), mine);
			var second = await Service().CreateAsync(As(Member2), theirs);
			second.Id.Should().NotBe(first.Id);
			_rows.Of<DepartmentTask>().Should().HaveCount(2);
		}

		// ---------------------------------------------------------------- CR54: cancellation

		[Test]
		public async Task ForkA_a_cancelled_create_stores_nothing_and_notifies_nobody()
		{
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();
			Func<Task> create = () => Service().CreateAsync(As(Manager), ForRole(), cancelled.Token);
			await create.Should().ThrowAsync<OperationCanceledException>();
			_rows.Of<DepartmentTask>().Should().BeEmpty();
			_sent.Should().BeEmpty();
			_commits.Should().Be(0);
		}

		// ---------------------------------------------------------------- CR12: bulk isolation

		[Test]
		public async Task ForkA_a_store_fault_on_one_bulk_item_is_reported_and_the_rest_are_still_applied()
		{
			var service = Full();
			var first = await service.CreateAsync(As(Manager), ForRole("Hydrant 1"));
			var broken = await service.CreateAsync(As(Manager), ForRole("Hydrant 2"));
			var last = await service.CreateAsync(As(Manager), ForRole("Hydrant 3"));
			var discards = 0;
			_uow.Setup(u => u.DiscardChanges()).Callback(() => discards++);
			_rows.BeforeUpdate = row => { if (row.Id == broken.Id) throw new InvalidOperationException("Invalid operation. The connection is closed."); };

			var result = await service.BulkAsync(As(Manager), new DepartmentTaskBulkInput
			{
				Action = (int)DepartmentTaskBulkActions.Cancel, Note = "Duplicate",
				Items = new List<DepartmentTaskBulkItem>
				{
					new DepartmentTaskBulkItem { TaskId = first.Id, Revision = first.Revision }, new DepartmentTaskBulkItem { TaskId = broken.Id, Revision = broken.Revision },
					new DepartmentTaskBulkItem { TaskId = last.Id, Revision = last.Revision }
				}
			});

			result.Succeeded.Should().BeEquivalentTo(new[] { first.Id, last.Id });
			result.Failed.Should().ContainSingle().Which.Should().Match<DepartmentTaskBulkFailure>(f =>
				f.TaskId == broken.Id && f.StatusCode == 500 && f.Code == DepartmentTasksService.BulkServerErrorCode);
			Stored(last.Id).State.Should().Be((int)DepartmentTaskStates.Cancelled, "the item after the fault was attempted");
			Stored(broken.Id).State.Should().Be((int)DepartmentTaskStates.Open);
			discards.Should().Be(1, "only the faulted item's transaction was discarded");
		}

		// ---------------------------------------------------------------- CR11: promotion

		private static WorkOrderDetail ForkAOrder(string id = "wo-1", string number = "WO-2026-0007") =>
			new WorkOrderDetail { Order = new WorkOrderSummary { Id = id, Number = number, Status = WorkOrderStatus.Requested } };

		private void ForkAMaintenance()
		{
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(true);
			_workOrders.Setup(w => w.GetAsync(It.IsAny<ChecklistActor>(), "wo-1")).ReturnsAsync(ForkAOrder());
		}

		[Test]
		public async Task ForkA_a_task_reserved_for_promotion_cannot_be_completed_while_its_work_order_is_created()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member, title: "Pump panel gauge cracked"));
			ForkAMaintenance();
			DepartmentTaskException concurrent = null, fresh = null;
			_workOrders.Setup(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>())).Returns(async (ChecklistActor _, WorkOrderInput _) =>
			{
				// The member completes the task while its order is being created: at the revision they saw, then at the current one.
				try { await service.CompleteAsync(As(Member), task.Id, task.Revision, "Fixed it myself"); }
				catch (DepartmentTaskException ex) { concurrent = ex; }
				try { await service.CompleteAsync(As(Member), task.Id, Stored(task.Id).Revision, "Fixed it myself"); }
				catch (DepartmentTaskException ex) { fresh = ex; }
				return ForkAOrder();
			});

			var result = await service.PromoteAsync(As(Manager), task.Id, task.Revision, null);

			concurrent.Should().NotBeNull("the reservation moved the revision on");
			concurrent.StatusCode.Should().Be(409);
			fresh.Should().NotBeNull("a reserved task is closed as Promoted");
			fresh.Code.Should().Be("InvalidTransition");
			result.WorkOrderId.Should().Be("wo-1");
			var stored = Stored(task.Id);
			stored.State.Should().Be((int)DepartmentTaskStates.Cancelled);
			stored.CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Promoted);
			stored.PromotedWorkOrderId.Should().Be("wo-1", "the created order is linked, never left without its task");
			_rows.Of<DepartmentTaskEvent>().Where(e => e.TaskId == task.Id && e.Kind == (int)DepartmentTaskEventKinds.Promoted).Should().ContainSingle()
				.Which.FromState.Should().Be((int)DepartmentTaskStates.Open);
			_published.Should().ContainSingle(e => e.TaskId == task.Id && e.CancelKind == "Promoted" && e.WorkOrderId == "wo-1");
		}

		[Test]
		public async Task ForkA_promoting_a_reservation_that_did_not_finish_links_the_order_its_request_id_created()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member));
			ForkAMaintenance();
			// An earlier attempt reserved the task and created the order, then stopped before linking it.
			var row = _rows.All.OfType<DepartmentTask>().Single(t => t.Id == task.Id);
			row.State = (int)DepartmentTaskStates.Cancelled; row.CancelKind = (int)DepartmentTaskCancelKinds.Promoted; row.CancelledOn = Now; row.CancelledByUserId = Manager;
			row.Revision += 1;
			_workOrders.Setup(w => w.OrderIdForRequestAsync(It.IsAny<ChecklistActor>(), DepartmentTasksService.PromoteRequestId(task.Id))).ReturnsAsync("wo-1");

			var result = await service.PromoteAsync(As(Manager), task.Id, row.Revision, null);

			result.WorkOrderId.Should().Be("wo-1");
			result.WorkOrderNumber.Should().Be("WO-2026-0007");
			Stored(task.Id).PromotedWorkOrderId.Should().Be("wo-1");
			_workOrders.Verify(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>()), Times.Never, "the order the request id created is reused");
			_published.Should().ContainSingle(e => e.TaskId == task.Id && e.WorkOrderId == "wo-1");
		}

		[Test]
		public async Task ForkA_a_refused_work_order_releases_the_reservation_and_a_later_promotion_succeeds()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member, description: "Leaking hose reel"));
			await service.StartAsync(As(Member), task.Id, task.Revision);
			var started = Stored(task.Id);
			ForkAMaintenance();
			_workOrders.Setup(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>())).ThrowsAsync(new WorkOrderException(403, "PermissionRequired"));

			(await Refused(() => service.PromoteAsync(As(Manager), task.Id, started.Revision, "Needs the shop")))
				.Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "WorkOrderPermissionRequired");

			var stored = Stored(task.Id);
			stored.State.Should().Be((int)DepartmentTaskStates.InProgress, "the task goes back as it was");
			stored.ClaimedByUserId.Should().Be(Member);
			stored.CancelKind.Should().BeNull();
			stored.CancelledOn.Should().BeNull();
			stored.PromotedWorkOrderId.Should().BeNull();
			stored.Content.Should().Be(started.Content, "the promotion's note is not kept");
			_rows.Of<DepartmentTaskEvent>().Should().NotContain(e => e.TaskId == task.Id && e.Kind == (int)DepartmentTaskEventKinds.Promoted);
			_published.Should().NotContain(e => e.TaskId == task.Id && e.CancelKind == "Promoted");

			_workOrders.Setup(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>())).ReturnsAsync(ForkAOrder());
			(await service.PromoteAsync(As(Manager), task.Id, stored.Revision, null)).WorkOrderId.Should().Be("wo-1");
			Stored(task.Id).PromotedWorkOrderId.Should().Be("wo-1");
		}

		// ---------------------------------------------------------------- CR15 / CR16: completion signatures

		private void ForkAFile(string taskId) => _rows.All.Add(new DepartmentTaskFile
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, CreatedOn = Now, CreatedBy = Member, TaskId = taskId, ContentType = "image/png", Size = 1, Sha256 = "00",
			ScanState = (int)RmsAttachmentScanState.Skipped, Purpose = (int)DepartmentTaskFilePurposes.Attachment
		});

		private void ForkASigns(Action<SignatureRequest> signed = null) =>
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Callback((SignatureRequest request, SignatureProof _, CancellationToken _) => signed?.Invoke(request))
				.ReturnsAsync(new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = new SignatureRecord { SignatureRecordId = 314, Level = (int)SignatureLevels.Attest } });

		private DepartmentTaskCompletionInput ForkASignedPhoto() => new DepartmentTaskCompletionInput { Proof = SignatureProof.SessionOnly(Member), File = Photo() };

		[Test]
		public async Task ForkA_a_signature_level_raised_during_completion_is_the_one_demanded()
		{
			var service = Full();
			var categoryId = await CategoryAsync(c => c.CompletionSignatureLevel = (int)SignatureLevels.Attest);
			var task = await service.CreateAsync(As(Member), For(Member, category: categoryId));
			// A manager raises the category to step-up while the photo is scanned: after the policy read, before the lock.
			_scanner.Setup(s => s.ScanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
				.Callback(() => _rows.All.OfType<DepartmentTaskCategory>().Single(c => c.Id == categoryId).CompletionSignatureLevel = (int)SignatureLevels.StepUp)
				.ReturnsAsync(new RecordAttachmentScanResult { State = RmsAttachmentScanState.Clean });
			var levels = new List<int?>();
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((SignatureRequest request, SignatureProof _, CancellationToken _) =>
				{
					levels.Add(request.DepartmentLevel);
					return request.DepartmentLevel >= (int)SignatureLevels.StepUp
						? SignatureResult.Of(SignatureOutcomes.StepUpRequired)
						: new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = new SignatureRecord { SignatureRecordId = 7, Level = (int)SignatureLevels.Attest } };
				});

			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, ForkASignedPhoto())))
				.Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "SignatureStepUpRequired");

			levels.Should().Equal(new int?[] { (int)SignatureLevels.StepUp }, "signed once, at the level the category has under the lock");
			Stored(task.Id).State.Should().Be((int)DepartmentTaskStates.Open);
			Stored(task.Id).CompletionSignatureId.Should().BeNull();
		}

		[Test]
		public async Task ForkA_a_completion_at_the_file_limit_is_refused_before_the_scan_and_the_signature()
		{
			var service = Full();
			var categoryId = await CategoryAsync(c => c.CompletionSignatureLevel = (int)SignatureLevels.Attest);
			var task = await service.CreateAsync(As(Member), For(Member, category: categoryId));
			for (var i = 0; i < DepartmentTaskRules.MaxFilesPerTask; i++) ForkAFile(task.Id);
			ForkASigns();

			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, ForkASignedPhoto()))).Code.Should().Be("FileLimit");

			_signatures.Verify(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()), Times.Never);
			_scanner.Verify(s => s.ScanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task ForkA_an_upload_that_fills_the_task_during_completion_is_refused_before_signing()
		{
			var service = Full();
			var categoryId = await CategoryAsync(c => c.CompletionSignatureLevel = (int)SignatureLevels.Attest);
			var task = await service.CreateAsync(As(Member), For(Member, category: categoryId));
			for (var i = 0; i < DepartmentTaskRules.MaxFilesPerTask - 1; i++) ForkAFile(task.Id);
			// Another upload lands while the completion photo is scanned (the early check passed with one slot left).
			_scanner.Setup(s => s.ScanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
				.Callback(() => ForkAFile(task.Id)).ReturnsAsync(new RecordAttachmentScanResult { State = RmsAttachmentScanState.Clean });
			ForkASigns();

			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, ForkASignedPhoto()))).Code.Should().Be("FileLimit");

			_signatures.Verify(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()), Times.Never,
				"no signature is recorded for a completion that is refused");
			Stored(task.Id).State.Should().Be((int)DepartmentTaskStates.Open);
		}

		[Test]
		public async Task ForkA_the_completion_signature_is_recorded_inside_the_completion_transaction()
		{
			var service = Full();
			var categoryId = await CategoryAsync(c => c.CompletionSignatureLevel = (int)SignatureLevels.Attest);
			var task = await service.CreateAsync(As(Member), For(Member, category: categoryId));
			var locksBefore = _rows.Locks; var commitsBefore = _commits;
			int locksAtSign = -1, commitsAtSign = -1, discardsAtSign = -1, discards = 0;
			_uow.Setup(u => u.DiscardChanges()).Callback(() => discards++);
			ForkASigns(_ => { locksAtSign = _rows.Locks; commitsAtSign = _commits; discardsAtSign = discards; });
			// The step fails after the signature: the photo's bytes cannot be sealed for this (protected) department.
			_write.Setup(w => w.PrepareRecordsBinaryWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Action<byte[]>>(), It.IsAny<Action>(),
				It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProtectedWriteResult.Allowed(isProtected: true));

			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, ForkASignedPhoto()))).Code.Should().Be("ProtectedDataRequired");

			locksAtSign.Should().Be(locksBefore + 1, "signed under the completion step's department lock");
			commitsAtSign.Should().Be(commitsBefore);
			discardsAtSign.Should().Be(0);
			discards.Should().Be(1, "the step's transaction, and the signature insert with it, was discarded");
			_commits.Should().Be(commitsBefore, "nothing of the failed completion committed");
		}

		// ---------------------------------------------------------------- CR9 / CR10: recurrence

		private DepartmentTaskRecurrence ForkARecurrence(string audience, DateTime createdOn) => new DepartmentTaskRecurrence
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, CreatedOn = createdOn, CreatedBy = Manager, Title = "Daily SCBA check",
			AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = audience, Frequency = (int)ChecklistScheduleFrequency.Daily, TimeZoneId = "UTC",
			StartDate = new DateTime(2026, 11, 1), ClockMinutes = "480", DueAfterMinutes = 60, IsActive = true, ActiveFromUtc = createdOn, GeneratedThroughUtc = createdOn,
			UpdatedOn = createdOn, Revision = 1
		};

		[Test]
		public async Task ForkA_the_sweep_reaches_active_recurrences_past_the_first_page()
		{
			_inactive.Add(Member2);
			var created = Now.AddDays(-1);
			// A full page of older recurrences that generate nothing (their member left), then one more.
			for (var i = 0; i < DepartmentTasksService.RecurrenceSweepPage; i++) _rows.All.Add(ForkARecurrence(Member2, created.AddSeconds(i)));
			var last = ForkARecurrence(Member, created.AddHours(1));
			_rows.All.Add(last);

			var result = await Full().SweepDepartmentAsync(Dept);

			result.OccurrencesGenerated.Should().Be(7, "the recurrence after the first page generates its week like any other");
			Occurrences(last.Id).Should().HaveCount(7);
		}

		[Test]
		public async Task ForkA_switching_a_recurrence_off_and_on_restores_its_withdrawn_occurrences_that_are_still_ahead()
		{
			var service = Full();
			var saved = await service.SaveRecurrenceAsync(As(Manager), null, Daily(Member));
			var id = saved.Recurrence.Id;
			var week = Occurrences(id); // 08:00 on Nov 29 .. Dec 5
			week.Should().HaveCount(7);
			await service.SkipOccurrenceAsync(As(Manager), week[0].Id, week[0].Revision, null);
			await service.CancelAsync(As(Manager), week[1].Id, week[1].Revision, "Not needed this week");

			var off = await service.SetRecurrenceActiveAsync(As(Manager), id, saved.Recurrence.Revision, false);
			Occurrences(id).Should().NotContain(t => t.State == (int)DepartmentTaskStates.Open);
			Occurrences(id).Count(t => t.CancelKind == (int)DepartmentTaskCancelKinds.Unscheduled).Should().Be(5, "withdrawn by the switch-off, told apart from the skip and the cancel");

			Advance(TimeSpan.FromDays(3)); // Dec 1 12:00: the Dec 1 occurrence has passed
			await service.SetRecurrenceActiveAsync(As(Manager), id, off.Recurrence.Revision, true);

			var after = Occurrences(id);
			after.Select(t => t.OccurrenceKey).Should().OnlyHaveUniqueItems();
			after.Should().HaveCount(10, "Dec 2..5 restored on their keys, Dec 6..8 generated");
			after.Where(t => t.State == (int)DepartmentTaskStates.Open).Select(t => t.Id).Should().Contain(week.Skip(3).Select(t => t.Id));
			after.Count(t => t.State == (int)DepartmentTaskStates.Open).Should().Be(7);
			Stored(week[0].Id).CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Skipped, "a skip stays a skip");
			Stored(week[1].Id).CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Cancelled, "a manager's cancel stays");
			Stored(week[2].Id).CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Unscheduled, "a start that passed while off is not brought back");
			Stored(week[3].Id).DueOn.Should().Be(new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc));
			_rows.Of<DepartmentTaskEvent>().Count(e => e.Kind == (int)DepartmentTaskEventKinds.Reopened).Should().Be(4);
		}

		[Test]
		public async Task ForkA_an_edit_and_its_undo_restore_the_occurrences_the_edit_withdrew()
		{
			var service = Full();
			var saved = await service.SaveRecurrenceAsync(As(Manager), null, Daily(Member));
			var morning = Occurrences(saved.Recurrence.Id).Select(t => t.Id).ToList();

			var evening = Daily(Member, "18:00"); evening.Revision = saved.Recurrence.Revision;
			var moved = await service.SaveRecurrenceAsync(As(Manager), saved.Recurrence.Id, evening);
			var back = Daily(Member, "08:00"); back.Revision = moved.Recurrence.Revision;
			await service.SaveRecurrenceAsync(As(Manager), saved.Recurrence.Id, back);

			var open = Occurrences(saved.Recurrence.Id).Where(t => t.State == (int)DepartmentTaskStates.Open).ToList();
			open.Select(t => t.Id).Should().BeEquivalentTo(morning, "the 08:00 occurrences come back on their own keys");
			open.Should().OnlyContain(t => t.OccurrenceKey.Contains("T08:00:00"));
		}

		// ---------------------------------------------------------------- CR48 / CR49: notices and labels

		[Test]
		public async Task ForkA_a_member_deactivated_before_the_notice_goes_out_is_not_sent_it()
		{
			// The workflow event goes out first after commit; the member is deactivated between it and the notices.
			_events.Setup(e => e.SendMessage(It.IsAny<DepartmentTaskWorkflowEvent>())).Callback<DepartmentTaskWorkflowEvent>(e => { _published.Add(e); _inactive.Add(Member2); });

			await Service().CreateAsync(As(Manager), ForRole());

			_sent.Select(s => s.User).Should().Contain(Member).And.NotContain(Member2);
		}

		[Test]
		public async Task ForkA_a_task_in_a_category_past_the_first_five_hundred_keeps_its_label_and_its_verification()
		{
			var start = Now.AddDays(-30);
			for (var i = 0; i < 500; i++)
				_rows.All.Add(new DepartmentTaskCategory { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Name = "Old " + i, CreatedOn = start.AddMinutes(i), UpdatedOn = start });
			var newest = await CategoryAsync(c => { c.Name = "Hose testing"; c.RequiresVerification = true; });
			var service = Service();
			var task = await service.CreateAsync(As(Member), For(Member, category: newest));

			var done = await service.CompleteAsync(As(Member), task.Id, task.Revision, "Tested");

			done.CategoryName.Should().Be("Hose testing");
			done.AwaitingVerification.Should().BeTrue("the category requires verification");
		}
	}
}
