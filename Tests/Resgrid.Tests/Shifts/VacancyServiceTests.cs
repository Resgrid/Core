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
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Services;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM5 vacancies and first-come callbacks (VacancyService, worker 106): the candidate filter and its order, wave timing and the
	/// one-sender wave claim, caps and quiet hours, the cap stop, accept / decline / too late, two simultaneous accepts (one fill), the
	/// automatic open dedupe, the once-only unfilled alert, the offer log verify and tamper detection, and Manage Vacancies with its group lock.
	/// The repositories are in-memory fakes whose conditional writes decide under a lock as the SQL does.
	/// </summary>
	[TestFixture]
	public partial class VacancyServiceTests
	{
		private const int Dept = 7;
		private const int ShiftId = 10;
		private const int DayId = 55;
		private const int Station1 = 100;
		private const int Station2 = 200;
		private const int Firefighter = 4;
		private const int Captain = 1;
		private const string Admin = "admin";
		private const string GroupAdmin = "gadm";
		private const string Plain = "plain";

		private FakeVacancies _vacancyRows;
		private FakeCampaigns _campaignRows;
		private FakeOffers _offerRows;
		private FakeOfferLog _log;
		private FakeCheckpoints _checkpoints;
		private Mock<ITimeOffRequestsRepository> _timeOff;
		private Mock<IShiftCoverageAlertsRepository> _alerts;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IPermissionsService> _permissions;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IShiftsService> _shifts;
		private Mock<IMemberLeaveService> _leave;
		private Mock<IEventAggregator> _events;
		private Mock<IDepartmentAbuseLimiter> _limiter;
		private Mock<IRosterService> _roster;
		private Mock<IShiftPositionsService> _positions;
		private Mock<IMemberAvailabilityService> _availability;
		private Mock<ILaborRulesService> _labor;
		private Mock<IShiftCoverageService> _coverage;
		private Mock<ICertificationService> _certifications;
		private Mock<IShiftOutreachService> _outreach;
		private Mock<ICommunicationService> _communication;
		private VacancyService _service;

		private readonly object _gate = new object();
		private VacancyDeliveryPolicy _policy;
		private bool _quiet;
		private int _monthlySmsUsed;
		private Permission _permission;
		private HashSet<string> _active;
		private Dictionary<string, string> _names;
		private Dictionary<string, int> _groupOf;
		private Dictionary<string, List<PersonnelRole>> _rolesOf;
		private List<PersonnelRoleCoverage> _coverages;
		private List<DepartmentGroupMember> _groupAdmins;
		private Dictionary<string, int> _reachable;
		private Dictionary<string, LaborRuleCheckResult> _laborResults;
		private List<RosterSegment> _segments;
		private List<MemberLeavePeriod> _leaves;
		private List<AvailabilityWindow> _windows;
		private List<AvailabilityWindow> _availableFor;
		private List<OutreachRequest> _sent;
		private List<VacancyWorkflowEvent> _workflow;
		private List<AuditEvent> _audits;
		private DateTime _start;

		[SetUp]
		public void SetUp()
		{
			_start = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2).AddHours(7), DateTimeKind.Utc);
			_vacancyRows = new FakeVacancies();
			_campaignRows = new FakeCampaigns();
			_offerRows = new FakeOffers();
			_offerRows.Campaigns = _campaignRows;
			_vacancyRows.Campaigns = _campaignRows;
			_vacancyRows.Offers = _offerRows;
			_log = new FakeOfferLog();
			_checkpoints = new FakeCheckpoints();
			_policy = new VacancyDeliveryPolicy { AllowSms = true, AllowVoice = true, DefaultChannels = (int)(OutreachChannels.Push | OutreachChannels.Sms) }.Normalized();
			_quiet = false;
			_monthlySmsUsed = 0;
			_permission = null;
			_active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Admin, GroupAdmin, Plain };
			_names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Admin] = "Ada Admin", [GroupAdmin] = "Gus Group", [Plain] = "Pat Plain" };
			_groupOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [GroupAdmin] = Station1 };
			_rolesOf = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
			_coverages = new List<PersonnelRoleCoverage>();
			_groupAdmins = new List<DepartmentGroupMember>
			{
				new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = Station1, UserId = GroupAdmin, IsAdmin = true }
			};
			_reachable = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			_laborResults = new Dictionary<string, LaborRuleCheckResult>(StringComparer.OrdinalIgnoreCase);
			_segments = new List<RosterSegment>();
			_leaves = new List<MemberLeavePeriod>();
			_windows = new List<AvailabilityWindow>();
			_availableFor = new List<AvailabilityWindow>();
			_sent = new List<OutreachRequest>();
			_workflow = new List<VacancyWorkflowEvent>();
			_audits = new List<AuditEvent>();

			_timeOff = new Mock<ITimeOffRequestsRepository>();
			_alerts = new Mock<IShiftCoverageAlertsRepository>();
			_alerts.Setup(a => a.GetDepartmentIdsWithShiftDaysAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<int>());

			// The managing admin stays a member even when a test drops them from _active (which only takes them off the candidate list).
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string userId, int departmentId, bool _) =>
				_active.Contains(userId) || userId == Admin ? new DepartmentMember { DepartmentId = Dept, UserId = userId, IsAdmin = userId == Admin } : null);
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, AdminUsers = new List<string> { Admin }, TimeZone = "UTC" });
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(() => new HashSet<string>(_active, StringComparer.OrdinalIgnoreCase));
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(() => _names.Select(p =>
			{
				var parts = p.Value.Split(' ');
				return new PersonName { UserId = p.Key, FirstName = parts[0], LastName = parts.Length > 1 ? parts[1] : string.Empty };
			}).ToList());
			_departments.Setup(d => d.GetActiveAdminsForDepartmentAsync(Dept)).ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = Admin } });

			_groups = new Mock<IDepartmentGroupsService>();
			_groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(() => new Dictionary<string, int>(_groupOf));
			_groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(() => _groupAdmins.ToList());
			_groups.Setup(g => g.GetGroupByIdAsync(It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((int id, bool _) => id == Station1 || id == Station2 ? new DepartmentGroup { DepartmentGroupId = id, DepartmentId = Dept, Name = "Station " + id } : null);

			_roles = new Mock<IPersonnelRolesService>();
			_roles.Setup(r => r.GetAllRolesForUsersInDepartmentAsync(Dept)).ReturnsAsync(() => new Dictionary<string, List<PersonnelRole>>(_rolesOf));
			_roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
			_roles.Setup(r => r.GetRoleByIdAsync(It.IsAny<int>()))
				.ReturnsAsync((int id) => new PersonnelRole { PersonnelRoleId = id, DepartmentId = Dept, Name = id == Firefighter ? "Firefighter" : "Captain" });

			_permissions = new Mock<IPermissionsService>();
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ManageVacancies)).ReturnsAsync(() => _permission);

			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsVacancies, Dept, true, null)).ReturnsAsync(true);

			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings());
			_settings.Setup(s => s.GetVacancyDeliveryPolicyAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => _policy);
			_settings.Setup(s => s.SetVacancyDeliveryPolicyAsync(Dept, It.IsAny<VacancyDeliveryPolicy>(), It.IsAny<CancellationToken>()))
				.Callback<int, VacancyDeliveryPolicy, CancellationToken>((_, p, _) => _policy = p).ReturnsAsync(new DepartmentSetting());

			_shifts = new Mock<IShiftsService>();
			_shifts.Setup(s => s.GetShiftByIdAsync(ShiftId)).ReturnsAsync(new Shift
			{
				ShiftId = ShiftId, DepartmentId = Dept, Name = "A Shift",
				Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = Station1 }, new ShiftGroup { DepartmentGroupId = Station2 } }
			});
			_shifts.Setup(s => s.AssignUserToShiftDayAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
				.ReturnsAsync(ShiftActionResult<ShiftSignup>.Ok(new ShiftSignup()));

			_leave = new Mock<IMemberLeaveService>();
			_leave.Setup(l => l.GetOffDutyOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(() => _leaves.ToList());

			_events = new Mock<IEventAggregator>();
			_limiter = new Mock<IDepartmentAbuseLimiter>();
			_limiter.Setup(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_events.Setup(e => e.SendMessage(It.IsAny<VacancyWorkflowEvent>())).Callback<VacancyWorkflowEvent>(e => { lock (_gate) _workflow.Add(e); });
			_events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback<AuditEvent>(e => { lock (_gate) _audits.Add(e); });

			_roster = new Mock<IRosterService>();
			_roster.Setup(r => r.GetPolicyAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new ShiftRosterPolicy());
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new RosterWindow { DepartmentId = Dept, Segments = _segments.ToList() });

			_positions = new Mock<IShiftPositionsService>();
			_positions.Setup(p => p.GetPositionsAsync(Dept, It.IsAny<int>())).ReturnsAsync(new List<ShiftPosition>());
			_positions.Setup(p => p.GetCoveragesAsync(Dept)).ReturnsAsync(() => _coverages.ToList());

			_availability = new Mock<IMemberAvailabilityService>();
			_availability.Setup(a => a.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_availability.Setup(a => a.GetWindowsAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>())).ReturnsAsync(() => _windows.ToList());
			_availability.Setup(a => a.GetAvailableForAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(() => _availableFor.ToList());

			_labor = new Mock<ILaborRulesService>();
			_labor.Setup(l => l.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_labor.Setup(l => l.CheckAsync(It.IsAny<LaborRuleCheckInput>(), It.IsAny<CancellationToken>())).ReturnsAsync((LaborRuleCheckInput input, CancellationToken _) =>
				_laborResults.TryGetValue(input.UserId, out var result) ? result : LaborRuleCheckResult.None);

			_coverage = new Mock<IShiftCoverageService>();
			_certifications = new Mock<ICertificationService>();

			_outreach = new Mock<IShiftOutreachService>();
			_outreach.Setup(o => o.GetBudgetAsync(Dept, It.IsAny<DateTime>())).ReturnsAsync(() => new OutreachBudget
			{
				Policy = _policy,
				MonthlySmsUsed = _monthlySmsUsed,
				QuietNow = _quiet
			});
			_outreach.Setup(o => o.GetReachableChannelsAsync(Dept, It.IsAny<string>())).ReturnsAsync((int _, string userId) =>
				_reachable.TryGetValue(userId, out var channels) ? channels : (int)(OutreachChannels.Push | OutreachChannels.Sms));
			_outreach.Setup(o => o.SendAsync(It.IsAny<OutreachRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync((OutreachRequest request, CancellationToken _) =>
			{
				lock (_gate)
					_sent.Add(request);
				var channels = (OutreachChannels)request.Channels;
				return new OutreachResult
				{
					ChannelsDelivered = request.Channels,
					Pushes = channels.HasFlag(OutreachChannels.Push) ? 1 : 0,
					Sms = channels.HasFlag(OutreachChannels.Sms) ? 1 : 0,
					VoiceCalls = channels.HasFlag(OutreachChannels.Voice) ? 1 : 0,
					Emails = channels.HasFlag(OutreachChannels.Email) ? 1 : 0
				};
			});

			_communication = new Mock<ICommunicationService>();

			SetUpHiring();
			var admission = new Mock<IShiftAdmissionService>();
			admission.Setup(x => x.TryFillAsync(It.IsAny<StaffingVacancy>(), It.IsAny<string>(), It.IsAny<Func<Task<bool>>>(), It.IsAny<CancellationToken>()))
				.Returns((StaffingVacancy _, string _, Func<Task<bool>> fill, CancellationToken _) => fill());
			_service = new VacancyService(_vacancyRows, _campaignRows, _offerRows, _log, _checkpoints, _timeOff.Object, _alerts.Object, _departments.Object,
				_groups.Object, _roles.Object, _permissions.Object, _flags.Object, _settings.Object, _shifts.Object, _leave.Object,
				new Mock<IUserProfileService>().Object, _events.Object, new Lazy<IRosterService>(() => _roster.Object),
				new Lazy<IShiftPositionsService>(() => _positions.Object), new Lazy<IMemberAvailabilityService>(() => _availability.Object),
				new Lazy<ILaborRulesService>(() => _labor.Object), new Lazy<IShiftCoverageService>(() => _coverage.Object),
				new Lazy<ICertificationService>(() => _certifications.Object), new Lazy<IShiftOutreachService>(() => _outreach.Object),
				new Lazy<ICommunicationService>(() => _communication.Object), new Lazy<ICallbackListService>(() => _hiring), admission.Object, _limiter.Object);
		}

		// ---------------------------------------------------------------- helpers

		private void Member(string userId, string name, int? group = null, int role = Firefighter, int reachable = (int)(OutreachChannels.Push | OutreachChannels.Sms))
		{
			_active.Add(userId);
			_names[userId] = name;
			if (group.HasValue)
				_groupOf[userId] = group.Value;
			_rolesOf[userId] = role == 0 ? new List<PersonnelRole>() : new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = role, DepartmentId = Dept } };
			_reachable[userId] = reachable;
		}

		private StaffingVacancy Vacancy(int? group = Station1, int? role = Firefighter, string replaces = null, DateTime? starts = null, int source = (int)VacancySources.Manual)
		{
			var startsOn = starts ?? _start;
			return _vacancyRows.InsertAsync(new StaffingVacancy
			{
				DepartmentId = Dept,
				ShiftId = ShiftId,
				ShiftDayId = DayId,
				RoleId = role,
				DepartmentGroupId = group,
				StartsOnUtc = startsOn,
				EndsOnUtc = startsOn.AddHours(24),
				Cause = (int)VacancyCauses.Absence,
				Source = source,
				ReplacesUserId = replaces,
				Status = (int)VacancyStatuses.Open,
				CreatedOn = DateTime.UtcNow.AddHours(-1)
			}, CancellationToken.None, true).Result;
		}

		private static VacancyActor As(string userId) => new VacancyActor(userId, "10.0.0.1", "tests");

		private async Task<VacancyCampaign> StartAsync(StaffingVacancy vacancy, CampaignOptions options = null)
		{
			var outcome = await _service.StartCampaignAsync(Dept, vacancy.StaffingVacancyId, options ?? new CampaignOptions { WaveSize = 0 }, As(Admin));
			outcome.Error.Should().Be(VacancyErrors.None);
			return outcome.Value;
		}

		private VacancyOffer OfferOf(string userId) => _offerRows.All.Single(o => o.UserId == userId);

		private List<VacancyOfferActions> Actions() => _log.Snapshot().OrderBy(r => r.Sequence).Select(r => (VacancyOfferActions)r.Action).ToList();

		// ---------------------------------------------------------------- candidates

		[Test]
		public async Task Preview_filters_every_skip_reason_and_orders_available_then_group_then_name()
		{
			Member("u-avail", "Zed Zulu", Station2);
			Member("u-group", "Yan York", Station1);
			Member("u-amy", "Amy Able", Station2);
			Member("u-bob", "Bob Baker");
			Member("u-wes", "Wes West");
			Member("u-repl", "Ray Replaced", Station1);
			Member("u-nq", "Ned None", role: 0);
			Member("u-leave", "Lee Leave");
			Member("u-duty", "Dee Duty");
			Member("u-unav", "Una Unavailable");
			Member("u-nochan", "Nate Nochannel", reachable: 0);
			Member("u-tired", "Ty Tired");
			Member("u-reason", "Rex Reason");
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			_rolesOf[Admin] = new List<PersonnelRole>();
			var vacancy = Vacancy(replaces: "u-repl");
			_leaves.Add(new MemberLeavePeriod { DepartmentId = Dept, UserId = "u-leave", StartsOn = _start.AddDays(-1), EndsOn = _start.AddDays(3) });
			_segments.Add(new RosterSegment
			{
				DepartmentId = Dept, UserId = "u-duty", StartsOnUtc = _start.AddHours(-2), EndsOnUtc = _start.AddHours(2), State = RosterSegmentStates.Confirmed
			});
			_windows.Add(new AvailabilityWindow { UserId = "u-unav", Kind = (int)MemberAvailabilityKinds.Unavailable, StartsOnUtc = _start, EndsOnUtc = _start.AddHours(1) });
			_availableFor.Add(new AvailabilityWindow { UserId = "u-avail", Kind = (int)MemberAvailabilityKinds.Available, StartsOnUtc = _start, EndsOnUtc = _start.AddHours(24) });
			_laborResults["u-tired"] = new LaborRuleCheckResult { IsBlocked = true, Findings = { new LaborRuleFinding { Severity = 2 } } };
			_laborResults["u-reason"] = new LaborRuleCheckResult { NeedsReason = true, Findings = { new LaborRuleFinding { Severity = 1 } } };
			_laborResults["u-wes"] = new LaborRuleCheckResult { Findings = { new LaborRuleFinding { Severity = 0 } } };

			var outcome = await _service.PreviewCampaignAsync(Dept, vacancy.StaffingVacancyId, new CampaignOptions { WaveSize = 2, SmsCap = 3 }, Admin);

			outcome.Error.Should().Be(VacancyErrors.None);
			var preview = outcome.Value;
			preview.Candidates.Select(c => c.UserId).Should().Equal("u-avail", "u-group", "u-amy", "u-bob", "u-wes");
			preview.Candidates.Select(c => c.Wave).Should().Equal(1, 1, 2, 2, 3);
			preview.Candidates.Select(c => c.ListPosition).Should().Equal(1, 2, 3, 4, 5);
			preview.Candidates.Single(c => c.UserId == "u-wes").LaborWarning.Should().BeTrue();
			preview.Skipped.ToDictionary(c => c.UserId, c => c.SkipReason).Should().BeEquivalentTo(new Dictionary<string, VacancySkipReasons>
			{
				["u-repl"] = VacancySkipReasons.Excluded,
				["u-nq"] = VacancySkipReasons.NotQualified,
				[Admin] = VacancySkipReasons.NotQualified,
				["u-leave"] = VacancySkipReasons.OnLeave,
				["u-duty"] = VacancySkipReasons.Conflict,
				["u-unav"] = VacancySkipReasons.Unavailable,
				["u-nochan"] = VacancySkipReasons.NoChannel,
				["u-tired"] = VacancySkipReasons.NotRested,
				["u-reason"] = VacancySkipReasons.NotRested
			});
			preview.Waves.Should().Be(3);
			preview.EstimatedSms.Should().Be(5);
			preview.EstimatedPushes.Should().Be(5);
			preview.SmsCap.Should().Be(3);
			preview.SmsCapped.Should().BeTrue("five SMS go past the campaign cap of three");
			_offerRows.All.Should().BeEmpty("a preview writes nothing");
		}

		[Test]
		public async Task A_member_covering_the_seat_role_through_the_coverage_hierarchy_qualifies()
		{
			Member("u-capt", "Cal Captain", role: Captain);
			_coverages.Add(new PersonnelRoleCoverage { DepartmentId = Dept, RoleId = Captain, CoversRoleId = Firefighter });
			var vacancy = Vacancy();

			var preview = (await _service.PreviewCampaignAsync(Dept, vacancy.StaffingVacancyId, null, Admin)).Value;

			preview.Candidates.Select(c => c.UserId).Should().Contain("u-capt");
		}

		// ---------------------------------------------------------------- waves

		[Test]
		public async Task Start_snapshots_offers_sends_wave_one_and_the_worker_claims_each_later_wave_once()
		{
			Member("u1", "Al One");
			Member("u2", "Bo Two");
			Member("u3", "Cy Three");
			Member("u4", "Di Four");
			_rolesOf[Admin] = new List<PersonnelRole>();
			_rolesOf[GroupAdmin] = new List<PersonnelRole>();
			_rolesOf[Plain] = new List<PersonnelRole>();
			var vacancy = Vacancy();

			var campaign = await StartAsync(vacancy, new CampaignOptions { WaveSize = 2, WaveMinutes = 15 });

			var started = DateTime.UtcNow;
			_vacancyRows.Get(vacancy.StaffingVacancyId).Status.Should().Be((int)VacancyStatuses.Offering);
			campaign.CurrentWave.Should().Be(1);
			campaign.NextWaveOnUtc.Should().BeCloseTo(started.AddMinutes(15), TimeSpan.FromMinutes(1));
			_sent.Select(s => s.UserId).Should().Equal("u1", "u2");
			_sent.Should().OnlyContain(s => s.Kind == OutreachKinds.VacancyOffer && s.ShiftName == "A Shift" && s.SeatName == "Firefighter");
			_offerRows.All.Where(o => o.Status != (int)VacancyOfferStatuses.Skipped).Should().HaveCount(4)
				.And.OnlyContain(o => o.Token.Length == 32 && o.Token.All(ch => "0123456789abcdef".Contains(ch)));
			OfferOf("u3").Status.Should().Be((int)VacancyOfferStatuses.Queued);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.CampaignStarted && a.After.Contains("\"VacancyCampaignId\":" + campaign.VacancyCampaignId));
			Actions().Should().StartWith(new[] { VacancyOfferActions.CampaignStarted });
			Actions().Count(a => a == VacancyOfferActions.Skipped).Should().Be(3, "the admin, group admin and plain member hold no role");
			Actions().Count(a => a == VacancyOfferActions.Offered).Should().Be(2);

			await _service.RunAsync(started.AddMinutes(5));
			_sent.Should().HaveCount(2, "wave 2 is not due yet");

			var due = started.AddMinutes(16);
			await Task.WhenAll(Task.Run(() => _service.RunAsync(due)), Task.Run(() => _service.RunAsync(due)));
			_sent.Select(s => s.UserId).Should().BeEquivalentTo(new[] { "u1", "u2", "u3", "u4" }, "two hosts never send one wave twice");
			_campaignRows.Get(campaign.VacancyCampaignId).CurrentWave.Should().Be(2);
			_campaignRows.Get(campaign.VacancyCampaignId).NextWaveOnUtc.Should().BeNull("wave 2 was the last");
		}

		[Test]
		public async Task Offers_time_out_as_no_answer_and_the_campaign_ends_exhausted_when_nobody_is_left()
		{
			Member("u1", "Al One");
			_active.Remove(Admin);
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			var vacancy = Vacancy();
			var campaign = await StartAsync(vacancy, new CampaignOptions { WaveSize = 0, OfferMinutes = 30 });

			await _service.RunAsync(DateTime.UtcNow.AddMinutes(31));

			OfferOf("u1").Status.Should().Be((int)VacancyOfferStatuses.NoAnswer);
			_campaignRows.Get(campaign.VacancyCampaignId).Status.Should().Be((int)VacancyCampaignStatuses.Exhausted);
			_vacancyRows.Get(vacancy.StaffingVacancyId).Status.Should().Be((int)VacancyStatuses.Open, "the seat is open again for another campaign or a hand fill");
			Actions().Should().Contain(VacancyOfferActions.NoAnswer).And.Contain(VacancyOfferActions.CampaignEnded);
		}

		// ---------------------------------------------------------------- caps and quiet hours

		[Test]
		public async Task The_campaign_sms_cap_drops_sms_for_later_offers_while_push_continues()
		{
			Member("u1", "Al One");
			Member("u2", "Bo Two");
			Member("u3", "Cy Three");
			_active.Remove(Admin);
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			var vacancy = Vacancy();

			var campaign = await StartAsync(vacancy, new CampaignOptions { WaveSize = 0, SmsCap = 1 });

			_sent.Should().HaveCount(3);
			_sent[0].Channels.Should().Be((int)(OutreachChannels.Push | OutreachChannels.Sms));
			_sent.Skip(1).Should().OnlyContain(s => s.Channels == (int)OutreachChannels.Push);
			_campaignRows.Get(campaign.VacancyCampaignId).SmsSent.Should().Be(1);
		}

		[Test]
		public async Task The_monthly_budget_counts_against_sms_as_the_campaign_cap_does()
		{
			Member("u1", "Al One");
			_active.Remove(Admin);
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			_monthlySmsUsed = _policy.MonthlySmsCap;
			var vacancy = Vacancy();

			await StartAsync(vacancy);

			_sent.Single().Channels.Should().Be((int)OutreachChannels.Push);
		}

		[Test]
		public async Task Quiet_hours_withhold_sms_hold_sms_only_members_and_send_them_once_quiet_ends()
		{
			Member("u1", "Al One");
			Member("u2", "Bo Two", reachable: (int)OutreachChannels.Sms);
			_active.Remove(Admin);
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			_quiet = true;
			var vacancy = Vacancy();

			await StartAsync(vacancy);

			_sent.Should().ContainSingle(s => s.UserId == "u1" && s.Channels == (int)OutreachChannels.Push);
			OfferOf("u2").Status.Should().Be((int)VacancyOfferStatuses.Queued, "SMS is the only way to reach the member and it is quiet");

			_quiet = false;
			await _service.RunAsync(DateTime.UtcNow.AddMinutes(1));

			_sent.Should().ContainSingle(s => s.UserId == "u2" && s.Channels == (int)OutreachChannels.Sms);
			OfferOf("u2").Status.Should().Be((int)VacancyOfferStatuses.Sent);
		}

		[Test]
		public async Task A_campaign_whose_caps_leave_no_channel_ends_cap_reached()
		{
			Member("u1", "Al One", reachable: (int)OutreachChannels.Sms);
			Member("u2", "Bo Two", reachable: (int)OutreachChannels.Sms);
			_active.Remove(Admin);
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			var vacancy = Vacancy();
			var campaign = await StartAsync(vacancy, new CampaignOptions { WaveSize = 1, WaveMinutes = 15, OfferMinutes = 60, SmsCap = 1 });
			var started = DateTime.UtcNow;

			await _service.RunAsync(started.AddMinutes(16));
			OfferOf("u2").Status.Should().Be((int)VacancyOfferStatuses.Bounced, "the one SMS the cap allows went to wave 1");
			_campaignRows.Get(campaign.VacancyCampaignId).IsRunning.Should().BeTrue("wave 1's offer is still open");

			await _service.RunAsync(started.AddMinutes(61));

			_campaignRows.Get(campaign.VacancyCampaignId).Status.Should().Be((int)VacancyCampaignStatuses.CapReached);
			_sent.Should().ContainSingle();
			_log.Snapshot().Should().Contain(r => r.Action == (int)VacancyOfferActions.CampaignEnded && r.ReasonCode == (int)VacancyCampaignStatuses.CapReached);
		}

		// ---------------------------------------------------------------- answers

		[Test]
		public async Task Accept_fills_assigns_withdraws_the_rest_and_a_later_accept_reads_too_late()
		{
			Member("u1", "Al One");
			Member("u2", "Bo Two");
			Member("u3", "Cy Three");
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			_rolesOf[Admin] = new List<PersonnelRole>();
			var vacancy = Vacancy();
			var campaign = await StartAsync(vacancy);

			var declined = await _service.RespondAsync(Dept, OfferOf("u1").VacancyOfferId, "u1", false, OutreachResponseChannels.Web);
			var filled = await _service.RespondByTokenAsync(OfferOf("u2").PushCode, true, OutreachResponseChannels.Push);
			var late = await _service.RespondByTokenAsync(OfferOf("u3").Token, true, OutreachResponseChannels.Sms);
			var again = await _service.RespondAsync(Dept, OfferOf("u1").VacancyOfferId, "u1", true, OutreachResponseChannels.Web);

			declined.Outcome.Should().Be(OfferResponseOutcomes.Declined);
			filled.Outcome.Should().Be(OfferResponseOutcomes.Filled);
			filled.Label.Should().Be("A Shift - Firefighter - Station 100");
			late.Outcome.Should().Be(OfferResponseOutcomes.TooLate);
			again.Outcome.Should().Be(OfferResponseOutcomes.AlreadyAnswered);

			var stored = _vacancyRows.Get(vacancy.StaffingVacancyId);
			stored.Status.Should().Be((int)VacancyStatuses.Filled);
			stored.FilledByUserId.Should().Be("u2");
			stored.FilledVia.Should().Be((int)VacancyFillMethods.Offer);
			_campaignRows.Get(campaign.VacancyCampaignId).Status.Should().Be((int)VacancyCampaignStatuses.Filled);
			OfferOf("u2").Status.Should().Be((int)VacancyOfferStatuses.Accepted);
			OfferOf("u2").ResponseChannel.Should().Be((int)OutreachResponseChannels.Push);
			OfferOf("u3").Status.Should().Be((int)VacancyOfferStatuses.TooLate);
			_shifts.Verify(s => s.AssignUserToShiftDayAsync(DayId, "u2", Station1, Admin, It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
			_roster.Verify(r => r.InvalidateAsync(Dept), Times.Once);
			_sent.Where(s => s.Kind == OutreachKinds.OfferOutcome).Select(s => (s.UserId, s.Won)).Should().BeEquivalentTo(new[] { ("u2", (bool?)true), ("u3", (bool?)false) });
			_workflow.Select(w => w.Change).Should().Equal(VacancyWorkflowChanges.OfferAccepted, VacancyWorkflowChanges.VacancyFilled);
			_workflow.Should().OnlyContain(w => w.VacancyCause == "Absence" && w.FilledByUserId == "u2" && w.FilledVia == "Offer");
			_workflow.Last().OffersSent.Should().Be(3);
			Actions().Should().ContainInOrder(VacancyOfferActions.Declined, VacancyOfferActions.Accepted, VacancyOfferActions.Filled, VacancyOfferActions.Withdrawn,
				VacancyOfferActions.CampaignEnded, VacancyOfferActions.TooLate);
		}

		[Test]
		public async Task Two_simultaneous_accepts_produce_exactly_one_fill()
		{
			Member("u1", "Al One");
			Member("u2", "Bo Two");
			_active.Remove(Admin);
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			var vacancy = Vacancy();
			await StartAsync(vacancy);
			using var barrier = new Barrier(2);
			_vacancyRows.BeforeFill = () => barrier.SignalAndWait(TimeSpan.FromSeconds(10));
			var first = OfferOf("u1");
			var second = OfferOf("u2");

			var results = await Task.WhenAll(
				Task.Run(() => _service.RespondAsync(Dept, first.VacancyOfferId, "u1", true, OutreachResponseChannels.Push)),
				Task.Run(() => _service.RespondAsync(Dept, second.VacancyOfferId, "u2", true, OutreachResponseChannels.Push)));

			results.Select(r => r.Outcome).Should().BeEquivalentTo(new[] { OfferResponseOutcomes.Filled, OfferResponseOutcomes.TooLate });
			var winner = results[0].Outcome == OfferResponseOutcomes.Filled ? "u1" : "u2";
			_vacancyRows.Get(vacancy.StaffingVacancyId).FilledByUserId.Should().Be(winner);
			_shifts.Verify(s => s.AssignUserToShiftDayAsync(DayId, It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()), Times.Once);
			_offerRows.All.Count(o => o.Status == (int)VacancyOfferStatuses.Accepted).Should().Be(1);
		}

		[Test]
		public async Task Accept_checks_the_roster_and_labor_block_again()
		{
			Member("u1", "Al One");
			Member("u2", "Bo Two");
			_active.Remove(Admin);
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			var vacancy = Vacancy();
			await StartAsync(vacancy);
			_segments.Add(new RosterSegment { DepartmentId = Dept, UserId = "u1", StartsOnUtc = _start, EndsOnUtc = _start.AddHours(8), State = RosterSegmentStates.Confirmed });
			_laborResults["u2"] = new LaborRuleCheckResult { IsBlocked = true };

			var conflict = await _service.RespondAsync(Dept, OfferOf("u1").VacancyOfferId, "u1", true, OutreachResponseChannels.Web);
			var blocked = await _service.RespondAsync(Dept, OfferOf("u2").VacancyOfferId, "u2", true, OutreachResponseChannels.Web);

			conflict.Outcome.Should().Be(OfferResponseOutcomes.Conflict);
			blocked.Outcome.Should().Be(OfferResponseOutcomes.Blocked);
			_vacancyRows.Get(vacancy.StaffingVacancyId).Status.Should().Be((int)VacancyStatuses.Offering);
		}

		[Test]
		public async Task A_token_answer_for_a_signed_in_member_must_be_their_own_offer()
		{
			Member("u1", "Al One");
			_active.Remove(Admin);
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			var vacancy = Vacancy();
			await StartAsync(vacancy);
			var token = OfferOf("u1").Token;

			(await _service.RespondByTokenAsync(Dept, token, "someone-else", true, OutreachResponseChannels.Api)).Outcome.Should().Be(OfferResponseOutcomes.NotFound);
			(await _service.RespondByTokenAsync(Dept + 1, token, "u1", true, OutreachResponseChannels.Api)).Outcome.Should().Be(OfferResponseOutcomes.NotFound);
			(await _service.RespondByTokenAsync("not-a-token", true, OutreachResponseChannels.Sms)).Outcome.Should().Be(OfferResponseOutcomes.NotFound);
			(await _service.RespondByTokenAsync(Dept, token, "U1", true, OutreachResponseChannels.Api)).Outcome.Should().Be(OfferResponseOutcomes.Filled);
		}

		// ---------------------------------------------------------------- manager actions

		[Test]
		public async Task Fill_by_hand_goes_through_the_labor_gate_assigns_and_ends_the_running_campaign()
		{
			Member("u1", "Al One");
			Member("u2", "Bo Two");
			_active.Remove(GroupAdmin);
			_active.Remove(Plain);
			_rolesOf[Admin] = new List<PersonnelRole>();
			var vacancy = Vacancy();
			var campaign = await StartAsync(vacancy);
			var needsReason = new LaborRuleGate
			{
				Items = { new LaborRuleGateItem { Outcome = LaborRuleGateOutcomes.ReasonRequired, Result = new LaborRuleCheckResult { NeedsReason = true } } }
			};
			var proceeds = new LaborRuleGate
			{
				Reason = "covering",
				Items = { new LaborRuleGateItem { Outcome = LaborRuleGateOutcomes.Proceed, Result = new LaborRuleCheckResult { NeedsReason = true } } }
			};
			_labor.Setup(l => l.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), Admin, null, It.IsAny<CancellationToken>())).ReturnsAsync(needsReason);
			_labor.Setup(l => l.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), Admin, "covering", It.IsAny<CancellationToken>())).ReturnsAsync(proceeds);

			(await _service.FillVacancyAsync(Dept, vacancy.StaffingVacancyId, "u1", VacancyReasonCodes.None, null, As(Admin))).Error
				.Should().Be(VacancyErrors.InvalidReason);
			var refused = await _service.FillVacancyAsync(Dept, vacancy.StaffingVacancyId, "u1", VacancyReasonCodes.SupervisorAssigned, null, As(Admin));
			refused.Error.Should().Be(VacancyErrors.LaborRuleReasonRequired);
			refused.LaborGate.Should().BeSameAs(needsReason);

			var outcome = await _service.FillVacancyAsync(Dept, vacancy.StaffingVacancyId, "u1", VacancyReasonCodes.SupervisorAssigned, "covering", As(Admin));

			outcome.Error.Should().Be(VacancyErrors.None);
			_vacancyRows.Get(vacancy.StaffingVacancyId).FilledVia.Should().Be((int)VacancyFillMethods.Manual);
			_labor.Verify(l => l.CompleteGateAsync(proceeds, Admin, It.IsAny<CancellationToken>()), Times.Once);
			_labor.Verify(l => l.GateAsync(It.Is<IEnumerable<LaborRuleCheckInput>>(inputs => inputs.Single().SubjectKind == "Vacancy"
				&& inputs.Single().StartsOnUtc == vacancy.StartsOnUtc && inputs.Single().EndsOnUtc == vacancy.EndsOnUtc),
				Admin, "covering", It.IsAny<CancellationToken>()), Times.Once);
			_shifts.Verify(s => s.AssignUserToShiftDayAsync(DayId, "u1", Station1, Admin, It.IsAny<CancellationToken>(), "covering"), Times.Once);
			_campaignRows.Get(campaign.VacancyCampaignId).Status.Should().Be((int)VacancyCampaignStatuses.Filled);
			OfferOf("u2").Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.VacancyFilledManually && a.TargetUserId == "u1" && a.IpAddress == "10.0.0.1"
			                                    && a.After.Contains("\"StaffingVacancyId\":" + vacancy.StaffingVacancyId));
			_log.Snapshot().Should().Contain(r => r.Action == (int)VacancyOfferActions.FilledManually && r.UserId == "u1"
			                                      && r.ReasonCode == (int)VacancyReasonCodes.SupervisorAssigned && r.ActorUserId == Admin);
			_workflow.Should().ContainSingle(w => w.Change == VacancyWorkflowChanges.VacancyFilled && w.FilledVia == "Manual");
		}

		[Test]
		public async Task Fill_by_hand_refuses_a_rostered_member_and_the_member_whose_seat_it_is()
		{
			Member("u1", "Al One");
			Member("u2", "Bo Two");
			var vacancy = Vacancy(replaces: "u2");
			_segments.Add(new RosterSegment { DepartmentId = Dept, UserId = "u1", StartsOnUtc = _start, EndsOnUtc = _start.AddHours(8), State = RosterSegmentStates.Confirmed });

			(await _service.FillVacancyAsync(Dept, vacancy.StaffingVacancyId, "u1", VacancyReasonCodes.Other, null, As(Admin))).Error.Should().Be(VacancyErrors.Conflict);
			(await _service.FillVacancyAsync(Dept, vacancy.StaffingVacancyId, "u2", VacancyReasonCodes.Other, null, As(Admin))).Error.Should().Be(VacancyErrors.InvalidMember);
			_vacancyRows.Get(vacancy.StaffingVacancyId).Status.Should().Be((int)VacancyStatuses.Open);
		}

		[Test]
		public async Task Cancel_needs_a_reason_stops_the_campaign_withdraws_offers_and_is_audited()
		{
			Member("u1", "Al One");
			var vacancy = Vacancy();
			var campaign = await StartAsync(vacancy);

			(await _service.CancelVacancyAsync(Dept, vacancy.StaffingVacancyId, VacancyReasonCodes.None, As(Admin))).Error.Should().Be(VacancyErrors.InvalidReason);
			var outcome = await _service.CancelVacancyAsync(Dept, vacancy.StaffingVacancyId, VacancyReasonCodes.CoveredAnotherWay, As(Admin));

			outcome.Error.Should().Be(VacancyErrors.None);
			outcome.Value.Status.Should().Be((int)VacancyStatuses.Cancelled);
			outcome.Value.ReasonCode.Should().Be((int)VacancyReasonCodes.CoveredAnotherWay);
			_campaignRows.Get(campaign.VacancyCampaignId).Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			OfferOf("u1").Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.VacancyCancelled);
			Actions().Should().ContainInOrder(VacancyOfferActions.Withdrawn, VacancyOfferActions.CampaignStopped, VacancyOfferActions.VacancyCancelled);
		}

		[Test]
		public async Task Stop_withdraws_open_offers_and_opens_the_vacancy_again()
		{
			Member("u1", "Al One");
			var vacancy = Vacancy();
			var campaign = await StartAsync(vacancy);

			var outcome = await _service.StopCampaignAsync(Dept, vacancy.StaffingVacancyId, VacancyReasonCodes.NoLongerNeeded, As(Admin));

			outcome.Error.Should().Be(VacancyErrors.None);
			outcome.Value.Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			_vacancyRows.Get(vacancy.StaffingVacancyId).Status.Should().Be((int)VacancyStatuses.Open);
			OfferOf("u1").Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.CampaignStopped && a.After.Contains("\"VacancyCampaignId\":" + campaign.VacancyCampaignId));
			(await _service.StopCampaignAsync(Dept, vacancy.StaffingVacancyId, VacancyReasonCodes.None, As(Admin))).Error.Should().Be(VacancyErrors.NoCampaign);
			(await _service.RespondAsync(Dept, OfferOf("u1").VacancyOfferId, "u1", true, OutreachResponseChannels.Web)).Outcome
				.Should().Be(OfferResponseOutcomes.Expired, "a withdrawn offer of a stopped campaign is not taken");
		}

		[Test]
		public async Task Open_by_hand_is_audited_logged_and_raises_vacancy_created()
		{
			var outcome = await _service.OpenVacancyAsync(new VacancyOpenInput
			{
				DepartmentId = Dept, StartsOnUtc = _start, EndsOnUtc = _start.AddHours(12), DepartmentGroupId = Station1, RoleId = Firefighter,
				Cause = (int)VacancyCauses.Event
			}, As(Admin));

			outcome.Error.Should().Be(VacancyErrors.None);
			outcome.Value.Source.Should().Be((int)VacancySources.Manual);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.VacancyCreatedManually && a.After.Contains("\"StaffingVacancyId\":" + outcome.Value.StaffingVacancyId));
			_workflow.Should().ContainSingle(w => w.Change == VacancyWorkflowChanges.VacancyCreated && w.VacancyCause == "Event");
			Actions().Should().Equal(VacancyOfferActions.VacancyOpened);
			(await _service.OpenVacancyAsync(new VacancyOpenInput { DepartmentId = Dept, StartsOnUtc = _start, EndsOnUtc = _start.AddDays(15) }, As(Admin))).Error
				.Should().Be(VacancyErrors.InvalidWindow);
			(await _service.OpenVacancyAsync(new VacancyOpenInput { DepartmentId = Dept, StartsOnUtc = DateTime.UtcNow.AddHours(-1), EndsOnUtc = _start }, As(Admin))).Error
				.Should().Be(VacancyErrors.AlreadyStarted);
		}

		// ---------------------------------------------------------------- permission and group lock

		[Test]
		public async Task A_group_locked_holder_works_only_their_own_groups_vacancies()
		{
			_permission = new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ManageVacancies, Action = (int)PermissionActions.DepartmentAndGroupAdmins, LockToGroup = true };
			VacancyOpenInput Input(int? group) => new VacancyOpenInput { DepartmentId = Dept, StartsOnUtc = _start, EndsOnUtc = _start.AddHours(12), DepartmentGroupId = group };

			var access = await _service.GetAccessAsync(Dept, GroupAdmin);
			access.CanManageAny.Should().BeTrue();
			access.CanManageDepartment.Should().BeFalse();
			(await _service.OpenVacancyAsync(Input(Station1), As(GroupAdmin))).Error.Should().Be(VacancyErrors.None);
			(await _service.OpenVacancyAsync(Input(Station2), As(GroupAdmin))).Error.Should().Be(VacancyErrors.NotAllowed);
			(await _service.OpenVacancyAsync(Input(null), As(GroupAdmin))).Error.Should().Be(VacancyErrors.NotAllowed);
			var other = Vacancy(group: Station2);
			(await _service.GetVacanciesAsync(Dept, GroupAdmin, null)).Should().OnlyContain(v => v.DepartmentGroupId == Station1).And.HaveCount(1);
			(await _service.GetVacancyAsync(Dept, other.StaffingVacancyId, GroupAdmin)).Should().BeNull();
			(await _service.SaveDeliveryPolicyAsync(Dept, new VacancyDeliveryPolicy(), As(GroupAdmin))).Error.Should().Be(VacancyErrors.NotAllowed);
			(await _service.VerifyChainAsync(Dept, GroupAdmin)).Error.Should().Be(VacancyErrors.NotAllowed);

			(await _service.OpenVacancyAsync(Input(Station1), As(Plain))).Error.Should().Be(VacancyErrors.NotAllowed);
			(await _service.GetVacanciesAsync(Dept, Plain, null)).Should().BeEmpty();

			_permission.LockToGroup = false;
			(await _service.OpenVacancyAsync(Input(Station2), As(GroupAdmin))).Error.Should().Be(VacancyErrors.None);
		}

		[Test]
		public async Task The_delivery_policy_is_saved_normalized_and_audited_by_department_wide_managers()
		{
			var outcome = await _service.SaveDeliveryPolicyAsync(Dept, new VacancyDeliveryPolicy { WaveSize = 9999, CampaignSmsCap = 5, AllowSms = true }, As(Admin));

			outcome.Error.Should().Be(VacancyErrors.None);
			outcome.Value.WaveSize.Should().Be(VacancyDeliveryPolicy.MaxWaveSize);
			_policy.CampaignSmsCap.Should().Be(5);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.VacancyDeliveryPolicyChanged && a.After.Contains("\"DepartmentId\":" + Dept));
		}

		[Test]
		public async Task Everything_is_off_while_the_flag_is_off()
		{
			_flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsVacancies, Dept, true, null)).ReturnsAsync(false);
			var vacancy = Vacancy();

			(await _service.GetAccessAsync(Dept, Admin)).Enabled.Should().BeFalse();
			(await _service.StartCampaignAsync(Dept, vacancy.StaffingVacancyId, null, As(Admin))).Error.Should().Be(VacancyErrors.Disabled);
			(await _service.OpenAutomaticAsync(new AutomaticVacancyRequest
			{
				DepartmentId = Dept, Source = VacancySources.TimeOff, DedupeKey = "TO:1:55:0:0", StartsOnUtc = _start, EndsOnUtc = _start.AddHours(1)
			})).Should().BeNull();
		}

		// ---------------------------------------------------------------- automatic vacancies

		[Test]
		public async Task An_automatic_vacancy_is_deduplicated_by_key_and_a_lost_insert_race_reads_already_open()
		{
			AutomaticVacancyRequest Request(string key) => new AutomaticVacancyRequest
			{
				DepartmentId = Dept, Source = VacancySources.TimeOff, Cause = VacancyCauses.Absence, SourceId = "1", DedupeKey = key, ShiftId = ShiftId, ShiftDayId = DayId,
				StartsOnUtc = _start, EndsOnUtc = _start.AddHours(24), ReplacesUserId = "u9"
			};

			var first = await _service.OpenAutomaticAsync(Request("TO:1:55:0:0"));
			var second = await _service.OpenAutomaticAsync(Request("TO:1:55:0:0"));
			second.StaffingVacancyId.Should().Be(first.StaffingVacancyId);
			_vacancyRows.All.Should().HaveCount(1);

			// Another host inserts the same key between this host's read and its insert: the unique index refuses, the row is read back.
			var original = _vacancyRows.InsertFault;
			_vacancyRows.InsertFault = v =>
			{
				_vacancyRows.InsertFault = original;
				_vacancyRows.InsertAsync(new StaffingVacancy
				{
					DepartmentId = Dept, DedupeKey = v.DedupeKey, StartsOnUtc = v.StartsOnUtc, EndsOnUtc = v.EndsOnUtc, Status = (int)VacancyStatuses.Open
				}, CancellationToken.None, true).Wait();
				return original(v);
			};
			var raced = await _service.OpenAutomaticAsync(Request("TO:2:55:0:0"));

			raced.Should().NotBeNull();
			_vacancyRows.All.Count(v => v.DedupeKey == "TO:2:55:0:0").Should().Be(1);
			_workflow.Count(w => w.Change == VacancyWorkflowChanges.VacancyCreated).Should().Be(1, "only the first open raised VacancyCreated");

			_policy.OpenFromAnalyzer = false;
			(await _service.OpenAutomaticAsync(new AutomaticVacancyRequest
			{
				DepartmentId = Dept, Source = VacancySources.Analyzer, DedupeKey = "AN:1:1", StartsOnUtc = _start, EndsOnUtc = _start.AddHours(1)
			})).Should().BeNull("the policy does not open analyzer vacancies");
		}

		[Test]
		public async Task Approved_time_off_over_a_rostered_seat_opens_a_vacancy_and_a_withdrawn_request_cancels_it()
		{
			var request = new TimeOffRequest
			{
				TimeOffRequestId = 31, DepartmentId = Dept, UserId = "u-off", StartsOnUtc = _start.AddHours(-12), EndsOnUtc = _start.AddDays(2),
				State = (int)TimeOffRequestStates.Approved
			};
			_alerts.Setup(a => a.GetDepartmentIdsWithShiftDaysAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<int> { Dept });
			_timeOff.Setup(t => t.GetOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<int>>(), null))
				.ReturnsAsync(() => request.State == (int)TimeOffRequestStates.Approved ? new List<TimeOffRequest> { request } : new List<TimeOffRequest>());
			_timeOff.Setup(t => t.GetForDepartmentAsync(Dept, 31)).ReturnsAsync(() => request);
			_segments.Add(new RosterSegment
			{
				DepartmentId = Dept, UserId = "u-off", ShiftId = ShiftId, ShiftDayId = DayId, GroupId = Station1, RoleId = Firefighter, StartsOnUtc = _start,
				EndsOnUtc = _start.AddHours(24), State = RosterSegmentStates.Confirmed, Source = RosterSegmentSources.Standing, OnLeave = true
			});
			var tick = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, 0, 0, DateTimeKind.Utc).AddHours(1);

			await _service.RunAsync(tick);
			await _service.RunAsync(tick.AddMinutes(10));

			var vacancy = _vacancyRows.All.Should().ContainSingle().Subject;
			vacancy.DedupeKey.Should().Be("TO:31:55:100:0");
			vacancy.Cause.Should().Be((int)VacancyCauses.Absence);
			vacancy.Source.Should().Be((int)VacancySources.TimeOff);
			vacancy.ReplacesUserId.Should().Be("u-off");
			vacancy.StartsOnUtc.Should().Be(_start);

			request.State = (int)TimeOffRequestStates.Withdrawn;
			await _service.RunAsync(tick.AddMinutes(20));

			var cancelled = _vacancyRows.Get(vacancy.StaffingVacancyId);
			cancelled.Status.Should().Be((int)VacancyStatuses.Cancelled);
			cancelled.ReasonCode.Should().Be((int)VacancyReasonCodes.MemberReturned);
		}

		[TestCase(-30, 0)] // filled after the analyzer last looked: the alert's shortfall still includes that seat
		[TestCase(-90, 1)] // filled before it looked: the shortfall is what is left
		public async Task A_seat_filled_from_another_source_since_the_analyzer_looked_is_not_opened_again(int filledMinutesAgo, int expected)
		{
			var now = DateTime.UtcNow;
			_policy.OpenFromAnalyzer = true;
			_coverage.Setup(c => c.IsEnabledAsync(Dept)).ReturnsAsync(true);
			_coverage.Setup(c => c.GetOpenAlertsAsync(Dept, It.IsAny<int>())).ReturnsAsync(new List<ShiftCoverageAlert>
			{
				new ShiftCoverageAlert
				{
					ShiftCoverageAlertId = 12, DepartmentId = Dept, ShiftId = ShiftId, ShiftDayId = DayId, DepartmentGroupId = Station1, RoleId = Firefighter,
					Required = 2, Filled = 1, StartsOnUtc = _start, EndsOnUtc = _start.AddHours(24), LastSeenOn = now.AddMinutes(-60)
				}
			});
			_vacancyRows.Change(Vacancy().StaffingVacancyId, v =>
			{
				v.Status = (int)VacancyStatuses.Filled;
				v.FilledOn = now.AddMinutes(filledMinutesAgo);
			});

			await _service.SyncAnalyzerAsync(Dept, _policy, now);

			_vacancyRows.All.Count(v => v.Source == (int)VacancySources.Analyzer).Should().Be(expected);
		}

		// ---------------------------------------------------------------- expiry and the unfilled alert

		[Test]
		public async Task Vacancy_unfilled_is_raised_once_at_the_policy_lead_and_a_started_vacancy_expires()
		{
			_policy.UnfilledAlertHours = 12;
			var now = DateTime.UtcNow;
			var near = Vacancy(starts: now.AddHours(10));
			var far = Vacancy(starts: now.AddHours(20));
			var started = Vacancy(starts: now.AddMinutes(1));

			await _service.RunAsync(now.AddMinutes(2));
			await _service.RunAsync(now.AddMinutes(3));

			_workflow.Where(w => w.Change == VacancyWorkflowChanges.VacancyUnfilled).Select(w => w.VacancyId)
				.Should().BeEquivalentTo(new int?[] { near.StaffingVacancyId, started.StaffingVacancyId });
			_vacancyRows.Get(near.StaffingVacancyId).UnfilledNotifiedOn.Should().NotBeNull();
			_vacancyRows.Get(far.StaffingVacancyId).UnfilledNotifiedOn.Should().BeNull();
			_vacancyRows.Get(started.StaffingVacancyId).Status.Should().Be((int)VacancyStatuses.Expired);
			_log.Snapshot().Should().ContainSingle(r => r.Action == (int)VacancyOfferActions.VacancyExpired && r.StaffingVacancyId == started.StaffingVacancyId);
		}

		// ---------------------------------------------------------------- the offer log

		private async Task AppendAsync(int count, int departmentId = Dept)
		{
			for (var i = 0; i < count; i++)
				await _log.AppendAsync(new VacancyOfferEvent
				{
					DepartmentId = departmentId, StaffingVacancyId = 1, UserId = "u" + i, Action = (int)VacancyOfferActions.Offered, OccurredUtc = DateTime.UtcNow
				});
		}

		[Test]
		public async Task The_offer_log_verifies_page_by_page_and_moves_the_checkpoint_to_the_tail()
		{
			await AppendAsync(2500);

			var status = await _service.VerifyDepartmentChainAsync(Dept, DateTime.UtcNow);

			status.IsBroken.Should().BeFalse();
			status.RowsChecked.Should().Be(2500);
			_checkpoints.Rows[Dept].Sequence.Should().Be(2500);
			_checkpoints.Rows[Dept].Hash.Should().Be(_log.Rows.Last().Hash);
		}

		[Test]
		public async Task A_changed_row_is_a_break_flagged_once_with_one_admin_notice()
		{
			await AppendAsync(5);
			await _service.VerifyDepartmentChainAsync(Dept, DateTime.UtcNow);
			_log.Rows.Single(r => r.Sequence == 3).UserId = "someone-else";

			var first = await _service.VerifyDepartmentChainAsync(Dept, DateTime.UtcNow);
			var second = await _service.VerifyDepartmentChainAsync(Dept, DateTime.UtcNow);

			first.IsBroken.Should().BeTrue();
			first.BrokenAtSequence.Should().Be(3);
			second.IsBroken.Should().BeTrue();
			_checkpoints.Rows[Dept].IsBroken.Should().BeTrue();
			_checkpoints.Rows[Dept].Sequence.Should().Be(5, "the checkpoint keeps its last good mark");
			_departments.Verify(d => d.GetActiveAdminsForDepartmentAsync(Dept), Times.Once, "one admin notice per break");
		}

		[Test]
		public async Task A_chain_shorter_than_its_checkpoint_or_another_hash_at_the_checkpoint_is_a_break()
		{
			await AppendAsync(5);
			await _service.VerifyDepartmentChainAsync(Dept, DateTime.UtcNow);
			_log.Rows.RemoveAll(r => r.Sequence == 5);

			(await _service.VerifyDepartmentChainAsync(Dept, DateTime.UtcNow)).BrokenAtSequence.Should().Be(5);

			// A rewritten tail whose own hash is consistent still differs from the checkpoint's.
			var rows = _log.Snapshot();
			var checkpoint = new VacancyOfferChainCheckpoint { DepartmentId = Dept, Sequence = 4, Hash = rows.Single(r => r.Sequence == 4).Hash };
			var forged = rows.Single(r => r.Sequence == 4);
			forged.UserId = "forged";
			forged.Hash = VacancyOfferChain.ComputeHash(forged);
			VacancyCampaignRules.Verify(Dept, new[] { rows }, checkpoint).BrokenAtSequence.Should().Be(4);
		}

		[Test]
		public async Task The_worker_verifies_each_department_weekly_and_the_detail_page_marks_tampered_rows()
		{
			await AppendAsync(3);
			var monday = new DateTime(2030, 1, 7, 9, 5, 0, DateTimeKind.Utc);

			await _service.RunAsync(monday);
			var verified = _checkpoints.Rows[Dept].VerifiedOn;
			await _service.RunAsync(monday.AddMinutes(10));

			_checkpoints.Rows[Dept].VerifiedOn.Should().Be(verified, "verified less than a week ago");
			await _service.RunAsync(monday.AddDays(7).AddMinutes(10));
			_checkpoints.Rows[Dept].VerifiedOn.Should().Be(monday.AddDays(7).AddMinutes(10));

			var vacancy = Vacancy();
			await _log.AppendAsync(new VacancyOfferEvent { DepartmentId = Dept, StaffingVacancyId = vacancy.StaffingVacancyId, Action = 0, OccurredUtc = DateTime.UtcNow });
			_log.Rows.Last().ActorUserId = "edited";
			var detail = await _service.GetVacancyAsync(Dept, vacancy.StaffingVacancyId, Admin);
			detail.TamperedSequences.Should().Equal(4L);
		}

		// ---------------------------------------------------------------- pure rules and the worker

		[Test]
		public void The_pure_rules_number_waves_bound_channels_and_count_analyzer_need()
		{
			VacancyCampaignRules.NewToken().Should().MatchRegex("^[0-9a-f]{32}$");
			VacancyCampaignRules.WaveFor(0, 0).Should().Be(1);
			VacancyCampaignRules.WaveFor(9, 0).Should().Be(1);
			VacancyCampaignRules.WaveFor(10, 10).Should().Be(2);
			const int all = (int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Voice | OutreachChannels.Email);
			VacancyCampaignRules.ChannelsNow(all, 0, 5, false).Should().Be((int)(OutreachChannels.Push | OutreachChannels.Voice | OutreachChannels.Email));
			VacancyCampaignRules.ChannelsNow(all, null, null, true).Should().Be((int)(OutreachChannels.Push | OutreachChannels.Email));
			VacancyCampaignRules.ChannelsUnderCaps((int)OutreachChannels.Sms, 0, null).Should().Be(0);
			VacancyCampaignRules.Remaining(0, 50).Should().BeNull("0 is no cap");
			VacancyCampaignRules.Least(3, null).Should().Be(3);
			var now = new DateTime(2030, 1, 1, 8, 0, 0, DateTimeKind.Utc);
			VacancyCampaignRules.OfferExpiry(now, 60, now.AddMinutes(30)).Should().Be(now.AddMinutes(30), "an offer never outlives the seat's start");
			VacancyCampaignRules.OfferExpiry(now, 60, now.AddHours(5)).Should().Be(now.AddMinutes(60));
			VacancyCampaignRules.NextWaveOn(2, 2, now, 15).Should().BeNull();
			VacancyCampaignRules.AnalyzerKeyIndex(VacancyCampaignRules.AnalyzerKey(12, 3)).Should().Be(3);
			VacancyCampaignRules.TimeOffKey(5, 55, null, 9).Should().Be("TO:5:55:0:9");

			var seen = now;
			var rows = new List<StaffingVacancy>
			{
				new StaffingVacancy { Status = (int)VacancyStatuses.Open, CreatedOn = now },
				new StaffingVacancy { Status = (int)VacancyStatuses.Filled, FilledOn = seen.AddMinutes(5), CreatedOn = now },
				new StaffingVacancy { Status = (int)VacancyStatuses.Filled, FilledOn = seen.AddMinutes(-5), CreatedOn = now },
				new StaffingVacancy { Status = (int)VacancyStatuses.Cancelled, UpdatedByUserId = "person", UpdatedOn = now.AddMinutes(1), CreatedOn = now }
			};
			VacancyCampaignRules.AnalyzerNeed(5, seen, rows).Should().Be(2, "open, a fill the analyzer has not seen and a person's cancel all count");
		}

		[Test]
		public async Task Worker_106_runs_recall_even_when_the_vacancy_pass_fails()
		{
			var vacancies = new Mock<IVacancyService>();
			vacancies.Setup(v => v.RunAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));
			var recalls = new Mock<IRecallService>();
			recalls.Setup(r => r.RunAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(3);

			var result = await ShiftCallbacksLogic.Process(vacancies.Object, recalls.Object, DateTime.UtcNow, CancellationToken.None);

			result.Item1.Should().BeFalse();
			result.Item2.Should().Contain("boom").And.Contain("recalls: 3 changes");
			recalls.Verify(r => r.RunAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
		}
	}
}
