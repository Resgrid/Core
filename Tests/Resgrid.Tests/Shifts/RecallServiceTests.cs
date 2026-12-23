using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM5 emergency recall, deployment poll and deployment holds (<see cref="RecallService"/>): who a recall pages (active, off duty,
	/// group and roles, not on leave, not held), that an emergency recall ignores quiet hours and caps while a poll honours them, answers that
	/// change while open and are refused once closed, the close at the close time, an exact headcount with 500 members answering at once, the
	/// deployment hold sync (create, extend, release, backfill, cancel on return) and the Start Recall permission.
	/// </summary>
	[TestFixture]
	public class RecallServiceTests
	{
		private const int Dept = 9;
		private const string Admin = "admin";
		private const string Owner = "owner";
		private const string Plain = "plain";
		private const int Station1 = 100;
		private const int Station1Engine = 101;
		private const int Station2 = 200;
		private const int Medic = 5;
		private const int Driver = 6;

		private Mock<IRecallsRepository> _recallRows;
		private FakeRecallResponses _responses;
		private Mock<IShiftDeploymentHoldsRepository> _holdRows;
		private Mock<IStaffingVacanciesRepository> _vacancyRows;
		private Mock<IShiftOutreachService> _outreach;
		private Mock<IVacancyService> _vacancies;
		private Mock<IRosterService> _roster;
		private Mock<IMemberLeaveService> _leave;
		private Mock<IDeploymentService> _deployments;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IPermissionsService> _permissions;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IEventAggregator> _events;
		private Mock<IDepartmentAbuseLimiter> _limiter;
		private Mock<ICallsService> _calls;
		private RecallService _service;
		private Mock<IUnitOfWork> _unitOfWork;

		private List<Recall> _recalls;
		private List<ShiftDeploymentHold> _holds;
		private List<MemberLeavePeriod> _leavePeriods;
		private List<RosterSegment> _onDuty;
		private List<RosterSegment> _segments;
		private List<Deployment> _deploymentStore;
		private List<StaffingVacancy> _existingVacancies;
		private ConcurrentBag<OutreachRequest> _sent;
		private ConcurrentBag<object> _raised;
		private List<AutomaticVacancyRequest> _opened;
		private List<string> _cancelledSources;
		private HashSet<string> _active;
		private Dictionary<string, int> _groupOf;
		private Dictionary<string, List<PersonnelRole>> _rolesOf;
		private Dictionary<string, DepartmentMember> _members;
		private OutreachBudget _budget;
		private VacancyDeliveryPolicy _policy;
		private Permission _startPermission;
		private bool _flagOn;
		private bool _rosterFails;
		private int _nextRecallId;
		private int _nextHoldId;
		private int _nextPeriodId;

		[SetUp]
		public void SetUp()
		{
			_recalls = new List<Recall>();
			_holds = new List<ShiftDeploymentHold>();
			_leavePeriods = new List<MemberLeavePeriod>();
			_onDuty = new List<RosterSegment>();
			_segments = new List<RosterSegment>();
			_deploymentStore = new List<Deployment>();
			_existingVacancies = new List<StaffingVacancy>();
			_sent = new ConcurrentBag<OutreachRequest>();
			_raised = new ConcurrentBag<object>();
			_opened = new List<AutomaticVacancyRequest>();
			_cancelledSources = new List<string>();
			_active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Admin, Plain, "a1", "a2", "b1", "c1" };
			_groupOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["a1"] = Station1, ["a2"] = Station1Engine, ["b1"] = Station2, ["c1"] = Station2 };
			_rolesOf = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase)
			{
				["a1"] = new List<PersonnelRole> { Role(Medic) },
				["b1"] = new List<PersonnelRole> { Role(Driver) },
				["c1"] = new List<PersonnelRole> { Role(Medic), Role(Driver) }
			};
			_members = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
			foreach (var user in _active)
				_members[user] = new DepartmentMember { DepartmentId = Dept, UserId = user, IsAdmin = user == Admin };
			_policy = new VacancyDeliveryPolicy { AllowSms = true, AllowVoice = true };
			_budget = new OutreachBudget { Policy = _policy, QuietNow = false };
			_startPermission = null;
			_flagOn = true;
			_rosterFails = false;
			_nextRecallId = 0;
			_nextHoldId = 0;
			_nextPeriodId = 0;

			_recallRows = new Mock<IRecallsRepository>();
			_unitOfWork = new Mock<IUnitOfWork>();
			_responses = new FakeRecallResponses(id => _recalls.FirstOrDefault(r => r.RecallId == id));
			_holdRows = new Mock<IShiftDeploymentHoldsRepository>();
			_vacancyRows = new Mock<IStaffingVacanciesRepository>();
			_outreach = new Mock<IShiftOutreachService>();
			_vacancies = new Mock<IVacancyService>();
			_roster = new Mock<IRosterService>();
			_leave = new Mock<IMemberLeaveService>();
			_deployments = new Mock<IDeploymentService>();
			_departments = new Mock<IDepartmentsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_permissions = new Mock<IPermissionsService>();
			_flags = new Mock<IFeatureToggleService>();
			_settings = new Mock<IDepartmentSettingsService>();
			_events = new Mock<IEventAggregator>();
			_calls = new Mock<ICallsService>();
			_limiter = new Mock<IDepartmentAbuseLimiter>();
			_limiter.Setup(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_limiter.Setup(l => l.TryAcquireEmergencyRecallAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			_recallRows.Setup(r => r.InsertAsync(It.IsAny<Recall>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((Recall r, CancellationToken c, bool f) => { r.RecallId = ++_nextRecallId; _recalls.Add(r); return r; });
			_recallRows.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>()))
				.ReturnsAsync((int d, int id) => _recalls.FirstOrDefault(r => r.RecallId == id));
			_recallRows.Setup(r => r.GetOpenAsync(Dept)).ReturnsAsync(() => _recalls.Where(r => r.IsOpen).ToList());
			_recallRows.Setup(r => r.GetOpenClosingBeforeAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((DateTime now, CancellationToken c) => _recalls.Where(r => r.IsOpen && r.ClosesOn.HasValue && r.ClosesOn.Value <= now).ToList());
			_recallRows.Setup(r => r.TryCloseAsync(Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, int id, string actor, DateTime now, CancellationToken c) =>
				{
					var recall = _recalls.FirstOrDefault(r => r.RecallId == id);
					if (recall == null || !recall.IsOpen)
						return false;
					recall.Status = (int)RecallStatuses.Closed;
					recall.ClosedOn = now;
					recall.ClosedByUserId = actor;
					return true;
				});

			_holdRows.Setup(h => h.GetForDepartmentAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync((int d, bool activeOnly) => _holds.Where(h => !activeOnly || !h.ReleasedOn.HasValue).ToList());
			_holdRows.Setup(h => h.GetDepartmentsToSyncAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<int> { Dept });
			_holdRows.Setup(h => h.InsertAsync(It.IsAny<ShiftDeploymentHold>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftDeploymentHold h, CancellationToken c, bool f) => { h.ShiftDeploymentHoldId = ++_nextHoldId; _holds.Add(h); return h; });
			_holdRows.Setup(h => h.UpdateAsync(It.IsAny<ShiftDeploymentHold>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftDeploymentHold h, CancellationToken c, bool f) => h);

			_vacancyRows.Setup(v => v.GetForDepartmentAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>()))
				.ReturnsAsync(() => _existingVacancies.ToList());

			_outreach.Setup(o => o.GetBudgetAsync(Dept, It.IsAny<DateTime>())).ReturnsAsync(() => _budget);
			_outreach.Setup(o => o.SendAsync(It.IsAny<OutreachRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((OutreachRequest request, CancellationToken c) =>
				{
					_sent.Add(request);
					return new OutreachResult
					{
						ChannelsDelivered = request.Channels,
						Sms = (request.Channels & (int)OutreachChannels.Sms) != 0 ? 1 : 0,
						VoiceCalls = (request.Channels & (int)OutreachChannels.Voice) != 0 ? 1 : 0
					};
				});

			_vacancies.Setup(v => v.OpenAutomaticAsync(It.IsAny<AutomaticVacancyRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((AutomaticVacancyRequest request, CancellationToken c) =>
				{
					_opened.Add(request);
					return new StaffingVacancy { DepartmentId = Dept, DedupeKey = request.DedupeKey };
				});
			_vacancies.Setup(v => v.CancelForSourceAsync(Dept, VacancySources.Deployment, It.IsAny<string>(), VacancyReasonCodes.MemberReturned, It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, VacancySources s, string id, VacancyReasonCodes reason, CancellationToken c) => { _cancelledSources.Add(id); return 1; });

			_roster.Setup(r => r.GetOnDutyAtAsync(Dept, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => _rosterFails ? throw new InvalidOperationException("roster down") : _onDuty.ToList());
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new RosterWindow { DepartmentId = Dept, Segments = _segments.ToList() });

			_leave.Setup(l => l.GetOffDutyOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(() => _leavePeriods.ToList());
			_leave.Setup(l => l.SyncDeploymentAsync(Dept, It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, int? id, string user, DateTime start, DateTime end, string actor, CancellationToken c) =>
				{
					var period = id.HasValue ? _leavePeriods.FirstOrDefault(p => p.MemberLeavePeriodId == id.Value) : null;
					if (period == null)
					{
						period = new MemberLeavePeriod { MemberLeavePeriodId = ++_nextPeriodId, DepartmentId = d, UserId = user, Source = (int)MemberLeaveSources.Deployment, OffDuty = true, PausesTraining = false };
						_leavePeriods.Add(period);
					}
					period.StartsOn = start;
					period.EndsOn = end;
					return period;
				});
			_leave.Setup(l => l.RemoveDeploymentAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, int id, CancellationToken c) => _leavePeriods.RemoveAll(p => p.MemberLeavePeriodId == id) > 0);

			_deployments.Setup(d => d.GetDeploymentByIdAsync(It.IsAny<string>(), Dept))
				.ReturnsAsync((string id, int d) => _deploymentStore.FirstOrDefault(x => x.DeploymentId == id));
			_deployments.Setup(d => d.GetDeploymentsForDepartmentAsync(Dept, It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync(() => _deploymentStore.Where(x => x.IsOpen).ToList());
			_deployments.Setup(d => d.GetDeploymentsByIdsAsync(Dept, It.IsAny<IEnumerable<string>>()))
				.ReturnsAsync((int d, IEnumerable<string> ids) => _deploymentStore.Where(x => ids.Contains(x.DeploymentId)).ToList());

			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(() => new HashSet<string>(_active, StringComparer.OrdinalIgnoreCase));
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, false))
				.ReturnsAsync((string user, int d, bool b) => user != null && _members.TryGetValue(user, out var m) ? m : null);
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false))
				.ReturnsAsync(() => new Department { DepartmentId = Dept, ManagingUserId = Owner, Members = _members.Values.ToList() });

			_groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = Station1, DepartmentId = Dept, Name = "Station 1" },
				new DepartmentGroup { DepartmentGroupId = Station1Engine, DepartmentId = Dept, Name = "Engine 1", ParentDepartmentGroupId = Station1 },
				new DepartmentGroup { DepartmentGroupId = Station2, DepartmentId = Dept, Name = "Station 2" }
			});
			_groups.Setup(g => g.GetGroupByIdAsync(It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((int id, bool b) => id == Station1 || id == Station1Engine || id == Station2 ? new DepartmentGroup { DepartmentGroupId = id, DepartmentId = Dept, Name = "G" + id } : null);
			_groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(() => new Dictionary<string, int>(_groupOf));
			_groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember>());

			_roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(() => _rolesOf.ToDictionary(p => p.Key, p => p.Value));
			_roles.Setup(r => r.GetRolesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonnelRole> { Role(Medic), Role(Driver) });
			_roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept))
				.ReturnsAsync((string user, int d) => _rolesOf.TryGetValue(user, out var list) ? list : new List<PersonnelRole>());

			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.StartRecall)).ReturnsAsync(() => _startPermission);
			_flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsRecall, Dept, true, It.IsAny<IDictionary<string, string>>())).ReturnsAsync(() => _flagOn);
			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings());
			_settings.Setup(s => s.GetVacancyDeliveryPolicyAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => _policy);
			_events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback((AuditEvent e) => _raised.Add(e));
			_events.Setup(e => e.SendMessage(It.IsAny<VacancyWorkflowEvent>())).Callback((VacancyWorkflowEvent e) => _raised.Add(e));

			_service = new RecallService(_recallRows.Object, _responses, _holdRows.Object, _vacancyRows.Object,
				new Lazy<IShiftOutreachService>(() => _outreach.Object), new Lazy<IVacancyService>(() => _vacancies.Object), new Lazy<IRosterService>(() => _roster.Object),
				_leave.Object, _deployments.Object, _departments.Object, _groups.Object, _roles.Object, _permissions.Object, _flags.Object, _settings.Object,
				Mock.Of<IUserProfileService>(), new Lazy<ICommunicationService>(() => Mock.Of<ICommunicationService>()), _events.Object, _limiter.Object, new Lazy<ICallsService>(() => _calls.Object), _unitOfWork.Object);
		}

		private static PersonnelRole Role(int id) => new PersonnelRole { PersonnelRoleId = id, DepartmentId = Dept, Name = "R" + id };

		private static RecallActor Actor(string userId = Admin) => new RecallActor { UserId = userId, IpAddress = "127.0.0.1", UserAgent = "tests" };

		private static StartRecallRequest Request(Action<StartRecallRequest> change = null)
		{
			var request = new StartRecallRequest { DepartmentId = Dept, Message = "Structure fire, all hands", ReportTo = "Station 1", Channels = (int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Voice) };
			change?.Invoke(request);
			return request;
		}

		private static RosterSegment OnDuty(string userId) => new RosterSegment
		{
			DepartmentId = Dept, UserId = userId, StartsOnUtc = DateTime.UtcNow.AddHours(-2), EndsOnUtc = DateTime.UtcNow.AddHours(6),
			Source = RosterSegmentSources.Standing, State = RosterSegmentStates.Confirmed
		};

		private List<string> SentTo() => _sent.Select(s => s.UserId).OrderBy(u => u, StringComparer.Ordinal).ToList();

		// ---------------------------------------------------------------- abuse caps

		[Test]
		public async Task ordinary_message_use_never_blocks_an_emergency_recall()
		{
			_limiter.Setup(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

			(await _service.StartRecallAsync(Request(), Actor())).Success.Should().BeTrue();

			_limiter.Verify(l => l.TryAcquireEmergencyRecallAsync(Dept, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task an_emergency_recall_past_its_own_cap_is_refused_and_pages_nobody()
		{
			_limiter.Setup(l => l.TryAcquireEmergencyRecallAsync(Dept, It.IsAny<CancellationToken>())).ReturnsAsync(false);

			(await _service.StartRecallAsync(Request(), Actor())).Error.Should().Be(RecallErrors.TooMany);

			_responses.All.Should().BeEmpty();
			SentTo().Should().BeEmpty();
		}

		[Test]
		public async Task a_refused_start_uses_nothing_of_the_cap()
		{
			(await _service.StartRecallAsync(Request(r => r.Message = ""), Actor())).Error.Should().Be(RecallErrors.InvalidMessage);

			_limiter.Verify(l => l.TryAcquireEmergencyRecallAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[TestCase(Dept, 77)]
		[TestCase(Dept + 1, null)]
		public async Task a_call_of_another_department_is_left_off_the_recall(int callDepartment, int? stored)
		{
			_calls.Setup(c => c.GetCallByIdAsync(77, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 77, DepartmentId = callDepartment });

			var outcome = await _service.StartRecallAsync(Request(r => r.CallId = 77), Actor());

			outcome.Success.Should().BeTrue();
			outcome.Recall.CallId.Should().Be(stored);
		}

		// ---------------------------------------------------------------- recipients

		[Test]
		public async Task an_emergency_recall_pages_every_active_member_who_is_off_duty_now()
		{
			_onDuty.Add(OnDuty("a1"));

			var outcome = await _service.StartRecallAsync(Request(), Actor());

			outcome.Success.Should().BeTrue();
			outcome.Recipients.Should().Be(5);
			SentTo().Should().Equal("a2", Admin, "b1", "c1", Plain);
			_responses.All.Should().HaveCount(5);
			_responses.All.Select(r => r.Token).Should().OnlyHaveUniqueItems().And.OnlyContain(t => t.Length == RecallResponse.TokenLength && t == t.ToLowerInvariant());
		}

		[Test]
		public async Task including_on_duty_members_pages_them_too()
		{
			_onDuty.Add(OnDuty("a1"));

			var outcome = await _service.StartRecallAsync(Request(r => r.IncludeOnDuty = true), Actor());

			outcome.Recipients.Should().Be(6);
			SentTo().Should().Contain("a1");
		}

		[Test]
		public async Task a_roster_failure_never_narrows_an_emergency_recall()
		{
			_onDuty.Add(OnDuty("a1"));
			_rosterFails = true;

			var outcome = await _service.StartRecallAsync(Request(), Actor());

			outcome.Recipients.Should().Be(6);
		}

		[Test]
		public async Task members_on_off_duty_leave_or_held_by_a_deployment_are_not_paged()
		{
			var now = DateTime.UtcNow;
			_leavePeriods.Add(new MemberLeavePeriod { DepartmentId = Dept, UserId = "a2", StartsOn = now.AddDays(-1), EndsOn = now.AddDays(1), OffDuty = true });
			_leavePeriods.Add(new MemberLeavePeriod { DepartmentId = Dept, UserId = "c1", StartsOn = now.AddDays(-1), EndsOn = now.AddDays(1), OffDuty = false });
			_holds.Add(new ShiftDeploymentHold { ShiftDeploymentHoldId = 1, DepartmentId = Dept, UserId = "b1", StartsOnUtc = now.AddDays(-2), DeploymentId = "d1" });
			_holds.Add(new ShiftDeploymentHold { ShiftDeploymentHoldId = 2, DepartmentId = Dept, UserId = Plain, StartsOnUtc = now.AddDays(-5), EndsOnUtc = now.AddDays(-1), DeploymentId = "d0" });

			await _service.StartRecallAsync(Request(), Actor());

			SentTo().Should().Equal("a1", Admin, "c1", Plain);
		}

		[Test]
		public async Task a_group_recall_pages_the_group_and_its_subgroups_only()
		{
			await _service.StartRecallAsync(Request(r => r.DepartmentGroupId = Station1), Actor());

			SentTo().Should().Equal("a1", "a2");
			_sent.Should().OnlyContain(s => s.GroupName == "G" + Station1);
		}

		[Test]
		public async Task a_role_recall_pages_members_holding_any_chosen_role()
		{
			await _service.StartRecallAsync(Request(r => r.RoleIds = new List<int> { Medic }), Actor());
			SentTo().Should().Equal("a1", "c1");

			_sent.Clear();
			await _service.StartRecallAsync(Request(r => { r.RoleIds = new List<int> { Driver }; r.DepartmentGroupId = Station2; }), Actor());
			SentTo().Should().Equal("b1", "c1");
		}

		[Test]
		public async Task inactive_members_are_never_paged_and_nobody_left_refuses()
		{
			_active.Remove("c1");
			(await _service.CountRecipientsAsync(Request(r => r.RoleIds = new List<int> { Medic, Driver }), RecallKinds.Emergency, DateTime.UtcNow)).Should().Be(2);

			_active.Clear();
			var outcome = await _service.StartRecallAsync(Request(), Actor());
			outcome.Error.Should().Be(RecallErrors.NoRecipients);
			_recalls.Should().BeEmpty();
		}

		[Test]
		public async Task invalid_requests_are_refused_before_anything_is_written()
		{
			(await _service.StartRecallAsync(Request(r => r.Message = " "), Actor())).Error.Should().Be(RecallErrors.InvalidMessage);
			(await _service.StartRecallAsync(Request(r => r.Message = new string('x', Recall.MaxMessageLength + 1)), Actor())).Error.Should().Be(RecallErrors.InvalidMessage);
			(await _service.StartRecallAsync(Request(r => r.ReportTo = new string('x', Recall.MaxReportToLength + 1)), Actor())).Error.Should().Be(RecallErrors.InvalidReportTo);
			(await _service.StartRecallAsync(Request(r => r.DepartmentGroupId = 999), Actor())).Error.Should().Be(RecallErrors.InvalidGroup);
			(await _service.StartRecallAsync(Request(r => r.RoleIds = new List<int> { 77 }), Actor())).Error.Should().Be(RecallErrors.InvalidRoles);
			(await _service.StartRecallAsync(Request(r => r.NeededCount = 0), Actor())).Error.Should().Be(RecallErrors.InvalidNeeded);
			(await _service.StartRecallAsync(Request(r => r.ClosesInMinutes = RecallLimits.MaxClosesInMinutes + 1), Actor())).Error.Should().Be(RecallErrors.InvalidCloses);
			_recalls.Should().BeEmpty();
			_sent.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- channels

		[Test]
		public async Task an_emergency_recall_ignores_quiet_hours_and_used_up_caps()
		{
			_budget = new OutreachBudget { Policy = _policy, QuietNow = true, MonthlySmsUsed = _policy.MonthlySmsCap, MonthlyVoiceUsed = _policy.MonthlyVoiceCap };

			await _service.StartRecallAsync(Request(), Actor());

			_sent.Should().HaveCount(6);
			_sent.Should().OnlyContain(s => s.Kind == OutreachKinds.EmergencyRecall && s.Critical &&
			                                s.Channels == (int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Voice));
			var recall = _recalls.Single();
			recall.SmsSent.Should().Be(6, "an emergency recall's SMS still count toward the month");
			recall.VoiceCalls.Should().Be(6);
		}

		[Test]
		public async Task a_deployment_poll_honours_quiet_hours_and_caps()
		{
			_deploymentStore.Add(new Deployment { DeploymentId = "dep", DepartmentId = Dept, Name = "Wildfire strike team", Status = (int)DeploymentStatuses.Active });
			_budget = new OutreachBudget { Policy = _policy, QuietNow = true };

			var outcome = await _service.StartDeploymentPollAsync(Request(r => { r.DeploymentId = "dep"; r.Message = null; }), Actor());

			outcome.Success.Should().BeTrue();
			_recalls.Single().Message.Should().Be("Wildfire strike team");
			_sent.Should().OnlyContain(s => s.Kind == OutreachKinds.DeploymentPoll && !s.Critical && s.Channels == (int)OutreachChannels.Push);

			_sent.Clear();
			_budget = new OutreachBudget { Policy = _policy, QuietNow = false, MonthlySmsUsed = _policy.MonthlySmsCap };
			await _service.StartDeploymentPollAsync(Request(r => r.DeploymentId = "dep"), Actor());
			_sent.Should().OnlyContain(s => s.Channels == (int)(OutreachChannels.Push | OutreachChannels.Voice));
		}

		[Test]
		public void channel_rules_per_kind()
		{
			var all = (int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Voice | OutreachChannels.Email);
			var noVoice = new VacancyDeliveryPolicy { AllowSms = true, AllowVoice = false };

			RecallRules.ChannelsFor(RecallKinds.Emergency, all, noVoice, true, 0, 0).Should().Be((int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Email));
			RecallRules.ChannelsFor(RecallKinds.DeploymentPoll, all, noVoice, true, 10, 10).Should().Be((int)(OutreachChannels.Push | OutreachChannels.Email));
			RecallRules.ChannelsFor(RecallKinds.DeploymentPoll, all, noVoice, false, 0, null).Should().Be((int)(OutreachChannels.Push | OutreachChannels.Email));
			RecallRules.ChannelsFor(RecallKinds.DeploymentPoll, all, noVoice, false, null, null).Should().Be((int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Email));
		}

		[Test]
		public async Task a_poll_skips_members_already_on_the_deployment_and_refuses_closed_deployments()
		{
			_deploymentStore.Add(new Deployment
			{
				DeploymentId = "dep", DepartmentId = Dept, Name = "Flood", Status = (int)DeploymentStatuses.Active,
				Personnel = new List<DeploymentPersonnel> { new DeploymentPersonnel { DeploymentPersonnelId = "p1", DepartmentId = Dept, UserId = "a1", AddedOn = DateTime.UtcNow } }
			});
			_deploymentStore.Add(new Deployment { DeploymentId = "done", DepartmentId = Dept, Name = "Done", Status = (int)DeploymentStatuses.Completed });

			(await _service.StartDeploymentPollAsync(Request(r => r.DeploymentId = "dep"), Actor())).Recipients.Should().Be(5);
			SentTo().Should().NotContain("a1");
			(await _service.StartDeploymentPollAsync(Request(r => r.DeploymentId = "done"), Actor())).Error.Should().Be(RecallErrors.DeploymentClosed);
			(await _service.StartDeploymentPollAsync(Request(r => r.DeploymentId = "nope"), Actor())).Error.Should().Be(RecallErrors.DeploymentNotFound);
		}

		[Test]
		public async Task nothing_delivered_reads_not_reached()
		{
			_outreach.Setup(o => o.SendAsync(It.IsAny<OutreachRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new OutreachResult { ChannelsDelivered = 0 });

			var outcome = await _service.StartRecallAsync(Request(), Actor());

			outcome.Sent.Should().Be(6);
			_responses.All.Should().OnlyContain(r => r.Answer == (int)RecallAnswers.Bounced && r.SentOn.HasValue);
			(await _service.GetConsoleAsync(Dept, outcome.Recall.RecallId)).Headcount.Bounced.Should().Be(6);
		}

		// ---------------------------------------------------------------- answers

		[Test]
		public async Task an_answer_can_change_while_open_and_is_refused_once_closed()
		{
			var outcome = await _service.StartRecallAsync(Request(r => r.NeededCount = 3), Actor());
			var id = outcome.Recall.RecallId;

			(await _service.RespondAsync(Dept, id, "a1", true, 9999, OutreachResponseChannels.Web)).Outcome.Should().Be(RecallResponseOutcomes.Recorded);
			var row = _responses.All.Single(r => r.UserId == "a1");
			row.Answer.Should().Be((int)RecallAnswers.Coming);
			row.EtaMinutes.Should().Be(RecallResponse.MaxEtaMinutes, "the ETA is clamped");

			(await _service.RespondAsync(Dept, id, "a1", false, 15, OutreachResponseChannels.Web)).Outcome.Should().Be(RecallResponseOutcomes.Recorded);
			row = _responses.All.Single(r => r.UserId == "a1");
			row.Answer.Should().Be((int)RecallAnswers.Cant);
			row.EtaMinutes.Should().BeNull("an ETA only goes with Coming");

			var token = _responses.All.Single(r => r.UserId == "b1").Token;
			(await _service.RespondByTokenAsync(RecallResponse.PushCodePrefix + token.ToUpperInvariant(), true, 12, OutreachResponseChannels.Push)).Outcome
				.Should().Be(RecallResponseOutcomes.Recorded);

			var console = await _service.GetConsoleAsync(Dept, id);
			console.Headcount.Coming.Should().Be(1);
			console.Headcount.Cant.Should().Be(1);
			console.Headcount.Short.Should().Be(2);

			(await _service.CloseRecallAsync(Dept, id, false, Actor())).Success.Should().BeTrue();
			(await _service.RespondAsync(Dept, id, "a1", true, 5, OutreachResponseChannels.Web)).Outcome.Should().Be(RecallResponseOutcomes.Closed);
			_responses.All.Single(r => r.UserId == "a1").Answer.Should().Be((int)RecallAnswers.Cant);
			_responses.All.Count(r => r.Answer == (int)RecallAnswers.NoAnswer).Should().Be(4, "pending answers read No answer at the close");
			(await _service.CloseRecallAsync(Dept, id, false, Actor())).Error.Should().Be(RecallErrors.AlreadyClosed);
		}

		[Test]
		public async Task an_answer_after_the_close_time_is_refused_and_unknown_tokens_are_not_found()
		{
			var outcome = await _service.StartRecallAsync(Request(r => r.ClosesInMinutes = 30), Actor());
			outcome.Recall.ClosesOn = DateTime.UtcNow.AddMinutes(-1);

			(await _service.RespondAsync(Dept, outcome.Recall.RecallId, "a1", true, 5, OutreachResponseChannels.Web)).Outcome.Should().Be(RecallResponseOutcomes.Closed);
			(await _service.RespondByTokenAsync("RC:" + new string('0', RecallResponse.TokenLength), true, null, OutreachResponseChannels.Push)).Outcome
				.Should().Be(RecallResponseOutcomes.NotFound);
			(await _service.RespondByTokenAsync("short", true, null, OutreachResponseChannels.Push)).Outcome.Should().Be(RecallResponseOutcomes.NotFound);
			(await _service.RespondAsync(Dept, outcome.Recall.RecallId, "stranger", true, null, OutreachResponseChannels.Web)).Outcome.Should().Be(RecallResponseOutcomes.NotFound);
		}

		[Test]
		public async Task a_flag_turned_off_refuses_starts_and_answers()
		{
			var outcome = await _service.StartRecallAsync(Request(), Actor());
			_flagOn = false;

			(await _service.StartRecallAsync(Request(), Actor())).Error.Should().Be(RecallErrors.Disabled);
			(await _service.RespondAsync(Dept, outcome.Recall.RecallId, "a1", true, 5, OutreachResponseChannels.Web)).Outcome.Should().Be(RecallResponseOutcomes.NotFound);
		}

		[Test]
		public async Task five_hundred_members_answering_at_once_give_an_exact_headcount()
		{
			_active.Clear();
			for (var i = 0; i < 500; i++)
			{
				var user = "m" + i.ToString("D3");
				_active.Add(user);
				_members[user] = new DepartmentMember { DepartmentId = Dept, UserId = user };
			}
			_outreach.Setup(o => o.SendAsync(It.IsAny<OutreachRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new OutreachResult { ChannelsDelivered = 1 });

			var outcome = await _service.StartRecallAsync(Request(r => r.NeededCount = 250), Actor());
			outcome.Recipients.Should().Be(500);
			var id = outcome.Recall.RecallId;

			// Every member answers at once: 400 Coming, 100 Can't.
			var results = await Task.WhenAll(Enumerable.Range(0, 500).Select(i => Task.Run(() =>
				_service.RespondAsync(Dept, id, "m" + i.ToString("D3"), i % 5 != 0, i % 60, OutreachResponseChannels.Push))));

			results.Should().OnlyContain(r => r.Outcome == RecallResponseOutcomes.Recorded);
			var counts = await _responses.CountByAnswerAsync(Dept, id);
			counts[(int)RecallAnswers.Coming].Should().Be(400);
			counts[(int)RecallAnswers.Cant].Should().Be(100);
			counts.ContainsKey((int)RecallAnswers.Pending).Should().BeFalse();

			// Then at once: half of those who can't change to Coming while 50 who are coming answer again.
			var changes = await Task.WhenAll(Enumerable.Range(0, 100).Select(n => n * 5).Take(50).Concat(Enumerable.Range(1, 50))
				.Select(i => Task.Run(() => _service.RespondAsync(Dept, id, "m" + i.ToString("D3"), true, 10, OutreachResponseChannels.Sms))));
			changes.Should().HaveCount(100).And.OnlyContain(r => r.Outcome == RecallResponseOutcomes.Recorded);

			var console = await _service.GetConsoleAsync(Dept, id);
			console.Headcount.Coming.Should().Be(450);
			console.Headcount.Cant.Should().Be(50);
			console.Headcount.Pending.Should().Be(0);
			console.Headcount.Short.Should().Be(0);
			console.Headcount.Recipients.Should().Be(500);
		}

		// ---------------------------------------------------------------- close

		[Test]
		public async Task the_worker_closes_a_recall_at_its_close_time_without_an_audit_row()
		{
			var outcome = await _service.StartRecallAsync(Request(r => r.ClosesInMinutes = 15), Actor());
			await _service.RespondAsync(Dept, outcome.Recall.RecallId, "a1", true, 10, OutreachResponseChannels.Web);
			var audits = _raised.OfType<AuditEvent>().Count();

			var changes = await _service.RunAsync(DateTime.UtcNow.AddMinutes(16));

			changes.Should().BeGreaterThanOrEqualTo(1);
			_recalls.Single().IsOpen.Should().BeFalse();
			_raised.OfType<AuditEvent>().Count().Should().Be(audits, "the close at the close time is a lifecycle step");
			var closed = _raised.OfType<VacancyWorkflowEvent>().Single(e => e.Change == VacancyWorkflowChanges.RecallClosed);
			closed.ComingCount.Should().Be(1);
			closed.CantCount.Should().Be(0);
			closed.RecallId.Should().Be(outcome.Recall.RecallId);
		}

		[Test]
		public async Task a_manual_close_is_audited_and_raises_recall_closed_with_the_headcount()
		{
			var outcome = await _service.StartRecallAsync(Request(), Actor());
			await _service.RespondAsync(Dept, outcome.Recall.RecallId, "a1", true, 10, OutreachResponseChannels.Web);
			await _service.RespondAsync(Dept, outcome.Recall.RecallId, "b1", false, null, OutreachResponseChannels.Web);

			(await _service.CloseRecallAsync(Dept, outcome.Recall.RecallId, false, Actor())).Success.Should().BeTrue();

			var audits = _raised.OfType<AuditEvent>().ToList();
			audits.Select(a => a.Type).Should().BeEquivalentTo(new[] { AuditLogTypes.RecallStarted, AuditLogTypes.RecallClosed });
			audits.Should().OnlyContain(a => a.IpAddress == "127.0.0.1" && a.UserId == Admin);
			audits.Should().OnlyContain(a => !a.After.Contains("Structure fire"), "snapshots hold ids, codes and counts only");
			var started = _raised.OfType<VacancyWorkflowEvent>().Single(e => e.Change == VacancyWorkflowChanges.RecallStarted);
			started.OffersSent.Should().Be(0, "RecallStarted is raised before the first page goes out");
			var closed = _raised.OfType<VacancyWorkflowEvent>().Single(e => e.Change == VacancyWorkflowChanges.RecallClosed);
			closed.OffersSent.Should().Be(6, "the pages that went out by the close");
			closed.ComingCount.Should().Be(1);
			closed.CantCount.Should().Be(1);
			closed.ActorUserId.Should().Be(Admin);
		}

		// ---------------------------------------------------------------- permission

		[Test]
		public async Task only_department_admins_start_a_recall_by_default()
		{
			(await _service.GetAccessAsync(Dept, Admin)).CanStart.Should().BeTrue();
			var plain = await _service.GetAccessAsync(Dept, Plain);
			plain.IsMember.Should().BeTrue();
			plain.CanStart.Should().BeFalse();
			(await _service.StartRecallAsync(Request(), Actor(Plain))).Error.Should().Be(RecallErrors.NotAllowed);
			(await _service.GetAccessAsync(Dept, "stranger")).IsMember.Should().BeFalse();
		}

		[Test]
		public async Task start_recall_granted_to_a_role_lets_its_holders_start()
		{
			_startPermission = new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.StartRecall, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = Medic.ToString() };

			(await _service.GetAccessAsync(Dept, "c1")).CanStart.Should().BeTrue();
			(await _service.GetAccessAsync(Dept, "b1")).CanStart.Should().BeFalse();
			(await _service.StartRecallAsync(Request(), Actor("c1"))).Success.Should().BeTrue();
			(await _service.CloseRecallAsync(Dept, _recalls.Single().RecallId, false, Actor("b1"))).Error.Should().Be(RecallErrors.NotAllowed);
		}

		// ---------------------------------------------------------------- deployment holds

		private Deployment Deploy(string id, DeploymentStatuses status, DateTime? startOn, DateTime? endOn, params DeploymentPersonnel[] people)
		{
			var deployment = new Deployment { DeploymentId = id, DepartmentId = Dept, Name = "Deployment " + id, Status = (int)status, StartOn = startOn, EndOn = endOn, Personnel = people.ToList() };
			_deploymentStore.Add(deployment);
			return deployment;
		}

		private static DeploymentPersonnel Person(string id, string userId, DateTime addedOn, DateTime? removedOn = null) =>
			new DeploymentPersonnel { DeploymentPersonnelId = id, DepartmentId = Dept, UserId = userId, AddedOn = addedOn, RemovedOn = removedOn };

		private RosterSegment Seat(string userId, int shiftDayId, DateTime startsOn, int hours, int? positionId = null, int? roleId = null) => new RosterSegment
		{
			DepartmentId = Dept, UserId = userId, ShiftId = 3, ShiftDayId = shiftDayId, GroupId = Station1, PositionId = positionId, RoleId = roleId,
			StartsOnUtc = startsOn, EndsOnUtc = startsOn.AddHours(hours), Source = RosterSegmentSources.Standing, State = RosterSegmentStates.Confirmed
		};

		[Test]
		public async Task a_deployed_member_is_held_off_duty_and_their_home_seats_open_backfill_vacancies()
		{
			var now = DateTime.UtcNow;
			Deploy("d1", DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5), Person("p1", "a1", now.AddDays(-2)));
			_segments.Add(Seat("a1", 41, now.AddDays(1), 24, positionId: 7));
			_segments.Add(Seat("a1", 42, now.AddHours(108), 24, roleId: Medic));
			_segments.Add(Seat("a1", 43, now.AddDays(9), 24));
			_segments.Add(Seat("b1", 41, now.AddDays(1), 24));
			_segments.Add(new RosterSegment { DepartmentId = Dept, UserId = "a1", ShiftDayId = 44, StartsOnUtc = now.AddDays(2), EndsOnUtc = now.AddDays(2).AddHours(8), Source = RosterSegmentSources.Standing, State = RosterSegmentStates.Pending });

			var changes = await _service.SyncDeploymentHoldsAsync(now);

			var hold = _holds.Single();
			hold.UserId.Should().Be("a1");
			hold.DeploymentPersonnelId.Should().Be("p1");
			hold.StartsOnUtc.Should().Be(now.AddDays(-1));
			hold.EndsOnUtc.Should().Be(now.AddDays(5));
			hold.MemberLeavePeriodId.Should().NotBeNull();
			var period = _leavePeriods.Single();
			period.Source.Should().Be((int)MemberLeaveSources.Deployment);
			period.OffDuty.Should().BeTrue();
			period.PausesTraining.Should().BeFalse();
			period.EndsOn.Should().Be(now.AddDays(5));

			_opened.Should().HaveCount(2, "the seats the hold covers, not the one after it, the other member's or an unconfirmed one");
			_opened.Select(o => o.DedupeKey).Should().Equal(
				RecallRules.BackfillDedupeKey(hold.ShiftDeploymentHoldId, 41, 7, null),
				RecallRules.BackfillDedupeKey(hold.ShiftDeploymentHoldId, 42, null, Medic));
			_opened.Should().OnlyContain(o => o.Source == VacancySources.Deployment && o.Cause == VacancyCauses.Deployment &&
			                                  o.SourceId == hold.ShiftDeploymentHoldId.ToString() && o.ReplacesUserId == "a1");
			var partial = _opened.Single(o => o.ShiftDayId == 42);
			partial.EndsOnUtc.Should().Be(now.AddDays(5), "a seat partly covered opens for the covered part");
			changes.Should().BeGreaterThanOrEqualTo(3);
			RecallRules.BackfillDedupeKey(5, 41, null, null).Should().Be("Deployment:5:41:0:0");

			// A second sync changes nothing: the hold is unchanged and the vacancies exist.
			_existingVacancies.AddRange(_opened.Select(o => new StaffingVacancy { DepartmentId = Dept, DedupeKey = o.DedupeKey }));
			_opened.Clear();
			(await _service.SyncDeploymentHoldsAsync(now.AddMinutes(15))).Should().Be(0);
			_opened.Should().BeEmpty();
			_holds.Should().HaveCount(1);
		}

		[Test]
		public async Task an_open_ended_hold_extends_its_period_every_sync()
		{
			var now = DateTime.UtcNow;
			Deploy("d1", DeploymentStatuses.Demobilizing, null, null, Person("p1", "b1", now.AddHours(-3)));

			await _service.SyncDeploymentHoldsAsync(now);
			var hold = _holds.Single();
			hold.EndsOnUtc.Should().BeNull();
			_leavePeriods.Single().EndsOn.Should().Be(now.AddDays(RecallLimits.BackfillDaysAhead));

			await _service.SyncDeploymentHoldsAsync(now.AddDays(3));
			_leavePeriods.Should().HaveCount(1);
			_leavePeriods.Single().EndsOn.Should().Be(now.AddDays(3 + RecallLimits.BackfillDaysAhead));
			_holds.Should().HaveCount(1);
		}

		[Test]
		public async Task a_member_removed_from_the_deployment_is_released_and_their_backfill_cancelled()
		{
			var now = DateTime.UtcNow;
			var deployment = Deploy("d1", DeploymentStatuses.Active, now.AddDays(-3), null, Person("p1", "a1", now.AddDays(-3)), Person("p2", "b1", now.AddDays(-3)));
			await _service.SyncDeploymentHoldsAsync(now.AddDays(-1));
			_holds.Should().HaveCount(2);

			var removedOn = now.AddHours(-2);
			deployment.Personnel[0].RemovedOn = removedOn;
			await _service.SyncDeploymentHoldsAsync(now);

			var released = _holds.Single(h => h.UserId == "a1");
			released.ReleasedOn.Should().Be(removedOn);
			released.EndsOnUtc.Should().Be(removedOn);
			_leavePeriods.Single(p => p.MemberLeavePeriodId == released.MemberLeavePeriodId).EndsOn.Should().Be(removedOn);
			_cancelledSources.Should().Equal(released.ShiftDeploymentHoldId.ToString());
			_holds.Single(h => h.UserId == "b1").ReleasedOn.Should().BeNull();
			_roster.Verify(r => r.InvalidateAsync(Dept), Times.AtLeastOnce());
		}

		[Test]
		public async Task a_completed_deployment_releases_everyone_at_its_completion()
		{
			var now = DateTime.UtcNow;
			var deployment = Deploy("d1", DeploymentStatuses.Active, now.AddDays(-3), null, Person("p1", "a1", now.AddDays(-3)));
			await _service.SyncDeploymentHoldsAsync(now.AddDays(-1));

			deployment.Status = (int)DeploymentStatuses.Completed;
			deployment.StatusChangedOn = now.AddHours(-1);
			await _service.SyncDeploymentHoldsAsync(now);

			var hold = _holds.Single();
			hold.ReleasedOn.Should().Be(now.AddHours(-1));
			_cancelledSources.Should().Equal(hold.ShiftDeploymentHoldId.ToString());
		}

		[Test]
		public async Task backfill_switched_off_releases_holds_and_opens_nothing()
		{
			var now = DateTime.UtcNow;
			Deploy("d1", DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5), Person("p1", "a1", now.AddDays(-2)));
			_segments.Add(Seat("a1", 41, now.AddDays(1), 24));
			await _service.SyncDeploymentHoldsAsync(now);
			_opened.Should().HaveCount(1);
			_opened.Clear();

			_policy = new VacancyDeliveryPolicy { BackfillDeployments = false };
			await _service.SyncDeploymentHoldsAsync(now.AddMinutes(15));

			_holds.Single().ReleasedOn.Should().NotBeNull();
			_opened.Should().BeEmpty();
		}

		[Test]
		public async Task planned_deployments_hold_nobody_and_former_members_are_not_held()
		{
			var now = DateTime.UtcNow;
			Deploy("d1", DeploymentStatuses.Planned, now.AddDays(1), now.AddDays(5), Person("p1", "a1", now));
			Deploy("d2", DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5), Person("p2", "gone", now));

			(await _service.SyncDeploymentHoldsAsync(now)).Should().Be(0);
			_holds.Should().BeEmpty();
			RecallService.IsHolding((int)DeploymentStatuses.Active).Should().BeTrue();
			RecallService.IsHolding((int)DeploymentStatuses.Demobilizing).Should().BeTrue();
			RecallService.IsHolding((int)DeploymentStatuses.Standby).Should().BeFalse();
		}

		[Test]
		public async Task a_held_member_is_left_out_of_a_recall_started_during_the_hold()
		{
			var now = DateTime.UtcNow;
			Deploy("d1", DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5), Person("p1", "a1", now.AddDays(-2)));
			await _service.SyncDeploymentHoldsAsync(now);
			_leavePeriods.Clear();

			await _service.StartRecallAsync(Request(), Actor());

			SentTo().Should().NotContain("a1");
		}

		// ---------------------------------------------------------------- rules

		[Test]
		public void hold_windows_and_tokens()
		{
			var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
			RecallRules.HoldWindow(start, start.AddDays(10), start.AddDays(2), null).Should().Be((start.AddDays(2), (DateTime?)start.AddDays(10)));
			RecallRules.HoldWindow(start.AddDays(1), start.AddDays(10), start, start.AddDays(4)).Should().Be((start.AddDays(1), (DateTime?)start.AddDays(4)));
			RecallRules.HoldWindow(null, null, start, null).Should().Be((start, (DateTime?)null));

			var tokens = Enumerable.Range(0, 200).Select(_ => RecallRules.NewToken()).ToList();
			tokens.Should().OnlyHaveUniqueItems();
			tokens.Should().OnlyContain(t => t.Length == 32 && t.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));

			RecallRules.ParseRoleIds(RecallRules.FormatRoleIds(new List<int> { 6, 5, 6 })).Should().BeEquivalentTo(new[] { 5, 6 });
			RecallRules.ParseRoleIds(null).Should().BeEmpty();
		}

		[Test]
		public void headcount_counts_every_answer_once()
		{
			var rows = new List<RecallResponse>
			{
				new RecallResponse { Answer = (int)RecallAnswers.Coming, SentOn = DateTime.UtcNow },
				new RecallResponse { Answer = (int)RecallAnswers.Coming, SentOn = DateTime.UtcNow },
				new RecallResponse { Answer = (int)RecallAnswers.Cant, SentOn = DateTime.UtcNow },
				new RecallResponse { Answer = (int)RecallAnswers.Pending },
				new RecallResponse { Answer = (int)RecallAnswers.NoAnswer, SentOn = DateTime.UtcNow },
				new RecallResponse { Answer = (int)RecallAnswers.Bounced, SentOn = DateTime.UtcNow }
			};

			var count = RecallHeadcount.From(rows, 5);

			count.Recipients.Should().Be(6);
			count.Coming.Should().Be(2);
			count.Cant.Should().Be(1);
			count.Pending.Should().Be(1);
			count.NoAnswer.Should().Be(1);
			count.Bounced.Should().Be(1);
			count.Unsent.Should().Be(1);
			count.Short.Should().Be(3);
			RecallHeadcount.From(rows, null).Short.Should().Be(0);
		}

		// ---------------------------------------------------------------- PR #600 review fixes

		private static RecallResponse Row(int recallId, string userId, int departmentId = Dept) => new RecallResponse
		{
			RecallId = recallId, DepartmentId = departmentId, UserId = userId, Answer = (int)RecallAnswers.Pending, Token = RecallRules.NewToken()
		};

		private Recall OpenRecall(int recallId, int departmentId, DateTime startedOn)
		{
			var recall = new Recall
			{
				RecallId = recallId, DepartmentId = departmentId, Kind = (int)RecallKinds.Emergency, Status = (int)RecallStatuses.Open, Message = "Fire",
				Channels = (int)OutreachChannels.Push, StartedOn = startedOn
			};
			_recalls.Add(recall);
			return recall;
		}

		[Test]
		public async Task the_recall_and_its_responses_commit_together_before_anything_goes_out()
		{
			var committedFirst = false;
			_unitOfWork.Setup(u => u.CommitChanges()).Callback(() => committedFirst = _sent.IsEmpty && _raised.IsEmpty && _responses.All.Count == 6);

			(await _service.StartRecallAsync(Request(), Actor())).Success.Should().BeTrue();

			_unitOfWork.Verify(u => u.CommitChanges(), Times.Once());
			committedFirst.Should().BeTrue();
		}

		[Test]
		public async Task a_failed_response_insert_rolls_back_the_start_and_nothing_goes_out()
		{
			_responses.FailInsertFor = "b1";

			Func<Task> start = () => _service.StartRecallAsync(Request(), Actor());

			await start.Should().ThrowAsync<InvalidOperationException>();
			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Once());
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Never());
			_sent.Should().BeEmpty();
			_raised.Should().BeEmpty("nothing is audited or raised before the start commits");
		}

		[Test]
		public async Task a_cancelled_request_writes_no_recall()
		{
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();

			Func<Task> recall = () => _service.StartRecallAsync(Request(), Actor(), cancelled.Token);
			Func<Task> poll = () => _service.StartDeploymentPollAsync(Request(r => r.DeploymentId = "dep"), Actor(), cancelled.Token);

			await recall.Should().ThrowAsync<OperationCanceledException>();
			await poll.Should().ThrowAsync<OperationCanceledException>();
			_recalls.Should().BeEmpty();
			_responses.All.Should().BeEmpty();
		}

		[Test]
		public async Task an_answer_racing_the_close_is_refused_and_no_answer_stands()
		{
			var id = (await _service.StartRecallAsync(Request(), Actor())).Recall.RecallId;
			(await _service.CloseRecallAsync(Dept, id, false, Actor())).Success.Should().BeTrue();
			// The answer read the recall just before the close landed.
			_recallRows.Setup(r => r.GetByIdForDepartmentAsync(Dept, id))
				.ReturnsAsync(new Recall { RecallId = id, DepartmentId = Dept, Kind = (int)RecallKinds.Emergency, Status = (int)RecallStatuses.Open });

			(await _service.RespondAsync(Dept, id, "a1", true, 5, OutreachResponseChannels.Web)).Outcome.Should().Be(RecallResponseOutcomes.Closed);
			_responses.All.Single(r => r.UserId == "a1").Answer.Should().Be((int)RecallAnswers.NoAnswer);
		}

		[Test]
		public async Task the_close_and_no_answer_commit_together()
		{
			var id = (await _service.StartRecallAsync(Request(), Actor())).Recall.RecallId;
			_unitOfWork.Invocations.Clear();

			(await _service.CloseRecallAsync(Dept, id, false, Actor())).Success.Should().BeTrue();

			_unitOfWork.Verify(u => u.CommitChanges(), Times.Once());
			_responses.All.Should().OnlyContain(r => r.Answer == (int)RecallAnswers.NoAnswer);
		}

		[Test]
		public async Task the_worker_resends_a_claim_that_never_recorded_an_outcome()
		{
			var now = DateTime.UtcNow;
			OpenRecall(70, Dept, now.AddMinutes(-30));
			var stale = await _responses.InsertAsync(Row(70, "a1"), CancellationToken.None);
			var inFlight = await _responses.InsertAsync(Row(70, "b1"), CancellationToken.None);
			var done = await _responses.InsertAsync(Row(70, "c1"), CancellationToken.None);
			_responses.Claim(stale.RecallResponseId, now.AddMinutes(-15));
			_responses.Claim(inFlight.RecallResponseId, now.AddMinutes(-1));
			await _responses.MarkSentAsync(Dept, done.RecallResponseId, (int)OutreachChannels.Push, now.AddMinutes(-20));

			await _service.RunAsync(now);

			SentTo().Should().Equal("a1");
			_responses.All.Single(r => r.UserId == "a1").ChannelsSent.Should().Be((int)OutreachChannels.Push);
		}

		[Test]
		public async Task no_new_claim_starts_once_the_recall_closed_or_its_close_time_passed()
		{
			var now = DateTime.UtcNow;
			var closed = OpenRecall(71, Dept, now.AddMinutes(-30));
			var due = OpenRecall(72, Dept, now.AddMinutes(-30));
			due.ClosesOn = now.AddMinutes(-1);
			var a = await _responses.InsertAsync(Row(71, "a1"), CancellationToken.None);
			var b = await _responses.InsertAsync(Row(72, "b1"), CancellationToken.None);
			closed.Status = (int)RecallStatuses.Closed;

			(await _responses.TryClaimSendAsync(Dept, a.RecallResponseId, now)).Should().BeFalse();
			(await _responses.TryClaimSendAsync(Dept, b.RecallResponseId, now)).Should().BeFalse();
			(await _responses.GetUnsentAsync(0, 10, now)).Should().BeEmpty();
		}

		[Test]
		public async Task the_catch_up_pages_past_departments_with_recall_off()
		{
			const int Other = 77;
			var now = DateTime.UtcNow;
			OpenRecall(80, Other, now.AddMinutes(-5));
			for (var i = 0; i < RecallService.CatchUpBatch; i++)
				await _responses.InsertAsync(Row(80, "x" + i.ToString("D4"), Other), CancellationToken.None);
			OpenRecall(81, Dept, now.AddMinutes(-5));
			await _responses.InsertAsync(Row(81, "a1"), CancellationToken.None);

			await _service.RunAsync(now);

			SentTo().Should().Equal("a1");
			_responses.UnsentReads.Should().Be(2);
		}

		[Test]
		public async Task sms_that_went_out_is_counted_even_when_its_delivery_record_fails()
		{
			var sms = 0;
			_recallRows.Setup(r => r.AddCountsAsync(Dept, It.IsAny<int>(), 0, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.Callback((int d, int id, int recipients, int s, int v, CancellationToken c) => sms += s).Returns(Task.CompletedTask);
			_responses.FailMarkSent = 1;

			var outcome = await _service.StartRecallAsync(Request(), Actor());

			outcome.Sent.Should().Be(6);
			sms.Should().Be(6, "the SMS whose delivery record failed still went out");
		}

		[Test]
		public async Task the_recipient_preview_shows_nobody_for_a_closed_or_deleted_deployment()
		{
			Deploy("dep", DeploymentStatuses.Active, null, null);
			Deploy("done", DeploymentStatuses.Completed, null, null);
			Deploy("gone", DeploymentStatuses.Active, null, null).IsDeleted = true;
			var now = DateTime.UtcNow;

			(await _service.CountRecipientsAsync(Request(r => r.DeploymentId = "dep"), RecallKinds.DeploymentPoll, now)).Should().Be(6);
			(await _service.CountRecipientsAsync(Request(r => r.DeploymentId = "done"), RecallKinds.DeploymentPoll, now)).Should().Be(0);
			(await _service.CountRecipientsAsync(Request(r => r.DeploymentId = "gone"), RecallKinds.DeploymentPoll, now)).Should().Be(0);
		}

		[Test]
		public async Task the_hold_sync_reads_every_page_of_open_deployments()
		{
			var now = DateTime.UtcNow;
			for (var i = 0; i < 500; i++)
				Deploy("x" + i.ToString("D3"), DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5));
			Deploy("d1", DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5), Person("p1", "a1", now.AddDays(-2)));
			_deployments.Setup(d => d.GetDeploymentsForDepartmentAsync(Dept, true, It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync((int d, bool open, int skip, int take) => _deploymentStore.Where(x => x.IsOpen).Skip(skip).Take(take).ToList());

			await _service.SyncDeploymentHoldsAsync(now);

			_holds.Should().ContainSingle(h => h.UserId == "a1" && h.ReleasedOn == null);
		}

		[Test]
		public async Task a_hold_is_kept_while_its_deployment_is_missing_from_the_list_but_still_holds_the_member()
		{
			var now = DateTime.UtcNow;
			Deploy("d1", DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5), Person("p1", "a1", now.AddDays(-2)));
			await _service.SyncDeploymentHoldsAsync(now);
			_holds.Single().ReleasedOn.Should().BeNull();

			// The open list comes back without it (a page boundary moved while it was read).
			_deployments.Setup(d => d.GetDeploymentsForDepartmentAsync(Dept, It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync(new List<Deployment>());
			await _service.SyncDeploymentHoldsAsync(now.AddMinutes(15));
			_holds.Single().ReleasedOn.Should().BeNull();

			// Its read by id fails: kept as well.
			_deployments.Setup(d => d.GetDeploymentByIdAsync("d1", Dept)).ThrowsAsync(new InvalidOperationException("deployments down"));
			await _service.SyncDeploymentHoldsAsync(now.AddMinutes(30));
			_holds.Single().ReleasedOn.Should().BeNull();
			_cancelledSources.Should().BeEmpty();
		}

		[Test]
		public async Task a_failed_backfill_cancel_is_retried_by_a_later_sync()
		{
			var now = DateTime.UtcNow;
			var deployment = Deploy("d1", DeploymentStatuses.Active, now.AddDays(-3), null, Person("p1", "a1", now.AddDays(-3)));
			await _service.SyncDeploymentHoldsAsync(now.AddDays(-1));
			var hold = _holds.Single();
			var sourceId = hold.ShiftDeploymentHoldId.ToString();
			var open = new List<StaffingVacancy>
			{
				new StaffingVacancy { DepartmentId = Dept, Source = (int)VacancySources.Deployment, SourceId = sourceId, Status = (int)VacancyStatuses.Open }
			};
			_vacancyRows.Setup(v => v.GetOpenBySourceAsync(Dept, (int)VacancySources.Deployment)).ReturnsAsync(() => open.ToList());
			var fail = true;
			_vacancies.Setup(v => v.CancelForSourceAsync(Dept, VacancySources.Deployment, sourceId, VacancyReasonCodes.MemberReturned, It.IsAny<CancellationToken>()))
				.Returns((int d, VacancySources s, string id, VacancyReasonCodes reason, CancellationToken c) =>
				{
					if (fail)
						return Task.FromException<int>(new InvalidOperationException("vacancies down"));
					_cancelledSources.Add(id);
					open.Clear();
					return Task.FromResult(1);
				});

			deployment.Status = (int)DeploymentStatuses.Completed;
			deployment.StatusChangedOn = now.AddHours(-1);
			await _service.SyncDeploymentHoldsAsync(now);
			hold.ReleasedOn.Should().NotBeNull();
			_cancelledSources.Should().BeEmpty();

			fail = false;
			await _service.SyncDeploymentHoldsAsync(now.AddMinutes(15));
			_cancelledSources.Should().Equal(sourceId);
			open.Should().BeEmpty();
		}

		[Test]
		public async Task the_roster_is_cleared_for_a_held_member_even_when_a_later_member_fails()
		{
			var now = DateTime.UtcNow;
			Deploy("d1", DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5), Person("p1", "a1", now.AddDays(-2)), Person("p2", "b1", now.AddDays(-2)));
			_departments.Setup(d => d.GetDepartmentMemberAsync("b1", Dept, false)).ThrowsAsync(new InvalidOperationException("members down"));

			await _service.SyncDeploymentHoldsAsync(now);

			_holds.Should().ContainSingle(h => h.UserId == "a1");
			_roster.Verify(r => r.InvalidateAsync(Dept), Times.AtLeastOnce());
		}

		[Test]
		public async Task a_failed_hold_link_rolls_back_the_new_leave_period()
		{
			var now = DateTime.UtcNow;
			Deploy("d1", DeploymentStatuses.Active, now.AddDays(-1), now.AddDays(5), Person("p1", "a1", now.AddDays(-2)));
			_holdRows.Setup(h => h.UpdateAsync(It.IsAny<ShiftDeploymentHold>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("holds down"));

			await _service.SyncDeploymentHoldsAsync(now);

			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Once());
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Never());
		}

		/// <summary>A thread-safe in-memory recall response store with the repository's conditional updates.</summary>
		private sealed class FakeRecallResponses : IRecallResponsesRepository
		{
			private readonly object _gate = new object();
			private readonly Dictionary<int, RecallResponse> _rows = new Dictionary<int, RecallResponse>();
			private readonly Func<int, Recall> _recall;
			private int _nextId;

			public FakeRecallResponses(Func<int, Recall> recall) => _recall = recall;

			public List<RecallResponse> All
			{
				get { lock (_gate) return _rows.Values.Select(Copy).ToList(); }
			}

			private static RecallResponse Copy(RecallResponse r) => new RecallResponse
			{
				RecallResponseId = r.RecallResponseId, RecallId = r.RecallId, DepartmentId = r.DepartmentId, UserId = r.UserId, Answer = r.Answer,
				EtaMinutes = r.EtaMinutes, ChannelsSent = r.ChannelsSent, Token = r.Token, SentOn = r.SentOn, RespondedOn = r.RespondedOn,
				ResponseChannel = r.ResponseChannel
			};

			private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

			// The repository's conditions: the recall open and its close time not passed; unsent, or a stale claim with no outcome.
			private bool OpenAt(RecallResponse row, DateTime nowUtc)
			{
				var recall = _recall(row.RecallId);
				return recall != null && recall.IsOpen && (!recall.ClosesOn.HasValue || recall.ClosesOn.Value > nowUtc);
			}

			private static bool Claimable(RecallResponse row, DateTime nowUtc) =>
				!row.SentOn.HasValue || (row.SentOn.Value < nowUtc - RecallLimits.SendClaimLease && row.ChannelsSent == 0 && row.Answer == (int)RecallAnswers.Pending);

			private List<RecallResponse> Where(Func<RecallResponse, bool> predicate)
			{
				lock (_gate) return _rows.Values.Where(predicate).Select(Copy).ToList();
			}

			/// <summary>Test hook: inserting this member's response fails.</summary>
			public string FailInsertFor { get; set; }

			public Task<RecallResponse> InsertAsync(RecallResponse entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			{
				if (FailInsertFor != null && Same(entity.UserId, FailInsertFor))
					throw new InvalidOperationException("insert failed");
				lock (_gate)
				{
					if (_rows.Values.Any(r => r.Token == entity.Token || (r.RecallId == entity.RecallId && Same(r.UserId, entity.UserId))))
						throw new InvalidOperationException("unique index");
					entity.RecallResponseId = ++_nextId;
					_rows[entity.RecallResponseId] = Copy(entity);
					return Task.FromResult(entity);
				}
			}

			public Task<List<RecallResponse>> GetForRecallAsync(int departmentId, int recallId) =>
				Task.FromResult(Where(r => r.DepartmentId == departmentId && r.RecallId == recallId));

			public Task<RecallResponse> GetByTokenAsync(string token) => Task.FromResult(Where(r => r.Token == token).FirstOrDefault());

			public Task<List<RecallResponse>> GetOpenForUserAsync(int departmentId, string userId) =>
				Task.FromResult(Where(r => r.DepartmentId == departmentId && Same(r.UserId, userId) && _recall(r.RecallId)?.IsOpen == true));

			public Task<bool> SetAnswerAsync(int departmentId, int recallResponseId, int answer, int? etaMinutes, int responseChannel, DateTime nowUtc,
				CancellationToken cancellationToken = default)
			{
				lock (_gate)
				{
					if (!_rows.TryGetValue(recallResponseId, out var row) || row.DepartmentId != departmentId || row.Answer == (int)RecallAnswers.NoAnswer ||
					    !OpenAt(row, nowUtc))
						return Task.FromResult(false);
					row.Answer = answer;
					row.EtaMinutes = etaMinutes;
					row.ResponseChannel = responseChannel;
					row.RespondedOn = nowUtc;
					return Task.FromResult(true);
				}
			}

			public Task<bool> MarkSentAsync(int departmentId, int recallResponseId, int channelsSent, DateTime sentOnUtc, CancellationToken cancellationToken = default)
			{
				if (FailMarkSent > 0)
				{
					FailMarkSent--;
					throw new InvalidOperationException("database down");
				}
				lock (_gate)
				{
					if (!_rows.TryGetValue(recallResponseId, out var row) || row.DepartmentId != departmentId)
						return Task.FromResult(false);
					row.ChannelsSent = channelsSent;
					row.SentOn = sentOnUtc;
					if (channelsSent == 0 && row.Answer == (int)RecallAnswers.Pending)
						row.Answer = (int)RecallAnswers.Bounced;
					return Task.FromResult(true);
				}
			}

			public Task<Dictionary<int, int>> CountByAnswerAsync(int departmentId, int recallId)
			{
				lock (_gate)
					return Task.FromResult(_rows.Values.Where(r => r.DepartmentId == departmentId && r.RecallId == recallId)
						.GroupBy(r => r.Answer).ToDictionary(g => g.Key, g => g.Count()));
			}

			public Task<RecallResponse> GetForRecallAndUserAsync(int departmentId, int recallId, string userId) =>
				Task.FromResult(Where(r => r.DepartmentId == departmentId && r.RecallId == recallId && Same(r.UserId, userId)).FirstOrDefault());

			public Task<bool> TryClaimSendAsync(int departmentId, int recallResponseId, DateTime nowUtc, CancellationToken cancellationToken = default)
			{
				lock (_gate)
				{
					if (!_rows.TryGetValue(recallResponseId, out var row) || row.DepartmentId != departmentId || !Claimable(row, nowUtc) || !OpenAt(row, nowUtc))
						return Task.FromResult(false);
					row.SentOn = nowUtc;
					return Task.FromResult(true);
				}
			}

			public Task<List<RecallResponse>> GetUnsentAsync(int afterRecallResponseId, int take, DateTime nowUtc, CancellationToken cancellationToken = default)
			{
				UnsentReads++;
				return Task.FromResult(Where(r => r.RecallResponseId > afterRecallResponseId && Claimable(r, nowUtc) && OpenAt(r, nowUtc))
					.OrderBy(r => r.RecallResponseId).Take(take).ToList());
			}

			public int UnsentReads { get; private set; }

			/// <summary>Test hook: a claim the sender never finished (SentOn set, nothing recorded).</summary>
			public void Claim(int recallResponseId, DateTime claimedOnUtc)
			{
				lock (_gate)
					_rows[recallResponseId].SentOn = claimedOnUtc;
			}

			/// <summary>Test hook: the next MarkSentAsync calls fail (a database fault after delivery).</summary>
			public int FailMarkSent { get; set; }

			public Task<int> MarkNoAnswerAsync(int departmentId, int recallId, CancellationToken cancellationToken = default)
			{
				lock (_gate)
				{
					var rows = _rows.Values.Where(r => r.DepartmentId == departmentId && r.RecallId == recallId && r.Answer == (int)RecallAnswers.Pending).ToList();
					foreach (var row in rows)
						row.Answer = (int)RecallAnswers.NoAnswer;
					return Task.FromResult(rows.Count);
				}
			}

			public Task<IEnumerable<RecallResponse>> GetAllAsync() => Task.FromResult<IEnumerable<RecallResponse>>(Where(r => true));

			public Task<RecallResponse> GetByIdAsync(object id) => Task.FromResult(Where(r => r.RecallResponseId == Convert.ToInt32(id)).FirstOrDefault());

			public Task<IEnumerable<RecallResponse>> GetAllByDepartmentIdAsync(int departmentId) =>
				Task.FromResult<IEnumerable<RecallResponse>>(Where(r => r.DepartmentId == departmentId));

			public Task<RecallResponse> UpdateAsync(RecallResponse entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			{
				lock (_gate)
				{
					_rows[entity.RecallResponseId] = Copy(entity);
					return Task.FromResult(entity);
				}
			}

			public Task<bool> DeleteAsync(RecallResponse entity, CancellationToken cancellationToken)
			{
				lock (_gate) return Task.FromResult(_rows.Remove(entity.RecallResponseId));
			}

			public Task<RecallResponse> SaveOrUpdateAsync(RecallResponse entity, CancellationToken cancellationToken, bool firstLevelOnly = false) =>
				entity.RecallResponseId == 0 ? InsertAsync(entity, cancellationToken, firstLevelOnly) : UpdateAsync(entity, cancellationToken, firstLevelOnly);

			public Task<IEnumerable<RecallResponse>> GetAllByUserIdAsync(string userId) =>
				Task.FromResult<IEnumerable<RecallResponse>>(Where(r => Same(r.UserId, userId)));

			public Task<bool> DeleteMultipleAsync(RecallResponse entity, string parentKeyName, object parentKeyId, List<object> ids, CancellationToken cancellationToken) =>
				Task.FromResult(false);
		}
	}
}
