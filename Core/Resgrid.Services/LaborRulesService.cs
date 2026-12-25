using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.LaborRules;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM4 labor rules as data with the free safety packs (shifts plan §4.12, R11, R12, R26, §12.2 F6, §12.3, §12.4, §12.5; free tier
	/// D4). Rule sets come from packs (NWCG, EU WTD, UK WTR, Canada federal, fatigue basics) or are custom; every change bumps the set's version
	/// and is audited; a set is activated after a 28-day impact preview. <see cref="CheckAsync"/> runs the pure <see cref="LaborRuleEvaluator"/>
	/// over the member's roster around a proposal; the gate (<see cref="GateAsync"/>, <see cref="CompleteGateAsync"/>) sits in front of
	/// sign-up, assignment and trade. Manage Labor Rules (148) administers; Override Labor Rules (149, lockable to group) goes past a Block
	/// finding with a reason, never for the holder themself. Override reasons are private (ADP catalog 43).
	/// </summary>
	public class LaborRulesService : ILaborRulesService
	{
		/// <summary>The roster is read at least this far past the proposal's end (rest and day-off rules look at what follows).</summary>
		public const int LookAheadDays = 14;

		/// <summary>
		/// Days read past the proposal's end: a rule's rolling window touches the proposal from either side, so the horizon is at least the
		/// rules' own reach (the evaluator's look-back days, e.g. a 28-day weekly-rest window), never under <see cref="LookAheadDays"/>.
		/// </summary>
		public static int LookAheadFor(int lookbackDays) => Math.Max(LookAheadDays, lookbackDays);

		/// <summary>The overrides log reaches back at most this far.</summary>
		public const int MaxOverrideDays = 366;

		public const string SubjectShiftDay = "ShiftDay";
		public const string SubjectTrade = "Trade";

		private readonly ILaborRuleSetsRepository _sets;
		private readonly ILaborRulesRepository _rules;
		private readonly ILaborRuleOverridesRepository _overrides;
		private readonly ILaborRuleOptOutsRepository _optOuts;
		private readonly IMemberLaborClassesRepository _classes;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentSettingsService _settings;
		private readonly IFeatureToggleService _flags;
		private readonly Lazy<IShiftsService> _shifts;
		private readonly Lazy<IRosterService> _roster;
		private readonly Lazy<IProtectedWriteService> _protectedWrite;
		private readonly Lazy<IProtectedReadService> _protectedRead;
		private readonly IProtectedGrantContext _grant;
		private readonly IEventAggregator _events;
		private readonly IUnitOfWork _unitOfWork;

		public LaborRulesService(ILaborRuleSetsRepository sets, ILaborRulesRepository rules, ILaborRuleOverridesRepository overrides,
			ILaborRuleOptOutsRepository optOuts, IMemberLaborClassesRepository classes, IDepartmentsService departments, IDepartmentGroupsService groups,
			IPersonnelRolesService roles, IPermissionsService permissions, IDepartmentSettingsService settings, IFeatureToggleService flags,
			Lazy<IShiftsService> shifts, Lazy<IRosterService> roster, Lazy<IProtectedWriteService> protectedWrite, Lazy<IProtectedReadService> protectedRead,
			IProtectedGrantContext grant, IEventAggregator events, IUnitOfWork unitOfWork = null)
		{
			_sets = sets;
			_rules = rules;
			_overrides = overrides;
			_optOuts = optOuts;
			_classes = classes;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_settings = settings;
			_flags = flags;
			_shifts = shifts;
			_roster = roster;
			_protectedWrite = protectedWrite;
			_protectedRead = protectedRead;
			_grant = grant;
			_events = events;
			_unitOfWork = unitOfWork;
		}

		#region Flag and access

		public async Task<bool> IsEnabledAsync(int departmentId) => await GetEnabledStateAsync(departmentId) == true;

		public async Task<bool?> GetEnabledStateAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				var modules = await _settings.GetDepartmentModuleSettingsAsync(departmentId);
				if (modules != null && modules.ShiftsDisabled)
					return false;
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsLaborRules, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts labor rules: the module setting or feature flag could not be read; labor rules stay off.");
				return null;
			}
		}

		public async Task<LaborRuleAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new LaborRuleAccess { Enabled = await IsEnabledAsync(departmentId) };
			if (!access.Enabled || string.IsNullOrWhiteSpace(userId))
				return access;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return access;

			access.IsMember = true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			access.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;

			var groupOfUser = await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>();
			foreach (var pair in groupOfUser)
				if (Same(pair.Key, userId) && pair.Value > 0)
					access.GroupIds.Add(pair.Value);
			var adminOf = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
				.Where(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId))
				.Select(a => a.DepartmentGroupId).Distinct().ToList();
			foreach (var group in adminOf)
				access.GroupIds.Add(group);

			if (access.IsDepartmentAdmin)
			{
				access.CanManage = true;
				access.CanOverride = true;
				return access;
			}

			var roles = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();

			var manage = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageLaborRules);
			var manageDescriptor = LaborRulePermissionCatalog.Get(PermissionTypes.ManageLaborRules);
			access.CanManage = RecordPermissionEvaluation.IsSatisfied(manage?.Action ?? (int)manageDescriptor.NoRowDefault, manage?.Data, false, adminOf.Count > 0, roles);

			var over = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.OverrideLaborRules);
			var overDescriptor = LaborRulePermissionCatalog.Get(PermissionTypes.OverrideLaborRules);
			access.CanOverride = RecordPermissionEvaluation.IsSatisfied(over?.Action ?? (int)overDescriptor.NoRowDefault, over?.Data, false, adminOf.Count > 0, roles);
			access.OverrideLockedToGroup = over?.LockToGroup ?? overDescriptor.NoRowLockToGroup;
			return access;
		}

		public async Task<bool> CanOverrideForAsync(int departmentId, string actorUserId, string memberUserId)
		{
			// Separation of duties (shifts plan §12.4 rule 4): an override never comes from the member it concerns.
			if (string.IsNullOrWhiteSpace(actorUserId) || string.IsNullOrWhiteSpace(memberUserId) || Same(actorUserId, memberUserId))
				return false;

			var access = await GetAccessAsync(departmentId, actorUserId);
			if (!access.Enabled || !access.IsMember || !access.CanOverride)
				return false;
			if (access.IsDepartmentAdmin || !access.OverrideLockedToGroup)
				return true;

			var groupOfUser = await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>();
			foreach (var pair in groupOfUser)
				if (Same(pair.Key, memberUserId) && access.GroupIds.Contains(pair.Value))
					return true;
			return false;
		}

		#endregion Flag and access

		#region Rule sets

		public IReadOnlyList<LaborRulePack> GetPacks() => LaborRulePacks.All;

		public async Task<List<LaborRuleSetView>> GetRuleSetsAsync(int departmentId)
		{
			if (departmentId <= 0)
				return new List<LaborRuleSetView>();
			var sets = (await _sets.GetForDepartmentAsync(departmentId) ?? new List<LaborRuleSet>()).Where(s => s.DepartmentId == departmentId && !s.IsDeleted).ToList();
			var rules = (await _rules.GetForDepartmentAsync(departmentId) ?? new List<LaborRule>()).Where(r => r.DepartmentId == departmentId).ToList();
			return sets.Select(s => new LaborRuleSetView
			{
				Set = s,
				Rules = rules.Where(r => r.LaborRuleSetId == s.LaborRuleSetId).OrderBy(r => r.SortOrder).ThenBy(r => r.LaborRuleId).ToList()
			}).ToList();
		}

		public async Task<LaborRuleSetView> GetRuleSetAsync(int departmentId, int laborRuleSetId)
		{
			var set = await LiveSetAsync(departmentId, laborRuleSetId);
			if (set == null)
				return null;
			var rules = (await _rules.GetForSetAsync(departmentId, laborRuleSetId) ?? new List<LaborRule>()).Where(r => r.DepartmentId == departmentId).ToList();
			return new LaborRuleSetView { Set = set, Rules = rules.OrderBy(r => r.SortOrder).ThenBy(r => r.LaborRuleId).ToList() };
		}

		public async Task<LaborRuleOutcome<LaborRuleSet>> AddPackAsync(int departmentId, string packKey, string name, DateTime effectiveFromLocal, string userId,
			CancellationToken cancellationToken = default)
		{
			var refusal = await ManageRefusalAsync(departmentId, userId);
			if (refusal != LaborRuleErrors.None)
				return LaborRuleOutcome<LaborRuleSet>.Fail(refusal);

			var pack = LaborRulePacks.Find(packKey);
			if (pack == null)
				return LaborRuleOutcome<LaborRuleSet>.Fail(LaborRuleErrors.InvalidPack);
			var cleanName = CleanName(name);
			if (cleanName == null)
				return LaborRuleOutcome<LaborRuleSet>.Fail(LaborRuleErrors.InvalidName);
			if (!IsValidDate(effectiveFromLocal))
				return LaborRuleOutcome<LaborRuleSet>.Fail(LaborRuleErrors.InvalidEffectiveDate);

			var (set, rules) = LaborRulePacks.Build(pack, departmentId, cleanName, effectiveFromLocal, userId, DateTime.UtcNow);
			// The set and its rules commit together: a failed rule insert leaves no partial set.
			LaborRuleSet saved = null;
			await InTransactionAsync(async () =>
			{
				saved = await _sets.InsertAsync(set, cancellationToken);
				foreach (var rule in rules)
				{
					rule.LaborRuleSetId = saved.LaborRuleSetId;
					await _rules.InsertAsync(rule, cancellationToken);
				}
			}, cancellationToken);

			Audit(departmentId, userId, AuditLogTypes.LaborRuleSetChanged, null, Json(SetSnapshot(saved, rules)));
			return LaborRuleOutcome<LaborRuleSet>.Ok(saved);
		}

		public Task<LaborRuleOutcome<LaborRuleSet>> SaveRuleSetAsync(LaborRuleSet set, string userId, CancellationToken cancellationToken = default) =>
			SaveRuleSetCoreAsync(set, userId, false, cancellationToken);

		public Task<LaborRuleOutcome<LaborRuleSet>> SaveRuleSetDetailsAsync(LaborRuleSet set, string userId, CancellationToken cancellationToken = default) =>
			SaveRuleSetCoreAsync(set, userId, true, cancellationToken);

		/// <param name="detailsOnly">Name, effective date and classes only: <see cref="LaborRuleSet.IsActive"/> is ignored (never activates or deactivates).</param>
		private async Task<LaborRuleOutcome<LaborRuleSet>> SaveRuleSetCoreAsync(LaborRuleSet set, string userId, bool detailsOnly, CancellationToken cancellationToken)
		{
			if (set == null)
				return LaborRuleOutcome<LaborRuleSet>.Fail(LaborRuleErrors.NotFound);
			var refusal = await ManageRefusalAsync(set.DepartmentId, userId);
			if (refusal != LaborRuleErrors.None)
				return LaborRuleOutcome<LaborRuleSet>.Fail(refusal);

			var existing = await LiveSetAsync(set.DepartmentId, set.LaborRuleSetId);
			if (existing == null)
				return LaborRuleOutcome<LaborRuleSet>.Fail(LaborRuleErrors.NotFound);
			var name = CleanName(set.Name);
			if (name == null)
				return LaborRuleOutcome<LaborRuleSet>.Fail(LaborRuleErrors.InvalidName);
			if (!IsValidDate(set.EffectiveFrom))
				return LaborRuleOutcome<LaborRuleSet>.Fail(LaborRuleErrors.InvalidEffectiveDate);
			if (!TryNormalizeClasses(set.AppliesToClasses, out var classes))
				return LaborRuleOutcome<LaborRuleSet>.Fail(LaborRuleErrors.InvalidClasses);

			var rules = await _rules.GetForSetAsync(set.DepartmentId, existing.LaborRuleSetId) ?? new List<LaborRule>();
			var activate = !detailsOnly && set.IsActive && !existing.IsActive;
			var deactivate = !detailsOnly && !set.IsActive && existing.IsActive;
			var changed = existing.Name != name || existing.EffectiveFrom.Date != set.EffectiveFrom.Date || (existing.AppliesToClasses ?? "") != (classes ?? "") || deactivate;

			if (changed)
			{
				var before = Json(SetSnapshot(existing, rules));
				existing.Name = name;
				existing.EffectiveFrom = set.EffectiveFrom.Date;
				existing.AppliesToClasses = classes;
				if (deactivate)
					existing.IsActive = false;
				existing.Version++;
				existing.UpdatedOn = DateTime.UtcNow;
				existing.UpdatedByUserId = userId;
				existing = await _sets.UpdateAsync(existing, cancellationToken);
				Audit(existing.DepartmentId, userId, AuditLogTypes.LaborRuleSetChanged, before, Json(SetSnapshot(existing, rules)));
			}

			if (activate)
			{
				var activated = await ActivateRuleSetAsync(existing.DepartmentId, existing.LaborRuleSetId, userId, cancellationToken);
				if (!activated.Success)
					return LaborRuleOutcome<LaborRuleSet>.Fail(activated.Error);
				existing = await LiveSetAsync(existing.DepartmentId, existing.LaborRuleSetId) ?? existing;
			}

			return LaborRuleOutcome<LaborRuleSet>.Ok(existing);
		}

		public async Task<LaborRuleOutcome<LaborRule>> SaveRuleAsync(LaborRule rule, string userId, CancellationToken cancellationToken = default)
		{
			if (rule == null)
				return LaborRuleOutcome<LaborRule>.Fail(LaborRuleErrors.NotFound);
			var refusal = await ManageRefusalAsync(rule.DepartmentId, userId);
			if (refusal != LaborRuleErrors.None)
				return LaborRuleOutcome<LaborRule>.Fail(refusal);

			var set = await LiveSetAsync(rule.DepartmentId, rule.LaborRuleSetId);
			if (set == null)
				return LaborRuleOutcome<LaborRule>.Fail(LaborRuleErrors.NotFound);
			var rules = await _rules.GetForSetAsync(rule.DepartmentId, set.LaborRuleSetId) ?? new List<LaborRule>();

			LaborRule existing = null;
			if (rule.LaborRuleId > 0)
			{
				existing = rules.FirstOrDefault(r => r.LaborRuleId == rule.LaborRuleId && r.DepartmentId == rule.DepartmentId);
				if (existing == null)
					return LaborRuleOutcome<LaborRule>.Fail(LaborRuleErrors.NotFound);
			}

			// A rule keeps its kind: a different kind is a new rule.
			var kindValue = existing?.Kind ?? rule.Kind;
			if (!LaborRuleParameters.IsKnownKind(kindValue))
				return LaborRuleOutcome<LaborRule>.Fail(LaborRuleErrors.InvalidKind);
			var kind = (LaborRuleKinds)kindValue;
			if (!LaborRuleParameters.TryParse(kind, rule.Parameters, out var parameters))
				return LaborRuleOutcome<LaborRule>.Fail(LaborRuleErrors.InvalidParameters, LaborRuleParameterErrors.Unreadable);
			var parameterError = parameters.Validate(kind);
			if (parameterError != LaborRuleParameterErrors.None)
				return LaborRuleOutcome<LaborRule>.Fail(LaborRuleErrors.InvalidParameters, parameterError);
			if (!Enum.IsDefined(typeof(LaborRuleSeverities), rule.Severity))
				return LaborRuleOutcome<LaborRule>.Fail(LaborRuleErrors.InvalidSeverity);
			if ((rule.AppliesAt & ~(int)LaborRulePoints.All) != 0)
				return LaborRuleOutcome<LaborRule>.Fail(LaborRuleErrors.InvalidPoints);

			var severity = LaborRuleEvaluator.SeverityOf(kind, rule.Severity);
			var json = parameters.Serialize(kind);
			var setBefore = Json(SetSnapshot(set, rules));
			LaborRule saved = null;
			if (existing != null && existing.Parameters == json && existing.Severity == severity && existing.AppliesAt == rule.AppliesAt && existing.IsActive == rule.IsActive)
				return LaborRuleOutcome<LaborRule>.Ok(existing);

			// The rule write and the set's version bump commit together; the audit follows the commit.
			await InTransactionAsync(async () =>
			{
				if (existing != null)
				{
					existing.Parameters = json;
					existing.Severity = severity;
					existing.AppliesAt = rule.AppliesAt;
					existing.IsActive = rule.IsActive;
					saved = await _rules.UpdateAsync(existing, cancellationToken);
				}
				else
				{
					saved = await _rules.InsertAsync(new LaborRule
					{
						DepartmentId = rule.DepartmentId,
						LaborRuleSetId = set.LaborRuleSetId,
						Kind = kindValue,
						Parameters = json,
						Severity = severity,
						AppliesAt = rule.AppliesAt,
						IsActive = rule.IsActive,
						SortOrder = rules.Count == 0 ? 0 : rules.Max(r => r.SortOrder) + 1
					}, cancellationToken);
					rules.Add(saved);
				}

				set.Version++;
				set.UpdatedOn = DateTime.UtcNow;
				set.UpdatedByUserId = userId;
				set = await _sets.UpdateAsync(set, cancellationToken);
			}, cancellationToken);
			Audit(set.DepartmentId, userId, AuditLogTypes.LaborRuleSetChanged, setBefore, Json(SetSnapshot(set, rules)));
			return LaborRuleOutcome<LaborRule>.Ok(saved);
		}

		public async Task<LaborRuleOutcome<bool>> DeleteRuleSetAsync(int departmentId, int laborRuleSetId, string userId, CancellationToken cancellationToken = default)
		{
			var refusal = await ManageRefusalAsync(departmentId, userId);
			if (refusal != LaborRuleErrors.None)
				return LaborRuleOutcome<bool>.Fail(refusal);
			var set = await LiveSetAsync(departmentId, laborRuleSetId);
			if (set == null)
				return LaborRuleOutcome<bool>.Fail(LaborRuleErrors.NotFound);

			var rules = await _rules.GetForSetAsync(departmentId, laborRuleSetId) ?? new List<LaborRule>();
			var before = Json(SetSnapshot(set, rules));
			set.IsDeleted = true;
			set.IsActive = false;
			set.Version++;
			set.UpdatedOn = DateTime.UtcNow;
			set.UpdatedByUserId = userId;
			await _sets.UpdateAsync(set, cancellationToken);
			Audit(departmentId, userId, AuditLogTypes.LaborRuleSetChanged, before, Json(SetSnapshot(set, rules)));
			return LaborRuleOutcome<bool>.Ok(true);
		}

		public async Task<LaborRuleOutcome<LaborRuleActivationPreview>> PreviewActivationAsync(int departmentId, int laborRuleSetId, string userId,
			CancellationToken cancellationToken = default)
		{
			var refusal = await ManageRefusalAsync(departmentId, userId);
			if (refusal != LaborRuleErrors.None)
				return LaborRuleOutcome<LaborRuleActivationPreview>.Fail(refusal);
			var view = await GetRuleSetAsync(departmentId, laborRuleSetId);
			if (view == null)
				return LaborRuleOutcome<LaborRuleActivationPreview>.Fail(LaborRuleErrors.NotFound);
			return LaborRuleOutcome<LaborRuleActivationPreview>.Ok(await ComputePreviewAsync(view.Set, view.Rules, DateTime.UtcNow, cancellationToken));
		}

		public async Task<LaborRuleOutcome<LaborRuleActivationPreview>> ActivateRuleSetAsync(int departmentId, int laborRuleSetId, string userId,
			CancellationToken cancellationToken = default)
		{
			var refusal = await ManageRefusalAsync(departmentId, userId);
			if (refusal != LaborRuleErrors.None)
				return LaborRuleOutcome<LaborRuleActivationPreview>.Fail(refusal);
			var view = await GetRuleSetAsync(departmentId, laborRuleSetId);
			if (view == null)
				return LaborRuleOutcome<LaborRuleActivationPreview>.Fail(LaborRuleErrors.NotFound);

			var now = DateTime.UtcNow;
			var preview = await ComputePreviewAsync(view.Set, view.Rules, now, cancellationToken);
			if (view.Set.IsActive)
				return LaborRuleOutcome<LaborRuleActivationPreview>.Ok(preview);

			var set = view.Set;
			var before = Json(SetSnapshot(set, view.Rules));
			// Only the version the preview evaluated, still inactive: a rule edit or another activation since then wins, and this one asks for
			// a new preview (an activation that already happened is not an error).
			if (!await _sets.TryActivateAsync(departmentId, set.LaborRuleSetId, preview.Version, userId, now, cancellationToken))
			{
				var current = await LiveSetAsync(departmentId, laborRuleSetId);
				return current != null && current.IsActive
					? LaborRuleOutcome<LaborRuleActivationPreview>.Ok(preview)
					: LaborRuleOutcome<LaborRuleActivationPreview>.Fail(LaborRuleErrors.SetChanged);
			}
			set.IsActive = true;
			set.Version = preview.Version + 1;
			set.UpdatedOn = now;
			set.UpdatedByUserId = userId;

			Audit(departmentId, userId, AuditLogTypes.LaborRuleSetActivated, before,
				Json(new { Set = SetSnapshot(set, view.Rules), preview.ImpactedMembers, preview.MembersChecked, preview.RosterUnavailable }));
			ContentWorkflowContext.Publish(_events, new LaborRuleWorkflowEvent
			{
				DepartmentId = departmentId,
				Change = LaborRuleWorkflowChanges.SetActivated,
				RuleSetId = set.LaborRuleSetId,
				RuleSetVersion = set.Version,
				PackKey = set.PackKey,
				RuleKind = string.Empty,
				ImpactedMembers = preview.ImpactedMembers,
				ActorUserId = userId,
				OccurredOn = now
			});
			return LaborRuleOutcome<LaborRuleActivationPreview>.Ok(preview);
		}

		public async Task<int> CountActiveRuleSetsAsync(int departmentId)
		{
			if (departmentId <= 0)
				return 0;
			return (await _sets.GetForDepartmentAsync(departmentId) ?? new List<LaborRuleSet>()).Count(s => s.DepartmentId == departmentId && s.IsActive && !s.IsDeleted);
		}

		private async Task<LaborRuleActivationPreview> ComputePreviewAsync(LaborRuleSet set, List<LaborRule> rules, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var preview = new LaborRuleActivationPreview
			{
				LaborRuleSetId = set.LaborRuleSetId,
				Version = set.Version,
				FromUtc = nowUtc,
				ToUtc = nowUtc.AddDays(LaborRuleActivationPreview.Days)
			};
			var active = (rules ?? new List<LaborRule>()).Where(r => r.IsActive && LaborRuleParameters.IsKnownKind(r.Kind)).ToList();
			if (active.Count == 0)
				return preview;

			var department = await _departments.GetDepartmentByIdAsync(set.DepartmentId, false);
			var clock = LaborRuleClock.For(department);
			var entries = LaborRuleEvaluationRule.From(set, active).ToList();
			var lookback = LaborRuleEvaluator.LookbackDays(active);

			RosterWindow window;
			try
			{
				window = await _roster.Value.ResolveAsync(set.DepartmentId, preview.FromUtc.AddDays(-lookback), preview.ToUtc.AddDays(LookAheadFor(lookback)),
					new RosterResolveOptions { IncludeDispatchers = true }, cancellationToken);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts labor rules: the roster could not be read for an activation preview.");
				preview.RosterUnavailable = true;
				return preview;
			}

			var classes = await _classes.GetForDepartmentAsync(set.DepartmentId) ?? new List<MemberLaborClass>();
			var optOuts = await _optOuts.GetForDepartmentAsync(set.DepartmentId) ?? new List<LaborRuleOptOut>();
			var setClasses = ParseClasses(set.AppliesToClasses);

			foreach (var member in Work(window?.Segments).GroupBy(s => s.UserId, StringComparer.OrdinalIgnoreCase))
			{
				var segments = member.ToList();
				var findings = new List<LaborRuleFinding>();
				var counted = false;
				foreach (var segment in segments.Where(s => s.StartsOnUtc >= preview.FromUtc && s.StartsOnUtc < preview.ToUtc))
				{
					var localDate = clock.LocalDate(segment.StartsOnUtc);
					if (set.EffectiveFrom.Date > localDate || !ClassesMatch(setClasses, ClassesOn(classes, member.Key, localDate)))
						continue;
					counted = true;
					findings.AddRange(LaborRuleEvaluator.Evaluate(new LaborRuleEvaluationInput
					{
						Rules = entries,
						Existing = segments.Where(s => !ReferenceEquals(s, segment) && !(s.StartsOnUtc == segment.StartsOnUtc && s.EndsOnUtc == segment.EndsOnUtc))
							.Select(s => new LaborWorkInterval(s.StartsOnUtc, s.EndsOnUtc, s.ShiftDayId)).ToList(),
						Proposed = new LaborWorkInterval(segment.StartsOnUtc, segment.EndsOnUtc, segment.ShiftDayId),
						Clock = clock,
						OptedOutKinds = OptedOutOn(optOuts, member.Key, localDate),
						Point = LaborRulePoints.All
					}));
				}

				if (counted)
					preview.MembersChecked++;
				var distinct = findings.GroupBy(f => (f.LaborRuleId, f.WindowStartUtc, f.WindowEndUtc)).Select(g => g.First()).ToList();
				if (distinct.Count > 0)
					preview.Members.Add(new LaborRuleMemberImpact { UserId = member.Key, Findings = distinct });
			}

			preview.Members = preview.Members.OrderByDescending(m => m.Findings.Max(f => LaborRuleEvaluator.Rank(f.Severity))).ThenByDescending(m => m.Findings.Count).ToList();
			return preview;
		}

		#endregion Rule sets

		#region Opt-outs

		public async Task<List<LaborRuleOptOut>> GetOptOutsAsync(int departmentId, string userId = null)
		{
			if (departmentId <= 0)
				return new List<LaborRuleOptOut>();
			var rows = string.IsNullOrWhiteSpace(userId)
				? await _optOuts.GetForDepartmentAsync(departmentId)
				: await _optOuts.GetForUserAsync(departmentId, userId);
			return (rows ?? new List<LaborRuleOptOut>()).Where(o => o.DepartmentId == departmentId).ToList();
		}

		public async Task<LaborRuleOutcome<LaborRuleOptOut>> RecordOptOutAsync(int departmentId, string memberUserId, int kind, DateTime signedOnLocal, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			var refusal = await ManageRefusalAsync(departmentId, actorUserId);
			if (refusal != LaborRuleErrors.None)
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(refusal);
			if (!LaborRuleParameters.IsOptOutKind(kind))
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(LaborRuleErrors.InvalidOptOutKind);
			if (!IsValidDate(signedOnLocal))
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(LaborRuleErrors.InvalidDate);
			var member = string.IsNullOrWhiteSpace(memberUserId) ? null : await _departments.GetDepartmentMemberAsync(memberUserId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(LaborRuleErrors.InvalidMember);

			var existing = await GetOptOutsAsync(departmentId, member.UserId);
			if (existing.Any(o => o.Kind == kind && (o.WithdrawnOn == null || o.WithdrawnOn.Value.Date > signedOnLocal.Date)))
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(LaborRuleErrors.OptOutExists);

			LaborRuleOptOut saved;
			try
			{
				saved = await _optOuts.InsertAsync(new LaborRuleOptOut
				{
					DepartmentId = departmentId,
					UserId = member.UserId,
					Kind = kind,
					SignedOn = signedOnLocal.Date,
					RecordedByUserId = actorUserId,
					RecordedOn = DateTime.UtcNow
				}, cancellationToken);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				// A concurrent record of the same kind won (UX_LaborRuleOptOuts_InForce): this one is the duplicate.
				var inForce = await GetOptOutsAsync(departmentId, member.UserId);
				if (inForce.Any(o => o.Kind == kind && o.WithdrawnOn == null))
					return LaborRuleOutcome<LaborRuleOptOut>.Fail(LaborRuleErrors.OptOutExists);
				throw;
			}
			Audit(departmentId, actorUserId, AuditLogTypes.WorkingTimeOptOutRecorded, null, Json(OptOutSnapshot(saved)), saved.UserId);
			return LaborRuleOutcome<LaborRuleOptOut>.Ok(saved);
		}

		public async Task<LaborRuleOutcome<LaborRuleOptOut>> WithdrawOptOutAsync(int departmentId, int laborRuleOptOutId, DateTime withdrawnOnLocal, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			var refusal = await ManageRefusalAsync(departmentId, actorUserId);
			if (refusal != LaborRuleErrors.None)
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(refusal);
			var row = laborRuleOptOutId <= 0 ? null : await _optOuts.GetByIdForDepartmentAsync(departmentId, laborRuleOptOutId);
			if (row == null || row.DepartmentId != departmentId)
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(LaborRuleErrors.NotFound);
			if (row.WithdrawnOn.HasValue)
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(LaborRuleErrors.AlreadyWithdrawn);
			if (!IsValidDate(withdrawnOnLocal) || withdrawnOnLocal.Date < row.SignedOn.Date)
				return LaborRuleOutcome<LaborRuleOptOut>.Fail(LaborRuleErrors.InvalidDate);

			var before = Json(OptOutSnapshot(row));
			row.WithdrawnOn = withdrawnOnLocal.Date;
			row.WithdrawnByUserId = actorUserId;
			row = await _optOuts.UpdateAsync(row, cancellationToken);
			Audit(departmentId, actorUserId, AuditLogTypes.WorkingTimeOptOutWithdrawn, before, Json(OptOutSnapshot(row)), row.UserId);
			return LaborRuleOutcome<LaborRuleOptOut>.Ok(row);
		}

		#endregion Opt-outs

		#region Overrides

		public async Task<List<LaborRuleOverrideView>> GetOverridesAsync(int departmentId, string viewerUserId, int days)
		{
			var views = new List<LaborRuleOverrideView>();
			var access = await GetAccessAsync(departmentId, viewerUserId);
			if (!access.Enabled || !access.IsMember)
				return views;

			var now = DateTime.UtcNow;
			var span = Math.Max(1, Math.Min(MaxOverrideDays, days));
			var rows = (await _overrides.GetForDepartmentAsync(departmentId, now.AddDays(-span), now) ?? new List<LaborRuleOverride>())
				.Where(o => o.DepartmentId == departmentId).ToList();

			if (!access.CanManage && !(access.CanOverride && (access.IsDepartmentAdmin || !access.OverrideLockedToGroup)))
			{
				HashSet<string> visible = null;
				if (access.CanOverride)
				{
					var groupOfUser = await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>();
					visible = new HashSet<string>(groupOfUser.Where(p => access.GroupIds.Contains(p.Value)).Select(p => p.Key), StringComparer.OrdinalIgnoreCase);
				}
				rows = rows.Where(o => Same(o.SubjectUserId, viewerUserId) || (visible != null && o.SubjectUserId != null && visible.Contains(o.SubjectUserId))).ToList();
			}

			// The reason is revealed only to the people who may read it (148/149 holders and the member); every row listed here is one of those.
			var withheld = await RevealAsync(departmentId, rows);
			var sets = (await _sets.GetForDepartmentAsync(departmentId) ?? new List<LaborRuleSet>()).ToDictionary(s => s.LaborRuleSetId, s => s.Name);
			foreach (var row in rows)
			{
				var reason = row.Reason;
				var sealedReason = reason != null && (ProtectedDataEnvelope.HasEnvelopePrefix(reason) || reason == ProtectedDataEnvelope.RedactionValue);
				views.Add(new LaborRuleOverrideView
				{
					Override = row,
					Reason = sealedReason ? null : reason,
					ReasonWithheld = sealedReason || (withheld && row.IsProtected && reason == null),
					SetName = sets.TryGetValue(row.LaborRuleSetId, out var name) ? name : null
				});
				row.Reason = null;
			}
			return views;
		}

		public async Task<int> CountOverridesAsync(int departmentId, int days)
		{
			if (departmentId <= 0)
				return 0;
			var now = DateTime.UtcNow;
			return await _overrides.CountForDepartmentAsync(departmentId, now.AddDays(-Math.Max(1, Math.Min(MaxOverrideDays, days))), now);
		}

		public async Task<List<LaborRuleOverride>> RecordOverrideAsync(LaborRuleCheckInput input, LaborRuleCheckResult result, string actorUserId, string reason,
			CancellationToken cancellationToken = default)
		{
			if (input == null || result == null || string.IsNullOrWhiteSpace(actorUserId))
				return null;
			var cleanReason = CleanReason(reason);
			if (cleanReason == null)
				return null;
			if (result.IsBlocked && !await CanOverrideForAsync(input.DepartmentId, actorUserId, input.UserId))
				return null;

			var rows = new List<LaborRuleOverride>();
			var now = DateTime.UtcNow;
			foreach (var finding in (result.Findings ?? new List<LaborRuleFinding>())
				         .Where(f => f.Severity == (int)LaborRuleSeverities.Block || f.Severity == (int)LaborRuleSeverities.RequireReason))
			{
				var row = await _overrides.InsertAsync(new LaborRuleOverride
				{
					DepartmentId = input.DepartmentId,
					LaborRuleSetId = finding.LaborRuleSetId,
					RuleSetVersion = finding.RuleSetVersion,
					LaborRuleId = finding.LaborRuleId,
					Kind = finding.Kind,
					Severity = finding.Severity,
					Point = (int)input.Point,
					SubjectUserId = input.UserId,
					SubjectKind = Truncate(string.IsNullOrWhiteSpace(input.SubjectKind) ? SubjectShiftDay : input.SubjectKind, 32),
					SubjectId = Truncate(input.SubjectId, 64),
					Measure = Truncate(finding.Measure, 64),
					Reason = null,
					OverriddenByUserId = actorUserId,
					OverriddenOn = now
				}, cancellationToken);

				await KeepReasonAsync(row, cleanReason, cancellationToken);
				rows.Add(row);

				Audit(input.DepartmentId, actorUserId, AuditLogTypes.LaborRuleOverridden, null, Json(OverrideSnapshot(row)), input.UserId);
				ContentWorkflowContext.Publish(_events, new LaborRuleWorkflowEvent
				{
					DepartmentId = input.DepartmentId,
					Change = LaborRuleWorkflowChanges.Overridden,
					RuleSetId = finding.LaborRuleSetId,
					RuleSetVersion = finding.RuleSetVersion,
					PackKey = finding.PackKey,
					RuleKind = ((LaborRuleKinds)finding.Kind).ToString(),
					Severity = ((LaborRuleSeverities)finding.Severity).ToString(),
					AppliesAt = input.Point.ToString(),
					SubjectKind = row.SubjectKind,
					SubjectId = row.SubjectId,
					MemberUserId = input.UserId,
					ActorUserId = actorUserId,
					OccurredOn = now
				});
			}
			return rows;
		}

		/// <summary>Seals the reason (ADP catalog 43) and writes it once; a reason that cannot be sealed is not kept rather than stored in plaintext.</summary>
		private async Task KeepReasonAsync(LaborRuleOverride row, string reason, CancellationToken cancellationToken)
		{
			row.Reason = reason;
			try
			{
				var result = await _protectedWrite.Value.PrepareRecordsEntityWriteAsync(row.DepartmentId, row, null, row.LaborRuleOverrideId.ToString(CultureInfo.InvariantCulture),
					LaborRuleProtectedFields.Overrides,
					() => { row.IsProtected = true; row.ProtectedCatalogVersion = Math.Max(row.ProtectedCatalogVersion, LaborRuleProtectedFields.CatalogVersion); },
					null, null, true, cancellationToken);
				if (result != null && !result.Success)
				{
					Logging.LogError($"Shifts labor rules: an override reason could not be sealed ({result.Reason}) and was not kept.");
					row.Reason = null;
					return;
				}
				await _overrides.SetReasonAsync(row.DepartmentId, row.LaborRuleOverrideId, row.Reason, row.IsProtected, row.ProtectedCatalogVersion, cancellationToken);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts labor rules: an override reason could not be sealed and was not kept.");
				row.Reason = null;
			}
		}

		/// <summary>Reveals for the caller's grant; true when something stayed withheld. Never throws (a failure withholds).</summary>
		private async Task<bool> RevealAsync(int departmentId, List<LaborRuleOverride> rows)
		{
			if (rows == null || rows.Count == 0)
				return false;
			try
			{
				var result = await _protectedRead.Value.ResolveRecordsEntitiesForReadAsync(departmentId,
					rows.Select(r => (r, r.LaborRuleOverrideId.ToString(CultureInfo.InvariantCulture))).ToList(), LaborRuleProtectedFields.Overrides, _grant?.GrantToken, _grant?.UserId);
				return result != null && result.RedactedFields != null && result.RedactedFields.Count > 0;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Protected labor rule override reasons could not be resolved for read.");
				foreach (var row in rows)
					if (ProtectedDataEnvelope.HasEnvelopePrefix(row.Reason))
						row.Reason = ProtectedDataEnvelope.RedactionValue;
				return true;
			}
		}

		#endregion Overrides

		#region Check and gate

		public async Task<LaborRuleCheckResult> CheckAsync(LaborRuleCheckInput input, CancellationToken cancellationToken = default)
		{
			try
			{
				if (input == null || input.DepartmentId <= 0 || string.IsNullOrWhiteSpace(input.UserId) || input.EndsOnUtc <= input.StartsOnUtc)
					return LaborRuleCheckResult.None;
				var enabled = await GetEnabledStateAsync(input.DepartmentId);
				if (enabled == null)
					return LaborRuleCheckResult.Failed;
				if (enabled == false)
					return LaborRuleCheckResult.None;

				var department = await _departments.GetDepartmentByIdAsync(input.DepartmentId, false);
				var clock = LaborRuleClock.For(department);
				var startUtc = DateTime.SpecifyKind(input.StartsOnUtc, DateTimeKind.Utc);
				var endUtc = DateTime.SpecifyKind(input.EndsOnUtc, DateTimeKind.Utc);
				var localDate = clock.LocalDate(startUtc);

				var entries = await ApplicableRulesAsync(input.DepartmentId, input.UserId, localDate, input.Point);
				// The overlap with the member's other shifts is checked with or without a rule set (a warning, never a refusal).
				var checkOverlap = input.ShiftDayId.HasValue && (input.Point & LaborRuleBuiltInKinds.OverlapPoints) != 0;
				if (entries.Count == 0 && !checkOverlap)
					return LaborRuleCheckResult.None;

				// Without rules only the proposal's own window is read.
				var lookback = entries.Count == 0 ? 0 : LaborRuleEvaluator.LookbackDays(entries.Select(e => e.Rule));
				var window = await _roster.Value.ResolveAsync(input.DepartmentId, startUtc.AddDays(-lookback),
					entries.Count == 0 ? endUtc : endUtc.AddDays(LookAheadFor(lookback)), new RosterResolveOptions { IncludeDispatchers = true }, cancellationToken);

				var others = Work(window?.Segments)
					.Where(s => Same(s.UserId, input.UserId))
					.Where(s => !(input.ReplacesShiftDayId.HasValue && s.ShiftDayId == input.ReplacesShiftDayId))
					.Where(s => !(s.Source == RosterSegmentSources.Standing && s.ShiftId.HasValue && input.LeavesStandingShiftIds?.Contains(s.ShiftId.Value) == true &&
						input.LeavesFromLocalDate.HasValue && clock.LocalDate(s.StartsOnUtc) >= input.LeavesFromLocalDate.Value.Date))
					.Where(s => !(input.ShiftDayId.HasValue && s.ShiftDayId == input.ShiftDayId &&
						(!input.IncludesOtherWorkOnShiftDay || (s.StartsOnUtc == startUtc && s.EndsOnUtc == endUtc))))
					.ToList();

				var findings = checkOverlap ? LaborRuleOverlaps.Find(others, startUtc, endUtc) : new List<LaborRuleFinding>();
				if (entries.Count == 0)
					return LaborRuleEvaluator.ToResult(findings);

				var existing = others
					.Where(s => !(s.StartsOnUtc == startUtc && s.EndsOnUtc == endUtc))
					.Select(s => new LaborWorkInterval(s.StartsOnUtc, s.EndsOnUtc, s.ShiftDayId))
					.ToList();

				var optOuts = await _optOuts.GetForUserAsync(input.DepartmentId, input.UserId) ?? new List<LaborRuleOptOut>();
				findings.AddRange(LaborRuleEvaluator.Evaluate(new LaborRuleEvaluationInput
				{
					Rules = entries,
					Existing = existing,
					Proposed = new LaborWorkInterval(startUtc, endUtc, input.ShiftDayId),
					Clock = clock,
					OptedOutKinds = OptedOutOn(optOuts, input.UserId, localDate),
					Point = input.Point
				}));
				return LaborRuleEvaluator.ToResult(findings);
			}
			catch (OperationCanceledException)
			{
				return LaborRuleCheckResult.Failed;
			}
			catch (Exception ex)
			{
				// Scheduling is never stopped by the checker being down; the result says the check did not run.
				Logging.LogException(ex, "Shifts labor rules: a check failed; the action goes ahead without labor rule findings.");
				return LaborRuleCheckResult.Failed;
			}
		}

		public async Task<LaborRuleCheckInput> BuildShiftDayInputAsync(int departmentId, int shiftDayId, string userId, LaborRulePoints point,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || shiftDayId <= 0 || string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return null;
			try
			{
				var day = await _shifts.Value.GetShiftDayByIdAsync(shiftDayId);
				if (day == null)
					return null;
				var shift = await _shifts.Value.GetShiftByIdAsync(day.ShiftId);
				if (shift == null || shift.DepartmentId != departmentId)
					return null;
				var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
				var (start, end) = ShiftTimes.UtcWindow(day, shift, department);
				return new LaborRuleCheckInput
				{
					DepartmentId = departmentId,
					UserId = userId,
					Point = point,
					StartsOnUtc = start,
					EndsOnUtc = end,
					SubjectKind = SubjectShiftDay,
					SubjectId = shiftDayId.ToString(CultureInfo.InvariantCulture),
					ShiftDayId = shiftDayId
				};
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts labor rules: a shift day could not be read for a check.");
				return null;
			}
		}

		public async Task<List<LaborRuleCheckInput>> BuildTradeInputsAsync(ShiftSignupTrade trade, string takerUserId, int? targetShiftSignupId,
			CancellationToken cancellationToken = default)
		{
			var inputs = new List<LaborRuleCheckInput>();
			var source = trade?.SourceShiftSignup;
			var departmentId = trade?.GetDepartmentId();
			if (source == null || !departmentId.HasValue || !await IsEnabledAsync(departmentId.Value))
				return inputs; // a static (workshift) day trade has no shift day to check; nothing is checked while labor rules are off

			try
			{
				var department = await _departments.GetDepartmentByIdAsync(departmentId.Value, false);
				var sourceDay = await DayOfSignupAsync(source, departmentId.Value);
				if (sourceDay.Day == null)
					return inputs;

				var targetId = targetShiftSignupId > 0 ? targetShiftSignupId : trade.TargetShiftSignupId;
				var target = targetId > 0 ? await _shifts.Value.GetShiftSignupByIdAsync(targetId.Value) : null;
				var taker = target?.UserId ?? (string.IsNullOrWhiteSpace(takerUserId) ? trade.UserId : takerUserId);
				var targetDay = target != null ? await DayOfSignupAsync(target, departmentId.Value) : (null, null);
				if (string.IsNullOrWhiteSpace(taker))
					return inputs;

				var tradeId = trade.ShiftSignupTradeId.ToString(CultureInfo.InvariantCulture);
				var (sourceStart, sourceEnd) = ShiftTimes.UtcWindow(sourceDay.Day, sourceDay.Shift, department);
				inputs.Add(new LaborRuleCheckInput
				{
					DepartmentId = departmentId.Value,
					UserId = taker,
					Point = LaborRulePoints.Trade,
					StartsOnUtc = sourceStart,
					EndsOnUtc = sourceEnd,
					SubjectKind = SubjectTrade,
					SubjectId = tradeId,
					ShiftDayId = sourceDay.Day.ShiftDayId,
					ReplacesShiftDayId = targetDay.Day?.ShiftDayId
				});

				var requester = trade.GetSourceUserId();
				if (targetDay.Day != null && !string.IsNullOrWhiteSpace(requester))
				{
					var (targetStart, targetEnd) = ShiftTimes.UtcWindow(targetDay.Day, targetDay.Shift, department);
					inputs.Add(new LaborRuleCheckInput
					{
						DepartmentId = departmentId.Value,
						UserId = requester,
						Point = LaborRulePoints.Trade,
						StartsOnUtc = targetStart,
						EndsOnUtc = targetEnd,
						SubjectKind = SubjectTrade,
						SubjectId = tradeId,
						ShiftDayId = targetDay.Day.ShiftDayId,
						ReplacesShiftDayId = sourceDay.Day.ShiftDayId
					});
				}
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts labor rules: a trade could not be read for a check.");
				inputs.Clear();
			}
			return inputs;
		}

		public async Task<LaborRuleGate> GateAsync(IEnumerable<LaborRuleCheckInput> inputs, string actorUserId, string reason, CancellationToken cancellationToken = default)
		{
			var gate = new LaborRuleGate { Reason = CleanReason(reason) };
			try
			{
				foreach (var input in (inputs ?? Enumerable.Empty<LaborRuleCheckInput>()).Where(i => i != null))
				{
					var result = await CheckAsync(input, cancellationToken) ?? LaborRuleCheckResult.None;
					var item = new LaborRuleGateItem { Input = input, Result = result };
					if (result.IsBlocked)
					{
						try
						{
							item.CanOverride = await CanOverrideForAsync(input.DepartmentId, actorUserId, input.UserId);
						}
						catch (Exception ex) when (!(ex is OperationCanceledException))
						{
							// A known block still applies when override authority cannot be established.
							Logging.LogException(ex, "Shifts labor rules override permission unavailable.");
							item.CanOverride = false;
						}
					}

					if (!result.NeedsReason)
						item.Outcome = LaborRuleGateOutcomes.Proceed;
					else if (result.IsBlocked && !item.CanOverride)
						item.Outcome = LaborRuleGateOutcomes.Blocked;
					else if (gate.Reason == null)
						item.Outcome = LaborRuleGateOutcomes.ReasonRequired;
					else
						item.Outcome = LaborRuleGateOutcomes.Proceed;
					gate.Items.Add(item);
				}
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts labor rules: a gate failed; the action goes ahead without labor rule findings.");
				return new LaborRuleGate { Reason = gate.Reason };
			}
			return gate;
		}

		public async Task<int> CompleteGateAsync(LaborRuleGate gate, string actorUserId, CancellationToken cancellationToken = default)
		{
			if (gate == null || !gate.RecordsOverride || gate.Reason == null)
				return 0;
			var written = 0;
			foreach (var item in gate.Items.Where(i => i.Result != null && i.Result.NeedsReason && i.Outcome == LaborRuleGateOutcomes.Proceed))
			{
				try
				{
					written += (await RecordOverrideAsync(item.Input, item.Result, actorUserId, gate.Reason, cancellationToken))?.Count ?? 0;
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					Logging.LogException(ex, "Shifts labor rules: an override could not be recorded.");
				}
			}
			return written;
		}

		private async Task<List<LaborRuleEvaluationRule>> ApplicableRulesAsync(int departmentId, string userId, DateTime localDate, LaborRulePoints point)
		{
			var sets = (await _sets.GetForDepartmentAsync(departmentId) ?? new List<LaborRuleSet>())
				.Where(s => s.DepartmentId == departmentId && s.IsActive && !s.IsDeleted && s.EffectiveFrom.Date <= localDate).ToList();
			if (sets.Count == 0)
				return new List<LaborRuleEvaluationRule>();

			var memberClasses = ClassesOn(await _classes.GetForUserAsync(departmentId, userId) ?? new List<MemberLaborClass>(), userId, localDate);
			sets = sets.Where(s => ClassesMatch(ParseClasses(s.AppliesToClasses), memberClasses)).ToList();
			if (sets.Count == 0)
				return new List<LaborRuleEvaluationRule>();

			var rules = (await _rules.GetForDepartmentAsync(departmentId) ?? new List<LaborRule>())
				.Where(r => r.DepartmentId == departmentId && r.IsActive && ((LaborRulePoints)r.AppliesAt & point) != 0).ToList();
			return sets.SelectMany(s => LaborRuleEvaluationRule.From(s, rules.Where(r => r.LaborRuleSetId == s.LaborRuleSetId))).ToList();
		}

		private async Task<(ShiftDay Day, Shift Shift)> DayOfSignupAsync(ShiftSignup signup, int departmentId)
		{
			var shift = await _shifts.Value.GetShiftByIdAsync(signup.ShiftId);
			if (shift == null || shift.DepartmentId != departmentId)
				return (null, null);
			var day = (shift.Days ?? new List<ShiftDay>()).FirstOrDefault(d => d != null && d.Day.Date == signup.ShiftDay.Date);
			return (day, shift);
		}

		#endregion Check and gate

		#region Helpers

		/// <summary>The member's work: segments with a member and a window, not on leave (pending sign-ups count: they are work the member asked for).</summary>
		private static IEnumerable<RosterSegment> Work(IEnumerable<RosterSegment> segments) =>
			(segments ?? Enumerable.Empty<RosterSegment>()).Where(s => s != null && !string.IsNullOrWhiteSpace(s.UserId) && !s.OnLeave && s.EndsOnUtc > s.StartsOnUtc);

		/// <summary>The member's labor class kinds in effect on the local date.</summary>
		public static HashSet<int> ClassesOn(IEnumerable<MemberLaborClass> classes, string userId, DateTime localDate) =>
			new HashSet<int>((classes ?? Enumerable.Empty<MemberLaborClass>())
				.Where(c => c != null && Same(c.UserId, userId) && (c.EffectiveFrom == null || c.EffectiveFrom.Value.Date <= localDate.Date) &&
				            (c.EffectiveTo == null || c.EffectiveTo.Value.Date >= localDate.Date))
				.Select(c => c.ClassKind));

		/// <summary>A set for every member (no classes) matches anyone; otherwise the member needs one of its classes on the date.</summary>
		public static bool ClassesMatch(HashSet<int> setClasses, HashSet<int> memberClasses) =>
			setClasses == null || setClasses.Count == 0 || (memberClasses != null && memberClasses.Overlaps(setClasses));

		public static HashSet<int> ParseClasses(string csv)
		{
			var result = new HashSet<int>();
			foreach (var part in (csv ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
				if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
					result.Add(value);
			return result;
		}

		/// <summary>Normalizes the classes CSV (sorted, distinct); false when a value is not a <see cref="MemberLaborClassKinds"/>.</summary>
		public static bool TryNormalizeClasses(string csv, out string normalized)
		{
			normalized = null;
			var values = new SortedSet<int>();
			foreach (var part in (csv ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
			{
				if (!int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || !Enum.IsDefined(typeof(MemberLaborClassKinds), value))
					return false;
				values.Add(value);
			}
			normalized = values.Count == 0 ? null : string.Join(",", values.Select(v => v.ToString(CultureInfo.InvariantCulture)));
			return normalized == null || normalized.Length <= 200;
		}

		/// <summary>The kinds the member has an opt-out in force for on the local date (signed on or before it, not withdrawn by it).</summary>
		public static List<int> OptedOutOn(IEnumerable<LaborRuleOptOut> optOuts, string userId, DateTime localDate) =>
			(optOuts ?? Enumerable.Empty<LaborRuleOptOut>())
			.Where(o => o != null && Same(o.UserId, userId) && o.SignedOn.Date <= localDate.Date && (o.WithdrawnOn == null || o.WithdrawnOn.Value.Date > localDate.Date))
			.Select(o => o.Kind).Distinct().ToList();

		/// <summary>Runs the writes in one transaction (joins the caller's when there is one); without a unit of work they run as they are.</summary>
		private async Task InTransactionAsync(Func<Task> work, CancellationToken cancellationToken)
		{
			var owns = _unitOfWork != null && _unitOfWork.Transaction == null;
			if (_unitOfWork != null)
				await _unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await work();
				if (owns)
					_unitOfWork.CommitChanges();
			}
			catch
			{
				if (owns)
					_unitOfWork.DiscardChanges();
				throw;
			}
		}

		private async Task<LaborRuleErrors> ManageRefusalAsync(int departmentId, string userId)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return LaborRuleErrors.Disabled;
			return access.IsMember && access.CanManage ? LaborRuleErrors.None : LaborRuleErrors.NotAllowed;
		}

		private async Task<LaborRuleSet> LiveSetAsync(int departmentId, int laborRuleSetId)
		{
			if (departmentId <= 0 || laborRuleSetId <= 0)
				return null;
			var set = await _sets.GetByIdForDepartmentAsync(departmentId, laborRuleSetId);
			return set == null || set.IsDeleted || set.DepartmentId != departmentId ? null : set;
		}

		private static string CleanName(string name)
		{
			var trimmed = (name ?? string.Empty).Trim();
			return trimmed.Length == 0 || trimmed.Length > LaborRuleSet.MaxNameLength ? null : trimmed;
		}

		/// <summary>The reason trimmed and capped at the column's length, or null when empty.</summary>
		public static string CleanReason(string reason)
		{
			var trimmed = (reason ?? string.Empty).Trim();
			if (trimmed.Length == 0)
				return null;
			return trimmed.Length > LaborRuleOverride.MaxReasonLength ? trimmed.Substring(0, LaborRuleOverride.MaxReasonLength) : trimmed;
		}

		private static bool IsValidDate(DateTime date) => date.Year >= 2000 && date.Year <= 2100;

		private static string Truncate(string value, int length) => value == null || value.Length <= length ? value : value.Substring(0, length);

		private static bool Same(string a, string b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string Json(object value) => JsonConvert.SerializeObject(value);

		private static object SetSnapshot(LaborRuleSet s, IEnumerable<LaborRule> rules) => new
		{
			s.LaborRuleSetId,
			s.PackKey,
			s.Name,
			s.Version,
			s.EffectiveFrom,
			s.AppliesToClasses,
			s.IsActive,
			s.IsDeleted,
			Rules = (rules ?? Enumerable.Empty<LaborRule>()).Select(r => new { r.LaborRuleId, r.Kind, r.Parameters, r.Severity, r.AppliesAt, r.IsActive }).ToList()
		};

		private static object OptOutSnapshot(LaborRuleOptOut o) =>
			new { o.LaborRuleOptOutId, o.UserId, o.Kind, o.SignedOn, o.WithdrawnOn, o.RecordedByUserId, o.WithdrawnByUserId };

		/// <summary>Never the reason (shifts plan §12.3 rule 3): whether one was kept.</summary>
		private static object OverrideSnapshot(LaborRuleOverride o) => new
		{
			o.LaborRuleOverrideId,
			o.LaborRuleSetId,
			o.RuleSetVersion,
			o.LaborRuleId,
			o.Kind,
			o.Severity,
			o.Point,
			o.SubjectUserId,
			o.SubjectKind,
			o.SubjectId,
			o.Measure,
			Reason = o.Reason == null ? "none" : "has a value",
			o.IsProtected,
			o.OverriddenByUserId,
			o.OverriddenOn
		};

		private void Audit(int departmentId, string userId, AuditLogTypes type, string before, string after, string targetUserId = null)
		{
			try
			{
				_events?.SendMessage(new AuditEvent
				{
					DepartmentId = departmentId,
					UserId = userId,
					Type = type,
					Before = before,
					After = after,
					Successful = true,
					TargetUserId = targetUserId
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts labor rules: the {type} audit could not be raised.");
			}
		}

		#endregion Helpers
	}
}
