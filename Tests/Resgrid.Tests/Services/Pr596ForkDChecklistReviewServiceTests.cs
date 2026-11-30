using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using FluentAssertions;
using Moq;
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
	/// PR #596 review, fork D (checklist reviews): the durable retry of the submit hook through the run's ChecklistCompleted outbox row (CR31), an
	/// approval signature voided when its decision does not commit (CR69), and the "My reviews" lanes reading past their first page, every group a
	/// member administers, per-queue failures and continuations, and names as best effort (CR32, CR62–CR67).
	/// </summary>
	public partial class ChecklistReviewServiceTests
	{
		private ChecklistReviewService ServiceWith(params IReviewInboxLaneSource[] laneSources) => new ChecklistReviewService(_rows, _workforcePro.Object, _flags.Object,
			_departments.Object, _groups.Object, _roles.Object, _permissions.Object, _checklists.Object, _checklistAuthorization.Object, new Lazy<IChecklistsService>(() => _runs.Object),
			_profiles.Object, _settings.Object, _communication.Object, _uow.Object, _audit.Object, _events.Object, new Lazy<IProtectedReadService>(() => _read.Object),
			new Lazy<IProtectedWriteService>(() => _write.Object), new Lazy<ISignatureService>(() => _signatures.Object), new Lazy<IRecordsService>(() => _records.Object),
			new Lazy<IRecordsAuthorizationService>(() => _recordsAuthorization.Object), new Lazy<IRecordsCutoverService>(() => _recordsCutover.Object),
			new Lazy<IWorkOrdersService>(() => _workOrders.Object), new Lazy<IWorkOrderAuthorizationService>(() => _workOrderAuthorization.Object),
			new Lazy<IReadinessAccessService>(() => _readiness.Object), new Lazy<ITrainingSubmissionService>(() => _training.Object),
			new Lazy<IEnumerable<IReviewInboxLaneSource>>(() => laneSources), new Lazy<IShiftsService>(() => _shifts.Object), new Lazy<IAuthorizationService>(() => _authorization.Object),
			new Lazy<IApprovalChainService>(() => _approvals.Object), new Lazy<IShiftLogService>(() => _shiftLogs.Object), _clock);

		private sealed class Queue : IReviewInboxLaneSource
		{
			public Func<ReviewInboxLaneContribution> Answer;
			public ReviewInboxLanes Lane => ReviewInboxLanes.TrainingSubmissions;
			public Task<ReviewInboxLaneContribution> GetAsync(int departmentId, string userId, int take, CancellationToken cancellationToken = default) => Task.FromResult(Answer());
		}

		private ChecklistReview PendingReview(DateTime createdOn, DateTime? dueOn, ChecklistReviewerKinds kind = ChecklistReviewerKinds.Role, string reviewerId = "7") => new ChecklistReview
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, CreatedOn = createdOn, CreatedBy = ChecklistReviewService.SystemUserId, CompletionId = Guid.NewGuid().ToString("D"),
			DefinitionId = DefinitionId, VersionId = VersionId, OccurrenceId = OccurrenceId, SubmitterUserId = Submitter, SubmittedOn = createdOn, FailedItemCount = 0,
			Policy = (int)ChecklistReviewPolicies.All, ReviewerKind = (int)kind, ReviewerId = reviewerId, State = (int)ChecklistReviewStates.Pending, DueOn = dueOn, UpdatedOn = createdOn, Revision = 1
		};

		// ---------------------------------------------------------------- CR31: the submit hook's durable retry

		[Test]
		public async Task The_outbox_retry_opens_a_review_the_in_request_hook_lost_and_throws_while_it_still_fails()
		{
			Policy(ChecklistReviewPolicies.All);
			var completion = Run(1);
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceReviews, Dept)).ThrowsAsync(new TimeoutException("flags down"));

			await Service().OnRunSubmittedAsync(Dept, completion, Submitter);
			_rows.Of<ChecklistReview>().Should().BeEmpty("the in-request hook failed (logged; the submission stands)");

			Func<Task> retry = () => Service().EnsureReviewForRunAsync(Dept, completion);
			await retry.Should().ThrowAsync<TimeoutException>("a flag that cannot be read is a failure the outbox retries, never \"off\"");
			_rows.Of<ChecklistReview>().Should().BeEmpty();

			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceReviews, Dept)).ReturnsAsync(() => new FeatureFlagEvaluation { IsEnabled = _reviewsFlag });
			(await Service().EnsureReviewForRunAsync(Dept, completion)).Should().BeTrue();
			(await Service().EnsureReviewForRunAsync(Dept, completion)).Should().BeFalse("idempotent per completion");
			await Service().OnRunSubmittedAsync(Dept, completion, Submitter);

			var review = _rows.Of<ChecklistReview>().Single();
			review.CompletionId.Should().Be(completion);
			review.SubmitterUserId.Should().Be(Submitter, "the submitter comes from the run, not the caller");
			_published.Count(e => e.Change == ChecklistReviewWorkflowChanges.Requested).Should().Be(1);
			_sent.Select(s => s.User).Should().OnlyHaveUniqueItems("each reviewer is told once");
		}

		[Test]
		public async Task The_outbox_retry_never_backfills_runs_outside_its_window_or_while_unlicensed()
		{
			Policy(ChecklistReviewPolicies.All);
			var old = Run(1);
			_clock.Now = _clock.Now.Add(ChecklistReviewService.ReviewRecoveryWindow).AddMinutes(1);
			(await Service().EnsureReviewForRunAsync(Dept, old)).Should().BeFalse("a run reviewable for longer than the window is not backfilled by a late re-drive");

			var fresh = Run(1);
			_access = Access(WorkforceProSubscriptionStates.None);
			(await Service().EnsureReviewForRunAsync(Dept, fresh)).Should().BeFalse("unlicensed: nothing to retry, no review");
			_rows.Of<ChecklistReview>().Should().BeEmpty();

			_access = Access(WorkforceProSubscriptionStates.Active);
			(await Service().EnsureReviewForRunAsync(Dept, fresh)).Should().BeTrue();
		}

		[Test]
		public async Task The_outbox_listener_hands_completed_runs_to_the_review_service_and_lets_its_failure_reach_the_outbox()
		{
			var reviews = new Mock<IChecklistReviewService>();
			var builder = new ContainerBuilder();
			builder.RegisterInstance(reviews.Object).As<IChecklistReviewService>();
			using var container = builder.Build();
			var bus = new Resgrid.Providers.Bus.EventAggregator();
			_ = new ChecklistReviewOutboxListener(bus, container);
			var completion = Guid.NewGuid().ToString("D");
			DomainEventDispatchedEvent Row(string producer = "Checklists", string name = "ChecklistCompleted", string aggregate = "ChecklistCompletion") => new DomainEventDispatchedEvent
			{
				DepartmentId = Dept, ProducerSubsystem = producer, EventName = name, AggregateType = aggregate, AggregateId = completion, EventId = Guid.NewGuid().ToString()
			};

			await bus.SendMessageAsync(Row());
			await bus.SendMessageAsync(Row(name: "ChecklistItemFailed"));
			await bus.SendMessageAsync(Row(producer: "Records"));
			await bus.SendMessageAsync(Row(aggregate: "ChecklistDefinition"));

			reviews.Verify(r => r.EnsureReviewForRunAsync(Dept, completion, It.IsAny<CancellationToken>()), Times.Once, "only a run that became Submitted is handed over");

			reviews.Setup(r => r.EnsureReviewForRunAsync(Dept, completion, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("review tables busy"));
			Func<Task> send = () => bus.SendMessageAsync(Row());
			await send.Should().ThrowAsync<TimeoutException>("the outbox marks the row failed and delivers it again (DomainEventOutboxService)");
		}

		// ---------------------------------------------------------------- CR69: no approval signature without its decision

		[Test]
		public async Task A_signed_approval_whose_decision_does_not_commit_voids_its_signature()
		{
			Policy(ChecklistReviewPolicies.All, signatureLevel: (int)SignatureLevels.Attest);
			var review = await Opened();
			var record = new SignatureRecord { SignatureRecordId = 91, DepartmentId = Dept, SubjectId = review.Id, SignerUserId = Reviewer, Level = (int)SignatureLevels.Attest };
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Callback(() => _rows.All.OfType<ChecklistReview>().Single(r => r.Id == review.Id).Revision++) // another reviewer's write lands meanwhile
				.ReturnsAsync(new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = record });
			_signatures.Setup(s => s.VoidAsync(Dept, 91, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(record);

			var refusal = await Refused(() => Service().ApproveSignedAsync(As(Reviewer), review.Id, review.Revision, null, SignatureProof.SessionOnly(Reviewer)));

			refusal.StatusCode.Should().Be(409);
			refusal.Code.Should().Be("Conflict");
			_signatures.Verify(s => s.VoidAsync(Dept, 91, Reviewer, ChecklistReviewService.ApprovalNotRecordedVoidReason, It.IsAny<CancellationToken>()), Times.Once);
			Stored(review.Id).State.Should().Be((int)ChecklistReviewStates.Pending);
			Stored(review.Id).SignatureId.Should().BeNull();
		}

		[Test]
		public async Task A_signed_approval_that_commits_keeps_its_signature()
		{
			Policy(ChecklistReviewPolicies.All, signatureLevel: (int)SignatureLevels.Attest);
			var review = await Opened();
			var (_, stored) = RealSignatures();

			(await Service().ApproveSignedAsync(As(Reviewer), review.Id, review.Revision, null, SignatureProof.SessionOnly(Reviewer))).State.Should().Be((int)ChecklistReviewStates.Approved);

			stored.Values.Single().VoidedOn.Should().BeNull();
			_signatures.Verify(s => s.VoidAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- CR32, CR67: the checklist lane

		[Test]
		public async Task The_checklist_lane_orders_and_counts_every_pending_review_not_only_the_first_page()
		{
			var start = _clock.Now.UtcDateTime.AddDays(-30);
			for (var i = 0; i < 600; i++) _rows.All.Add(PendingReview(start.AddMinutes(i), _clock.Now.UtcDateTime.AddDays(10)));
			var urgent = PendingReview(start.AddMinutes(700), _clock.Now.UtcDateTime.AddHours(1));
			_rows.All.Add(urgent);

			var lane = (await Service().GetInboxAsync(As(Admin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns);

			lane.Count.Should().Be(601);
			lane.Items.First().Id.Should().Be(urgent.Id, "the soonest due review leads even though it was created last");
			lane.MorePath.Should().Be("/User/Reviews/Index?lane=" + (int)ReviewInboxLanes.ChecklistRuns);
		}

		[Test]
		public async Task The_checklist_lane_lists_group_admin_reviews_for_every_group_the_member_administers()
		{
			var other = new DepartmentGroup
			{
				DepartmentGroupId = 9, DepartmentId = Dept, Name = "Station 9",
				Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentGroupId = 9, DepartmentId = Dept, UserId = Reviewer, IsAdmin = true } }
			};
			_groups.Setup(g => g.GetAllGroupsForDepartmentUnlimitedThinAsync(Dept)).ReturnsAsync(new List<DepartmentGroup> { other });
			_groups.Setup(g => g.GetGroupByIdAsync(9, It.IsAny<bool>())).ReturnsAsync(other);
			Policy(ChecklistReviewPolicies.All, ChecklistReviewerKinds.GroupAdmins, "9");
			var review = await Opened();

			var lane = (await Service().GetInboxAsync(As(Reviewer))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns);

			lane.Items.Select(i => i.Id).Should().Equal(review.Id);
			(await Service().AcknowledgeAsync(As(Reviewer), review.Id, review.Revision, null)).State.Should().Be((int)ChecklistReviewStates.Acknowledged,
				"the lane lists exactly what the reviewer rule accepts");
		}

		// ---------------------------------------------------------------- CR64: task verification

		[Test]
		public async Task Task_verification_counts_only_tasks_the_actor_can_verify_past_the_first_page()
		{
			_rows.All.Add(new DepartmentTaskCategory { Id = "cat-v", DepartmentId = Dept, Name = "Corrective action", RequiresVerification = true, VerifierMustDiffer = true, CreatedOn = _clock.Now.UtcDateTime });
			DepartmentTask Done(string id, string completedBy) => new DepartmentTask
			{
				Id = id, DepartmentId = Dept, DisplayNumber = "TK-" + id, Title = "Fix " + id, CategoryId = "cat-v", State = (int)DepartmentTaskStates.Done, CompletedByUserId = completedBy,
				CompletedOn = _clock.Now.UtcDateTime, AudienceKind = (int)DepartmentTaskAudienceKinds.Group, AudienceId = GroupId.ToString(), CreatedOn = _clock.Now.UtcDateTime
			};
			for (var i = 0; i < 501; i++) _rows.All.Add(Done("own-" + i, GroupAdmin));

			var lane = (await Service().GetInboxAsync(As(GroupAdmin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.TaskVerification);
			lane.Count.Should().Be(0, "every Done task in the category is the actor's own completion, past the first page too");
			lane.Items.Should().BeEmpty();

			_rows.All.Add(Done("theirs", Member));
			lane = (await Service().GetInboxAsync(As(GroupAdmin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.TaskVerification);
			lane.Count.Should().Be(1);
			lane.Items.Select(i => i.Id).Should().Equal("theirs");
		}

		// ---------------------------------------------------------------- CR62: work orders

		[Test]
		public async Task The_work_order_lane_keeps_its_link_when_the_capped_scan_stops_with_pages_left()
		{
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(true);
			_workOrderAuthorization.Setup(w => w.CanManageAsync(It.IsAny<ChecklistActor>(), It.IsAny<int?>())).ReturnsAsync((ChecklistActor _, int? group) => group == null || group == GroupId);
			_workOrders.Setup(w => w.ListAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderFilter>())).ReturnsAsync((ChecklistActor _, WorkOrderFilter filter) => new WorkOrderPage
			{
				HasMore = true,
				Items = { new WorkOrderSummary { Id = "w" + filter.Page, Number = "WO-" + filter.Page, Status = WorkOrderStatus.Completed, GroupId = 99 } }
			});

			var lane = (await Service().GetInboxAsync(As(Reviewer))).Lanes.Single(l => l.Lane == ReviewInboxLanes.WorkOrdersAwaitingClose);

			lane.Items.Should().BeEmpty("none of the pages read holds an order this member closes");
			lane.MorePath.Should().Be("/User/WorkOrders/Index?Status=" + (int)WorkOrderStatus.Completed, "the module's list still has pages the lane did not read");
			_workOrders.Verify(w => w.ListAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderFilter>()), Times.Exactly(ChecklistReviewService.WorkOrderScanPages));
		}

		// ---------------------------------------------------------------- CR63, CR66: the training lane

		private void TrainingHours(int count)
		{
			_training.Setup(t => t.GetInboxAsync(It.IsAny<TrainingReviewInboxQuery>())).ReturnsAsync(() =>
			{
				var inbox = new TrainingReviewInbox { IsReviewer = true, AwaitingCount = count };
				for (var i = 0; i < count; i++)
					inbox.Items.Add(new LearningRecord { LearningRecordId = 500 + i, DepartmentId = Dept, Title = "Hose drill " + i, UserId = Member, SubmittedOn = _clock.Now.UtcDateTime.AddDays(-10 + i) });
				return inbox;
			});
		}

		private static ReviewInboxLaneContribution Grading(int count, DateTime from) => new ReviewInboxLaneContribution
		{
			Count = count, Path = "/User/Courses/Grading",
			Items = Enumerable.Range(0, count).Select(i => new ReviewInboxItem { Id = "g" + i, Label = "Pump ops", SubmittedOn = from.AddDays(i), Path = "/User/Courses/Grading" }).ToList()
		};

		[Test]
		public async Task The_training_lane_keeps_the_hours_queue_when_the_grading_queue_fails()
		{
			TrainingHours(1);
			var lane = (await ServiceWith(new Queue { Answer = () => throw new TimeoutException("lms down") }).GetInboxAsync(As(Reviewer)))
				.Lanes.Single(l => l.Lane == ReviewInboxLanes.TrainingSubmissions);

			lane.Items.Select(i => i.Id).Should().Equal("500");
			lane.Count.Should().Be(1);
		}

		[Test]
		public async Task The_training_lane_links_to_each_queue_that_has_items_past_those_shown()
		{
			TrainingHours(2);
			var older = _clock.Now.UtcDateTime.AddDays(-30);
			var lane = (await ServiceWith(new Queue { Answer = () => Grading(2, older.AddDays(15)) }).GetInboxAsync(As(Reviewer), 1))
				.Lanes.Single(l => l.Lane == ReviewInboxLanes.TrainingSubmissions);
			lane.Items.Select(i => i.Id).Should().Equal(new[] { "g0" }, "the oldest item of the two queues leads; both queues have more");
			lane.MorePath.Should().BeNull();
			lane.MoreLinks.Select(l => (l.Queue, l.Path)).Should().BeEquivalentTo(new[]
			{
				(ChecklistReviewService.TrainingHoursQueue, "/User/TrainingReviews/Index"), (ChecklistReviewService.GradingQueue, "/User/Courses/Grading")
			});

			// Only the grading queue has more: its own list, not the training hours list.
			TrainingHours(1);
			lane = (await ServiceWith(new Queue { Answer = () => Grading(2, older.AddDays(25)) }).GetInboxAsync(As(Reviewer), 1))
				.Lanes.Single(l => l.Lane == ReviewInboxLanes.TrainingSubmissions);
			lane.Items.Select(i => i.Id).Should().Equal("500");
			lane.MorePath.Should().Be("/User/Courses/Grading");
			lane.MoreLinks.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- CR65: names are best effort

		[Test]
		public async Task The_inbox_answers_without_names_when_they_cannot_be_read()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			_profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Dept, It.IsAny<bool>())).ThrowsAsync(new TimeoutException("profiles down"));

			var lane = (await Service().GetInboxAsync(As(Reviewer))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns);

			lane.Items.Single().Id.Should().Be(review.Id);
			lane.Items.Single().SubmittedByName.Should().BeNull();
		}
	}

	/// <summary>PR #596 CR31: the outbox listener is registered (auto-activated, so it subscribes when each host's container is built) and the
	/// review service it resolves per row composes from the container.</summary>
	[TestFixture]
	public class Pr596ForkDChecklistReviewCompositionTests : TestBase
	{
		[Test]
		public void The_outbox_listener_and_the_review_service_resolve_from_the_container()
		{
			Resolve<ChecklistReviewOutboxListener>().Should().NotBeNull();
			Resolve<ChecklistReviewOutboxListener>().Should().BeSameAs(Resolve<ChecklistReviewOutboxListener>(), "one subscription per process");
			Resolve<IChecklistReviewService>().Should().BeOfType<ChecklistReviewService>();
		}
	}
}
