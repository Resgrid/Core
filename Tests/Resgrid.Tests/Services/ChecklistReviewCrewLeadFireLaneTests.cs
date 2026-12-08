using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// SM11 gaps closed 2026-12-07: CrewLead reviewers (an SM3 crew label, or "*" for whichever crew is on duty; the lead read at the moment of
	/// review) and the fire-watch close-out lane (lane 9), a module lane built from a registered <see cref="IReviewInboxLaneSource"/> after the
	/// built-in lanes. Crew A is on duty now with GroupAdmin (admin of group 5, so its lead) and Member; crew B is off with Reviewer.
	/// </summary>
	public partial class ChecklistReviewServiceTests
	{
		private Mock<IShiftRotationService> _crewRotations;
		private List<CrewSummary> _reviewCrews;
		private Dictionary<string, List<string>> _reviewOnDuty;

		private ChecklistReviewService CrewService(params IReviewInboxLaneSource[] extra)
		{
			if (_crewRotations == null || _reviewCrews == null)
			{
				_reviewCrews = new List<CrewSummary>
				{
					new CrewSummary { Crew = "A", ShiftId = 12, OnDutyNow = true }, new CrewSummary { Crew = "B", ShiftId = 13, OnDutyNow = false }
				};
				_reviewOnDuty = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { ["A"] = new List<string> { GroupAdmin, Member } };
				_crewRotations = new Mock<IShiftRotationService>();
				_crewRotations.Setup(r => r.GetCrewsAsync(Dept, It.IsAny<DateTime>())).ReturnsAsync(() => _reviewCrews.ToList());
				_crewRotations.Setup(r => r.ResolveCrewAsync(Dept, It.IsAny<string>(), true, It.IsAny<DateTime>()))
					.ReturnsAsync((int _, string crew, bool _, DateTime _) => _reviewOnDuty.TryGetValue(crew ?? "", out var users) ? users.ToList() : new List<string>());
			}
			var sources = new IReviewInboxLaneSource[] { new LmsGradingReviewInboxSource(_lmsGate.Object, _lmsAssessments.Object) }.Concat(extra).ToArray();
			return new ChecklistReviewService(_rows, _workforcePro.Object, _flags.Object, _departments.Object, _groups.Object, _roles.Object,
				_permissions.Object, _checklists.Object, _checklistAuthorization.Object, new Lazy<IChecklistsService>(() => _runs.Object), _profiles.Object, _settings.Object,
				_communication.Object, _uow.Object, _audit.Object, _events.Object, new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object),
				new Lazy<ISignatureService>(() => _signatures.Object), new Lazy<IRecordsService>(() => _records.Object), new Lazy<IRecordsAuthorizationService>(() => _recordsAuthorization.Object),
				new Lazy<IRecordsCutoverService>(() => _recordsCutover.Object), new Lazy<IWorkOrdersService>(() => _workOrders.Object),
				new Lazy<IWorkOrderAuthorizationService>(() => _workOrderAuthorization.Object), new Lazy<IReadinessAccessService>(() => _readiness.Object),
				new Lazy<ITrainingSubmissionService>(() => _training.Object), new Lazy<IEnumerable<IReviewInboxLaneSource>>(() => sources),
				new Lazy<IShiftsService>(() => _shifts.Object), new Lazy<IAuthorizationService>(() => _authorization.Object), new Lazy<IApprovalChainService>(() => _approvals.Object),
				new Lazy<IShiftLogService>(() => _shiftLogs.Object), _clock, new Lazy<IShiftRotationService>(() => _crewRotations.Object));
		}

		[TearDown]
		public void ResetCrews()
		{
			_crewRotations = null; _reviewCrews = null; _reviewOnDuty = null;
		}

		private async Task<ChecklistReview> OpenedBy(ChecklistReviewService service, string submitter = Submitter)
		{
			var completion = Run(1, submitter);
			await service.OnRunSubmittedAsync(Dept, completion, submitter);
			return _rows.Of<ChecklistReview>().Single(r => r.CompletionId == completion);
		}

		private async Task<int> RunsLane(ChecklistReviewService service, string user) =>
			(await service.GetInboxAsync(As(user))).Lanes.SingleOrDefault(l => l.Lane == ReviewInboxLanes.ChecklistRuns)?.Count ?? -1;

		// ---------------------------------------------------------------- CrewLead

		[Test]
		public async Task A_crew_lead_policy_names_a_bound_crew_or_any_crew_on_duty()
		{
			var service = CrewService();
			(await Refused(() => service.SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 4, ReviewerId = "Z" }))).Code.Should().Be("ReviewerNotFound");
			(await service.SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 4, ReviewerId = "a" })).ReviewerId.Should().Be("A", "the binding's spelling");
			var any = await service.SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 4, ReviewerId = null, Revision = 1 });
			any.ReviewerId.Should().Be(ChecklistReviewService.AnyCrew);

			_reviewCrews.Clear();
			(await Refused(() => service.SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 4, ReviewerId = "A", Revision = 2 })))
				.Code.Should().Be("ReviewerNotSupported", "no crew is bound while the rotations are off");
			(await service.GetCrewLabelsAsync(As(Member))).Should().BeEmpty();
		}

		[Test]
		public async Task The_on_duty_crews_group_admin_is_its_lead_and_reviews_while_the_crew_is_on()
		{
			Policy(ChecklistReviewPolicies.All, ChecklistReviewerKinds.CrewLead, "A");
			var service = CrewService();
			var review = await OpenedBy(service);
			_sent.Select(s => s.User).Should().Contain(GroupAdmin).And.NotContain(new[] { Member, Reviewer }, "the lead on duty when it opens, not every crew member");

			(await RunsLane(service, GroupAdmin)).Should().Be(1);
			(await RunsLane(service, Reviewer)).Should().Be(0, "not on crew A");
			(await RunsLane(service, Admin)).Should().Be(1, "department admins review every run");
			var approved = await service.ApproveAsync(As(GroupAdmin), review.Id, review.Revision, null);
			approved.State.Should().Be((int)ChecklistReviewStates.Approved);
		}

		[Test]
		public async Task When_the_tour_changes_the_review_moves_with_the_crew_on_duty()
		{
			Policy(ChecklistReviewPolicies.All, ChecklistReviewerKinds.CrewLead, ChecklistReviewService.AnyCrew);
			var service = CrewService();
			var review = await OpenedBy(service);
			(await RunsLane(service, GroupAdmin)).Should().Be(1);

			// B comes on with Reviewer alone: no group admin on duty, so every one of them on duty leads.
			_reviewCrews[0].OnDutyNow = false; _reviewCrews[1].OnDutyNow = true;
			_reviewOnDuty.Remove("A"); _reviewOnDuty["B"] = new List<string> { Reviewer };
			(await RunsLane(service, GroupAdmin)).Should().Be(0, "crew A is off");
			(await RunsLane(service, Reviewer)).Should().Be(1);
			(await Refused(() => service.ApproveAsync(As(GroupAdmin), review.Id, review.Revision, null))).StatusCode.Should().Be(403);
			(await service.ApproveAsync(As(Reviewer), review.Id, review.Revision, null)).ReviewedByUserId.Should().Be(Reviewer);
		}

		[Test]
		public async Task Without_the_rotations_a_crew_lead_review_is_left_to_department_admins()
		{
			Policy(ChecklistReviewPolicies.All, ChecklistReviewerKinds.CrewLead, "A");
			var review = await Opened();
			(await RunsLane(Service(), GroupAdmin)).Should().Be(0);
			(await Refused(() => Service().ApproveAsync(As(GroupAdmin), review.Id, review.Revision, null))).StatusCode.Should().Be(403);
			(await Service().ApproveAsync(As(Admin), review.Id, review.Revision, null)).State.Should().Be((int)ChecklistReviewStates.Approved);
		}

		// ---------------------------------------------------------------- fire-watch close-out lane (9)

		private Mock<IFireProtectionService> FireQueue(int total, params FireWatchCloseOut[] items)
		{
			var fire = new Mock<IFireProtectionService>();
			fire.Setup(f => f.IsAvailableAsync(Dept)).ReturnsAsync(true);
			fire.Setup(f => f.CloseOutQueueAsync(It.Is<FireProtectionActor>(a => a.DepartmentId == Dept), It.IsAny<int>()))
				.ReturnsAsync(new FireWatchCloseOutQueue { Total = total, Items = items.ToList() });
			return fire;
		}

		private DateTime Now => _clock.Now.UtcDateTime;

		[Test]
		public async Task Fire_watches_ready_to_close_are_their_own_lane_after_the_built_in_lanes_and_need_no_seat()
		{
			var fire = FireQueue(3,
				new FireWatchCloseOut { Id = "fw-2", Title = "Hot work, bay 2", StartedOn = Now.AddHours(-3), MonitoringEndOn = Now.AddMinutes(-30) },
				new FireWatchCloseOut { Id = "fw-1", Title = null, StartedOn = Now.AddHours(-5), MonitoringEndOn = Now.AddHours(-1) });
			_approvals.Setup(a => a.GetInboxAsync(Dept, Unseated)).ReturnsAsync(new List<Resgrid.Model.Approvals.ApprovalInboxItem>
			{
				new Resgrid.Model.Approvals.ApprovalInboxItem { ApprovalRequestId = 9, Title = "Purchase request", SubmittedOn = Now, ExpiresOn = Now.AddDays(3) }
			});

			var inbox = await CrewService(new FireWatchCloseOutReviewSource(fire.Object)).GetInboxAsync(As(Unseated), 1);

			inbox.Lanes.Select(l => l.Lane).Should().Equal(ReviewInboxLanes.ApprovalRequests, ReviewInboxLanes.FireWatchCloseOuts);
			var lane = inbox.Lanes.Last();
			lane.Count.Should().Be(3);
			lane.Items.Should().ContainSingle();
			lane.Items[0].Id.Should().Be("fw-1", "due first");
			lane.Items[0].Label.Should().Be("fw-1", "no title: the id");
			lane.Items[0].DueOn.Should().Be(Now.AddHours(-1));
			lane.Items[0].Path.Should().Be("/User/FireProtection/Watch/fw-1");
			lane.MorePath.Should().Be(FireWatchCloseOutReviewSource.BoardPath);
			fire.Verify(f => f.CloseOutQueueAsync(It.Is<FireProtectionActor>(a => a.UserId == Unseated), It.IsAny<int>()), Times.Once);
		}

		[Test]
		public async Task The_fire_watch_lane_hides_without_fire_protection_or_anything_to_close_and_a_failure_never_breaks_the_inbox()
		{
			var off = FireQueue(1, new FireWatchCloseOut { Id = "fw-1", MonitoringEndOn = Now });
			off.Setup(f => f.IsAvailableAsync(Dept)).ReturnsAsync(false);
			(await CrewService(new FireWatchCloseOutReviewSource(off.Object)).GetInboxAsync(As(Reviewer))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.FireWatchCloseOuts);
			off.Verify(f => f.CloseOutQueueAsync(It.IsAny<FireProtectionActor>(), It.IsAny<int>()), Times.Never);

			var empty = FireQueue(0);
			(await CrewService(new FireWatchCloseOutReviewSource(empty.Object)).GetInboxAsync(As(Reviewer))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.FireWatchCloseOuts);

			var broken = FireQueue(1);
			broken.Setup(f => f.CloseOutQueueAsync(It.IsAny<FireProtectionActor>(), It.IsAny<int>())).ThrowsAsync(new TimeoutException());
			Policy(ChecklistReviewPolicies.All);
			await Opened();
			var inbox = await CrewService(new FireWatchCloseOutReviewSource(broken.Object)).GetInboxAsync(As(Reviewer));
			inbox.Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.FireWatchCloseOuts);
			inbox.Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns).Count.Should().Be(1, "the rest of the inbox still builds");
		}

		[Test]
		public void Lane_9_is_a_module_lane_not_a_built_in_one()
		{
			ChecklistReviewService.BuiltInLanes.Should().NotContain(ReviewInboxLanes.FireWatchCloseOuts);
			((int)ReviewInboxLanes.FireWatchCloseOuts).Should().Be(9);
			ChecklistReviewService.BuiltInLanes.Should().HaveCount(8);
			new FireWatchCloseOutReviewSource(Mock.Of<IFireProtectionService>()).Lane.Should().Be(ReviewInboxLanes.FireWatchCloseOuts);
		}

		[Test]
		public async Task The_fire_watch_source_hands_back_nothing_for_a_bad_actor()
		{
			var source = new FireWatchCloseOutReviewSource(FireQueue(1, new FireWatchCloseOut { Id = "fw-1", MonitoringEndOn = Now }).Object);
			(await source.GetAsync(0, Reviewer, 10)).Should().BeNull();
			(await source.GetAsync(Dept, " ", 10)).Should().BeNull();
			(await source.GetAsync(Dept, Reviewer, 10, CancellationToken.None)).Count.Should().Be(1);
		}
	}
}
