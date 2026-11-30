using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review round 2, fork B (checklist reviews): a late opener uses the policy in force when the run became reviewable (IN4735336911), a
	/// correction is linked once however often its submission is delivered (R2-11), a void that did not persist is caught (R2-13), and the inbox
	/// lanes report continuations and counts only for rows that exist (R2-8, R2-9, R2-10).
	/// </summary>
	public partial class ChecklistReviewServiceTests
	{
		/// <summary>The audit repository's paged, type-filtered read over the rows the service wrote (newest first, as the SQL orders them).</summary>
		private void AuditHistory() =>
			_audit.Setup(a => a.GetAuditLogsForDepartmentPagedAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync((int department, DateTime start, DateTime end, int? type, int page, int size) => (IEnumerable<AuditLog>)_audits
					.Where(l => l.DepartmentId == department && l.LoggedOn >= start && l.LoggedOn < end && (type == null || l.LogType == type.Value))
					.OrderByDescending(l => l.LoggedOn).Skip((page - 1) * size).Take(size).ToList());

		private Task<ChecklistReviewPolicy> SavePolicy(ChecklistReviewPolicies policy, ChecklistReviewerKinds kind, string reviewerId, int dueMinutes = 0)
		{
			var revision = _rows.Of<ChecklistReviewPolicy>().SingleOrDefault()?.Revision ?? 0;
			return Service().SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput
			{
				Policy = (int)policy, ReviewerKind = (int)kind, ReviewerId = reviewerId, DueMinutes = dueMinutes, Revision = revision
			});
		}

		// ---------------------------------------------------------------- IN4735336911: the policy in force at submission

		[Test]
		public async Task A_delayed_retry_opens_the_review_under_the_policy_in_force_when_the_run_was_submitted()
		{
			AuditHistory();
			Policy(ChecklistReviewPolicies.All, dueMinutes: 60);
			var submittedOn = _clock.Now.UtcDateTime;
			var completion = Run(0); // the in-request hook is lost; the outbox retry runs later

			_clock.Now = _clock.Now.AddMinutes(10);
			await SavePolicy(ChecklistReviewPolicies.All, ChecklistReviewerKinds.Person, GroupAdmin);
			_clock.Now = _clock.Now.AddMinutes(10);
			await SavePolicy(ChecklistReviewPolicies.FailedOnly, ChecklistReviewerKinds.Person, Admin, 5);
			_clock.Now = _clock.Now.AddMinutes(10);

			(await Service().EnsureReviewForRunAsync(Dept, completion)).Should().BeTrue("the run was submitted under policy All");

			var review = _rows.Of<ChecklistReview>().Single();
			review.Policy.Should().Be((int)ChecklistReviewPolicies.All);
			review.ReviewerKind.Should().Be((int)ChecklistReviewerKinds.Role, "the reviewer in force at submission, not either later save");
			review.ReviewerId.Should().Be(RoleId.ToString());
			review.DueOn.Should().Be(submittedOn.AddMinutes(60));
			_sent.Select(s => s.User).Should().BeEquivalentTo(new[] { Reviewer }, "the role's seated members other than the submitter");

			// A run submitted after the saves is opened under the live policy (FailedOnly: a clean run needs no review).
			(await Service().EnsureReviewForRunAsync(Dept, Run(0))).Should().BeFalse();
			var failing = Run(1);
			(await Service().EnsureReviewForRunAsync(Dept, failing)).Should().BeTrue();
			_rows.Of<ChecklistReview>().Single(r => r.CompletionId == failing).ReviewerId.Should().Be(Admin);
		}

		[Test]
		public async Task A_policy_turned_off_after_submission_still_reviews_the_run()
		{
			AuditHistory();
			Policy(ChecklistReviewPolicies.All);
			var completion = Run(0);
			_clock.Now = _clock.Now.AddHours(2);
			await SavePolicy(ChecklistReviewPolicies.None, ChecklistReviewerKinds.Role, null);

			(await Service().EnsureReviewForRunAsync(Dept, completion)).Should().BeTrue();
			_rows.Of<ChecklistReview>().Single().CompletionId.Should().Be(completion);
		}

		[Test]
		public async Task A_policy_created_after_submission_opens_no_review_for_the_run()
		{
			AuditHistory();
			var completion = Run(1);
			_clock.Now = _clock.Now.AddMinutes(30);
			await SavePolicy(ChecklistReviewPolicies.All, ChecklistReviewerKinds.Role, RoleId.ToString());

			(await Service().EnsureReviewForRunAsync(Dept, completion)).Should().BeFalse("no policy was in force when the run was submitted");
			await Service().OnRunSubmittedAsync(Dept, completion, Submitter);
			_rows.Of<ChecklistReview>().Should().BeEmpty();
		}

		[Test]
		public async Task An_unchanged_policy_never_reads_the_history_and_an_unreadable_history_is_retried_not_guessed()
		{
			Policy(ChecklistReviewPolicies.All);
			await Opened();
			_audit.Verify(a => a.GetAuditLogsForDepartmentPagedAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<int>()),
				Times.Never, "the common path costs nothing extra");

			// A later change whose audit row cannot be found: the outbox retries rather than open under the live terms.
			var completion = Run(1);
			var policy = _rows.Of<ChecklistReviewPolicy>().Single();
			policy.UpdatedOn = _clock.Now.UtcDateTime.AddMinutes(5);
			policy.ReviewerKind = (int)ChecklistReviewerKinds.Person; policy.ReviewerId = GroupAdmin;
			_clock.Now = _clock.Now.AddMinutes(10);
			AuditHistory();

			Func<Task> retry = () => Service().EnsureReviewForRunAsync(Dept, completion);
			await retry.Should().ThrowAsync<InvalidOperationException>();
			_rows.Of<ChecklistReview>().Should().NotContain(r => r.CompletionId == completion);
		}

		// ---------------------------------------------------------------- R2-11: CorrectionLinked once

		[Test]
		public async Task A_correction_that_opens_no_review_is_linked_once_however_often_it_is_delivered()
		{
			AuditHistory();
			Policy(ChecklistReviewPolicies.FailedOnly);
			var review = await Opened(failed: 1);
			await Service().ReturnAsync(As(Reviewer), review.Id, review.Revision, Comment);
			_runs.Setup(r => r.StartAsync(It.IsAny<ChecklistActor>(), DefinitionId, "77", It.IsAny<string>())).ReturnsAsync((ChecklistActor _, string _, string _, string id) => id);
			var correction = await Service().StartCorrectionAsync(As(Submitter), review.Id);

			_clock.Now = _clock.Now.AddMinutes(5);
			await SavePolicy(ChecklistReviewPolicies.None, ChecklistReviewerKinds.Role, null);
			_clock.Now = _clock.Now.AddMinutes(5);
			_completions[correction] = new ChecklistCompletion
			{
				Id = correction, DepartmentId = Dept, ParentId = DefinitionId, VersionId = VersionId, OccurrenceId = OccurrenceId, CreatedBy = Submitter,
				State = (int)ChecklistRunState.Submitted, SubmittedOn = _clock.Now.UtcDateTime, TargetId = "77"
			};

			await Service().OnRunSubmittedAsync(Dept, correction, Submitter);
			(await Service().EnsureReviewForRunAsync(Dept, correction)).Should().BeFalse("already linked by the in-request hook");
			(await Service().EnsureReviewForRunAsync(Dept, correction)).Should().BeFalse("an outbox redelivery");

			_rows.Of<ChecklistReview>().Should().NotContain(r => r.CompletionId == correction, "the policy was None when the correction was submitted");
			var linked = _rows.Of<ChecklistReviewAction>().Where(a => a.ReviewId == review.Id && a.Kind == (int)ChecklistReviewActionKinds.CorrectionLinked).ToList();
			linked.Should().ContainSingle();
			linked[0].Id.Should().Be(ChecklistReviewService.CorrectionLinkActionId(review.Id, correction));
			Stored(review.Id).CorrectedByCompletionId.Should().Be(correction);
			NoChecklistWrites();
		}

		[Test]
		public void The_correction_link_id_is_one_per_review_and_correction()
		{
			var a = ChecklistReviewService.CorrectionLinkActionId("r1", "c1");
			a.Should().Be(ChecklistReviewService.CorrectionLinkActionId("R1", "C1"), "ids compare case-insensitively");
			a.Should().NotBe(ChecklistReviewService.CorrectionLinkActionId("r1", "c2"));
			a.Should().NotBe(ChecklistReviewService.CorrectionLinkActionId("r2", "c1"));
			Guid.TryParseExact(a, "D", out _).Should().BeTrue();
		}

		// ---------------------------------------------------------------- R2-13: a void that did not persist

		[Test]
		public async Task A_void_the_store_did_not_keep_is_logged_as_a_failure()
		{
			Policy(ChecklistReviewPolicies.All, signatureLevel: (int)SignatureLevels.Attest);
			var review = await Opened();
			SignatureRecord Record() => new SignatureRecord { SignatureRecordId = 92, DepartmentId = Dept, SubjectId = review.Id, SignerUserId = Reviewer, Level = (int)SignatureLevels.Attest };
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Callback(() => _rows.All.OfType<ChecklistReview>().Single(r => r.Id == review.Id).Revision++) // the decision cannot commit
				.ReturnsAsync(new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = Record() });
			// The save matched no row: the call returns the record with VoidedOn set in memory, the stored row is still active.
			_signatures.Setup(s => s.VoidAsync(Dept, 92, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => { var r = Record(); r.VoidedOn = _clock.Now.UtcDateTime; return r; });
			_signatures.Setup(s => s.GetByIdAsync(Dept, 92)).ReturnsAsync(() => Record());

			var output = await ConsoleOf(async () =>
			{
				var refusal = await Refused(() => Service().ApproveSignedAsync(As(Reviewer), review.Id, review.Revision, null, SignatureProof.SessionOnly(Reviewer)));
				refusal.Code.Should().Be("Conflict", "the reviewer still sees the refusal");
			});

			output.Should().Contain("Approval signature 92 is still active after its void");
			_signatures.Verify(s => s.GetByIdAsync(Dept, 92), Times.Once);

			// A void that was stored reads back voided: nothing to report.
			_signatures.Setup(s => s.GetByIdAsync(Dept, 92)).ReturnsAsync(() => { var r = Record(); r.VoidedOn = _clock.Now.UtcDateTime; return r; });
			var current = Stored(review.Id);
			output = await ConsoleOf(() => Refused(() => Service().ApproveSignedAsync(As(Reviewer), review.Id, current.Revision, null, SignatureProof.SessionOnly(Reviewer))));
			output.Should().NotContain("still active after its void");
		}

		private static async Task<string> ConsoleOf(Func<Task> action)
		{
			var original = Console.Out;
			var writer = new StringWriter();
			Console.SetOut(writer);
			try { await action(); }
			finally { Console.SetOut(original); }
			return writer.ToString();
		}

		// ---------------------------------------------------------------- R2-8, R2-9, R2-10: inbox lanes

		[Test]
		public async Task The_training_lane_keeps_the_hours_queue_when_the_grading_sources_cannot_be_resolved()
		{
			TrainingHours(1);
			var service = new ChecklistReviewService(_rows, _workforcePro.Object, _flags.Object, _departments.Object, _groups.Object, _roles.Object, _permissions.Object,
				_checklists.Object, _checklistAuthorization.Object, new Lazy<IChecklistsService>(() => _runs.Object), _profiles.Object, _settings.Object, _communication.Object,
				_uow.Object, _audit.Object, _events.Object, new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object),
				new Lazy<ISignatureService>(() => _signatures.Object), new Lazy<IRecordsService>(() => _records.Object), new Lazy<IRecordsAuthorizationService>(() => _recordsAuthorization.Object),
				new Lazy<IRecordsCutoverService>(() => _recordsCutover.Object), new Lazy<IWorkOrdersService>(() => _workOrders.Object),
				new Lazy<IWorkOrderAuthorizationService>(() => _workOrderAuthorization.Object), new Lazy<IReadinessAccessService>(() => _readiness.Object),
				new Lazy<ITrainingSubmissionService>(() => _training.Object),
				new Lazy<IEnumerable<IReviewInboxLaneSource>>(() => throw new InvalidOperationException("LMS lane source could not be resolved")),
				new Lazy<IShiftsService>(() => _shifts.Object), new Lazy<IAuthorizationService>(() => _authorization.Object), new Lazy<IApprovalChainService>(() => _approvals.Object),
				new Lazy<IShiftLogService>(() => _shiftLogs.Object), _clock);

			var lane = (await service.GetInboxAsync(As(Reviewer))).Lanes.Single(l => l.Lane == ReviewInboxLanes.TrainingSubmissions);

			lane.Items.Select(i => i.Id).Should().Equal("500");
			lane.Count.Should().Be(1);
		}

		[Test]
		public async Task Task_verification_past_the_scan_cap_counts_only_the_verifiable_tasks_it_found_and_keeps_the_continuation()
		{
			_rows.All.Add(new DepartmentTaskCategory { Id = "cat-cap", DepartmentId = Dept, Name = "Corrective action", RequiresVerification = true, VerifierMustDiffer = true, CreatedOn = _clock.Now.UtcDateTime });
			for (var i = 0; i <= ChecklistReviewService.InboxScanCap; i++)
				_rows.All.Add(new DepartmentTask
				{
					Id = "own-" + i, DepartmentId = Dept, CategoryId = "cat-cap", State = (int)DepartmentTaskStates.Done, CompletedByUserId = GroupAdmin, CompletedOn = _clock.Now.UtcDateTime,
					AudienceKind = (int)DepartmentTaskAudienceKinds.Group, AudienceId = GroupId.ToString(), CreatedOn = _clock.Now.UtcDateTime
				});

			var lane = (await Service().GetInboxAsync(As(GroupAdmin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.TaskVerification);

			lane.Items.Should().BeEmpty();
			lane.Count.Should().Be(0, "every task the scan read is the actor's own; the one past the cap is not counted as verifiable");
			lane.MorePath.Should().Be("/User/Tasks/Board?State=" + (int)DepartmentTaskStates.Done, "the board still holds tasks the lane did not read");
		}

		[Test]
		public async Task The_checklist_lane_reports_a_continuation_only_when_a_row_exists_past_the_scan_cap()
		{
			var start = _clock.Now.UtcDateTime.AddDays(-30);
			// Exactly the cap, all the admin's own runs: separation of duties hides every one of them.
			for (var i = 0; i < ChecklistReviewService.InboxScanCap; i++)
			{
				var row = PendingReview(start.AddSeconds(i), null);
				row.SubmitterUserId = Admin;
				_rows.All.Add(row);
			}

			var lane = (await Service().GetInboxAsync(As(Admin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns);
			lane.Count.Should().Be(0);
			lane.MorePath.Should().BeNull("no pending row exists past the ones read");

			var beyond = PendingReview(start.AddDays(1), null);
			beyond.SubmitterUserId = Admin;
			_rows.All.Add(beyond);
			lane = (await Service().GetInboxAsync(As(Admin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns);
			lane.MorePath.Should().Be("/User/Reviews/Index?lane=" + (int)ReviewInboxLanes.ChecklistRuns, "one row lies past the cap");
		}

		// ---------------------------------------------------------------- R2-12: the 250-row reads hold every answer

		[Test]
		public void A_run_never_stores_more_answers_than_one_items_read_returns()
		{
			var input = new ChecklistRunInput
			{
				Answers = Enumerable.Range(0, 251).Select(_ => new ChecklistAnswer { ItemId = Guid.NewGuid().ToString("D"), Status = ChecklistAnswerStatus.Answered, Value = "pass" }).ToList()
			};
			ChecklistValidation.Evaluate(new ChecklistForm(), input, new HashSet<string>(), true).Errors.Should()
				.ContainSingle(e => e.Contains("at most 250"), "every save is evaluated first, so a completion holds at most the 250 items OpenReviewAsync reads");
		}
	}
}
