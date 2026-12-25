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
using Resgrid.Model.LaborRules;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.LaborRules;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 labor rules through LaborRulesService: Manage (148) and Override (149, group lock) access, never overriding for oneself,
	/// version bumps and audits on every change, the 28-day activation preview, checks over the member's roster, the gate in front of
	/// sign-up/assignment/trade, override rows with sealed reasons (never in the audit), the overrides log by viewer, opt-outs, and the
	/// rule that the flag off or a failing checker never stops scheduling.
	/// </summary>
	[TestFixture]
	public class LaborRulesServiceTests
	{
		private const int Dept = 7;
		private const string Admin = "admin-1";
		private const string Manager = "manager-1";
		private const string Overrider = "over-1";
		private const string Member = "member-1";
		private const string Peer = "peer-1";
		private const string Outsider = "outsider-1";
		private const int ManageRole = 81;
		private const int OverrideRole = 82;

		private Mock<ILaborRuleSetsRepository> _sets;
		private Mock<ILaborRulesRepository> _rules;
		private Mock<ILaborRuleOverridesRepository> _overrides;
		private Mock<ILaborRuleOptOutsRepository> _optOuts;
		private Mock<IMemberLaborClassesRepository> _classes;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IPermissionsService> _permissions;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IShiftsService> _shifts;
		private Mock<IRosterService> _roster;
		private Mock<IProtectedWriteService> _protectedWrite;
		private Mock<IProtectedReadService> _protectedRead;
		private Mock<IEventAggregator> _events;
		private Mock<IUnitOfWork> _unitOfWork;

		private List<LaborRuleSet> _setRows;
		private List<LaborRule> _ruleRows;
		private List<LaborRuleOverride> _overrideRows;
		private List<LaborRuleOptOut> _optOutRows;
		private List<MemberLaborClass> _classRows;
		private List<RosterSegment> _segments;
		private List<AuditEvent> _audits;
		private List<LaborRuleWorkflowEvent> _raised;
		private List<(int Id, string Reason, bool IsProtected, int CatalogVersion)> _reasons;
		private Permission _overridePermission;
		private bool _flagOn;
		private LaborRulesService _service;

		private static readonly DateTime Today = DateTime.UtcNow.Date;

		[SetUp]
		public void SetUp()
		{
			_sets = new Mock<ILaborRuleSetsRepository>();
			_rules = new Mock<ILaborRulesRepository>();
			_overrides = new Mock<ILaborRuleOverridesRepository>();
			_optOuts = new Mock<ILaborRuleOptOutsRepository>();
			_classes = new Mock<IMemberLaborClassesRepository>();
			_departments = new Mock<IDepartmentsService>();
			_groups = new Mock<IDepartmentGroupsService>();
			_roles = new Mock<IPersonnelRolesService>();
			_permissions = new Mock<IPermissionsService>();
			_settings = new Mock<IDepartmentSettingsService>();
			_flags = new Mock<IFeatureToggleService>();
			_shifts = new Mock<IShiftsService>();
			_roster = new Mock<IRosterService>();
			_protectedWrite = new Mock<IProtectedWriteService>();
			_protectedRead = new Mock<IProtectedReadService>();
			_events = new Mock<IEventAggregator>();
			_unitOfWork = new Mock<IUnitOfWork>();

			_setRows = new List<LaborRuleSet>();
			_ruleRows = new List<LaborRule>();
			_overrideRows = new List<LaborRuleOverride>();
			_optOutRows = new List<LaborRuleOptOut>();
			_classRows = new List<MemberLaborClass>();
			_segments = new List<RosterSegment>();
			_audits = new List<AuditEvent>();
			_raised = new List<LaborRuleWorkflowEvent>();
			_reasons = new List<(int, string, bool, int)>();
			_flagOn = true;

			_flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsLaborRules, Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(() => _flagOn);
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "Eastern Standard Time", ManagingUserId = "owner" });
			foreach (var user in new[] { Admin, Manager, Overrider, Member, Peer, Outsider })
				_departments.Setup(d => d.GetDepartmentMemberAsync(user, Dept, It.IsAny<bool>()))
					.ReturnsAsync(new DepartmentMember { DepartmentId = Dept, UserId = user, IsAdmin = user == Admin });
			_groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept))
				.ReturnsAsync(new Dictionary<string, int> { [Overrider] = 5, [Member] = 5, [Peer] = 5, [Outsider] = 6, [Manager] = 6 });
			_groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember>());
			_roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
			_roles.Setup(r => r.GetRolesForUserAsync(Manager, Dept)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = ManageRole, DepartmentId = Dept } });
			_roles.Setup(r => r.GetRolesForUserAsync(Overrider, Dept)).ReturnsAsync(new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = OverrideRole, DepartmentId = Dept } });
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ManageLaborRules)).ReturnsAsync(new Permission
			{
				DepartmentId = Dept, PermissionType = (int)PermissionTypes.ManageLaborRules, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = ManageRole.ToString()
			});
			_overridePermission = new Permission
			{
				DepartmentId = Dept, PermissionType = (int)PermissionTypes.OverrideLaborRules, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles,
				Data = OverrideRole.ToString(), LockToGroup = true
			};
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.OverrideLaborRules)).ReturnsAsync(() => _overridePermission);

			_sets.Setup(s => s.GetForDepartmentAsync(Dept)).ReturnsAsync(() => _setRows.ToList());
			_sets.Setup(s => s.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int d, int id) => _setRows.FirstOrDefault(s => s.LaborRuleSetId == id));
			_sets.Setup(s => s.InsertAsync(It.IsAny<LaborRuleSet>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((LaborRuleSet s, CancellationToken c, bool f) => { s.LaborRuleSetId = 100 + _setRows.Count; _setRows.Add(s); return s; });
			_sets.Setup(s => s.UpdateAsync(It.IsAny<LaborRuleSet>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((LaborRuleSet s, CancellationToken c, bool f) => s);
			// The conditional activation as the database runs it: still inactive, live and at the version the preview evaluated.
			_sets.Setup(s => s.TryActivateAsync(Dept, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, int id, int expected, string user, DateTime now, CancellationToken c) =>
				{
					var row = _setRows.FirstOrDefault(s => s.LaborRuleSetId == id);
					if (row == null || row.IsActive || row.IsDeleted || row.Version != expected)
						return false;
					row.IsActive = true;
					row.Version++;
					row.UpdatedOn = now;
					row.UpdatedByUserId = user;
					return true;
				});
			_rules.Setup(r => r.GetForSetAsync(Dept, It.IsAny<int>())).ReturnsAsync((int d, int id) => _ruleRows.Where(r => r.LaborRuleSetId == id).ToList());
			_rules.Setup(r => r.GetForDepartmentAsync(Dept)).ReturnsAsync(() => _ruleRows.ToList());
			_rules.Setup(r => r.InsertAsync(It.IsAny<LaborRule>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((LaborRule r, CancellationToken c, bool f) => { r.LaborRuleId = 500 + _ruleRows.Count; _ruleRows.Add(r); return r; });
			_rules.Setup(r => r.UpdateAsync(It.IsAny<LaborRule>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((LaborRule r, CancellationToken c, bool f) => r);
			_overrides.Setup(o => o.InsertAsync(It.IsAny<LaborRuleOverride>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((LaborRuleOverride o, CancellationToken c, bool f) => { o.LaborRuleOverrideId = 900 + _overrideRows.Count; _overrideRows.Add(o); return o; });
			_overrides.Setup(o => o.SetReasonAsync(Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.Callback((int d, int id, string reason, bool isProtected, int version, CancellationToken c) => _reasons.Add((id, reason, isProtected, version)))
				.ReturnsAsync(true);
			// Fresh rows on every read, as the database gives them.
			_overrides.Setup(o => o.GetForDepartmentAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ReturnsAsync(() => _overrideRows.Select(Copy).ToList());
			_optOuts.Setup(o => o.GetForDepartmentAsync(Dept)).ReturnsAsync(() => _optOutRows.ToList());
			_optOuts.Setup(o => o.GetForUserAsync(Dept, It.IsAny<string>())).ReturnsAsync((int d, string u) => _optOutRows.Where(o => o.UserId == u).ToList());
			_optOuts.Setup(o => o.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int d, int id) => _optOutRows.FirstOrDefault(o => o.LaborRuleOptOutId == id));
			_optOuts.Setup(o => o.InsertAsync(It.IsAny<LaborRuleOptOut>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((LaborRuleOptOut o, CancellationToken c, bool f) => { o.LaborRuleOptOutId = 700 + _optOutRows.Count; _optOutRows.Add(o); return o; });
			_optOuts.Setup(o => o.UpdateAsync(It.IsAny<LaborRuleOptOut>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((LaborRuleOptOut o, CancellationToken c, bool f) => o);
			_classes.Setup(c => c.GetForDepartmentAsync(Dept)).ReturnsAsync(() => _classRows.ToList());
			_classes.Setup(c => c.GetForUserAsync(Dept, It.IsAny<string>())).ReturnsAsync((int d, string u) => _classRows.Where(c => c.UserId == u).ToList());
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new RosterWindow { DepartmentId = Dept, Segments = _segments.ToList() });

			// A protected department: the reason is sealed in place and the row marked.
			SealWith(ProtectedWriteResult.Allowed(true, true), "rgdp:sealed");

			_events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback((AuditEvent a) => _audits.Add(a));
			_events.Setup(e => e.SendMessage(It.IsAny<LaborRuleWorkflowEvent>())).Callback((LaborRuleWorkflowEvent e) => _raised.Add(e));

			_service = new LaborRulesService(_sets.Object, _rules.Object, _overrides.Object, _optOuts.Object, _classes.Object, _departments.Object,
				_groups.Object, _roles.Object, _permissions.Object, _settings.Object, _flags.Object, new Lazy<IShiftsService>(() => _shifts.Object),
				new Lazy<IRosterService>(() => _roster.Object), new Lazy<IProtectedWriteService>(() => _protectedWrite.Object),
				new Lazy<IProtectedReadService>(() => _protectedRead.Object), new Mock<IProtectedGrantContext>().Object, _events.Object, _unitOfWork.Object);
		}

		private static LaborRuleOverride Copy(LaborRuleOverride o) => new LaborRuleOverride
		{
			LaborRuleOverrideId = o.LaborRuleOverrideId, DepartmentId = o.DepartmentId, LaborRuleSetId = o.LaborRuleSetId, RuleSetVersion = o.RuleSetVersion,
			LaborRuleId = o.LaborRuleId, Kind = o.Kind, Severity = o.Severity, Point = o.Point, SubjectUserId = o.SubjectUserId, SubjectKind = o.SubjectKind,
			SubjectId = o.SubjectId, Measure = o.Measure, Reason = o.Reason, IsProtected = o.IsProtected, ProtectedCatalogVersion = o.ProtectedCatalogVersion,
			OverriddenByUserId = o.OverriddenByUserId, OverriddenOn = o.OverriddenOn
		};

		private void SealWith(ProtectedWriteResult result, string sealedValue)
		{
			_protectedWrite.Setup(p => p.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<LaborRuleOverride>(), It.IsAny<LaborRuleOverride>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<LaborRuleOverride, string> Get, Action<LaborRuleOverride, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback((int d, LaborRuleOverride row, LaborRuleOverride existing, string key, IReadOnlyDictionary<string, (Func<LaborRuleOverride, string> Get, Action<LaborRuleOverride, string> Set)> accessors,
					Action mark, string grant, string user, bool workload, CancellationToken c) =>
				{
					if (result.Success && result.Changed)
					{
						row.Reason = sealedValue;
						mark();
					}
				})
				.ReturnsAsync(result);
		}

		/// <summary>An active set (effective yesterday) with the given rules, all at the scheduling points.</summary>
		private LaborRuleSet ActiveSet(params (LaborRuleKinds Kind, LaborRuleParameters Parameters, LaborRuleSeverities Severity)[] rules)
		{
			var set = new LaborRuleSet
			{
				LaborRuleSetId = 100 + _setRows.Count, DepartmentId = Dept, PackKey = LaborRulePackKeys.Custom, Name = "House rules", Version = 4,
				EffectiveFrom = Today.AddDays(-1), IsActive = true
			};
			_setRows.Add(set);
			foreach (var rule in rules)
				_ruleRows.Add(new LaborRule
				{
					LaborRuleId = 500 + _ruleRows.Count, DepartmentId = Dept, LaborRuleSetId = set.LaborRuleSetId, Kind = (int)rule.Kind,
					Parameters = rule.Parameters.Serialize(rule.Kind), Severity = (int)rule.Severity, AppliesAt = (int)LaborRulePacks.Scheduling, IsActive = true
				});
			return set;
		}

		private LaborRuleSet SixteenHourSet(LaborRuleSeverities severity) =>
			ActiveSet((LaborRuleKinds.MaxShiftLength, new LaborRuleParameters { Hours = 16m }, severity));

		private static DateTime Soon(int days, double hour) => Today.AddDays(days).AddHours(hour);

		private static LaborRuleCheckInput Proposal(string userId, double hours, int days = 3, int? shiftDayId = 41, LaborRulePoints point = LaborRulePoints.SignUp) =>
			new LaborRuleCheckInput
			{
				DepartmentId = Dept, UserId = userId, Point = point, StartsOnUtc = Soon(days, 10), EndsOnUtc = Soon(days, 10 + hours),
				SubjectKind = LaborRulesService.SubjectShiftDay, SubjectId = (shiftDayId ?? 0).ToString(), ShiftDayId = shiftDayId
			};

		private void Segment(string userId, DateTime start, double hours, int? shiftDayId = null, bool onLeave = false) =>
			_segments.Add(new RosterSegment { DepartmentId = Dept, UserId = userId, StartsOnUtc = start, EndsOnUtc = start.AddHours(hours), ShiftDayId = shiftDayId, OnLeave = onLeave });

		#region Access

		[Test]
		public async Task Department_admins_hold_both_permissions_and_others_follow_their_roles()
		{
			var admin = await _service.GetAccessAsync(Dept, Admin);
			admin.Enabled.Should().BeTrue();
			admin.IsDepartmentAdmin.Should().BeTrue();
			admin.CanManage.Should().BeTrue();
			admin.CanOverride.Should().BeTrue();

			var manager = await _service.GetAccessAsync(Dept, Manager);
			manager.CanManage.Should().BeTrue();
			manager.CanOverride.Should().BeFalse();
			manager.CanViewOverrides.Should().BeTrue();

			var overrider = await _service.GetAccessAsync(Dept, Overrider);
			overrider.CanManage.Should().BeFalse();
			overrider.CanOverride.Should().BeTrue();
			overrider.OverrideLockedToGroup.Should().BeTrue();
			overrider.GroupIds.Should().BeEquivalentTo(new[] { 5 });

			var peer = await _service.GetAccessAsync(Dept, Peer);
			peer.IsMember.Should().BeTrue();
			peer.CanManage.Should().BeFalse();
			peer.CanOverride.Should().BeFalse();
			peer.CanViewOverrides.Should().BeFalse();

			(await _service.GetAccessAsync(Dept, "stranger")).IsMember.Should().BeFalse();
		}

		[Test]
		public async Task With_no_permission_rows_only_department_admins_manage_or_override()
		{
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, It.IsAny<PermissionTypes>())).ReturnsAsync((Permission)null);
			_overridePermission = null;

			var manager = await _service.GetAccessAsync(Dept, Manager);
			manager.CanManage.Should().BeFalse();
			manager.CanOverride.Should().BeFalse();
			(await _service.GetAccessAsync(Dept, Admin)).CanManage.Should().BeTrue();
		}

		[Test]
		public async Task An_override_is_never_for_oneself_and_the_group_lock_keeps_a_holder_to_their_groups()
		{
			(await _service.CanOverrideForAsync(Dept, Overrider, Member)).Should().BeTrue("same group");
			(await _service.CanOverrideForAsync(Dept, Overrider, Outsider)).Should().BeFalse("another group while locked");
			(await _service.CanOverrideForAsync(Dept, Overrider, Overrider)).Should().BeFalse("never for oneself");
			(await _service.CanOverrideForAsync(Dept, Admin, Admin)).Should().BeFalse("not even a department admin");
			(await _service.CanOverrideForAsync(Dept, Admin, Outsider)).Should().BeTrue("department admins are not group locked");
			(await _service.CanOverrideForAsync(Dept, Peer, Member)).Should().BeFalse("no 149");

			_overridePermission.LockToGroup = false;
			(await _service.CanOverrideForAsync(Dept, Overrider, Outsider)).Should().BeTrue("unlocked");
		}

		#endregion Access

		#region Flag off and failures

		[Test]
		public async Task With_the_flag_off_labor_rules_are_off_everywhere_and_nothing_is_checked()
		{
			_flagOn = false;
			SixteenHourSet(LaborRuleSeverities.Block);

			(await _service.IsEnabledAsync(Dept)).Should().BeFalse();
			(await _service.GetAccessAsync(Dept, Admin)).Enabled.Should().BeFalse();
			(await _service.AddPackAsync(Dept, LaborRulePackKeys.EuWtd, "EU", Today, Admin)).Error.Should().Be(LaborRuleErrors.Disabled);
			var result = await _service.CheckAsync(Proposal(Member, 20));
			result.Findings.Should().BeEmpty();
			result.IsBlocked.Should().BeFalse();
			(await _service.BuildShiftDayInputAsync(Dept, 41, Member, LaborRulePoints.SignUp)).Should().BeNull();
			(await _service.GateAsync(new[] { Proposal(Member, 20) }, Peer, null)).Proceeds.Should().BeTrue();
			_roster.Verify(r => r.ResolveAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task With_the_shifts_module_off_labor_rules_are_off()
		{
			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentModuleSettings { ShiftsDisabled = true });
			(await _service.IsEnabledAsync(Dept)).Should().BeFalse();

			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(Dept, It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("settings down"));
			(await _service.IsEnabledAsync(Dept)).Should().BeFalse("a setting that cannot be read leaves labor rules off");
		}

		[Test]
		public async Task A_failing_checker_never_stops_scheduling()
		{
			SixteenHourSet(LaborRuleSeverities.Block);
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("roster down"));

			var result = await _service.CheckAsync(Proposal(Member, 20));
			result.Findings.Should().BeEmpty();
			result.IsBlocked.Should().BeFalse();

			var gate = await _service.GateAsync(new[] { Proposal(Member, 20) }, Peer, null);
			gate.Proceeds.Should().BeTrue();
			gate.HasFindings.Should().BeFalse();

			_sets.Setup(s => s.GetForDepartmentAsync(Dept)).ThrowsAsync(new InvalidOperationException("db down"));
			(await _service.CheckAsync(Proposal(Member, 20))).Findings.Should().BeEmpty();
		}

		#endregion Flag off and failures

		#region Rule sets and versions

		[Test]
		public async Task Adding_a_pack_needs_manage_and_builds_an_inactive_audited_set()
		{
			(await _service.AddPackAsync(Dept, LaborRulePackKeys.NwcgWorkRest, "Fire line", Today, Peer)).Error.Should().Be(LaborRuleErrors.NotAllowed);
			(await _service.AddPackAsync(Dept, "nope", "Fire line", Today, Manager)).Error.Should().Be(LaborRuleErrors.InvalidPack);
			(await _service.AddPackAsync(Dept, LaborRulePackKeys.NwcgWorkRest, "   ", Today, Manager)).Error.Should().Be(LaborRuleErrors.InvalidName);
			(await _service.AddPackAsync(Dept, LaborRulePackKeys.NwcgWorkRest, "Fire line", new DateTime(1990, 1, 1), Manager)).Error.Should().Be(LaborRuleErrors.InvalidEffectiveDate);
			_setRows.Should().BeEmpty();
			_audits.Should().BeEmpty();

			var added = await _service.AddPackAsync(Dept, LaborRulePackKeys.NwcgWorkRest, "  Fire line ", Today, Manager);

			added.Success.Should().BeTrue();
			added.Value.Name.Should().Be("Fire line");
			added.Value.IsActive.Should().BeFalse();
			added.Value.Version.Should().Be(1);
			_ruleRows.Should().HaveCount(4).And.OnlyContain(r => r.LaborRuleSetId == added.Value.LaborRuleSetId);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.LaborRuleSetChanged && a.Before == null && a.UserId == Manager);
			(await _service.CountActiveRuleSetsAsync(Dept)).Should().Be(0);
		}

		[Test]
		public async Task Every_change_bumps_the_set_version_and_is_audited_and_nothing_changed_is_not()
		{
			var set = (await _service.AddPackAsync(Dept, LaborRulePackKeys.NwcgWorkRest, "Fire line", Today, Manager)).Value;
			var sixteen = _ruleRows.Single(r => r.Kind == (int)LaborRuleKinds.MaxShiftLength);
			_audits.Clear();

			var changed = await _service.SaveRuleAsync(new LaborRule
			{
				LaborRuleId = sixteen.LaborRuleId, DepartmentId = Dept, LaborRuleSetId = set.LaborRuleSetId, Kind = (int)LaborRuleKinds.WeeklyRest,
				Parameters = "{\"Hours\":14}", Severity = (int)LaborRuleSeverities.Block, AppliesAt = (int)LaborRulePoints.Assign, IsActive = true
			}, Manager);

			changed.Success.Should().BeTrue();
			changed.Value.Kind.Should().Be((int)LaborRuleKinds.MaxShiftLength, "a rule keeps its kind");
			LaborRuleParameters.Parse(LaborRuleKinds.MaxShiftLength, changed.Value.Parameters).Hours.Should().Be(14m);
			changed.Value.Severity.Should().Be((int)LaborRuleSeverities.Block);
			set.Version.Should().Be(2);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.LaborRuleSetChanged && a.Before.Contains("\"Version\":1") && a.After.Contains("\"Version\":2"));

			(await _service.SaveRuleAsync(new LaborRule
			{
				LaborRuleId = sixteen.LaborRuleId, DepartmentId = Dept, LaborRuleSetId = set.LaborRuleSetId, Parameters = "{\"Hours\":14}",
				Severity = (int)LaborRuleSeverities.Block, AppliesAt = (int)LaborRulePoints.Assign, IsActive = true
			}, Manager)).Success.Should().BeTrue();
			set.Version.Should().Be(2, "nothing changed");

			var renamed = set.Name;
			(await _service.SaveRuleSetAsync(new LaborRuleSet { LaborRuleSetId = set.LaborRuleSetId, DepartmentId = Dept, Name = "Fire line 2026", EffectiveFrom = set.EffectiveFrom }, Manager))
				.Success.Should().BeTrue();
			set.Version.Should().Be(3);
			set.Name.Should().NotBe(renamed);
			(await _service.SaveRuleSetAsync(new LaborRuleSet { LaborRuleSetId = set.LaborRuleSetId, DepartmentId = Dept, Name = "Fire line 2026", EffectiveFrom = set.EffectiveFrom }, Manager))
				.Success.Should().BeTrue();
			set.Version.Should().Be(3, "nothing changed");
			_audits.Should().HaveCount(2);
		}

		[Test]
		public async Task Rules_are_validated_and_a_break_rule_is_kept_to_a_warning()
		{
			var set = (await _service.AddPackAsync(Dept, LaborRulePackKeys.Custom, "Custom", Today, Manager)).Value;
			LaborRule New(LaborRuleKinds kind, string parameters, LaborRuleSeverities severity = LaborRuleSeverities.Warn, int appliesAt = (int)LaborRulePacks.Scheduling) => new LaborRule
			{
				DepartmentId = Dept, LaborRuleSetId = set.LaborRuleSetId, Kind = (int)kind, Parameters = parameters, Severity = (int)severity, AppliesAt = appliesAt, IsActive = true
			};

			var outOfRange = await _service.SaveRuleAsync(New(LaborRuleKinds.MaxShiftLength, "{\"Hours\":500}"), Manager);
			outOfRange.Error.Should().Be(LaborRuleErrors.InvalidParameters);
			outOfRange.ParameterError.Should().Be(LaborRuleParameterErrors.HoursOutOfRange);
			(await _service.SaveRuleAsync(New(LaborRuleKinds.MaxShiftLength, "{not json"), Manager)).ParameterError.Should().Be(LaborRuleParameterErrors.Unreadable);
			(await _service.SaveRuleAsync(New(LaborRuleKinds.MaxShiftLength, "{\"Hours\":12}", (LaborRuleSeverities)9), Manager)).Error.Should().Be(LaborRuleErrors.InvalidSeverity);
			(await _service.SaveRuleAsync(New(LaborRuleKinds.MaxShiftLength, "{\"Hours\":12}", appliesAt: 1 << 12), Manager)).Error.Should().Be(LaborRuleErrors.InvalidPoints);
			var unknown = New(LaborRuleKinds.MaxShiftLength, "{}");
			unknown.Kind = 77;
			(await _service.SaveRuleAsync(unknown, Manager)).Error.Should().Be(LaborRuleErrors.InvalidKind);
			(await _service.SaveRuleAsync(New(LaborRuleKinds.MaxShiftLength, "{\"Hours\":12}"), Peer)).Error.Should().Be(LaborRuleErrors.NotAllowed);
			_ruleRows.Should().BeEmpty();
			set.Version.Should().Be(1);

			var breakRule = await _service.SaveRuleAsync(New(LaborRuleKinds.BreakAfterHours, "{\"Hours\":6}", LaborRuleSeverities.Block), Manager);
			breakRule.Success.Should().BeTrue();
			breakRule.Value.Severity.Should().Be((int)LaborRuleSeverities.Warn);
			set.Version.Should().Be(2);
		}

		[Test]
		public async Task A_retired_set_is_soft_deleted_inactive_and_gone_from_the_lists()
		{
			var set = SixteenHourSet(LaborRuleSeverities.Warn);

			(await _service.DeleteRuleSetAsync(Dept, set.LaborRuleSetId, Peer)).Error.Should().Be(LaborRuleErrors.NotAllowed);
			(await _service.DeleteRuleSetAsync(Dept, set.LaborRuleSetId, Manager)).Success.Should().BeTrue();

			set.IsDeleted.Should().BeTrue();
			set.IsActive.Should().BeFalse();
			set.Version.Should().Be(5);
			(await _service.GetRuleSetAsync(Dept, set.LaborRuleSetId)).Should().BeNull();
			(await _service.GetRuleSetsAsync(Dept)).Should().BeEmpty();
			(await _service.CountActiveRuleSetsAsync(Dept)).Should().Be(0);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.LaborRuleSetChanged);
		}

		#endregion Rule sets and versions

		#region Activation

		[Test]
		public async Task Activation_previews_the_next_28_days_then_activates_audits_and_raises_the_event()
		{
			var set = SixteenHourSet(LaborRuleSeverities.RequireReason);
			set.IsActive = false;
			Segment(Member, Soon(3, 6), 17, 41);   // over 16 hours
			Segment(Peer, Soon(3, 6), 12, 41);     // fine
			Segment(Outsider, Soon(40, 6), 20, 42); // outside the 28 days

			var preview = await _service.PreviewActivationAsync(Dept, set.LaborRuleSetId, Manager);

			preview.Success.Should().BeTrue();
			preview.Value.MembersChecked.Should().Be(2);
			preview.Value.ImpactedMembers.Should().Be(1);
			preview.Value.Members.Single().UserId.Should().Be(Member);
			preview.Value.Members.Single().Findings.Single().Measured.Should().Be(17m);
			set.IsActive.Should().BeFalse("a preview writes nothing");
			_audits.Should().BeEmpty();
			(await _service.PreviewActivationAsync(Dept, set.LaborRuleSetId, Peer)).Error.Should().Be(LaborRuleErrors.NotAllowed);

			var activated = await _service.ActivateRuleSetAsync(Dept, set.LaborRuleSetId, Manager);

			activated.Success.Should().BeTrue();
			set.IsActive.Should().BeTrue();
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.LaborRuleSetActivated && a.After.Contains("\"ImpactedMembers\":1"));
			_raised.Should().ContainSingle(e => e.Change == LaborRuleWorkflowChanges.SetActivated && e.ImpactedMembers == 1 && e.RuleSetId == set.LaborRuleSetId && e.ActorUserId == Manager);
			(await _service.CountActiveRuleSetsAsync(Dept)).Should().Be(1);

			(await _service.ActivateRuleSetAsync(Dept, set.LaborRuleSetId, Manager)).Success.Should().BeTrue();
			_audits.Should().HaveCount(1, "activating an active set changes nothing");
			_raised.Should().HaveCount(1);
		}

		[Test]
		public async Task A_preview_with_no_roster_says_so_rather_than_no_impact()
		{
			var set = SixteenHourSet(LaborRuleSeverities.Block);
			set.IsActive = false;
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new RosterUnavailableException(Dept, new Exception("down")));

			var preview = await _service.PreviewActivationAsync(Dept, set.LaborRuleSetId, Admin);

			preview.Value.RosterUnavailable.Should().BeTrue();
			preview.Value.ImpactedMembers.Should().Be(0);
		}

		[Test]
		public async Task Saving_a_set_as_active_goes_through_activation()
		{
			var set = SixteenHourSet(LaborRuleSeverities.Warn);
			set.IsActive = false;

			var saved = await _service.SaveRuleSetAsync(new LaborRuleSet
			{
				LaborRuleSetId = set.LaborRuleSetId, DepartmentId = Dept, Name = set.Name, EffectiveFrom = set.EffectiveFrom, IsActive = true
			}, Manager);

			saved.Success.Should().BeTrue();
			set.IsActive.Should().BeTrue();
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.LaborRuleSetActivated);
			_raised.Should().ContainSingle(e => e.Change == LaborRuleWorkflowChanges.SetActivated);
		}

		#endregion Activation

		#region Check

		[Test]
		public async Task A_check_reads_the_members_own_roster_and_leaves_out_the_day_proposed()
		{
			ActiveSet((LaborRuleKinds.MinRestBetweenShifts, new LaborRuleParameters { Hours = 11m, JoinGapMinutes = 60 }, LaborRuleSeverities.Block));
			Segment(Member, Soon(3, 0), 6, 40);       // ends 06:00: four hours before the proposal at 10:00
			Segment(Peer, Soon(2, 20), 13, 40);       // someone else's work is not the member's
			Segment(Member, Soon(3, 10), 8, 41);      // the member's own pending sign-up for the day proposed

			var result = await _service.CheckAsync(Proposal(Member, 8));

			result.IsBlocked.Should().BeTrue();
			result.Findings.Should().ContainSingle().Which.Measured.Should().Be(4m);

			_segments.Clear();
			Segment(Member, Soon(3, 0), 6, 40, onLeave: true);
			(await _service.CheckAsync(Proposal(Member, 8))).Findings.Should().BeEmpty("time on leave is not work");
		}

		[Test]
		public async Task Without_a_rule_set_a_shift_that_overlaps_another_the_member_is_on_is_a_warning_that_goes_ahead()
		{
			// No rule set at all. The member is on Station 1 A (day 40) from 07:00 for 24 hours; the proposal (day 41) is 10:00 for 12 hours.
			_segments.Add(new RosterSegment { DepartmentId = Dept, UserId = Member, ShiftDayId = 40, ShiftName = "Station 1 A", StartsOnUtc = Soon(3, 7), EndsOnUtc = Soon(3, 31) });
			Segment(Peer, Soon(3, 7), 24, 40);

			var result = await _service.CheckAsync(Proposal(Member, 12));

			var finding = result.Findings.Should().ContainSingle().Subject;
			finding.Kind.Should().Be(LaborRuleBuiltInKinds.OverlappingShift);
			finding.Severity.Should().Be((int)LaborRuleSeverities.Warn);
			finding.Measured.Should().Be(12m);
			finding.Detail.Should().Be("Station 1 A");
			finding.WindowStartUtc.Should().Be(Soon(3, 10));
			finding.WindowEndUtc.Should().Be(Soon(3, 22));
			result.IsBlocked.Should().BeFalse();
			result.NeedsReason.Should().BeFalse();
			(await _service.GateAsync(new[] { Proposal(Member, 12) }, Member, null)).Proceeds.Should().BeTrue("an overlap only warns");

			(await _service.CheckAsync(Proposal(Peer, 12))).Findings.Should().ContainSingle("the other member is on day 40 too");
			(await _service.CheckAsync(Proposal(Member, 12, shiftDayId: 40))).Findings.Should().BeEmpty("the day the member is already on is not an overlap with itself");
			(await _service.CheckAsync(Proposal(Member, 12, point: LaborRulePoints.TimeOff))).Findings.Should().BeEmpty("time off covers shifts by design");

			var trade = Proposal(Member, 12, point: LaborRulePoints.Trade);
			trade.ReplacesShiftDayId = 40;
			(await _service.CheckAsync(trade)).Findings.Should().BeEmpty("a trade gives up the day it replaces");
		}

		[Test]
		public async Task Standing_work_on_a_shift_the_member_leaves_is_not_counted_but_the_rest_still_is()
		{
			var proposal = Proposal(Member, 12);
			proposal.LeavesStandingShiftIds = new[] { 7 };
			proposal.LeavesFromLocalDate = Soon(2, 0).Date;
			RosterSegment On(int shiftId, RosterSegmentSources source) => new RosterSegment
			{
				DepartmentId = Dept, UserId = Member, ShiftId = shiftId, ShiftDayId = 40, ShiftName = "Station 1 A", Source = source, StartsOnUtc = Soon(3, 7), EndsOnUtc = Soon(3, 31)
			};

			_segments.Add(On(7, RosterSegmentSources.Standing));
			(await _service.CheckAsync(proposal)).Findings.Should().BeEmpty("the bid ends the member's place on shift 7");

			proposal.LeavesFromLocalDate = Soon(5, 0).Date;
			(await _service.CheckAsync(proposal)).Findings.Should().ContainSingle("they are still on shift 7 that day");
			proposal.LeavesFromLocalDate = Soon(2, 0).Date;

			_segments.Clear();
			_segments.Add(On(7, RosterSegmentSources.Signup));
			(await _service.CheckAsync(proposal)).Findings.Should().ContainSingle("a sign-up on it stays");
			_segments.Clear();
			_segments.Add(On(8, RosterSegmentSources.Standing));
			(await _service.CheckAsync(proposal)).Findings.Should().ContainSingle("shift 8 is not in the bid");
		}

		[Test]
		public async Task With_a_rule_set_the_overlap_warning_comes_with_the_rule_findings()
		{
			SixteenHourSet(LaborRuleSeverities.Block);
			_segments.Add(new RosterSegment { DepartmentId = Dept, UserId = Member, ShiftDayId = 40, ShiftName = "Station 1 A", StartsOnUtc = Soon(3, 7), EndsOnUtc = Soon(3, 11) });

			var result = await _service.CheckAsync(Proposal(Member, 20));

			result.IsBlocked.Should().BeTrue();
			result.Findings.Select(f => f.Kind).Should().BeEquivalentTo(new[] { (int)LaborRuleKinds.MaxShiftLength, LaborRuleBuiltInKinds.OverlappingShift });
			result.Findings.Single(f => f.Kind == LaborRuleBuiltInKinds.OverlappingShift).Measured.Should().Be(1m);
		}

		[Test]
		public async Task A_check_uses_only_sets_in_effect_for_the_members_classes()
		{
			var set = SixteenHourSet(LaborRuleSeverities.Block);
			set.EffectiveFrom = Today.AddDays(10);
			(await _service.CheckAsync(Proposal(Member, 20))).Findings.Should().BeEmpty("the set is not in effect yet");
			// With no rule in effect only the built-in overlap check reads the roster, over the proposal's own window.
			_roster.Verify(r => r.ResolveAsync(Dept, Soon(3, 10), Soon(3, 30), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()), Times.Once);
			(await _service.CheckAsync(Proposal(Member, 20, point: LaborRulePoints.Offer))).Findings.Should().BeEmpty();
			_roster.Verify(r => r.ResolveAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()), Times.Once,
				"an offer is not checked for overlaps, so with no rule nothing is read");

			set.EffectiveFrom = Today.AddDays(-1);
			set.AppliesToClasses = ((int)MemberLaborClassKinds.Volunteer).ToString();
			_classRows.Add(new MemberLaborClass { DepartmentId = Dept, UserId = Member, ClassKind = (int)MemberLaborClassKinds.Career });
			(await _service.CheckAsync(Proposal(Member, 20))).Findings.Should().BeEmpty("the set is for volunteers");

			_classRows.Add(new MemberLaborClass { DepartmentId = Dept, UserId = Member, ClassKind = (int)MemberLaborClassKinds.Volunteer, EffectiveFrom = Today.AddDays(-30) });
			(await _service.CheckAsync(Proposal(Member, 20))).IsBlocked.Should().BeTrue();

			set.IsActive = false;
			(await _service.CheckAsync(Proposal(Member, 20))).Findings.Should().BeEmpty("an inactive set checks nothing");
		}

		[Test]
		public async Task An_opt_out_in_force_switches_the_48_hour_average_off_for_the_member()
		{
			_optOutRows.Add(new LaborRuleOptOut { LaborRuleOptOutId = 1, DepartmentId = Dept, UserId = Member, Kind = (int)LaborRuleKinds.RollingAverageHours, SignedOn = Today.AddDays(-5) });
			_optOutRows.Add(new LaborRuleOptOut { LaborRuleOptOutId = 2, DepartmentId = Dept, UserId = Peer, Kind = (int)LaborRuleKinds.RollingAverageHours, SignedOn = Today.AddDays(-50),
				WithdrawnOn = Today.AddDays(-2) });

			LaborRulesService.OptedOutOn(_optOutRows, Member, Today).Should().Equal((int)LaborRuleKinds.RollingAverageHours);
			LaborRulesService.OptedOutOn(_optOutRows, Member, Today.AddDays(-6)).Should().BeEmpty("not signed yet");
			LaborRulesService.OptedOutOn(_optOutRows, Peer, Today).Should().BeEmpty("withdrawn");
			LaborRulesService.OptedOutOn(_optOutRows, Peer, Today.AddDays(-3)).Should().Equal((int)LaborRuleKinds.RollingAverageHours);

			ActiveSet((LaborRuleKinds.RollingAverageHours, new LaborRuleParameters { Hours = 10m, ReferenceWeeks = 1 }, LaborRuleSeverities.Block));
			(await _service.CheckAsync(Proposal(Member, 80))).Findings.Should().BeEmpty();
			(await _service.CheckAsync(Proposal(Peer, 80))).IsBlocked.Should().BeTrue();
		}

		[Test]
		public void Classes_are_parsed_normalized_and_matched()
		{
			LaborRulesService.TryNormalizeClasses(" 3, 0,3 ", out var normalized).Should().BeTrue();
			normalized.Should().Be("0,3");
			LaborRulesService.TryNormalizeClasses("", out var none).Should().BeTrue();
			none.Should().BeNull();
			LaborRulesService.TryNormalizeClasses("3,x", out _).Should().BeFalse();
			LaborRulesService.TryNormalizeClasses("77", out _).Should().BeFalse();

			LaborRulesService.ClassesMatch(new HashSet<int>(), new HashSet<int>()).Should().BeTrue("a set without classes is for everyone");
			LaborRulesService.ClassesMatch(new HashSet<int> { 3 }, new HashSet<int> { 0 }).Should().BeFalse();
			LaborRulesService.ClassesMatch(new HashSet<int> { 3 }, new HashSet<int> { 0, 3 }).Should().BeTrue();

			var classes = new[]
			{
				new MemberLaborClass { UserId = Member, ClassKind = 3, EffectiveFrom = Today, EffectiveTo = Today.AddDays(5) },
				new MemberLaborClass { UserId = Peer, ClassKind = 0 }
			};
			LaborRulesService.ClassesOn(classes, Member, Today.AddDays(2)).Should().BeEquivalentTo(new[] { 3 });
			LaborRulesService.ClassesOn(classes, Member, Today.AddDays(6)).Should().BeEmpty();
		}

		#endregion Check

		#region Gate and overrides

		[Test]
		public async Task A_require_reason_finding_waits_for_a_reason_and_going_ahead_records_a_sealed_override()
		{
			SixteenHourSet(LaborRuleSeverities.RequireReason);

			var asked = await _service.GateAsync(new[] { Proposal(Member, 17) }, Member, "  ");
			asked.Outcome.Should().Be(LaborRuleGateOutcomes.ReasonRequired, "the member may give their own reason for a RequireReason finding");
			(await _service.CompleteGateAsync(asked, Member)).Should().Be(0);

			var gate = await _service.GateAsync(new[] { Proposal(Member, 17) }, Member, "  Covering the storm surge  ");
			gate.Proceeds.Should().BeTrue();
			gate.RecordsOverride.Should().BeTrue();
			gate.Reason.Should().Be("Covering the storm surge");

			(await _service.CompleteGateAsync(gate, Member)).Should().Be(1);

			var row = _overrideRows.Single();
			row.SubjectUserId.Should().Be(Member);
			row.OverriddenByUserId.Should().Be(Member);
			row.Kind.Should().Be((int)LaborRuleKinds.MaxShiftLength);
			row.Severity.Should().Be((int)LaborRuleSeverities.RequireReason);
			row.RuleSetVersion.Should().Be(4);
			row.Point.Should().Be((int)LaborRulePoints.SignUp);
			row.SubjectKind.Should().Be(LaborRulesService.SubjectShiftDay);
			row.SubjectId.Should().Be("41");
			row.Measure.Should().Be("17/16");
			row.IsProtected.Should().BeTrue();
			var kept = _reasons.Should().ContainSingle().Subject;
			kept.Id.Should().Be(row.LaborRuleOverrideId);
			kept.Reason.Should().Be("rgdp:sealed");
			kept.IsProtected.Should().BeTrue();
			kept.CatalogVersion.Should().Be(LaborRuleProtectedFields.CatalogVersion);

			var audit = _audits.Single(a => a.Type == AuditLogTypes.LaborRuleOverridden);
			audit.TargetUserId.Should().Be(Member);
			audit.After.Should().NotContain("storm").And.NotContain("rgdp:").And.Contain("has a value");
			_raised.Should().ContainSingle(e => e.Change == LaborRuleWorkflowChanges.Overridden && e.MemberUserId == Member && e.ActorUserId == Member &&
			                                    e.RuleKind == nameof(LaborRuleKinds.MaxShiftLength) && e.Severity == nameof(LaborRuleSeverities.RequireReason));
		}

		[Test]
		public async Task A_block_finding_stops_the_member_and_non_holders_but_a_holder_goes_ahead_with_a_reason()
		{
			SixteenHourSet(LaborRuleSeverities.Block);
			var proposal = Proposal(Member, 17, point: LaborRulePoints.Assign);

			(await _service.GateAsync(new[] { proposal }, Member, "I'm fine")).Outcome.Should().Be(LaborRuleGateOutcomes.Blocked, "never an override for oneself");
			(await _service.GateAsync(new[] { proposal }, Peer, "Short staffed")).Outcome.Should().Be(LaborRuleGateOutcomes.Blocked, "no 149");

			var withoutReason = await _service.GateAsync(new[] { proposal }, Overrider, null);
			withoutReason.Outcome.Should().Be(LaborRuleGateOutcomes.ReasonRequired);
			withoutReason.Items.Single().CanOverride.Should().BeTrue();

			var gate = await _service.GateAsync(new[] { proposal }, Overrider, "Mutual aid request");
			gate.Proceeds.Should().BeTrue();
			(await _service.CompleteGateAsync(gate, Overrider)).Should().Be(1);
			_overrideRows.Single().OverriddenByUserId.Should().Be(Overrider);
			_overrideRows.Single().Point.Should().Be((int)LaborRulePoints.Assign);

			var other = Proposal(Outsider, 17, point: LaborRulePoints.Assign);
			(await _service.GateAsync(new[] { other }, Overrider, "Mutual aid request")).Outcome.Should().Be(LaborRuleGateOutcomes.Blocked, "another group while locked");
		}

		[Test]
		public async Task Warnings_go_ahead_without_a_reason_and_record_nothing()
		{
			SixteenHourSet(LaborRuleSeverities.Warn);

			var gate = await _service.GateAsync(new[] { Proposal(Member, 17) }, Member, null);

			gate.Proceeds.Should().BeTrue();
			gate.HasFindings.Should().BeTrue();
			gate.RecordsOverride.Should().BeFalse();
			(await _service.CompleteGateAsync(gate, Member)).Should().Be(0);
			_overrideRows.Should().BeEmpty();
		}

		[Test]
		public async Task The_worst_member_decides_a_trade_gate()
		{
			SixteenHourSet(LaborRuleSeverities.Block);
			var taker = Proposal(Member, 17, point: LaborRulePoints.Trade);
			var requester = Proposal(Peer, 8, days: 4, point: LaborRulePoints.Trade);

			var gate = await _service.GateAsync(new[] { taker, requester }, Peer, "Swap");

			gate.Items.Should().HaveCount(2);
			gate.Items[1].Outcome.Should().Be(LaborRuleGateOutcomes.Proceed);
			gate.Outcome.Should().Be(LaborRuleGateOutcomes.Blocked);
		}

		[Test]
		public async Task A_reason_that_cannot_be_sealed_is_not_kept_but_the_override_is_still_recorded()
		{
			SixteenHourSet(LaborRuleSeverities.RequireReason);
			SealWith(ProtectedWriteResult.Blocked("broker_unavailable"), null);
			var input = Proposal(Member, 17);
			var result = await _service.CheckAsync(input);

			var rows = await _service.RecordOverrideAsync(input, result, Member, "Storm");

			rows.Should().ContainSingle();
			rows[0].Reason.Should().BeNull();
			_reasons.Should().BeEmpty("no plaintext is written when the seal fails");
			_audits.Single(a => a.Type == AuditLogTypes.LaborRuleOverridden).After.Should().Contain("\"Reason\":\"none\"");

			_protectedWrite.Setup(p => p.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<LaborRuleOverride>(), It.IsAny<LaborRuleOverride>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<LaborRuleOverride, string> Get, Action<LaborRuleOverride, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("broker down"));
			(await _service.RecordOverrideAsync(input, result, Member, "Storm")).Single().Reason.Should().BeNull();
			_reasons.Should().BeEmpty();
		}

		[Test]
		public async Task An_unprotected_department_keeps_the_reason_as_written()
		{
			SixteenHourSet(LaborRuleSeverities.RequireReason);
			SealWith(ProtectedWriteResult.Allowed(), null);
			var input = Proposal(Member, 17);

			await _service.RecordOverrideAsync(input, await _service.CheckAsync(input), Member, "Storm");

			var kept = _reasons.Should().ContainSingle().Subject;
			kept.Reason.Should().Be("Storm");
			kept.IsProtected.Should().BeFalse();
		}

		[Test]
		public async Task Recording_an_override_needs_a_reason_and_for_a_block_the_override_permission()
		{
			SixteenHourSet(LaborRuleSeverities.Block);
			var input = Proposal(Member, 17);
			var result = await _service.CheckAsync(input);
			result.IsBlocked.Should().BeTrue();

			(await _service.RecordOverrideAsync(input, result, Overrider, "   ")).Should().BeNull();
			(await _service.RecordOverrideAsync(input, result, Peer, "Short staffed")).Should().BeNull();
			(await _service.RecordOverrideAsync(input, result, Member, "Short staffed")).Should().BeNull();
			_overrideRows.Should().BeEmpty();
			_audits.Should().BeEmpty();

			(await _service.RecordOverrideAsync(input, result, Overrider, new string('x', 1500))).Should().ContainSingle();
			LaborRulesService.CleanReason(new string('x', 1500)).Should().HaveLength(LaborRuleOverride.MaxReasonLength);
		}

		#endregion Gate and overrides

		#region Overrides log

		private void LoggedOverride(string subject, string reason = "rgdp:sealed") => _overrideRows.Add(new LaborRuleOverride
		{
			LaborRuleOverrideId = 900 + _overrideRows.Count, DepartmentId = Dept, LaborRuleSetId = 100, RuleSetVersion = 4, LaborRuleId = 500,
			Kind = (int)LaborRuleKinds.MaxShiftLength, Severity = (int)LaborRuleSeverities.Block, Point = (int)LaborRulePoints.Assign, SubjectUserId = subject,
			SubjectKind = LaborRulesService.SubjectShiftDay, SubjectId = "41", Measure = "17/16", Reason = reason, IsProtected = reason != null,
			OverriddenByUserId = Admin, OverriddenOn = DateTime.UtcNow.AddDays(-2)
		});

		private void RevealAs(string plain, bool redacted)
		{
			_protectedRead.Setup(p => p.ResolveRecordsEntitiesForReadAsync(Dept, It.IsAny<IReadOnlyList<(LaborRuleOverride Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<LaborRuleOverride, string> Get, Action<LaborRuleOverride, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<CancellationToken>()))
				.Callback((int d, IReadOnlyList<(LaborRuleOverride Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<LaborRuleOverride, string> Get, Action<LaborRuleOverride, string> Set)> a,
					string grant, string user, CancellationToken c) =>
				{
					foreach (var row in rows.Where(r => ProtectedDataEnvelope.HasEnvelopePrefix(r.Entity.Reason)))
						row.Entity.Reason = redacted ? ProtectedDataEnvelope.RedactionValue : plain;
				})
				.ReturnsAsync(new ProtectedReadResult { RedactedFields = redacted ? new List<string> { "laborruleoverrides.reason" } : new List<string>() });
		}

		[Test]
		public async Task The_overrides_log_shows_managers_everything_locked_holders_their_groups_and_members_their_own()
		{
			SixteenHourSet(LaborRuleSeverities.Block);
			LoggedOverride(Member);
			LoggedOverride(Outsider);
			LoggedOverride(Peer);
			RevealAs("Mutual aid", redacted: false);

			(await _service.GetOverridesAsync(Dept, Manager, 90)).Should().HaveCount(3);
			(await _service.GetOverridesAsync(Dept, Overrider, 90)).Select(v => v.Override.SubjectUserId).Should().BeEquivalentTo(new[] { Member, Peer });
			var own = await _service.GetOverridesAsync(Dept, Peer, 90);
			own.Should().ContainSingle();
			own[0].Override.SubjectUserId.Should().Be(Peer);
			own[0].Reason.Should().Be("Mutual aid");
			own[0].ReasonWithheld.Should().BeFalse();
			own[0].SetName.Should().Be("House rules");
			(await _service.GetOverridesAsync(Dept, "stranger", 90)).Should().BeEmpty();

			_overridePermission.LockToGroup = false;
			(await _service.GetOverridesAsync(Dept, Overrider, 90)).Should().HaveCount(3);
		}

		[Test]
		public async Task Reasons_stay_withheld_without_a_grant_and_when_the_reveal_fails()
		{
			LoggedOverride(Member);
			LoggedOverride(Peer, reason: null);
			RevealAs(null, redacted: true);

			var views = await _service.GetOverridesAsync(Dept, Manager, 30);

			views.Single(v => v.Override.SubjectUserId == Member).Should().Match<LaborRuleOverrideView>(v => v.Reason == null && v.ReasonWithheld);
			views.Single(v => v.Override.SubjectUserId == Peer).Should().Match<LaborRuleOverrideView>(v => v.Reason == null && !v.ReasonWithheld);
			views.Should().OnlyContain(v => v.Override.Reason == null, "the row handed back never carries the reason");

			_overrideRows.Clear();
			LoggedOverride(Member);
			_protectedRead.Setup(p => p.ResolveRecordsEntitiesForReadAsync(Dept, It.IsAny<IReadOnlyList<(LaborRuleOverride Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<LaborRuleOverride, string> Get, Action<LaborRuleOverride, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("broker down"));
			(await _service.GetOverridesAsync(Dept, Manager, 30)).Single().Should().Match<LaborRuleOverrideView>(v => v.Reason == null && v.ReasonWithheld);
		}

		[Test]
		public async Task Admin_assist_counts_overrides_of_the_last_30_days_and_active_sets()
		{
			_overrides.Setup(o => o.CountForDepartmentAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(6);
			var active = SixteenHourSet(LaborRuleSeverities.Warn);
			var inactive = SixteenHourSet(LaborRuleSeverities.Warn);
			inactive.IsActive = false;
			var retired = SixteenHourSet(LaborRuleSeverities.Warn);
			retired.IsDeleted = true;

			(await _service.CountOverridesAsync(Dept, 30)).Should().Be(6);
			_overrides.Verify(o => o.CountForDepartmentAsync(Dept, It.Is<DateTime>(f => Math.Abs((DateTime.UtcNow.AddDays(-30) - f).TotalMinutes) < 5), It.IsAny<DateTime>()), Times.Once);
			(await _service.CountActiveRuleSetsAsync(Dept)).Should().Be(1);
			active.IsActive.Should().BeTrue();
		}

		#endregion Overrides log

		#region Opt-outs

		[Test]
		public async Task An_opt_out_is_recorded_once_by_a_manager_and_withdrawn_from_a_date()
		{
			(await _service.RecordOptOutAsync(Dept, Member, (int)LaborRuleKinds.RollingAverageHours, Today, Peer)).Error.Should().Be(LaborRuleErrors.NotAllowed);
			(await _service.RecordOptOutAsync(Dept, Member, (int)LaborRuleKinds.MinRestBetweenShifts, Today, Manager)).Error.Should().Be(LaborRuleErrors.InvalidOptOutKind);
			(await _service.RecordOptOutAsync(Dept, "stranger", (int)LaborRuleKinds.RollingAverageHours, Today, Manager)).Error.Should().Be(LaborRuleErrors.InvalidMember);

			var recorded = await _service.RecordOptOutAsync(Dept, Member, (int)LaborRuleKinds.RollingAverageHours, Today.AddHours(15), Manager);
			recorded.Success.Should().BeTrue();
			recorded.Value.SignedOn.Should().Be(Today);
			recorded.Value.RecordedByUserId.Should().Be(Manager);
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.WorkingTimeOptOutRecorded && a.TargetUserId == Member);
			(await _service.RecordOptOutAsync(Dept, Member, (int)LaborRuleKinds.RollingAverageHours, Today, Manager)).Error.Should().Be(LaborRuleErrors.OptOutExists);

			var id = recorded.Value.LaborRuleOptOutId;
			(await _service.WithdrawOptOutAsync(Dept, id, Today.AddDays(-1), Manager)).Error.Should().Be(LaborRuleErrors.InvalidDate);
			var withdrawn = await _service.WithdrawOptOutAsync(Dept, id, Today.AddDays(20), Manager);
			withdrawn.Success.Should().BeTrue();
			withdrawn.Value.WithdrawnOn.Should().Be(Today.AddDays(20));
			withdrawn.Value.WithdrawnByUserId.Should().Be(Manager);
			_audits.Should().Contain(a => a.Type == AuditLogTypes.WorkingTimeOptOutWithdrawn && a.TargetUserId == Member);
			(await _service.WithdrawOptOutAsync(Dept, id, Today.AddDays(21), Manager)).Error.Should().Be(LaborRuleErrors.AlreadyWithdrawn);
			(await _service.WithdrawOptOutAsync(Dept, 12345, Today, Manager)).Error.Should().Be(LaborRuleErrors.NotFound);

			(await _service.RecordOptOutAsync(Dept, Member, (int)LaborRuleKinds.RollingAverageHours, Today.AddDays(20), Manager)).Success
				.Should().BeTrue("a new opt-out may start when the last one is withdrawn");
		}

		#endregion Opt-outs

		#region PR #600 review fixes

		[Test]
		public async Task A_pack_whose_rule_insert_fails_rolls_back_the_set_and_audits_nothing()
		{
			var inserts = 0;
			_rules.Setup(r => r.InsertAsync(It.IsAny<LaborRule>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Returns((LaborRule r, CancellationToken c, bool f) => ++inserts > 1 ? Task.FromException<LaborRule>(new InvalidOperationException("db down")) : Task.FromResult(r));

			Func<Task> add = () => _service.AddPackAsync(Dept, LaborRulePackKeys.NwcgWorkRest, "Fire line", Today, Manager);

			await add.Should().ThrowAsync<InvalidOperationException>();
			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Once);
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Never);
			_audits.Should().BeEmpty();
		}

		[Test]
		public async Task A_rule_edit_commits_with_the_version_bump_and_a_failed_bump_audits_nothing()
		{
			var set = SixteenHourSet(LaborRuleSeverities.Warn);
			var rule = _ruleRows.Single();
			LaborRule Edit(decimal hours) => new LaborRule
			{
				LaborRuleId = rule.LaborRuleId, DepartmentId = Dept, LaborRuleSetId = set.LaborRuleSetId, Parameters = "{\"Hours\":" + hours.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}",
				Severity = (int)LaborRuleSeverities.Warn, AppliesAt = rule.AppliesAt, IsActive = true
			};

			(await _service.SaveRuleAsync(Edit(14m), Manager)).Success.Should().BeTrue();
			set.Version.Should().Be(5);
			_unitOfWork.Verify(u => u.CommitChanges(), Times.Once);
			_audits.Should().ContainSingle();

			_sets.Setup(s => s.UpdateAsync(It.IsAny<LaborRuleSet>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("db down"));
			Func<Task> edit = () => _service.SaveRuleAsync(Edit(12m), Manager);

			await edit.Should().ThrowAsync<InvalidOperationException>();
			_unitOfWork.Verify(u => u.DiscardChanges(), Times.Once);
			_audits.Should().ContainSingle("the failed edit rolled back and is not audited");
		}

		[Test]
		public async Task Activation_advances_the_version_and_refuses_a_set_changed_after_its_preview()
		{
			var set = SixteenHourSet(LaborRuleSeverities.Block);
			set.IsActive = false;
			Segment(Member, Soon(2, 8), 17, 41);
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.Callback(() => set.Version++) // a rule edit lands while the preview runs
				.ReturnsAsync(() => new RosterWindow { DepartmentId = Dept, Segments = _segments.ToList() });

			var refused = await _service.ActivateRuleSetAsync(Dept, set.LaborRuleSetId, Manager);

			refused.Error.Should().Be(LaborRuleErrors.SetChanged);
			set.IsActive.Should().BeFalse();
			_audits.Should().BeEmpty();
			_raised.Should().BeEmpty();

			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new RosterWindow { DepartmentId = Dept, Segments = _segments.ToList() });
			var activated = await _service.ActivateRuleSetAsync(Dept, set.LaborRuleSetId, Manager);

			activated.Success.Should().BeTrue();
			activated.Value.Version.Should().Be(5, "the preview evaluated version 5");
			set.IsActive.Should().BeTrue();
			set.Version.Should().Be(6, "activation advances the version");
			_raised.Should().ContainSingle(e => e.RuleSetVersion == 6);
		}

		[Test]
		public async Task An_activation_that_lost_to_another_activation_is_not_an_error()
		{
			var set = SixteenHourSet(LaborRuleSeverities.Block);
			set.IsActive = false;
			Segment(Member, Soon(2, 8), 17, 41);
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.Callback(() => set.IsActive = true)
				.ReturnsAsync(() => new RosterWindow { DepartmentId = Dept, Segments = _segments.ToList() });

			(await _service.ActivateRuleSetAsync(Dept, set.LaborRuleSetId, Manager)).Success.Should().BeTrue();
			_audits.Should().BeEmpty("the other activation audited it");
			_raised.Should().BeEmpty();
		}

		[Test]
		public async Task A_details_save_never_activates_or_deactivates_a_set()
		{
			var inactive = SixteenHourSet(LaborRuleSeverities.Warn);
			inactive.IsActive = false;
			var active = SixteenHourSet(LaborRuleSeverities.Warn);

			(await _service.SaveRuleSetDetailsAsync(new LaborRuleSet
			{
				LaborRuleSetId = inactive.LaborRuleSetId, DepartmentId = Dept, Name = "Renamed", EffectiveFrom = inactive.EffectiveFrom, IsActive = true
			}, Manager)).Success.Should().BeTrue();
			(await _service.SaveRuleSetDetailsAsync(new LaborRuleSet
			{
				LaborRuleSetId = active.LaborRuleSetId, DepartmentId = Dept, Name = active.Name, EffectiveFrom = active.EffectiveFrom, IsActive = false
			}, Manager)).Success.Should().BeTrue();

			inactive.Name.Should().Be("Renamed");
			inactive.IsActive.Should().BeFalse("a stale active switch never reactivates the set");
			active.IsActive.Should().BeTrue();
			_audits.Should().ContainSingle(a => a.Type == AuditLogTypes.LaborRuleSetChanged);
			_raised.Should().BeEmpty();
		}

		[Test]
		public async Task A_check_reads_the_roster_as_far_ahead_as_its_longest_rule_window()
		{
			var to = new List<DateTime>();
			_roster.Setup(r => r.ResolveAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<RosterResolveOptions>(), It.IsAny<CancellationToken>()))
				.Callback((int d, DateTime from, DateTime until, RosterResolveOptions o, CancellationToken c) => to.Add(until))
				.ReturnsAsync(() => new RosterWindow { DepartmentId = Dept, Segments = _segments.ToList() });
			var proposal = Proposal(Member, 8);

			SixteenHourSet(LaborRuleSeverities.Warn);
			await _service.CheckAsync(proposal);
			ActiveSet((LaborRuleKinds.WeeklyRest, new LaborRuleParameters { WindowDays = 28, Hours = 36m }, LaborRuleSeverities.Warn));
			await _service.CheckAsync(proposal);

			to.Should().Equal(proposal.EndsOnUtc.AddDays(LaborRulesService.LookAheadDays), proposal.EndsOnUtc.AddDays(29));
		}

		[Test]
		public async Task A_failed_override_lookup_for_one_trade_participant_keeps_the_others_block()
		{
			SixteenHourSet(LaborRuleSeverities.Block);
			var reads = 0;
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.OverrideLaborRules))
				.Returns(() => ++reads > 1 ? Task.FromException<Permission>(new InvalidOperationException("permissions down")) : Task.FromResult(_overridePermission));
			var outsider = Proposal(Outsider, 17, point: LaborRulePoints.Trade);   // another group while locked: blocked
			var member = Proposal(Member, 17, days: 4, point: LaborRulePoints.Trade); // the lookup fails

			var gate = await _service.GateAsync(new[] { outsider, member }, Overrider, "Swap");

			gate.Items.Should().HaveCount(2);
			gate.Items[0].Outcome.Should().Be(LaborRuleGateOutcomes.Blocked);
			gate.Items[1].Outcome.Should().Be(LaborRuleGateOutcomes.Blocked);
			gate.Items[1].Result.Findings.Should().NotBeEmpty();
			gate.Outcome.Should().Be(LaborRuleGateOutcomes.Blocked, "the known block stands");
		}

		[Test]
		public async Task A_concurrent_duplicate_opt_out_loses_as_opt_out_exists()
		{
			_optOuts.Setup(o => o.InsertAsync(It.IsAny<LaborRuleOptOut>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Returns((LaborRuleOptOut o, CancellationToken c, bool f) =>
				{
					// The other request committed first; the unique in-force index refuses this one.
					_optOutRows.Add(new LaborRuleOptOut { LaborRuleOptOutId = 799, DepartmentId = Dept, UserId = o.UserId, Kind = o.Kind, SignedOn = o.SignedOn });
					return Task.FromException<LaborRuleOptOut>(new InvalidOperationException("UX_LaborRuleOptOuts_InForce"));
				});

			(await _service.RecordOptOutAsync(Dept, Member, (int)LaborRuleKinds.RollingAverageHours, Today, Manager)).Error.Should().Be(LaborRuleErrors.OptOutExists);
			_audits.Should().BeEmpty();

			_optOutRows.Clear();
			_optOuts.Setup(o => o.InsertAsync(It.IsAny<LaborRuleOptOut>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("db down"));
			Func<Task> record = () => _service.RecordOptOutAsync(Dept, Member, (int)LaborRuleKinds.RollingAverageHours, Today, Manager);
			await record.Should().ThrowAsync<InvalidOperationException>("any other failure is not a duplicate");
		}

		[Test]
		public void Numbers_past_the_int_range_are_refused_as_out_of_range_rather_than_overflowing()
		{
			var p = new LaborRuleParameters();
			p.Set(LaborRuleParameterFields.Days, 99999999999m);
			p.Set(LaborRuleParameterFields.Hours, 1e20m);

			p.Days.Should().Be(int.MaxValue);
			p.Hours.Should().Be(1e20m, "a decimal field keeps its value");
			p.Validate(LaborRuleKinds.MaxConsecutiveDays).Should().Be(LaborRuleParameterErrors.DaysOutOfRange);
			p.Validate(LaborRuleKinds.MaxShiftLength).Should().Be(LaborRuleParameterErrors.HoursOutOfRange);
		}

		[Test]
		public void A_night_time_must_be_exactly_hours_and_minutes()
		{
			LaborRuleFormat.ParseMinute("10:30").Should().Be(630);
			LaborRuleFormat.ParseMinute("9:05").Should().Be(545);
			LaborRuleFormat.ParseMinute("10:30:99").Should().BeNull();
			LaborRuleFormat.ParseMinute("10").Should().BeNull();
		}

		#endregion PR #600 review fixes
	}
}
