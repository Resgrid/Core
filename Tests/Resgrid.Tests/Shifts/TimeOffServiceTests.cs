using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 time off through TimeOffService (D45): approved time off writes the shared leave record (training pauses only for whole
	/// days of a pausing type), a full slot sends the request back to pending, a chain-routed request is decided only by the chain or an
	/// Approve Time Off holder (audited, the chain request withdrawn), self-approval is refused, and cancelling removes the leave and slots.
	/// </summary>
	[TestFixture]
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
			// View Users: everyone may view everyone unless a test narrows it.
			_authorization.Setup(a => a.GetViewablePersonIdsAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), Dept))
				.ReturnsAsync((string viewer, IEnumerable<string> targets, int d) => new HashSet<string>(targets));
			var flags = new Mock<IFeatureToggleService>();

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
				new Mock<ITimeOffRequestFilesRepository>().Object, _slots.Object, _departments.Object, _groups.Object, _roles.Object, _permissions.Object,
				new Mock<IShiftsService>().Object, _leave.Object, new Mock<IUserStateService>().Object, flags.Object, new Mock<IApprovalGateService>().Object,
				new Lazy<IApprovalChainService>(() => _chains.Object), new Lazy<IProtectedWriteService>(() => _protectedWrite.Object),
				new Lazy<IProtectedReadService>(() => new Mock<IProtectedReadService>().Object), new Mock<IProtectedGrantContext>().Object,
				new Lazy<ICommunicationService>(() => new Mock<ICommunicationService>().Object), new Mock<IDepartmentSettingsService>().Object,
				new Mock<IUserProfileService>().Object, _events.Object, new Lazy<IAuthorizationService>(() => _authorization.Object));
		}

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
	}
}
