using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Approvals;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Tests.Helpers;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 time off through TimeOffService (D45): approved time off writes the shared leave record (training pauses only for whole
	/// days of a pausing type), a full slot sends the request back to pending, a chain-routed request is decided only by the chain or an
	/// Approve Time Off holder (audited, the chain request withdrawn), self-approval is refused, and cancelling removes the leave and slots.
	/// </summary>
	[TestFixture]
	[BroadcastEnabled] // asserts on sent notices; a TestBase fixture run first turns DoNotBroadcast on for the process
	public class TimeOffServiceTests
	{
		private const int Dept = 7;
		private const int Group = 5;
		private const string Member = "member-1";
		private const string GroupAdmin = "gadmin-1";
		private const string Holder = "holder-1";
		private const string Peer = "peer-1";
		private const int RequestId = 55;

		private Mock<ITimeOffTypesRepository> _types;
		private Mock<ITimeOffPoliciesRepository> _policies;
		private Mock<ITimeOffBlackoutsRepository> _blackouts;
		private Mock<ITimeOffRequestsRepository> _requests;
		private Mock<ITimeOffDecisionsRepository> _decisions;
		private Mock<ITimeOffSlotClaimsRepository> _slots;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IPermissionsService> _permissions;
		private Mock<IMemberLeaveService> _leave;
		private Mock<IApprovalChainService> _chains;
		private Mock<IProtectedWriteService> _protectedWrite;
		private Mock<IEventAggregator> _events;
		private Mock<IAuthorizationService> _authorization;
		private Mock<IUnitOfWork> _unitOfWork;
		private Mock<IShiftsService> _shifts;
		private Mock<IUserStateService> _userStates;
		private Mock<ITimeOffRequestFilesRepository> _files;
		private Mock<IFeatureToggleService> _flags;
		private Mock<ICommunicationService> _communication;
		private TimeOffPolicy _policy;
		private TimeOffService _service;

		private static readonly DateTime Today = DateTime.UtcNow.Date;

		[SetUp]
		public void SetUp()
		{
			_types = new Mock<ITimeOffTypesRepository>();
			_policies = new Mock<ITimeOffPoliciesRepository>();
			_blackouts = new Mock<ITimeOffBlackoutsRepository>();
			_requests = new Mock<ITimeOffRequestsRepository>();
			_decisions = new Mock<ITimeOffDecisionsRepository>();
			_slots = new Mock<ITimeOffSlotClaimsRepository>();
			_departments = new Mock<IDepartmentsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_permissions = new Mock<IPermissionsService>();
			_leave = new Mock<IMemberLeaveService>();
			_chains = new Mock<IApprovalChainService>();
			_protectedWrite = new Mock<IProtectedWriteService>();
			_events = new Mock<IEventAggregator>();
			_authorization = new Mock<IAuthorizationService>();
			_unitOfWork = new Mock<IUnitOfWork>();
			_shifts = new Mock<IShiftsService>();
			_userStates = new Mock<IUserStateService>();
			_files = new Mock<ITimeOffRequestFilesRepository>();
			_communication = new Mock<ICommunicationService>();
			TimeOffService.ResetSweepCursor();
			// The leave record is written for current members.
			_leave.Setup(l => l.SyncTimeOffAsync(Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>())).ReturnsAsync(new MemberLeavePeriod { DepartmentId = Dept, Source = (int)MemberLeaveSources.TimeOff });
			// View Users: everyone may view everyone unless a test narrows it.
			_authorization.Setup(a => a.GetViewablePersonIdsAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), Dept))
				.ReturnsAsync((string viewer, IEnumerable<string> targets, int d) => new HashSet<string>(targets));
			var flags = _flags = new Mock<IFeatureToggleService>();

			flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsTimeOff, Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "Eastern Standard Time", ManagingUserId = "owner" });
			foreach (var user in new[] { Member, GroupAdmin, Holder, Peer })
				_departments.Setup(d => d.GetDepartmentMemberAsync(user, Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentMember { DepartmentId = Dept, UserId = user });
			_groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept))
				.ReturnsAsync(new Dictionary<string, int> { [Member] = Group, [GroupAdmin] = Group, [Peer] = Group, [Holder] = 9 });
			_groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept))
				.ReturnsAsync(new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = Group, UserId = GroupAdmin, IsAdmin = true } });
			_roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
			// Approve Time Off held by the members of role 77; only the holder has it.
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ApproveTimeOff))
				.ReturnsAsync(new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ApproveTimeOff, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = "77" });
			_roles.Setup(r => r.GetRolesForUserAsync(Holder, Dept)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 77, DepartmentId = Dept } });

			_policy = new TimeOffPolicy { TimeOffPolicyId = 3, DepartmentId = Dept, ApprovalMode = (int)TimeOffApprovalModes.Supervisors, GroupAdminsApprove = true, MaxOffPerDay = 2, MemberCancelUntilHours = 24 };
			_policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(() => new List<TimeOffPolicy> { _policy });
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 1, DepartmentId = Dept, Name = "Vacation", RequiresApproval = true, PausesTraining = true },
				new TimeOffType { TimeOffTypeId = 2, DepartmentId = Dept, Name = "Sick", RequiresApproval = false, PausesTraining = true },
				new TimeOffType { TimeOffTypeId = 3, DepartmentId = Dept, Name = "Light duty", RequiresApproval = false, PausesTraining = false }
			});

			_requests.Setup(r => r.InsertAsync(It.IsAny<TimeOffRequest>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((TimeOffRequest r, CancellationToken c, bool f) => { r.TimeOffRequestId = RequestId; return r; });
			_requests.Setup(r => r.GetOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<string>()))
				.ReturnsAsync(new List<TimeOffRequest>());
			_requests.Setup(r => r.TryMoveStateAsync(Dept, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_decisions.Setup(d => d.InsertAsync(It.IsAny<TimeOffDecision>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((TimeOffDecision d, CancellationToken c, bool f) => d);
			_slots.Setup(s => s.CountAsync(Dept, It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new Dictionary<DateTime, int>());
			_slots.Setup(s => s.TryClaimAsync(Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);

			_service = new TimeOffService(_types.Object, _policies.Object, _blackouts.Object, _requests.Object, _decisions.Object,
				_files.Object, _slots.Object, _departments.Object, _groups.Object, _roles.Object, _permissions.Object,
				_shifts.Object, _leave.Object, _userStates.Object, flags.Object, new Mock<IApprovalGateService>().Object,
				new Lazy<IApprovalChainService>(() => _chains.Object), new Lazy<IProtectedWriteService>(() => _protectedWrite.Object),
				new Lazy<IProtectedReadService>(() => new Mock<IProtectedReadService>().Object), new Mock<IProtectedGrantContext>().Object,
				new Lazy<ICommunicationService>(() => _communication.Object), new Mock<IDepartmentSettingsService>().Object,
				new Mock<IUserProfileService>().Object, _events.Object, new Lazy<IAuthorizationService>(() => _authorization.Object), _unitOfWork.Object);
		}

		// The sweep's resume point is process-wide: no test leaves it for the next.
		[TearDown]
		public void TearDown() => TimeOffService.ResetSweepCursor();

		private static TimeOffSubmitInput Submit(int typeId, int fromDays, int toDays, bool partial = false) => new TimeOffSubmitInput
		{
			DepartmentId = Dept, UserId = Member, TimeOffTypeId = typeId, StartLocalDate = Today.AddDays(fromDays), EndLocalDate = Today.AddDays(toDays),
			IsPartial = partial, FromTime = partial ? TimeSpan.FromHours(9) : (TimeSpan?)null, ToTime = partial ? TimeSpan.FromHours(13) : (TimeSpan?)null
		};

		private TimeOffRequest Stored(bool chain = false, int state = (int)TimeOffRequestStates.Pending, int startsInDays = 10)
		{
			var request = new TimeOffRequest
			{
				TimeOffRequestId = RequestId, DepartmentId = Dept, UserId = Member, TimeOffTypeId = 1, State = state,
				StartsOnUtc = Today.AddDays(startsInDays).AddHours(5), EndsOnUtc = Today.AddDays(startsInDays + 2).AddHours(5), Hours = 48m,
				ApprovalMode = (int)(chain ? TimeOffApprovalModes.ApprovalChain : TimeOffApprovalModes.Supervisors), ApprovalRequestId = chain ? 900 : (int?)null,
				TimeOffPolicyId = 3, SubmittedOn = DateTime.UtcNow.AddHours(-1)
			};
			_requests.Setup(r => r.GetForDepartmentAsync(Dept, RequestId)).ReturnsAsync(request);
			return request;
		}

		private void VerifyLeaveWritten(bool pausesTraining) =>
			_leave.Verify(l => l.SyncTimeOffAsync(Dept, RequestId, Member, It.IsAny<DateTime>(), It.IsAny<DateTime>(), pausesTraining, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

		private void VerifyNoLeave() =>
			_leave.Verify(l => l.SyncTimeOffAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>()), Times.Never);

		[Test]
		public async Task A_type_needing_no_approval_is_approved_at_once_writes_the_leave_record_and_takes_its_slots()
		{
			var result = await _service.SubmitAsync(Submit(2, 3, 4));

			result.Success.Should().BeTrue(result.Refusal.ToString());
			result.Request.State.Should().Be((int)TimeOffRequestStates.Approved);
			VerifyLeaveWritten(pausesTraining: true);
			_slots.Verify(s => s.TryClaimAsync(Dept, RequestId, TimeOffRules.DayScope(null), It.IsAny<DateTime>(), 2, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
		}

		[Test]
		public async Task Training_pauses_only_for_whole_days_of_a_pausing_type()
		{
			(await _service.SubmitAsync(Submit(2, 3, 3, partial: true))).Success.Should().BeTrue();
			VerifyLeaveWritten(pausesTraining: false);

			_leave.Invocations.Clear();
			(await _service.SubmitAsync(Submit(3, 5, 6))).Success.Should().BeTrue();
			VerifyLeaveWritten(pausesTraining: false);
		}

		[Test]
		public async Task A_request_needing_approval_waits_and_writes_no_leave_until_a_group_admin_approves()
		{
			var submitted = await _service.SubmitAsync(Submit(1, 10, 12));
			submitted.Success.Should().BeTrue();
			submitted.Request.State.Should().Be((int)TimeOffRequestStates.Pending);
			VerifyNoLeave();

			Stored();
			var decided = await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = true });

			decided.Success.Should().BeTrue(decided.Refusal.ToString());
			VerifyLeaveWritten(pausesTraining: true);
			_events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.TimeOffDecidedOutsideChain)), Times.Never, "a policy approver is in the chain");
		}

		[Test]
		public async Task A_full_day_sends_the_approval_back_to_pending_without_leave()
		{
			Stored();
			_slots.Setup(s => s.TryClaimAsync(Dept, RequestId, It.IsAny<string>(), Today.AddDays(11), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(false);

			var result = await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = true });

			result.Refusal.Should().Be(TimeOffRefusals.SlotsFull);
			result.FullDates.Should().Contain(Today.AddDays(11));
			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Approved, (int)TimeOffRequestStates.Pending, GroupAdmin, It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Once);
			_slots.Verify(s => s.ReleaseAsync(Dept, RequestId, null, It.IsAny<CancellationToken>()), Times.Once);
			VerifyNoLeave();
		}

		[Test]
		public async Task Members_cannot_approve_their_own_time_off_and_peers_cannot_decide_it()
		{
			Stored();
			(await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = Member, Approve = true }))
				.Refusal.Should().Be(TimeOffRefusals.SelfApproval);
			(await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = Peer, Approve = true }))
				.Refusal.Should().Be(TimeOffRefusals.NotAllowed);
			VerifyNoLeave();
		}

		[Test]
		public async Task A_chain_routed_request_is_closed_to_group_admins_but_an_Approve_Time_Off_holder_decides_it_audited()
		{
			Stored(chain: true);
			(await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = true }))
				.Refusal.Should().Be(TimeOffRefusals.NotAllowed);

			var result = await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = Holder, Approve = true });

			result.Success.Should().BeTrue(result.Refusal.ToString());
			VerifyLeaveWritten(pausesTraining: true);
			_events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.TimeOffDecidedOutsideChain && a.UserId == Holder)), Times.Once);
			_chains.Verify(c => c.WithdrawAsync(Dept, 900, Holder, true, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Denying_writes_no_leave()
		{
			Stored();
			var result = await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = false, Note = "Short staffed" });

			result.Success.Should().BeTrue();
			result.Request.State.Should().Be((int)TimeOffRequestStates.Denied);
			VerifyNoLeave();
		}

		[Test]
		public async Task Cancelling_approved_time_off_removes_the_leave_record_and_releases_the_slots()
		{
			Stored(state: (int)TimeOffRequestStates.Approved);

			var result = await _service.CancelAsync(Dept, RequestId, GroupAdmin, "Staffing changed");

			result.Success.Should().BeTrue(result.Refusal.ToString());
			result.Request.State.Should().Be((int)TimeOffRequestStates.Cancelled);
			_leave.Verify(l => l.RemoveTimeOffAsync(Dept, RequestId, GroupAdmin, It.IsAny<CancellationToken>()), Times.Once);
			_slots.Verify(s => s.ReleaseAsync(Dept, RequestId, null, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_peer_cannot_cancel_someone_elses_time_off()
		{
			Stored(state: (int)TimeOffRequestStates.Approved);

			(await _service.CancelAsync(Dept, RequestId, Peer, null)).Refusal.Should().Be(TimeOffRefusals.NotAllowed);
			_leave.Verify(l => l.RemoveTimeOffAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Employees_off_shows_only_the_people_the_viewer_may_view_unless_the_viewer_approves_for_them()
		{
			var start = Today.AddDays(3).AddHours(5);
			_requests.Setup(r => r.GetOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<string>()))
				.ReturnsAsync(new List<TimeOffRequest>
				{
					new TimeOffRequest { TimeOffRequestId = 1, DepartmentId = Dept, UserId = Member, TimeOffTypeId = 1, State = (int)TimeOffRequestStates.Approved, StartsOnUtc = start, EndsOnUtc = start.AddDays(1) },
					new TimeOffRequest { TimeOffRequestId = 2, DepartmentId = Dept, UserId = Holder, TimeOffTypeId = 1, State = (int)TimeOffRequestStates.Approved, StartsOnUtc = start, EndsOnUtc = start.AddDays(1) }
				});
			// View Users locked to group: the peer (group 5) may view only group 5; the group admin may view nobody listed.
			_authorization.Setup(a => a.GetViewablePersonIdsAsync(Peer, It.IsAny<IEnumerable<string>>(), Dept)).ReturnsAsync(new HashSet<string> { Member, Peer });
			_authorization.Setup(a => a.GetViewablePersonIdsAsync(GroupAdmin, It.IsAny<IEnumerable<string>>(), Dept)).ReturnsAsync(new HashSet<string>());

			var peerView = await _service.GetEmployeesOffAsync(Dept, Peer, Today.AddDays(1), Today.AddDays(10));
			peerView.Should().ContainSingle().Which.UserId.Should().Be(Member);
			peerView[0].TypeName.Should().BeNull("a peer sees only that the member is off (D14)");

			var adminView = await _service.GetEmployeesOffAsync(Dept, GroupAdmin, Today.AddDays(1), Today.AddDays(10));
			adminView.Should().ContainSingle().Which.UserId.Should().Be(Member, "the group admin approves for the member, whatever View Users says");
			adminView[0].TypeName.Should().Be("Vacation");
		}

		[Test]
		public async Task A_blackout_refusal_names_the_requested_dates_it_covers()
		{
			_blackouts.Setup(b => b.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffBlackout>
			{
				new TimeOffBlackout { TimeOffBlackoutId = 1, DepartmentId = Dept, TimeOffPolicyId = 3, StartDate = Today.AddDays(12), EndDate = Today.AddDays(20), Label = "Holiday staffing" },
				new TimeOffBlackout { TimeOffBlackoutId = 2, DepartmentId = Dept, TimeOffPolicyId = 99, StartDate = Today.AddDays(10), EndDate = Today.AddDays(10), Label = "Another policy" }
			});

			var preview = await _service.PreviewAsync(Submit(1, 10, 13));

			preview.Refusal.Should().Be(TimeOffRefusals.Blackout);
			preview.BlackoutDates.Should().Equal(Today.AddDays(12), Today.AddDays(13));
			preview.FullDates.Should().BeEmpty("a blackout is not a full day");
		}

		// ---- PR #599 review fixes ----

		[Test]
		public async Task An_approval_commits_its_state_claims_and_leave_in_one_transaction()
		{
			Stored();
			var result = await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = true });

			result.Success.Should().BeTrue(result.Refusal.ToString());
			_unitOfWork.Verify(u => u.CreateOrGetConnectionAsync(It.IsAny<CancellationToken>()), Times.Once);
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Once);
			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Never);
		}

		[Test]
		public async Task An_approval_whose_leave_record_cannot_be_written_rolls_back_and_stays_pending()
		{
			Stored();
			_leave.Setup(l => l.SyncTimeOffAsync(Dept, RequestId, Member, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("leave write failed"));

			Func<Task> decide = () => _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = true });

			await decide.Should().ThrowAsync<InvalidOperationException>();
			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Once, "the state move and the claims roll back with the failed leave write");
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Never);
			_decisions.Verify(d => d.InsertAsync(It.Is<TimeOffDecision>(x => x.Outcome == (int)TimeOffDecisionOutcomes.Approved), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task An_approval_for_someone_no_longer_a_member_is_refused_and_taken_back()
		{
			Stored();
			_leave.Setup(l => l.SyncTimeOffAsync(Dept, RequestId, Member, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((MemberLeavePeriod)null);

			var result = await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = true });

			result.Refusal.Should().Be(TimeOffRefusals.NotAMember);
			_slots.Verify(s => s.ReleaseAsync(Dept, RequestId, null, It.IsAny<CancellationToken>()), Times.Once);
			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Approved, (int)TimeOffRequestStates.Pending, GroupAdmin, It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_per_shift_day_limit_refuses_to_approve_when_the_roster_cannot_be_read()
		{
			Stored();
			_policy.MaxOffPerShiftDay = 1;
			_shifts.Setup(s => s.GetShiftDaySchedulesOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ThrowsAsync(new TimeoutException("roster"));

			Func<Task> decide = () => _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = true });

			await decide.Should().ThrowAsync<TimeoutException>("approving without the per-shift-day claims would exceed the limit");
			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Approved, It.IsAny<string>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never, "the roster is read before anything is written");
		}

		[Test]
		public async Task Cancelling_runs_the_state_slots_and_leave_removal_in_one_transaction()
		{
			Stored(state: (int)TimeOffRequestStates.Approved);
			_leave.Setup(l => l.RemoveTimeOffAsync(Dept, RequestId, GroupAdmin, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("leave delete failed"));

			Func<Task> cancel = () => _service.CancelAsync(Dept, RequestId, GroupAdmin, null);

			await cancel.Should().ThrowAsync<InvalidOperationException>();
			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Once, "the cancellation does not stand without its leave removal");
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Never);
		}

		[Test]
		public async Task A_chain_approval_without_a_required_document_is_not_applied()
		{
			var request = Stored(chain: true);
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 1, DepartmentId = Dept, Name = "Family", RequiresApproval = true, RequiresDocumentation = true }
			});

			Func<Task> apply = () => _service.OnChainApprovedAsync(Approval(ApprovalRequestStatuses.Approved), Holder);

			await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("*document*");
			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Approved, It.IsAny<string>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never);
			request.IsPending.Should().BeTrue();
		}

		[Test]
		public async Task A_failed_chain_rejection_is_not_swallowed()
		{
			Stored(chain: true);
			_requests.Setup(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Denied, It.IsAny<string>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("db"));

			Func<Task> reject = () => _service.OnChainRejectedAsync(Approval(ApprovalRequestStatuses.Rejected), Holder, "No");

			await reject.Should().ThrowAsync<TimeoutException>("the sweep applies the rejection again only if the request stays pending");
		}

		[Test]
		public async Task The_sweep_applies_again_a_chain_approval_its_callback_could_not_apply()
		{
			var request = Stored(chain: true);
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), 0, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<TimeOffRequest> { request });
			_chains.Setup(c => c.GetRequestAsync(Dept, 900)).ReturnsAsync(Approval(ApprovalRequestStatuses.Approved));
			_chains.Setup(c => c.GetDeciderUserIdAsync(Dept, 900)).ReturnsAsync(Holder);

			var acted = await _service.SweepAsync(DateTime.UtcNow);

			acted.Should().Be(1);
			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Approved, Holder, It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Once);
			VerifyLeaveWritten(pausesTraining: true);
			_chains.Verify(c => c.MarkAppliedAsync(Dept, 900, It.IsAny<CancellationToken>()), Times.Once, "the approval no longer shows the failure its callback recorded");
		}

		[Test]
		public async Task The_sweep_waits_to_apply_a_chain_approval_until_its_decider_is_known()
		{
			// The completion hook claimed Approved but has not recorded who signed: the request is not approved by nobody.
			var request = Stored(chain: true);
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), 0, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<TimeOffRequest> { request });
			var approval = Approval(ApprovalRequestStatuses.Approved);
			approval.DecidedByUserId = null;
			_chains.Setup(c => c.GetRequestAsync(Dept, 900)).ReturnsAsync(approval);
			_chains.Setup(c => c.GetDeciderUserIdAsync(Dept, 900)).ReturnsAsync((string)null);

			(await _service.SweepAsync(DateTime.UtcNow)).Should().Be(0);

			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Approved, It.IsAny<string>(), It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Never);
			_chains.Verify(c => c.MarkAppliedAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_sweep_pass_capped_at_its_pages_resumes_where_it_stopped_and_wraps_once()
		{
			// A first pass over 10,000+ candidates in a department where time off is off stops at its page cap (50 pages of 200).
			var now = DateTime.UtcNow;
			var rows = new List<TimeOffRequest>();
			for (var id = 1; id <= 15000; id++)
				rows.Add(new TimeOffRequest { TimeOffRequestId = id, DepartmentId = 999, State = (int)TimeOffRequestStates.Approved });
			var reads = new List<int>();
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), TimeOffService.SweepBatch, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((DateTime n, TimeSpan l, int take, int after, CancellationToken c) =>
				{
					reads.Add(after);
					return rows.Where(r => r.TimeOffRequestId > after).OrderBy(r => r.TimeOffRequestId).Take(take).ToList();
				});
			_requests.Setup(r => r.MarkLeaveStaffingAsync(Dept, It.IsAny<int>(), It.IsAny<DateTime>(), null, false, It.IsAny<CancellationToken>())).ReturnsAsync(true);

			await _service.SweepAsync(now);
			reads.Should().HaveCount(TimeOffService.SweepPages);

			// The next pass starts where that one stopped, wraps to the first candidates, and stops where it began (each row once).
			rows = new List<TimeOffRequest>();
			foreach (var id in new[] { 5, 10, 10050, 10060 })
				rows.Add(new TimeOffRequest { TimeOffRequestId = id, DepartmentId = Dept, UserId = Member, TimeOffTypeId = 1, State = (int)TimeOffRequestStates.Approved,
					StartsOnUtc = now.AddHours(-1), EndsOnUtc = now.AddDays(1) });
			reads.Clear();

			(await _service.SweepAsync(now)).Should().Be(4);

			reads.Should().Equal(new[] { TimeOffService.SweepPages * TimeOffService.SweepBatch, 0 });
			foreach (var id in new[] { 5, 10, 10050, 10060 })
				_requests.Verify(r => r.MarkLeaveStaffingAsync(Dept, id, It.IsAny<DateTime>(), null, false, It.IsAny<CancellationToken>()), Times.Once);

			// That pass reached the end: the one after it starts from the first candidate again.
			reads.Clear();
			await _service.SweepAsync(now);
			reads[0].Should().Be(0);
		}

		[Test]
		public async Task The_sweep_denies_again_a_chain_rejection_its_callback_could_not_apply()
		{
			var request = Stored(chain: true);
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), 0, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<TimeOffRequest> { request });
			_chains.Setup(c => c.GetRequestAsync(Dept, 900)).ReturnsAsync(Approval(ApprovalRequestStatuses.Rejected));

			(await _service.SweepAsync(DateTime.UtcNow)).Should().Be(1);
			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Denied, Holder, It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task The_sweep_pages_past_a_full_page_of_rows_it_skips()
		{
			// A full first page from a department where time off is off: the pass still reaches the rows after it.
			var skipped = new List<TimeOffRequest>();
			for (var i = 1; i <= TimeOffService.SweepBatch; i++)
				skipped.Add(new TimeOffRequest { TimeOffRequestId = i, DepartmentId = 999, State = (int)TimeOffRequestStates.Approved });
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), TimeOffService.SweepBatch, 0, It.IsAny<CancellationToken>())).ReturnsAsync(skipped);
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), TimeOffService.SweepBatch, TimeOffService.SweepBatch, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<TimeOffRequest>());

			await _service.SweepAsync(DateTime.UtcNow);

			_requests.Verify(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), TimeOffService.SweepBatch, TimeOffService.SweepBatch, It.IsAny<CancellationToken>()),
				Times.Once);
		}

		[Test]
		public async Task An_escalation_whose_notice_could_not_go_out_is_taken_back_for_the_next_pass()
		{
			_policy.EscalateAfterHours = 1;
			var request = Stored();
			request.SubmittedOn = DateTime.UtcNow.AddHours(-5);
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), 0, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<TimeOffRequest> { request });
			_requests.Setup(r => r.MarkEscalatedAsync(Dept, RequestId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			// The sweep's own read of the active members works; the notice's read fails.
			_departments.SetupSequence(d => d.GetActiveMemberUserIdsAsync(Dept))
				.ReturnsAsync(new HashSet<string> { Member, GroupAdmin, Holder })
				.ThrowsAsync(new TimeoutException("members"));

			var acted = await _service.SweepAsync(DateTime.UtcNow);

			acted.Should().Be(0);
			_requests.Verify(r => r.ClearEscalatedAsync(Dept, RequestId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_decisions.Verify(d => d.InsertAsync(It.Is<TimeOffDecision>(x => x.Outcome == (int)TimeOffDecisionOutcomes.Escalated), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task Leave_staffing_never_adopts_a_state_it_did_not_write()
		{
			var request = Stored(state: (int)TimeOffRequestStates.Approved, startsInDays: -1);
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 1, DepartmentId = Dept, Name = "Vacation", RequiresApproval = true, StaffingLevel = 4 }
			});
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), 0, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<TimeOffRequest> { request });
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string> { Member });
			_userStates.Setup(u => u.GetLastUserStateByUserIdAsync(Member))
				.ReturnsAsync(new UserState { UserStateId = 31, UserId = Member, DepartmentId = Dept, State = 4, AutoGenerated = true, Timestamp = request.StartsOnUtc.AddMinutes(5) });
			// The member's latest state is a shift-end update at the leave's level written after the leave began; it is not the leave's.
			_userStates.Setup(u => u.CreateUserState(Member, Dept, 4, "Time off", It.IsAny<CancellationToken>(), true))
				.ReturnsAsync(new UserState { UserStateId = 32, UserId = Member, DepartmentId = Dept, State = 4 });

			await _service.SweepAsync(DateTime.UtcNow);

			_userStates.Verify(u => u.CreateUserState(Member, Dept, 4, "Time off", It.IsAny<CancellationToken>(), true), Times.Once);
			_requests.Verify(r => r.MarkLeaveStaffingAsync(Dept, RequestId, It.IsAny<DateTime>(), 32, false, It.IsAny<CancellationToken>()), Times.Once,
				"only the row this request wrote is recorded, so its return staffing never overwrites another process's state");
			_requests.Verify(r => r.MarkLeaveStaffingAsync(Dept, RequestId, It.IsAny<DateTime>(), 31, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		private TimeOffRequest DueEscalation()
		{
			_policy.EscalateAfterHours = 1;
			var request = Stored();
			request.SubmittedOn = DateTime.UtcNow.AddHours(-5);
			_requests.Setup(r => r.GetSweepCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), 0, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<TimeOffRequest> { request });
			_requests.Setup(r => r.MarkEscalatedAsync(Dept, RequestId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string> { Member, GroupAdmin, Holder });
			// The backup approver: the Approve Time Off holder (role 77).
			_roles.Setup(r => r.GetAllMembersOfRoleAsync(77)).ReturnsAsync(new List<PersonnelRoleUser> { new PersonnelRoleUser { DepartmentId = Dept, UserId = Holder } });
			return request;
		}

		private void NoticeSends(bool delivered) =>
			_communication.Setup(c => c.SendNotificationAsync(It.IsAny<string>(), Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(),
				It.IsAny<UserProfile>(), It.IsAny<bool>(), It.IsAny<string>())).ReturnsAsync(delivered);

		[Test]
		public async Task An_escalation_no_backup_approver_received_is_taken_back_for_the_next_pass()
		{
			DueEscalation();
			NoticeSends(false);

			(await _service.SweepAsync(DateTime.UtcNow)).Should().Be(0);

			_communication.Verify(c => c.SendNotificationAsync(Holder, Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(),
				It.IsAny<UserProfile>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Once);
			_requests.Verify(r => r.ClearEscalatedAsync(Dept, RequestId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_decisions.Verify(d => d.InsertAsync(It.Is<TimeOffDecision>(x => x.Outcome == (int)TimeOffDecisionOutcomes.Escalated), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_delivered_escalation_keeps_its_mark_and_is_recorded()
		{
			DueEscalation();
			NoticeSends(true);

			(await _service.SweepAsync(DateTime.UtcNow)).Should().Be(1);

			_requests.Verify(r => r.ClearEscalatedAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
			_decisions.Verify(d => d.InsertAsync(It.Is<TimeOffDecision>(x => x.Outcome == (int)TimeOffDecisionOutcomes.Escalated), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
		}

		[Test]
		public async Task An_escalation_cancelled_before_its_notice_went_out_takes_its_mark_back()
		{
			DueEscalation();
			using var cancel = new CancellationTokenSource();
			_communication.Setup(c => c.SendNotificationAsync(It.IsAny<string>(), Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(),
					It.IsAny<UserProfile>(), It.IsAny<bool>(), It.IsAny<string>()))
				.Returns(() => { cancel.Cancel(); throw new OperationCanceledException(cancel.Token); });

			Func<Task> sweep = () => _service.SweepAsync(DateTime.UtcNow, cancel.Token);

			await sweep.Should().ThrowAsync<OperationCanceledException>();
			_requests.Verify(r => r.ClearEscalatedAsync(Dept, RequestId, It.IsAny<DateTime>(), CancellationToken.None), Times.Once, "the next pass escalates again");
		}

		[Test]
		public async Task Default_types_are_seeded_as_one_set_through_the_locked_insert()
		{
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType>());
			_types.Setup(t => t.InsertDefaultsIfEmptyAsync(Dept, It.IsAny<IReadOnlyList<TimeOffType>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, IReadOnlyList<TimeOffType> rows, CancellationToken c) => new List<TimeOffType>(rows));

			await _service.EnsureDefaultTypesAsync(Dept, GroupAdmin);

			_types.Verify(t => t.InsertDefaultsIfEmptyAsync(Dept, It.Is<IReadOnlyList<TimeOffType>>(rows => rows.Count == 3), It.IsAny<CancellationToken>()), Times.Once);
			_types.Verify(t => t.SaveOrUpdateAsync(It.IsAny<TimeOffType>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.TimeOffTypeChanged)), Times.Exactly(3));
		}

		[Test]
		public async Task An_update_keeps_the_policy_scope_whatever_group_is_posted()
		{
			var groupPolicy = new TimeOffPolicy { TimeOffPolicyId = 4, DepartmentId = Dept, DepartmentGroupId = Group };
			_policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(() => new List<TimeOffPolicy> { _policy, groupPolicy });
			_groups.Setup(g => g.GetGroupByIdAsync(Group, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = Group, DepartmentId = Dept });
			TimeOffPolicy written = null;
			_policies.Setup(p => p.SaveOrUpdateAsync(It.IsAny<TimeOffPolicy>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback<TimeOffPolicy, CancellationToken, bool>((row, _, _) => written = row)
				.ReturnsAsync((TimeOffPolicy row, CancellationToken _, bool _) => row);

			var saved = await _service.SavePolicyAsync(new TimeOffPolicy { TimeOffPolicyId = 3, DepartmentId = Dept, DepartmentGroupId = Group, MaxOffPerDay = 4 }, GroupAdmin);

			saved.Should().NotBeNull();
			written.TimeOffPolicyId.Should().Be(3);
			written.DepartmentGroupId.Should().BeNull("the department default stays the department default");
			written.MaxOffPerDay.Should().Be(4);
			groupPolicy.DepartmentGroupId.Should().Be(Group);
		}

		[Test]
		public async Task A_new_policy_for_a_scope_another_policy_holds_is_refused_not_merged()
		{
			var groupPolicy = new TimeOffPolicy { TimeOffPolicyId = 4, DepartmentId = Dept, DepartmentGroupId = Group, MaxOffPerDay = 1 };
			_policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(() => new List<TimeOffPolicy> { _policy, groupPolicy });
			_groups.Setup(g => g.GetGroupByIdAsync(Group, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = Group, DepartmentId = Dept });

			(await _service.SavePolicyAsync(new TimeOffPolicy { DepartmentId = Dept, DepartmentGroupId = Group, MaxOffPerDay = 9 }, GroupAdmin)).Should().BeNull();
			(await _service.SavePolicyAsync(new TimeOffPolicy { DepartmentId = Dept, MaxOffPerDay = 9 }, GroupAdmin)).Should().BeNull();

			groupPolicy.MaxOffPerDay.Should().Be(1);
			_policy.MaxOffPerDay.Should().Be(2);
			_policies.Verify(p => p.SaveOrUpdateAsync(It.IsAny<TimeOffPolicy>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task A_new_policy_that_loses_the_scope_race_to_the_unique_index_is_refused()
		{
			_policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(() => new List<TimeOffPolicy> { _policy });
			_groups.Setup(g => g.GetGroupByIdAsync(Group, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = Group, DepartmentId = Dept });
			_policies.Setup(p => p.SaveOrUpdateAsync(It.IsAny<TimeOffPolicy>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new Npgsql.PostgresException("duplicate key value violates unique constraint \"ux_timeoffpolicies_department_group\"", "ERROR", "ERROR", "23505"));

			var saved = await _service.SavePolicyAsync(new TimeOffPolicy { DepartmentId = Dept, DepartmentGroupId = Group }, GroupAdmin);

			saved.Should().BeNull();
			_events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.TimeOffPolicyChanged)), Times.Never);
		}

		[Test]
		public async Task Any_other_failure_saving_a_new_policy_still_throws()
		{
			_policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(() => new List<TimeOffPolicy> { _policy });
			_groups.Setup(g => g.GetGroupByIdAsync(Group, It.IsAny<bool>())).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = Group, DepartmentId = Dept });
			_policies.Setup(p => p.SaveOrUpdateAsync(It.IsAny<TimeOffPolicy>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("connection lost"));

			Func<Task> save = () => _service.SavePolicyAsync(new TimeOffPolicy { DepartmentId = Dept, DepartmentGroupId = Group }, GroupAdmin);

			await save.Should().ThrowAsync<InvalidOperationException>();
		}

		[Test]
		public async Task Editing_a_type_keeps_its_archived_state()
		{
			var archived = new TimeOffType { TimeOffTypeId = 8, DepartmentId = Dept, Name = "Old", IsArchived = true };
			var active = new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Current", IsArchived = false };
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType> { archived, active });
			var edited = new List<TimeOffType>();
			_types.Setup(t => t.UpdateEditableAsync(It.IsAny<TimeOffType>(), It.IsAny<CancellationToken>()))
				.Callback<TimeOffType, CancellationToken>((row, _) => edited.Add(row)).ReturnsAsync(true);
			var inserted = new List<TimeOffType>();
			_types.Setup(t => t.SaveOrUpdateAsync(It.IsAny<TimeOffType>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback<TimeOffType, CancellationToken, bool>((row, _, _) => inserted.Add(row))
				.ReturnsAsync((TimeOffType row, CancellationToken _, bool _) => row);

			await _service.SaveTypeAsync(new TimeOffType { TimeOffTypeId = 8, DepartmentId = Dept, Name = "Old renamed", IsArchived = false }, GroupAdmin);
			await _service.SaveTypeAsync(new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Current renamed", IsArchived = true }, GroupAdmin);
			await _service.SaveTypeAsync(new TimeOffType { DepartmentId = Dept, Name = "New", IsArchived = false }, GroupAdmin);

			// An edit writes only the edited fields (never IsArchived, so an archive saved after the edit read the type stands); a new type is inserted.
			edited.Should().HaveCount(2);
			edited[0].Name.Should().Be("Old renamed");
			edited[0].IsArchived.Should().BeTrue("restore goes through SetTypeArchivedAsync");
			edited[1].IsArchived.Should().BeFalse("archive goes through SetTypeArchivedAsync");
			inserted.Should().ContainSingle().Which.Name.Should().Be("New");
			_types.Verify(t => t.UpdateAsync(It.IsAny<TimeOffType>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task An_edit_is_audited_with_what_it_wrote_not_a_later_writers_values()
		{
			_types.SetupSequence(t => t.GetForDepartmentAsync(Dept))
				.ReturnsAsync(new List<TimeOffType> { new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Current" } })
				.ReturnsAsync(new List<TimeOffType> { new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Another admin's name" } });
			_types.Setup(t => t.UpdateEditableAsync(It.IsAny<TimeOffType>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			var audits = new List<AuditEvent>();
			_events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback<AuditEvent>(audits.Add);

			var saved = await _service.SaveTypeAsync(new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Renamed" }, GroupAdmin);

			saved.Name.Should().Be("Another admin's name", "the refreshed row is what the caller sees");
			audits.Should().ContainSingle(a => a.Type == AuditLogTypes.TimeOffTypeChanged).Which.After.Should().Contain("Renamed").And.NotContain("Another admin");
		}

		[Test]
		public async Task A_saved_edit_whose_refresh_fails_is_still_audited_and_returned()
		{
			_types.SetupSequence(t => t.GetForDepartmentAsync(Dept))
				.ReturnsAsync(new List<TimeOffType> { new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Current" } })
				.ThrowsAsync(new TimeoutException("refresh"));
			_types.Setup(t => t.UpdateEditableAsync(It.IsAny<TimeOffType>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			var saved = await _service.SaveTypeAsync(new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Renamed" }, GroupAdmin);

			saved.Name.Should().Be("Renamed");
			_events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.TimeOffTypeChanged)), Times.Once);
		}

		[Test]
		public async Task Archiving_a_type_writes_only_its_archived_flag()
		{
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType> { new TimeOffType { TimeOffTypeId = 9, DepartmentId = Dept, Name = "Current" } });
			_types.Setup(t => t.SetArchivedAsync(Dept, 9, true, GroupAdmin, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			(await _service.SetTypeArchivedAsync(Dept, 9, true, GroupAdmin)).Should().BeTrue();

			_types.Verify(t => t.SetArchivedAsync(Dept, 9, true, GroupAdmin, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_types.Verify(t => t.UpdateAsync(It.IsAny<TimeOffType>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never, "a full-row write would reverse an edit saved meanwhile");
		}

		[Test]
		public async Task A_policy_and_its_blackouts_are_deleted_in_one_transaction()
		{
			_policies.Setup(p => p.DeleteForDepartmentAsync(Dept, 3, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("policy delete"));

			Func<Task> delete = () => _service.DeletePolicyAsync(Dept, 3, GroupAdmin);

			await delete.Should().ThrowAsync<TimeoutException>();
			_blackouts.Verify(b => b.DeleteForPolicyAsync(Dept, 3, It.IsAny<CancellationToken>()), Times.Once);
			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Once, "the blackout delete does not stand without the policy delete");
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Never);
		}

		[Test]
		public async Task A_failed_sent_to_chain_history_entry_keeps_the_request_on_the_chain()
		{
			_policy.ApprovalMode = (int)TimeOffApprovalModes.ApprovalChain;
			_chains.Setup(c => c.IsKindAvailableAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval)).ReturnsAsync(true);
			_chains.Setup(c => c.GetActiveChainAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval)).ReturnsAsync(new ApprovalChainDefinition { Chain = new ApprovalChain { ApprovalChainId = 1, DepartmentId = Dept } });
			_chains.Setup(c => c.SubmitAsync(It.IsAny<ApprovalSubmitInput>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ApprovalResult { Request = new ApprovalRequest { ApprovalRequestId = 900, DepartmentId = Dept } });
			_decisions.Setup(d => d.InsertAsync(It.Is<TimeOffDecision>(x => x.Outcome == (int)TimeOffDecisionOutcomes.SentToChain), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new TimeoutException("history"));

			var result = await _service.SubmitAsync(Submit(1, 10, 12));

			result.Success.Should().BeTrue(result.Refusal.ToString());
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.ApprovalChain, 900, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.Supervisors, It.IsAny<int?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_submission_that_failed_after_the_chain_took_it_is_linked_not_sent_to_supervisors()
		{
			_policy.ApprovalMode = (int)TimeOffApprovalModes.ApprovalChain;
			_chains.Setup(c => c.IsKindAvailableAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval)).ReturnsAsync(true);
			_chains.Setup(c => c.GetActiveChainAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval)).ReturnsAsync(new ApprovalChainDefinition { Chain = new ApprovalChain { ApprovalChainId = 1, DepartmentId = Dept } });
			_chains.Setup(c => c.SubmitAsync(It.IsAny<ApprovalSubmitInput>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("after commit"));
			_chains.Setup(c => c.GetSubjectStatusAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval, RequestId.ToString(), Member, true))
				.ReturnsAsync(new ApprovalSubjectStatus { History = new List<ApprovalRequest> { new ApprovalRequest { ApprovalRequestId = 901, DepartmentId = Dept, Status = (int)ApprovalRequestStatuses.Pending } } });
			_chains.Setup(c => c.HasAllStepsAsync(Dept, 901)).ReturnsAsync(true);

			(await _service.SubmitAsync(Submit(1, 10, 12))).Success.Should().BeTrue();

			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.ApprovalChain, 901, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.Supervisors, It.IsAny<int?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		private void ChainRoutes(Exception submitFailure, bool complete)
		{
			_policy.ApprovalMode = (int)TimeOffApprovalModes.ApprovalChain;
			_chains.Setup(c => c.IsKindAvailableAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval)).ReturnsAsync(true);
			_chains.Setup(c => c.GetActiveChainAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval)).ReturnsAsync(new ApprovalChainDefinition { Chain = new ApprovalChain { ApprovalChainId = 1, DepartmentId = Dept } });
			_chains.Setup(c => c.SubmitAsync(It.IsAny<ApprovalSubmitInput>(), It.IsAny<CancellationToken>())).ThrowsAsync(submitFailure);
			_chains.Setup(c => c.GetSubjectStatusAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval, RequestId.ToString(), Member, true))
				.ReturnsAsync(new ApprovalSubjectStatus { History = new List<ApprovalRequest> { new ApprovalRequest { ApprovalRequestId = 901, DepartmentId = Dept, Status = (int)ApprovalRequestStatuses.Pending } } });
			_chains.Setup(c => c.HasAllStepsAsync(Dept, 901)).ReturnsAsync(complete);
		}

		[Test]
		public async Task A_chain_request_a_failed_submission_left_without_all_its_steps_is_withdrawn_and_supervisors_decide()
		{
			ChainRoutes(new TimeoutException("second step insert"), complete: false);

			(await _service.SubmitAsync(Submit(1, 10, 12))).Success.Should().BeTrue();

			_chains.Verify(c => c.WithdrawAsync(Dept, 901, Member, true, It.IsAny<CancellationToken>()), Times.Once, "an approver without a step row is never told it is their turn");
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.ApprovalChain, It.IsAny<int?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.Supervisors, null, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task A_recovered_chain_request_whose_steps_cannot_be_checked_is_withdrawn_and_supervisors_decide()
		{
			ChainRoutes(new TimeoutException("after commit"), complete: true);
			_chains.Setup(c => c.HasAllStepsAsync(Dept, 901)).ThrowsAsync(new TimeoutException("step read"));

			(await _service.SubmitAsync(Submit(1, 10, 12))).Success.Should().BeTrue();

			_chains.Verify(c => c.WithdrawAsync(Dept, 901, Member, true, It.IsAny<CancellationToken>()), Times.Once);
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.Supervisors, null, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.ApprovalChain, It.IsAny<int?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_recovered_chain_request_that_can_be_neither_checked_nor_withdrawn_stays_linked()
		{
			ChainRoutes(new TimeoutException("after commit"), complete: true);
			_chains.Setup(c => c.HasAllStepsAsync(Dept, 901)).ThrowsAsync(new TimeoutException("step read"));
			_chains.Setup(c => c.WithdrawAsync(Dept, 901, Member, true, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException("withdraw"));

			(await _service.SubmitAsync(Submit(1, 10, 12))).Success.Should().BeTrue();

			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.ApprovalChain, 901, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once,
				"an active chain request nothing points at would decide nothing; linked, its decision applies");
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.Supervisors, It.IsAny<int?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_cancelled_chain_submission_still_links_what_the_chain_stored_before_the_cancellation_stands()
		{
			ChainRoutes(new OperationCanceledException("caller went away"), complete: true);

			Func<Task> submit = () => _service.SubmitAsync(Submit(1, 10, 12));

			await submit.Should().ThrowAsync<OperationCanceledException>();
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.ApprovalChain, 901, It.IsAny<DateTime>(), CancellationToken.None), Times.Once,
				"the linked decision path only reaches requests that carry the chain request's id");
		}

		[Test]
		public async Task A_cancelled_chain_submission_with_nothing_stored_goes_to_supervisors()
		{
			ChainRoutes(new OperationCanceledException("caller went away"), complete: true);
			_chains.Setup(c => c.GetSubjectStatusAsync(Dept, SignatureSubjectKinds.TimeOffRequestApproval, RequestId.ToString(), Member, true))
				.ReturnsAsync(new ApprovalSubjectStatus { History = new List<ApprovalRequest>() });

			Func<Task> submit = () => _service.SubmitAsync(Submit(1, 10, 12));

			await submit.Should().ThrowAsync<OperationCanceledException>();
			_requests.Verify(r => r.SetApprovalRoutingAsync(Dept, RequestId, (int)TimeOffApprovalModes.Supervisors, null, It.IsAny<DateTime>(), CancellationToken.None), Times.Once);
		}

		[Test]
		public async Task The_gdpr_export_view_reads_the_members_request_when_time_off_is_off()
		{
			Stored();
			_flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsTimeOff, Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(false);

			(await _service.GetRequestViewAsync(Dept, RequestId, Member)).Should().BeNull("the product hides time off while it is off");
			var export = await _service.GetMemberExportViewAsync(Dept, RequestId, Member);

			export.Should().NotBeNull();
			export.Request.TimeOffRequestId.Should().Be(RequestId);
			(await _service.GetMemberExportViewAsync(Dept, RequestId, Peer)).Should().BeNull("only the member's own requests are exported");
		}

		[Test]
		public async Task Deleting_a_file_sets_the_document_flag_from_the_files_left_in_one_update()
		{
			Stored();
			_files.Setup(f => f.GetForDepartmentAsync(Dept, 12)).ReturnsAsync(new TimeOffRequestFile { TimeOffRequestFileId = 12, DepartmentId = Dept, TimeOffRequestId = RequestId });
			_files.Setup(f => f.DeleteForDepartmentAsync(Dept, 12, It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_requests.Setup(r => r.LockPendingAsync(Dept, RequestId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			(await _service.DeleteFileAsync(Dept, 12, Member)).Should().BeTrue();

			_requests.Verify(r => r.RefreshHasDocumentAsync(Dept, RequestId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
			_requests.Verify(r => r.SetHasDocumentAsync(It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Once, "the row lock, the delete and the flag commit together");
		}

		[Test]
		public async Task A_file_is_not_deleted_once_an_approval_took_the_request()
		{
			// The approval committed between the read and the delete: the pending row lock finds it approved and its document stays.
			Stored();
			_files.Setup(f => f.GetForDepartmentAsync(Dept, 12)).ReturnsAsync(new TimeOffRequestFile { TimeOffRequestFileId = 12, DepartmentId = Dept, TimeOffRequestId = RequestId });
			_requests.Setup(r => r.LockPendingAsync(Dept, RequestId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

			(await _service.DeleteFileAsync(Dept, 12, Member)).Should().BeFalse();

			_files.Verify(f => f.DeleteForDepartmentAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task An_approval_finds_the_document_under_its_state_move_not_from_the_flag_it_read()
		{
			// The flag said a document was attached, but it was removed before the approval's state move: the approval does not stand.
			var request = Stored(chain: true);
			request.HasDocument = true;
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 1, DepartmentId = Dept, Name = "Family", RequiresApproval = true, RequiresDocumentation = true }
			});
			_files.Setup(f => f.HasCompletedFileAsync(Dept, RequestId, It.IsAny<CancellationToken>())).ReturnsAsync(false);

			Func<Task> apply = () => _service.OnChainApprovedAsync(Approval(ApprovalRequestStatuses.Approved), Holder);

			await apply.Should().ThrowAsync<InvalidOperationException>().WithMessage("*document*");
			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Approved, (int)TimeOffRequestStates.Pending, Holder, It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Once, "moved back to pending in the same transaction");
			_slots.Verify(s => s.TryClaimAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
			VerifyNoLeave();
		}

		[Test]
		public async Task An_approval_with_a_completed_document_stands()
		{
			var request = Stored(chain: true);
			request.HasDocument = true;
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 1, DepartmentId = Dept, Name = "Family", RequiresApproval = true, RequiresDocumentation = true }
			});
			_files.Setup(f => f.HasCompletedFileAsync(Dept, RequestId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

			await _service.OnChainApprovedAsync(Approval(ApprovalRequestStatuses.Approved), Holder);

			VerifyLeaveWritten(pausesTraining: false);
		}

		[Test]
		public async Task A_failed_approval_history_entry_rolls_the_approval_back_and_the_request_waits_for_an_approver()
		{
			_decisions.Setup(d => d.InsertAsync(It.Is<TimeOffDecision>(x => x.Outcome == (int)TimeOffDecisionOutcomes.AutoApproved), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new TimeoutException("history"));

			var result = await _service.SubmitAsync(Submit(2, 3, 4));

			result.Success.Should().BeTrue();
			result.Request.State.Should().Be((int)TimeOffRequestStates.Pending, "an approval never stands without its history entry");
			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Once);
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Never);
		}

		[Test]
		public async Task An_approval_that_committed_before_a_later_failure_stands_and_is_not_sent_to_approvers()
		{
			// The commit itself reported a failure, but the stored request is approved: it is not handed to approvers as pending.
			_unitOfWork.Setup(u => u.CommitChanges()).Throws(new TimeoutException("commit acknowledgement lost"));
			_requests.Setup(r => r.GetForDepartmentAsync(Dept, RequestId)).ReturnsAsync(new TimeOffRequest
			{
				TimeOffRequestId = RequestId, DepartmentId = Dept, UserId = Member, TimeOffTypeId = 2, State = (int)TimeOffRequestStates.Approved
			});

			var result = await _service.SubmitAsync(Submit(2, 3, 4));

			result.Success.Should().BeTrue();
			result.Request.State.Should().Be((int)TimeOffRequestStates.Approved);
			_departments.Verify(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept), Times.Never, "no approver is told about an approved request");
			_requests.Verify(r => r.SetApprovalRoutingAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		private static ShiftDaySchedule Rostered(int shiftDayId, DateTime localDay, string startTime, int hours, string userId = Member)
		{
			var shift = new Shift { ShiftId = 1, DepartmentId = Dept, Name = "Shift", StartTime = startTime, Hours = hours };
			return new ShiftDaySchedule
			{
				Day = new ShiftDay { ShiftDayId = shiftDayId, ShiftId = 1, Day = localDay.Date, Shift = shift },
				Shift = shift,
				Roster = new List<ShiftDayRosterEntry> { new ShiftDayRosterEntry { UserId = userId } }
			};
		}

		[Test]
		public async Task A_per_shift_day_limit_claims_a_long_shift_that_began_days_before_the_request()
		{
			// A 96-hour shift from two days before the request's first day still overlaps it: its place is claimed.
			Stored();
			_policy.MaxOffPerShiftDay = 1;
			_shifts.Setup(s => s.GetShiftDaySchedulesOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<ShiftDaySchedule> { Rostered(77, Today.AddDays(8), "08:00", 96) });

			(await _service.DecideAsync(new TimeOffDecideInput { DepartmentId = Dept, TimeOffRequestId = RequestId, ActingUserId = GroupAdmin, Approve = true })).Success.Should().BeTrue();

			_shifts.Verify(s => s.GetShiftDaySchedulesForDateRangeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>()), Times.Never);
			_slots.Verify(s => s.TryClaimAsync(Dept, RequestId, TimeOffRules.ShiftDayScope(77, null), Today.AddDays(8), 1, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Ending_early_releases_a_claimed_shift_day_the_member_traded_away_and_keeps_one_still_covered()
		{
			// Approved with places on shift days 77 and 78; 77 was traded away since (no longer on the roster), 78 is running now.
			Stored(state: (int)TimeOffRequestStates.Approved, startsInDays: -1);
			_policy.MaxOffPerShiftDay = 1;
			_slots.Setup(s => s.GetForRequestAsync(Dept, RequestId)).ReturnsAsync(new List<TimeOffSlotClaim>
			{
				new TimeOffSlotClaim { DepartmentId = Dept, TimeOffRequestId = RequestId, ScopeKey = TimeOffRules.ShiftDayScope(77, null), SlotDate = Today.AddDays(-1) },
				new TimeOffSlotClaim { DepartmentId = Dept, TimeOffRequestId = RequestId, ScopeKey = TimeOffRules.ShiftDayScope(78, null), SlotDate = Today.AddDays(-1) },
				new TimeOffSlotClaim { DepartmentId = Dept, TimeOffRequestId = RequestId, ScopeKey = TimeOffRules.DayScope(null), SlotDate = Today.AddDays(-1) }
			});
			_shifts.Setup(s => s.GetShiftDaySchedulesOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(new List<ShiftDaySchedule> { Rostered(78, Today.AddDays(-1), "08:00", 24) });
			_requests.Setup(r => r.SetApprovedEndAsync(Dept, RequestId, It.IsAny<DateTime>(), It.IsAny<decimal>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);

			(await _service.EndEarlyAsync(Dept, RequestId, Member)).Success.Should().BeTrue();

			_slots.Verify(s => s.ReleaseShiftDaysAsync(Dept, RequestId, It.Is<IReadOnlyCollection<int>>(ids => ids.Count == 1 && ids.Contains(77)), It.IsAny<CancellationToken>()), Times.Once);
		}

		// SM3 relief (Kelly) days as time off: a system grant the relief ledger owns.
		[Test]
		public async Task A_relief_grant_is_an_approved_relief_request_that_owns_the_leave_period_with_no_slots_or_notice()
		{
			var starts = Today.AddDays(3).AddHours(12);
			var leave = await _service.GrantReliefAsync(Dept, Member, 2, starts, starts.AddHours(24), "rotation-admin");

			leave.Should().NotBeNull();
			_requests.Verify(r => r.InsertAsync(It.Is<TimeOffRequest>(x => x.Source == (int)TimeOffRequestSources.Relief && x.State == (int)TimeOffRequestStates.Approved
				&& x.TimeOffTypeId == 2 && x.UserId == Member && x.Hours == 24m && x.IsRelief), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
			VerifyLeaveWritten(pausesTraining: true);
			_decisions.Verify(d => d.InsertAsync(It.Is<TimeOffDecision>(x => x.Outcome == (int)TimeOffDecisionOutcomes.GrantedByRelief), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
			_slots.Verify(s => s.TryClaimAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
			_events.Verify(e => e.SendMessage(It.IsAny<AuditEvent>()), Times.Never, "the rotation's own audit covers the grant");
		}

		[Test]
		public async Task A_relief_grant_for_a_member_who_is_not_current_rolls_back_and_one_is_refused_when_time_off_is_off_or_the_type_is_archived()
		{
			var starts = Today.AddDays(3).AddHours(12);
			_leave.Setup(l => l.SyncTimeOffAsync(Dept, RequestId, Member, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((MemberLeavePeriod)null);
			(await _service.GrantReliefAsync(Dept, Member, 2, starts, starts.AddHours(24), "rotation-admin")).Should().BeNull();
			_requests.Verify(r => r.DeleteAsync(It.Is<TimeOffRequest>(x => x.TimeOffRequestId == RequestId), It.IsAny<CancellationToken>()), Times.Once);
			_decisions.Verify(d => d.InsertAsync(It.IsAny<TimeOffDecision>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);

			_requests.Invocations.Clear();
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 2, DepartmentId = Dept, Name = "Kelly", IsArchived = true }
			});
			(await _service.GrantReliefAsync(Dept, Member, 2, starts, starts.AddHours(24), "rotation-admin")).Should().BeNull();
			(await _service.GrantReliefAsync(Dept, Member, 99, starts, starts.AddHours(24), "rotation-admin")).Should().BeNull();
			_flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsTimeOff, Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(false);
			(await _service.GrantReliefAsync(Dept, Member, 1, starts, starts.AddHours(24), "rotation-admin")).Should().BeNull();
			_requests.Verify(r => r.InsertAsync(It.IsAny<TimeOffRequest>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task Revoking_a_relief_grant_cancels_it_and_removes_the_leave_but_never_touches_a_member_request()
		{
			var request = Stored(state: (int)TimeOffRequestStates.Approved);
			request.Source = (int)TimeOffRequestSources.Relief;

			(await _service.RevokeReliefAsync(Dept, RequestId, "rotation-admin")).Should().BeTrue();
			_requests.Verify(r => r.TryMoveStateAsync(Dept, RequestId, (int)TimeOffRequestStates.Approved, (int)TimeOffRequestStates.Cancelled, "rotation-admin", It.IsAny<DateTime>(),
				It.IsAny<CancellationToken>()), Times.Once);
			_leave.Verify(l => l.RemoveTimeOffAsync(Dept, RequestId, "rotation-admin", It.IsAny<CancellationToken>()), Times.Once);

			_leave.Invocations.Clear();
			request.Source = (int)TimeOffRequestSources.Member;
			(await _service.RevokeReliefAsync(Dept, RequestId, "rotation-admin")).Should().BeFalse();
			_leave.Verify(l => l.RemoveTimeOffAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Time_off_actions_refuse_a_relief_request_which_changes_only_through_the_rotation()
		{
			var request = Stored(state: (int)TimeOffRequestStates.Approved, startsInDays: -1);
			request.Source = (int)TimeOffRequestSources.Relief;

			(await _service.CancelAsync(Dept, RequestId, Member, null)).Refusal.Should().Be(TimeOffRefusals.NotAllowed);
			(await _service.CancelAsync(Dept, RequestId, Holder, null)).Refusal.Should().Be(TimeOffRefusals.NotAllowed);
			(await _service.EndEarlyAsync(Dept, RequestId, Member)).Refusal.Should().Be(TimeOffRefusals.NotAllowed);
			(await _service.AttachFileAsync(Dept, RequestId, Member, "note.pdf", "application/pdf", new byte[] { 1 })).Success.Should().BeFalse();
			_leave.Verify(l => l.RemoveTimeOffAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
			_requests.Verify(r => r.TryMoveStateAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		private static ApprovalRequest Approval(ApprovalRequestStatuses status) => new ApprovalRequest
		{
			ApprovalRequestId = 900, DepartmentId = Dept, SubjectKind = (int)SignatureSubjectKinds.TimeOffRequestApproval, SubjectId = RequestId.ToString(),
			Status = (int)status, DecidedByUserId = Holder, RejectReason = status == ApprovalRequestStatuses.Rejected ? "No" : null
		};
	}
}
