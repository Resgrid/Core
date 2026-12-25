using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.Workforce;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services.Workforce;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM7 time and pay (shifts plan §4.7-§4.17, §14). Rows ride the generic Workforce Pro store (IWorkforceRowRepository);
	/// wholly private Content is sealed through ADP catalog 42; member pay rates live in the shared compensation store (member scope) so
	/// Business Ops reads them without double entry. Every public method enforces the Workforce Pro gate itself: offered and the
	/// Workforce.Timecards flag on to read, licensed to write (read-only after a lapse), the acting member's seat and the pay permission to
	/// manage others. "Resgrid calculates; your department confirms."
	/// </summary>
	public sealed partial class WorkforcePayService : IWorkforcePayService
	{
		public const string SystemUserId = "system";
		public const string BusinessOpsSource = "workforce-pro";
		private const int MaxText = 1000;

		private readonly IWorkforceRowRepository _rows;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IFeatureToggleService _flags;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IUserProfileService _profiles;
		private readonly IShiftStaffingService _staffing;
		private readonly ICompensationCostService _compensation;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IEventAggregator _events;
		private readonly Lazy<IProtectedReadService> _read;
		private readonly Lazy<IProtectedWriteService> _write;
		private readonly Lazy<ITimeOffService> _timeOff;
		private readonly Lazy<IWorkforceService> _workforce;
		private readonly Lazy<IBusinessOperationsAccessService> _businessOps;
		/// <summary>Compensation profile rows, for their effective dates only (rates are resolved through <see cref="ICompensationCostService"/>).</summary>
		private readonly IEmployeeCompensationProfileRepository _profileRows;
		private readonly IDomainEventOutboxService _outbox;
		private readonly TimeProvider _clock;
		/// <summary>SM4/SM5 and call facts the timecard builder reads (segment adjustments, filled vacancies, recalls, call activity, station points).</summary>
		private readonly IWorkforcePaySources _sources;
		/// <summary>The generic approval-chain engine, lazily (it resolves approval sources, one of which is the timecard source).</summary>
		private readonly Lazy<IApprovalChainService> _approvals;
		private readonly Lazy<IApprovalGateService> _approvalGate;

		public WorkforcePayService(IWorkforceRowRepository rows, IWorkforceProAccessService workforcePro, IFeatureToggleService flags, IPermissionsService permissions,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IUserProfileService profiles, IShiftStaffingService staffing,
			ICompensationCostService compensation, IUnitOfWork uow, IAuditLogsRepository audit, IEventAggregator events, Lazy<IProtectedReadService> read,
			Lazy<IProtectedWriteService> write, Lazy<ITimeOffService> timeOff, Lazy<IWorkforceService> workforce, Lazy<IBusinessOperationsAccessService> businessOps,
			IEmployeeCompensationProfileRepository profileRows, IDomainEventOutboxService outbox, TimeProvider clock = null,
			IWorkforcePaySources sources = null, Lazy<IApprovalChainService> approvals = null, Lazy<IApprovalGateService> approvalGate = null)
		{
			_rows = rows; _workforcePro = workforcePro; _flags = flags; _permissions = permissions; _departments = departments; _groups = groups; _roles = roles;
			_profiles = profiles; _staffing = staffing; _compensation = compensation; _uow = uow; _audit = audit; _events = events; _read = read; _write = write;
			_timeOff = timeOff; _workforce = workforce; _businessOps = businessOps; _profileRows = profileRows; _outbox = outbox;
			_clock = clock ?? TimeProvider.System;
			_sources = sources; _approvals = approvals; _approvalGate = approvalGate;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		private static WorkforcePayException Fail(int status, string code, IReadOnlyList<string> errors = null) => new WorkforcePayException(status, code, errors);

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string NewId() => Guid.NewGuid().ToString("D");

		// ---------------------------------------------------------------- gate

		private sealed class Ctx
		{
			public WorkforcePayActor Actor { get; init; }
			public WorkforceProAccess Access { get; init; }
			public Department Department { get; init; }
			public bool IsAdmin { get; init; }
			public bool IsGroupAdmin { get; init; }
			public int? GroupId { get; init; }
			public bool HoldsManagePay { get; init; }
			public bool HoldsApprove { get; init; }
			public bool ApproveLockedToGroup { get; init; }
			public bool HoldsExport { get; init; }
			public bool TimeClock { get; init; }
			public bool Accruals { get; init; }
			public bool PayrollExport { get; init; }
			public int DepartmentId => Actor.DepartmentId;
			public string UserId => Actor.UserId;
			public bool Licensed => Access.Licensed;
			public bool Seated => Access.HoldsSeat(Actor.UserId);
		}

		private async Task<WorkforceProAccess> WorkforceProAsync(int departmentId)
		{
			try { return await _workforcePro.GetAccessAsync(departmentId) ?? WorkforceProAccess.NotOffered(departmentId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); return WorkforceProAccess.NotOffered(departmentId); }
		}

		/// <summary>A flag evaluated fresh (no flag cache); any failure reads as off.</summary>
		private async Task<bool> FlagAsync(string key, int departmentId)
		{
			try { return (await _flags.EvaluateFreshAsync(key, departmentId))?.IsEnabled == true; }
			catch (Exception ex) { Framework.Logging.LogException(ex); return false; }
		}

		/// <summary>Reads: Workforce.Pro offered and Workforce.Timecards on (404 PayUnavailable), an active member (403 MembershipRequired).</summary>
		private async Task<Ctx> ReadGateAsync(WorkforcePayActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) throw Fail(403, "MembershipRequired");
			var access = await WorkforceProAsync(actor.DepartmentId);
			if (!access.Offered || !await FlagAsync(FeatureFlagKeys.WorkforceTimecards, actor.DepartmentId)) throw Fail(404, "PayUnavailable");
			var member = await _departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, actor.DepartmentId)) throw Fail(403, "MembershipRequired");

			var departmentId = actor.DepartmentId;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var isAdmin = member.IsAdmin == true || Same(department?.ManagingUserId, actor.UserId);
			var group = await _groups.GetGroupForUserAsync(actor.UserId, departmentId);
			if (group != null && group.DepartmentId != departmentId) group = null;
			var isGroupAdmin = group?.IsUserGroupAdmin(actor.UserId) == true;
			var roles = ((await _roles.GetRolesForUserAsync(actor.UserId, departmentId)) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();

			async Task<(bool Holds, bool Locked)> Holds(PermissionTypes type)
			{
				var rule = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, type);
				var descriptor = WorkforcePayPermissionCatalog.Get(type);
				var action = rule?.Action ?? (int)descriptor.NoRowDefault;
				var holds = isAdmin || RecordPermissionEvaluation.IsSatisfied(action, rule?.Data, isAdmin, isGroupAdmin, roles);
				var locked = !isAdmin && (rule != null ? rule.LockToGroup : descriptor.NoRowLockToGroup);
				return (holds, locked);
			}

			var manage = await Holds(PermissionTypes.ManagePaySetup);
			var approve = await Holds(PermissionTypes.ApproveTimecards);
			var export = await Holds(PermissionTypes.ExportPayroll);
			return new Ctx
			{
				Actor = actor, Access = access, Department = department, IsAdmin = isAdmin, IsGroupAdmin = isGroupAdmin, GroupId = group?.DepartmentGroupId,
				HoldsManagePay = manage.Holds, HoldsApprove = approve.Holds, ApproveLockedToGroup = approve.Locked, HoldsExport = export.Holds,
				TimeClock = await FlagAsync(FeatureFlagKeys.WorkforceTimeClock, departmentId),
				Accruals = await FlagAsync(FeatureFlagKeys.WorkforceAccruals, departmentId),
				PayrollExport = await FlagAsync(FeatureFlagKeys.WorkforcePayrollExport, departmentId)
			};
		}

		/// <summary>Writes: the add-on licensed (402 WorkforceProRequired; read-only after a lapse, grace is licensed).</summary>
		private async Task<Ctx> WriteGateAsync(WorkforcePayActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.Licensed) throw Fail(402, "WorkforceProRequired");
			return ctx;
		}

		private static void RequireSeat(Ctx ctx)
		{
			try { ctx.Access.EnsureSeatedActor(ctx.UserId); }
			catch (WorkforceProAccessException ex)
			{
				if (ex.Code == WorkforceProCodes.Unavailable) throw Fail(404, "PayUnavailable");
				if (ex.Code == WorkforceProCodes.Required) throw Fail(402, "WorkforceProRequired");
				throw Fail(403, "SeatRequired");
			}
		}

		private static void RequireManagePay(Ctx ctx)
		{
			RequireSeat(ctx);
			if (!ctx.HoldsManagePay) throw Fail(403, "PermissionRequired");
		}

		private static void RequireExport(Ctx ctx)
		{
			RequireSeat(ctx);
			if (!ctx.HoldsExport) throw Fail(403, "PermissionRequired");
			if (!ctx.PayrollExport) throw Fail(404, "PayrollExportUnavailable");
		}

		/// <summary>Approvers reach a member's card when they hold Approve timecards and, locked to group, the member is in their group.</summary>
		private async Task<bool> CanApproveForAsync(Ctx ctx, string subjectUserId)
		{
			if (!ctx.HoldsApprove) return false;
			if (!ctx.ApproveLockedToGroup) return true;
			if (!ctx.GroupId.HasValue) return false;
			var group = await _groups.GetGroupForUserAsync(subjectUserId, ctx.DepartmentId);
			return group != null && group.DepartmentId == ctx.DepartmentId && group.DepartmentGroupId == ctx.GroupId.Value;
		}

		private async Task RequireApproveForAsync(Ctx ctx, string subjectUserId)
		{
			RequireSeat(ctx);
			if (!await CanApproveForAsync(ctx, subjectUserId)) throw Fail(403, "PermissionRequired");
		}

		/// <summary>Who may see a member's pay: the member, pay setup managers, export holders and approvers in scope.</summary>
		private async Task<bool> CanViewMemberAsync(Ctx ctx, string subjectUserId) =>
			Same(subjectUserId, ctx.UserId) || ctx.HoldsManagePay || ctx.HoldsExport || await CanApproveForAsync(ctx, subjectUserId);

		/// <summary>Money (rates and the estimated labor cost, hours × rate): the member's own and pay setup managers (the Business Ops internal-costs precedent).</summary>
		private static bool CanViewMoney(Ctx ctx, string subjectUserId) => Same(subjectUserId, ctx.UserId) || ctx.HoldsManagePay;

		private static WorkforcePayModuleAccess AccessView(Ctx ctx) => new WorkforcePayModuleAccess
		{
			Offered = true, Writable = ctx.Licensed, ReadOnly = !ctx.Licensed, InDunningGrace = ctx.Access.InDunningGrace, HoldsSeat = ctx.Seated,
			IsDepartmentAdmin = ctx.IsAdmin, CanManagePay = ctx.HoldsManagePay, CanApproveTimecards = ctx.HoldsApprove, CanExportPayroll = ctx.HoldsExport,
			TimecardsEnabled = true, TimeClockEnabled = ctx.TimeClock, AccrualsEnabled = ctx.Accruals, PayrollExportEnabled = ctx.PayrollExport
		};

		public async Task<WorkforcePayModuleAccess> GetAccessAsync(WorkforcePayActor actor)
		{
			try { return AccessView(await ReadGateAsync(actor)); }
			catch (WorkforcePayException) { return new WorkforcePayModuleAccess(); }
		}

		// ---------------------------------------------------------------- transactions, audit, workflow

		/// <summary>One transaction under the department's Workforce Pro lock; the after-commit steps (workflow, Business Ops hours) run once it commits.</summary>
		private async Task<T> WriteAsync<T>(int departmentId, Func<List<Func<Task>>, Task<T>> command, CancellationToken cancellationToken = default)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Pay commands own their transaction.");
			var after = new List<Func<Task>>();
			T result;
			try
			{
				await _uow.CreateOrGetConnectionAsync(cancellationToken);
				await _rows.LockDepartmentAsync(departmentId, cancellationToken);
				result = await command(after);
				cancellationToken.ThrowIfCancellationRequested();
				_uow.CommitChanges();
			}
			catch
			{
				_uow.DiscardChanges();
				throw;
			}
			foreach (var step in after)
			{
				try { await step(); }
				catch (Exception ex) { Framework.Logging.LogException(ex); /* workflows and costing copies are not the record */ }
			}
			return result;
		}

		private async Task AuditAsync(WorkforcePayActor actor, int departmentId, AuditLogTypes type, string objectId, object data)
		{
			await _audit.InsertAsync(new AuditLog
			{
				DepartmentId = departmentId, ObjectDepartmentId = departmentId, UserId = actor?.UserId ?? SystemUserId, ObjectId = objectId, LogType = (int)type,
				LoggedOn = Now, Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName,
				IpAddress = actor?.IpAddress, UserAgent = actor?.UserAgent
			}, CancellationToken.None);
		}

		private void Publish(WorkforceProAccess access, TimecardWorkflowEvent workflowEvent)
		{
			if (access?.Licensed != true) return;
			ContentWorkflowContext.Publish(_events, workflowEvent);
		}

		private TimecardWorkflowEvent Workflow(WorkforceTimecard card, TimecardWorkflowChanges change, string actorUserId, int groupId) => new TimecardWorkflowEvent
		{
			DepartmentId = card.DepartmentId, Change = change, TimecardId = card.Id, UserId = card.UserId, ActorUserId = actorUserId,
			State = ((TimecardStates)card.State).ToString(), PayCalendarId = card.PayCalendarId, PeriodStart = card.PeriodStart, PeriodEnd = card.PeriodEnd,
			TotalHours = card.TotalHours, RegularHours = card.RegularHours, OvertimeHours = card.OvertimeHours + card.DoubleTimeHours, LeaveHours = card.LeaveHours,
			FindingCount = card.FindingCount, BlockingCount = card.BlockingCount, GroupId = groupId, OccurredOn = Now
		};

		private async Task<int> GroupIdOfAsync(int departmentId, string userId)
		{
			try
			{
				var group = await _groups.GetGroupForUserAsync(userId, departmentId);
				return group != null && group.DepartmentId == departmentId ? group.DepartmentGroupId : 0;
			}
			catch (Exception ex) { Framework.Logging.LogException(ex); return 0; }
		}

		// ---------------------------------------------------------------- ADP seal / reveal

		/// <summary>Seals a row's wholly private Content: refused 403 ProtectedDataRequired when the department enforces protection and the text
		/// could not be enveloped. <paramref name="workload"/> seals without the member's grant (system-produced rows: export files, sweeps).</summary>
		private async Task SealAsync<T>(WorkforcePayActor actor, T row, bool workload = false) where T : WorkforceRow
		{
			var fields = WorkforcePayTables.Fields<T>();
			if (fields.Count == 0 || fields.Values.All(f => string.IsNullOrEmpty(f.Get(row)))) return;
			ProtectedWriteResult result;
			try
			{
				result = await _write.Value.PrepareRecordsEntityWriteAsync(row.DepartmentId, row, (T)null, row.Id, fields, () => WorkforcePayTables.MarkProtected(row),
					workload ? null : actor?.GrantToken, actor?.UserId, workload);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				throw Fail(403, "ProtectedDataRequired");
			}
			if (result?.Success != true || result.IsProtected && fields.Values.Any(f => !string.IsNullOrEmpty(f.Get(row)) && !ProtectedDataEnvelope.HasEnvelopePrefix(f.Get(row))))
				throw Fail(403, "ProtectedDataRequired");
		}

		/// <summary>Resolves private Content for display under the member's grant; returns the rows that stay withheld.</summary>
		private async Task<HashSet<T>> RevealAsync<T>(WorkforcePayActor actor, IReadOnlyList<T> rows) where T : WorkforceRow
		{
			var fields = WorkforcePayTables.Fields<T>();
			var withheld = new HashSet<T>();
			var sealedRows = rows.Where(r => fields.Values.Any(f => !string.IsNullOrEmpty(f.Get(r)))).ToList();
			if (sealedRows.Count == 0 || fields.Count == 0) return withheld;
			ProtectedReadResult result = null;
			try { result = await _read.Value.ResolveRecordsEntitiesForReadAsync(actor.DepartmentId, sealedRows.Select(r => (r, r.Id)).ToList(), fields, actor.GrantToken, actor.UserId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			foreach (var row in sealedRows)
			{
				var values = fields.Values.Select(f => f.Get(row)).Where(v => !string.IsNullOrEmpty(v)).ToList();
				if (result == null || values.Any(v => v == ProtectedDataEnvelope.RedactionValue || ProtectedDataEnvelope.HasEnvelopePrefix(v)))
				{
					withheld.Add(row);
					foreach (var f in fields.Values) f.Set(row, null);
				}
			}
			return withheld;
		}

		/// <summary>Workload decrypt for engines (purpose workforce-costing) and payroll exports (<paramref name="purpose"/> payroll-export): false
		/// when any slot stayed sealed.</summary>
		private async Task<bool> RevealForWorkloadAsync<T>(int departmentId, IReadOnlyList<T> rows, CancellationToken cancellationToken = default, string purpose = null) where T : WorkforceRow
		{
			var fields = WorkforcePayTables.Fields<T>();
			var sealedRows = rows.Where(r => fields.Values.Any(f => ProtectedDataEnvelope.HasEnvelopePrefix(f.Get(r) ?? string.Empty))).ToList();
			if (sealedRows.Count == 0) return true;
			try
			{
				await _read.Value.ResolveRecordsEntitiesForWorkloadAsync(departmentId, purpose ?? WorkforcePayTables.WorkloadPurpose, sealedRows.Select(r => (r, r.Id)).ToList(), fields, cancellationToken);
				var ok = sealedRows.All(r => fields.Values.All(f => !WorkforceProtectionSeam.IsUnavailable(f.Get(r))));
				if (!ok) foreach (var row in sealedRows) foreach (var f in fields.Values) f.Set(row, null);
				return ok;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				foreach (var row in sealedRows) foreach (var f in fields.Values) f.Set(row, null);
				return false;
			}
		}

		private static T Decode<T>(string json) where T : class
		{
			if (string.IsNullOrWhiteSpace(json)) return null;
			try { return JsonConvert.DeserializeObject<T>(json); }
			catch (JsonException) { return null; }
		}

		private static string Encode(object value) => value == null ? null : JsonConvert.SerializeObject(value, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

		private static string Text(string value, int max, bool required = false)
		{
			var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
			if (trimmed == null && required) throw Fail(400, "InvalidInput");
			if (trimmed != null && trimmed.Length > max) throw Fail(400, "TextTooLong");
			return trimmed;
		}

		// ---------------------------------------------------------------- members and names

		private async Task<List<DepartmentMember>> ActiveMembersAsync(int departmentId) =>
			((await _departments.GetAllMembersForDepartmentAsync(departmentId)) ?? new List<DepartmentMember>())
				.Where(m => DepartmentMemberStateHelper.IsActiveMember(m, departmentId)).GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var pair in (await _profiles.GetAllProfilesForDepartmentAsync(departmentId)) ?? new Dictionary<string, UserProfile>())
					if (pair.Value != null) names[pair.Key] = pair.Value.FullName?.AsFirstNameLastName ?? pair.Key;
			}
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			return names;
		}

		private static string NameOf(Dictionary<string, string> names, string userId) => userId != null && names.TryGetValue(userId, out var name) ? name : userId;

		private async Task<Dictionary<string, (int Id, string Name)>> GroupsByUserAsync(int departmentId)
		{
			var map = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
			foreach (var group in (await _groups.GetAllGroupsForDepartmentAsync(departmentId)) ?? new List<DepartmentGroup>())
				foreach (var member in group?.Members ?? new List<DepartmentGroupMember>())
					if (member != null && !string.IsNullOrWhiteSpace(member.UserId) && !map.ContainsKey(member.UserId)) map[member.UserId] = (group.DepartmentGroupId, group.Name);
			return map;
		}

		private async Task<Dictionary<string, IReadOnlyCollection<int>>> RoleIdsByUserAsync(int departmentId)
		{
			var map = new Dictionary<string, IReadOnlyCollection<int>>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var pair in (await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId)) ?? new Dictionary<string, List<PersonnelRole>>())
					map[pair.Key] = (pair.Value ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).Select(r => r.PersonnelRoleId).Distinct().ToArray();
			}
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			return map;
		}

		// ---------------------------------------------------------------- setup reads

		private sealed class Setup
		{
			public List<WorkforcePayCode> PayCodes { get; init; }
			public List<WorkforcePayCalendar> Calendars { get; init; }
			public List<WorkforcePayRuleSet> RuleSets { get; init; }
			public List<WorkforceAccrualBank> Banks { get; init; }
			public List<WorkforceAccrualRule> AccrualRules { get; init; }
			public Dictionary<string, WorkforcePayCode> CodesById => PayCodes.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
			public WorkforcePayCalendar DefaultCalendar => Calendars.Where(c => !c.IsArchived).OrderByDescending(c => c.IsDefault).ThenBy(c => c.CreatedOn).FirstOrDefault();
		}

		private async Task<Setup> SetupAsync(int departmentId) => new Setup
		{
			PayCodes = (await _rows.ListAsync<WorkforcePayCode>(departmentId, null, 0, 1000)).OrderBy(c => c.SortOrder).ThenBy(c => c.Code, StringComparer.OrdinalIgnoreCase).ToList(),
			Calendars = (await _rows.ListAsync<WorkforcePayCalendar>(departmentId, null, 0, 200)).OrderByDescending(c => c.IsDefault).ThenBy(c => c.Name).ToList(),
			RuleSets = (await _rows.ListAsync<WorkforcePayRuleSet>(departmentId, null, 0, 200)).OrderBy(r => r.Priority).ThenBy(r => r.Name).ToList(),
			Banks = (await _rows.ListAsync<WorkforceAccrualBank>(departmentId, null, 0, 200)).OrderBy(b => b.SortOrder).ThenBy(b => b.Name).ToList(),
			AccrualRules = (await _rows.ListAsync<WorkforceAccrualRule>(departmentId, null, 0, 1000)).ToList()
		};

		private static bool IsConfigured(Setup setup) =>
			setup.DefaultCalendar != null && setup.RuleSets.Any(r => !r.IsArchived && !string.IsNullOrWhiteSpace(r.RegularPayCodeId) && !string.IsNullOrWhiteSpace(r.OvertimePayCodeId));

		/// <summary>The member's rule set: their own, else the highest-priority set for one of their roles, else the default set. With
		/// <paramref name="asOf"/>, a set whose EffectiveFrom is later is not in force yet and takes no part in the precedence (when no set is in
		/// force on that date, every active set stays eligible, so an older card is still priced rather than left without rules). A default saved
		/// for a later date leaves the default in force flagged until then, so of the defaults in force the newest EffectiveFrom is the default.</summary>
		private static WorkforcePayRuleSet RuleSetFor(Setup setup, WorkforcePayMember payMember, IReadOnlyCollection<int> roleIds, DateTime? asOf = null)
		{
			var active = setup.RuleSets.Where(r => !r.IsArchived).ToList();
			if (asOf.HasValue)
			{
				var inForce = active.Where(r => r.EffectiveFrom == default || r.EffectiveFrom.Date <= asOf.Value.Date).ToList();
				if (inForce.Count > 0) active = inForce;
			}
			if (!string.IsNullOrWhiteSpace(payMember?.RuleSetId))
			{
				var own = active.FirstOrDefault(r => Same(r.Id, payMember.RuleSetId));
				if (own != null) return own;
			}
			var byRole = active.Where(r => AccrualCalculator.RoleIds(r.RoleIdsCsv).Any(id => roleIds?.Contains(id) == true)).OrderBy(r => r.Priority).ThenBy(r => r.Name).FirstOrDefault();
			return byRole ?? active.OrderByDescending(r => r.IsDefault).ThenByDescending(r => r.IsDefault ? r.EffectiveFrom.Date : DateTime.MinValue)
				.ThenBy(r => r.Priority).ThenBy(r => r.CreatedOn).FirstOrDefault();
		}

		private static WorkforcePayCalendar CalendarFor(Setup setup, WorkforcePayRuleSet ruleSet) =>
			(!string.IsNullOrWhiteSpace(ruleSet?.PayCalendarId) ? setup.Calendars.FirstOrDefault(c => Same(c.Id, ruleSet.PayCalendarId) && !c.IsArchived) : null) ?? setup.DefaultCalendar;

		public async Task<WorkforcePaySetupView> GetSetupAsync(WorkforcePayActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.HoldsManagePay && !ctx.HoldsApprove && !ctx.HoldsExport) throw Fail(403, "PermissionRequired");
			var setup = await SetupAsync(ctx.DepartmentId);
			return new WorkforcePaySetupView
			{
				Access = AccessView(ctx), PayCodes = setup.PayCodes, Calendars = setup.Calendars, RuleSets = setup.RuleSets, Banks = setup.Banks, AccrualRules = setup.AccrualRules,
				ExportProfiles = (await _rows.ListAsync<WorkforcePayrollExportProfile>(ctx.DepartmentId, null, 0, 200)).OrderBy(p => p.Name).ToList(),
				RulePresets = PayRulePresets.All.Select(k => new WorkforcePayPresetOption { Key = k, WorkPeriodDays = PayRulePresets.WorkPeriodDays(k), Rules = PayRulePresets.Rules(k, PayRulePresets.WorkPeriodDays(k)) }).ToList(),
				IsConfigured = IsConfigured(setup)
			};
		}

		// ---------------------------------------------------------------- setup writes

		/// <summary>Saves one setup row under the department lock. <paramref name="check"/> runs under the lock before the change, with the stored row
		/// (null for a new one): uniqueness and in-use checks belong there so a concurrent write cannot slip past them. <paramref name="afterSave"/> runs in
		/// the same transaction once the row is written (moving the default flag off the other rows).</summary>
		private async Task<T> SaveConfigAsync<T>(Ctx ctx, T input, Action<T, T> apply, Func<T, Task> check = null, Func<T, Task> afterSave = null) where T : WorkforceRow
		{
			var saved = await WriteAsync(ctx.DepartmentId, async after =>
			{
				T row;
				if (string.IsNullOrWhiteSpace(input.Id))
				{
					if (check != null) await check(null);
					row = Activator.CreateInstance<T>();
					row.Id = NewId(); row.DepartmentId = ctx.DepartmentId; row.CreatedOn = Now; row.CreatedBy = ctx.UserId;
					apply(input, row);
					Stamp(row, ctx.UserId, null);
					await _rows.InsertAsync(row);
				}
				else
				{
					row = await _rows.GetAsync<T>(ctx.DepartmentId, input.Id);
					if (row == null || row.DepartmentId != ctx.DepartmentId) throw Fail(404, "NotFound");
					var expected = RevisionOf(row);
					var given = RevisionOf(input);
					if (given > 0 && given != expected) throw Fail(409, "Conflict");
					if (check != null) await check(row);
					apply(input, row);
					Stamp(row, ctx.UserId, expected);
					if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
				}
				if (afterSave != null) await afterSave(row);
				return row;
			});
			await AuditAsync(ctx.Actor, ctx.DepartmentId, SetupAuditType(saved), saved.Id, new { Table = saved.TableName, saved.Id });
			return saved;
		}

		/// <summary>The §12.3 audit type of a setup row: pay code, pay calendar (pay period), rule set (its work period and pay rules), leave bank or
		/// accrual rule (the accrual profile), or payroll export profile.</summary>
		internal static AuditLogTypes SetupAuditType(WorkforceRow row) => row switch
		{
			WorkforcePayCode => AuditLogTypes.WorkforcePayCodeChanged,
			WorkforcePayCalendar => AuditLogTypes.WorkforcePayPeriodChanged,
			WorkforcePayRuleSet => AuditLogTypes.WorkforceWorkPeriodChanged,
			WorkforceAccrualBank => AuditLogTypes.WorkforceAccrualProfileChanged,
			WorkforceAccrualRule => AuditLogTypes.WorkforceAccrualProfileChanged,
			WorkforcePayrollExportProfile => AuditLogTypes.WorkforcePayrollExportProfileChanged,
			_ => AuditLogTypes.WorkforcePaySetupChanged
		};

		private static int RevisionOf(WorkforceRow row) => row switch
		{
			WorkforcePayCode c => c.Revision, WorkforcePayCalendar c => c.Revision, WorkforcePayRuleSet r => r.Revision, WorkforceAccrualBank b => b.Revision,
			WorkforceAccrualRule r => r.Revision, WorkforcePayrollExportProfile p => p.Revision, WorkforcePayMember m => m.Revision,
			WorkforceTimecard t => t.Revision, WorkforceTimeEntry e => e.Revision, _ => 0
		};

		private void Stamp(WorkforceRow row, string userId, int? previousRevision)
		{
			var revision = (previousRevision ?? 0) + 1;
			switch (row)
			{
				case WorkforcePayCode c: c.UpdatedOn = Now; c.UpdatedBy = userId; c.Revision = revision; break;
				case WorkforcePayCalendar c: c.UpdatedOn = Now; c.UpdatedBy = userId; c.Revision = revision; break;
				case WorkforcePayRuleSet r: r.UpdatedOn = Now; r.UpdatedBy = userId; r.Revision = revision; break;
				case WorkforceAccrualBank b: b.UpdatedOn = Now; b.UpdatedBy = userId; b.Revision = revision; break;
				case WorkforceAccrualRule r: r.UpdatedOn = Now; r.UpdatedBy = userId; r.Revision = revision; break;
				case WorkforcePayrollExportProfile p: p.UpdatedOn = Now; p.UpdatedBy = userId; p.Revision = revision; break;
				case WorkforcePayMember m: m.UpdatedOn = Now; m.UpdatedBy = userId; m.Revision = revision; break;
				case WorkforceTimecard t: t.UpdatedOn = Now; t.UpdatedBy = userId; t.Revision = revision; break;
				case WorkforceTimeEntry e: e.UpdatedOn = Now; e.UpdatedBy = userId; e.Revision = revision; break;
			}
		}

		public async Task<WorkforcePayCode> SavePayCodeAsync(WorkforcePayActor actor, WorkforcePayCode payCode)
		{
			if (payCode == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			var code = Text(payCode.Code, 20, true).ToUpperInvariant();
			var name = Text(payCode.Name, 100, true);
			if (!Enum.IsDefined(typeof(PayCodeCategories), payCode.Category) || !Enum.IsDefined(typeof(PayCodeBases), payCode.Basis)) throw Fail(400, "InvalidInput");
			if (payCode.Multiplier < 0 || payCode.Multiplier > 5 || payCode.FlatAmount < 0) throw Fail(400, "InvalidInput");
			if (payCode.Basis == (int)PayCodeBases.FlatPerUnit && !payCode.FlatAmount.HasValue) throw Fail(400, "FlatAmountRequired");
			if (!Enum.IsDefined(typeof(PayCodes), payCode.CostingPayCode)) throw Fail(400, "InvalidInput");
			if (!string.IsNullOrWhiteSpace(payCode.AccrualBankId) && await _rows.GetAsync<WorkforceAccrualBank>(ctx.DepartmentId, payCode.AccrualBankId) == null) throw Fail(400, "BankNotFound");
			return await SaveConfigAsync(ctx, payCode, (i, r) =>
			{
				r.Code = code; r.Name = name; r.Category = i.Category; r.Basis = i.Basis; r.Multiplier = i.Multiplier; r.FlatAmount = i.FlatAmount;
				r.ExternalCode = Text(i.ExternalCode, 50); r.CostingPayCode = i.CostingPayCode; r.CountsAsHoursWorked = i.CountsAsHoursWorked; r.IsPaid = i.IsPaid;
				r.AccrualBankId = string.IsNullOrWhiteSpace(i.AccrualBankId) ? null : i.AccrualBankId; r.Color = Text(i.Color, 20); r.SortOrder = i.SortOrder; r.IsArchived = i.IsArchived;
				r.SystemKey ??= Text(i.SystemKey, 50);
			}, check: async _ =>
			{
				// Under the lock: two saves of the same new code cannot both pass (the code index is not unique).
				var existing = await _rows.ListAsync<WorkforcePayCode>(ctx.DepartmentId, new { Code = code });
				if (existing.Any(c => !Same(c.Id, payCode.Id) && !c.IsArchived && !payCode.IsArchived)) throw Fail(409, "PayCodeExists");
			});
		}

		public async Task<WorkforcePayCalendar> SavePayCalendarAsync(WorkforcePayActor actor, WorkforcePayCalendar calendar)
		{
			if (calendar == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			var name = Text(calendar.Name, 100, true);
			if (!Enum.IsDefined(typeof(PayFrequencies), calendar.Frequency) || calendar.AnchorDate.Year < 2000 || calendar.AnchorDate.Year > 2200) throw Fail(400, "InvalidInput");
			if (calendar.SecondPeriodStartDay < 2 || calendar.SecondPeriodStartDay > 28 || calendar.PayDateOffsetDays < 0 || calendar.PayDateOffsetDays > 60) throw Fail(400, "InvalidInput");
			return await SaveConfigAsync(ctx, calendar, (i, r) =>
			{
				r.Name = name; r.Frequency = i.Frequency; r.AnchorDate = i.AnchorDate.Date; r.SecondPeriodStartDay = i.SecondPeriodStartDay; r.PayDateOffsetDays = i.PayDateOffsetDays;
				r.IsDefault = i.IsDefault; r.IsArchived = i.IsArchived;
			}, check: async current =>
			{
				// Under the lock, so card generation cannot add a card between this count and the update. The period math of a calendar with
				// cards never moves: a new calendar is the way to change frequency or anchor; other edits stay allowed.
				if (current != null && (current.Frequency != calendar.Frequency || current.AnchorDate.Date != calendar.AnchorDate.Date || current.SecondPeriodStartDay != calendar.SecondPeriodStartDay)
					&& await _rows.CountAsync<WorkforceTimecard>(ctx.DepartmentId, new { PayCalendarId = current.Id }) > 0)
					throw Fail(409, "CalendarInUse");
			}, afterSave: saved => saved.IsDefault ? ClearOtherDefaultsAsync<WorkforcePayCalendar>(ctx, saved.Id) : Task.CompletedTask);
		}

		/// <summary>Moves the default flag off every other row, in the caller's transaction (the same lock as the row that took it): a row that
		/// changed under us is a conflict, never a silent second default. <paramref name="alsoKeep"/> keeps more rows' flags (rule set defaults
		/// that take over on another date: the default timeline).</summary>
		private async Task ClearOtherDefaultsAsync<T>(Ctx ctx, string keepId, IReadOnlyCollection<string> alsoKeep = null) where T : WorkforceRow
		{
			foreach (var row in await _rows.ListAsync<T>(ctx.DepartmentId, new { IsDefault = true }))
			{
				if (Same(row.Id, keepId) || (alsoKeep != null && alsoKeep.Any(id => Same(row.Id, id)))) continue;
				var revision = RevisionOf(row);
				switch (row) { case WorkforcePayCalendar c: c.IsDefault = false; break; case WorkforcePayRuleSet r: r.IsDefault = false; break; }
				Stamp(row, ctx.UserId, revision);
				if (!await _rows.UpdateAsync(row, revision)) throw Fail(409, "Conflict");
			}
		}

		public async Task<WorkforcePayRuleSet> SaveRuleSetAsync(WorkforcePayActor actor, WorkforcePayRuleSet ruleSet)
		{
			if (ruleSet == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			var name = Text(ruleSet.Name, 100, true);
			if (ruleSet.WorkPeriodDays < 1 || ruleSet.WorkPeriodDays > 28 || !Enum.IsDefined(typeof(TimeClockModes), ruleSet.TimeClockMode)) throw Fail(400, "InvalidInput");
			if (!Enum.IsDefined(typeof(TimeClockGeofenceModes), ruleSet.GeofenceMode)
				|| ruleSet.GeofenceRadiusMeters.HasValue && (ruleSet.GeofenceRadiusMeters < TimeClockGeofence.MinRadiusMeters || ruleSet.GeofenceRadiusMeters > TimeClockGeofence.MaxRadiusMeters))
				throw Fail(400, "InvalidInput");
			// Strict: malformed JSON (or a null rule) is refused, never saved as an empty rule set; an explicit [] stays valid.
			if (!PayRuleJson.TryParseStrict(ruleSet.RulesJson, out var rules)) throw Fail(400, "RulesInvalid", new[] { "rules_json_invalid" });
			var errors = PayRuleJson.Validate(rules);
			if (errors.Count > 0) throw Fail(400, "RulesInvalid", errors);
			var setup = await SetupAsync(ctx.DepartmentId);
			foreach (var id in new[] { ruleSet.RegularPayCodeId, ruleSet.OvertimePayCodeId, ruleSet.DoubleTimePayCodeId }.Where(i => !string.IsNullOrWhiteSpace(i)))
				if (!setup.PayCodes.Any(c => Same(c.Id, id))) throw Fail(400, "PayCodeNotFound");
			if (string.IsNullOrWhiteSpace(ruleSet.RegularPayCodeId) || string.IsNullOrWhiteSpace(ruleSet.OvertimePayCodeId)) throw Fail(400, "PayCodesRequired");
			if (!string.IsNullOrWhiteSpace(ruleSet.PayCalendarId) && !setup.Calendars.Any(c => Same(c.Id, ruleSet.PayCalendarId))) throw Fail(400, "CalendarNotFound");
			// Per-call pay is one unit per call: its code must be a flat-per-unit code of this department.
			foreach (var perCall in rules.Where(r => r.Kind == (int)PayRuleKinds.PerCallPay && !string.IsNullOrWhiteSpace(r.PayCodeId)))
				if (!setup.PayCodes.Any(c => Same(c.Id, perCall.PayCodeId) && c.Basis == (int)PayCodeBases.FlatPerUnit)) throw Fail(400, "RulesInvalid", new[] { "rule_paycode_flat_required" });
			var rulesJson = PayRuleJson.Write(rules);
			return await SaveConfigAsync(ctx, ruleSet, (i, r) =>
			{
				// A change to what prices a card raises the version; locked and exported cards keep the version they were priced with.
				var priced = (r.RulesJson, r.WorkPeriodDays, r.WorkPeriodAnchor.Date, r.RegularPayCodeId, r.OvertimePayCodeId, r.DoubleTimePayCodeId, r.TimeClockMode).ToString();
				r.Name = name; r.PresetKey = Text(i.PresetKey, 50); r.EffectiveFrom = i.EffectiveFrom == default ? Now.Date : i.EffectiveFrom.Date;
				r.PayCalendarId = string.IsNullOrWhiteSpace(i.PayCalendarId) ? null : i.PayCalendarId; r.WorkPeriodDays = i.WorkPeriodDays;
				r.WorkPeriodAnchor = i.WorkPeriodAnchor == default ? (setup.DefaultCalendar?.AnchorDate ?? Now.Date) : i.WorkPeriodAnchor.Date;
				r.TimeClockMode = i.TimeClockMode; r.RoleIdsCsv = string.Join(",", AccrualCalculator.RoleIds(i.RoleIdsCsv)); r.IsDefault = i.IsDefault; r.Priority = i.Priority;
				r.IsArchived = i.IsArchived; r.RulesJson = rulesJson; r.RegularPayCodeId = i.RegularPayCodeId; r.OvertimePayCodeId = i.OvertimePayCodeId;
				r.DoubleTimePayCodeId = string.IsNullOrWhiteSpace(i.DoubleTimePayCodeId) ? null : i.DoubleTimePayCodeId;
				// The punch location check does not price a card (it flags or refuses punches at the clock), so it does not raise the version.
				r.GeofenceMode = i.GeofenceMode; r.GeofenceRadiusMeters = i.GeofenceRadiusMeters;
				var after = (r.RulesJson, r.WorkPeriodDays, r.WorkPeriodAnchor.Date, r.RegularPayCodeId, r.OvertimePayCodeId, r.DoubleTimePayCodeId, r.TimeClockMode).ToString();
				r.Version = r.Version <= 0 ? 1 : priced != after ? r.Version + 1 : r.Version;
			}, afterSave: row => row.IsDefault ? ClearOtherRuleSetDefaultsAsync(ctx, row) : Task.CompletedTask);
		}

		/// <summary>
		/// A default rule set takes over on its EffectiveFrom (RuleSetFor picks the newest default in force on a date), so the defaults form a
		/// timeline: each governs from its date until the next one takes over. Saving a default therefore replaces only a default that takes
		/// over on the same date. An earlier default keeps its flag (it still governs the dates before the saved one, so a rebuild of an older
		/// card is priced by the set that was the default then, not by whichever set has the best priority), and a default scheduled for a later
		/// date keeps its flag too (re-saving today's default never cancels it).
		/// </summary>
		private async Task ClearOtherRuleSetDefaultsAsync(Ctx ctx, WorkforcePayRuleSet saved)
		{
			var others = (await _rows.ListAsync<WorkforcePayRuleSet>(ctx.DepartmentId, new { IsDefault = true })).Where(r => !Same(r.Id, saved.Id) && !r.IsArchived).ToList();
			var keep = others.Where(r => r.EffectiveFrom.Date != saved.EffectiveFrom.Date).Select(r => r.Id).ToList();
			await ClearOtherDefaultsAsync<WorkforcePayRuleSet>(ctx, saved.Id, keep);
		}

		public async Task<WorkforceAccrualBank> SaveAccrualBankAsync(WorkforcePayActor actor, WorkforceAccrualBank bank)
		{
			if (bank == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			var name = Text(bank.Name, 100, true);
			var code = Text(bank.Code, 20, true).ToUpperInvariant();
			if (!Enum.IsDefined(typeof(AccrualBankKinds), bank.Kind) || bank.FiscalYearStartMonth < 1 || bank.FiscalYearStartMonth > 12 || bank.MaxBalanceHours < 0 || bank.CarryoverMaxHours < 0)
				throw Fail(400, "InvalidInput");
			if (!string.IsNullOrWhiteSpace(bank.PayoutPayCodeId) && await _rows.GetAsync<WorkforcePayCode>(ctx.DepartmentId, bank.PayoutPayCodeId) == null) throw Fail(400, "PayCodeNotFound");
			return await SaveConfigAsync(ctx, bank, (i, r) =>
			{
				r.Name = name; r.Code = code; r.Kind = i.Kind; r.AllowNegative = i.AllowNegative; r.MaxBalanceHours = i.MaxBalanceHours; r.CarryoverMaxHours = i.CarryoverMaxHours;
				r.FiscalYearStartMonth = i.FiscalYearStartMonth; r.PayoutPayCodeId = string.IsNullOrWhiteSpace(i.PayoutPayCodeId) ? null : i.PayoutPayCodeId; r.SortOrder = i.SortOrder;
				r.IsArchived = i.IsArchived;
			}, check: async _ =>
			{
				// Under the lock, like the pay code check.
				if ((await _rows.ListAsync<WorkforceAccrualBank>(ctx.DepartmentId, new { Code = code })).Any(b => !Same(b.Id, bank.Id) && !b.IsArchived)) throw Fail(409, "BankExists");
			});
		}

		public async Task<WorkforceAccrualRule> SaveAccrualRuleAsync(WorkforcePayActor actor, WorkforceAccrualRule rule)
		{
			if (rule == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			if (string.IsNullOrWhiteSpace(rule.BankId) || await _rows.GetAsync<WorkforceAccrualBank>(ctx.DepartmentId, rule.BankId) == null) throw Fail(400, "BankNotFound");
			if (!Enum.IsDefined(typeof(AccrualMethods), rule.Method) || rule.RateHours < 0 || rule.RateHours > 1000 || rule.WaitingDays < 0 || rule.WaitingDays > 3650
				|| rule.MinServiceMonths < 0 || rule.MaxServiceMonths < 0 || rule.MinServiceMonths.HasValue && rule.MaxServiceMonths.HasValue && rule.MaxServiceMonths <= rule.MinServiceMonths)
				throw Fail(400, "InvalidInput");
			return await SaveConfigAsync(ctx, rule, (i, r) =>
			{
				r.BankId = i.BankId; r.Name = Text(i.Name, 100); r.RoleIdsCsv = string.Join(",", AccrualCalculator.RoleIds(i.RoleIdsCsv)); r.MinServiceMonths = i.MinServiceMonths;
				r.MaxServiceMonths = i.MaxServiceMonths; r.Method = i.Method; r.RateHours = i.RateHours; r.WaitingDays = i.WaitingDays; r.IsArchived = i.IsArchived;
			});
		}

		public async Task<WorkforcePayrollExportProfile> SaveExportProfileAsync(WorkforcePayActor actor, WorkforcePayrollExportProfile profile)
		{
			if (profile == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			if (string.IsNullOrWhiteSpace(profile.Id) && string.IsNullOrWhiteSpace(profile.ColumnsJson) && !string.IsNullOrWhiteSpace(profile.PresetKey))
			{
				var preset = PayrollExportPresets.Create(profile.PresetKey, profile.Name);
				preset.Name = profile.Name;
				profile = preset;
			}
			var name = Text(profile.Name, 100, true);
			if (!Enum.IsDefined(typeof(PayrollExportFormats), profile.Format) || !Enum.IsDefined(typeof(PayrollExportGroupings), profile.Grouping)) throw Fail(400, "InvalidInput");
			var errors = PayrollExportFormatter.Validate(PayrollExportLayout.From(profile));
			if (errors.Count > 0) throw Fail(400, "ExportProfileInvalid", errors);
			var input = profile;
			return await SaveConfigAsync(ctx, profile, (i, r) =>
			{
				var shape = (r.Format, r.Grouping, r.IncludeHeader, r.DateFormat, r.DecimalPlaces, r.ColumnsJson, r.PayCodeMapJson, r.IncludeAmounts).ToString();
				r.Name = name; r.Format = input.Format; r.Grouping = input.Grouping; r.IncludeHeader = input.IncludeHeader; r.DateFormat = Text(input.DateFormat, 30) ?? "yyyy-MM-dd";
				r.DecimalPlaces = Math.Max(0, Math.Min(6, input.DecimalPlaces)); r.ColumnsJson = PayrollExportFormatter.WriteColumns(PayrollExportFormatter.ParseColumns(input.ColumnsJson));
				r.PayCodeMapJson = string.IsNullOrWhiteSpace(input.PayCodeMapJson) ? null : input.PayCodeMapJson; r.PresetKey = Text(input.PresetKey, 50);
				r.IncludeAmounts = input.IncludeAmounts; r.IsArchived = input.IsArchived;
				var after = (r.Format, r.Grouping, r.IncludeHeader, r.DateFormat, r.DecimalPlaces, r.ColumnsJson, r.PayCodeMapJson, r.IncludeAmounts).ToString();
				r.Version = r.Version <= 0 ? 1 : shape != after ? r.Version + 1 : r.Version;
				// The egress acknowledgement covers the layout it was given for: a new layout (format, columns, amounts) needs a new one.
				if (shape != after) { r.EgressAcknowledgedOn = null; r.EgressAcknowledgedByUserId = null; }
			});
		}

		/// <summary>The standard pay codes a quick start creates (system keys keep them findable; departments rename and recode freely).</summary>
		/// <summary>
		/// Whether the department's own code can stand in for a standard quick start code on a rule set: paid, the same category, the same basis.
		/// A hand-made "REG" that is unpaid or flat per unit would otherwise become the rule set's regular code and price regular hours at nothing.
		/// </summary>
		public static bool QuickStartCodeFits(WorkforcePayCode code, WorkforcePayCode standard) =>
			code != null && standard != null && code.IsPaid && code.Category == standard.Category && code.Basis == standard.Basis;

		private static IEnumerable<WorkforcePayCode> StandardCodes() => new[]
		{
			new WorkforcePayCode { SystemKey = "regular", Code = "REG", Name = "Regular", Category = (int)PayCodeCategories.Regular, Multiplier = 1m, CostingPayCode = (int)PayCodes.Regular, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 10 },
			new WorkforcePayCode { SystemKey = "overtime", Code = "OT", Name = "Overtime", Category = (int)PayCodeCategories.Overtime, Multiplier = 1.5m, CostingPayCode = (int)PayCodes.Overtime, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 20 },
			new WorkforcePayCode { SystemKey = "doubletime", Code = "DT", Name = "Double time", Category = (int)PayCodeCategories.DoubleTime, Multiplier = 2m, CostingPayCode = (int)PayCodes.DoubleTime, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 30 },
			new WorkforcePayCode { SystemKey = "callback", Code = "CB", Name = "Callback", Category = (int)PayCodeCategories.Callback, Multiplier = 1m, CostingPayCode = (int)PayCodes.Regular, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 40 },
			new WorkforcePayCode { SystemKey = "holdover", Code = "HO", Name = "Holdover", Category = (int)PayCodeCategories.Holdover, Multiplier = 1m, CostingPayCode = (int)PayCodes.Regular, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 50 },
			new WorkforcePayCode { SystemKey = "training", Code = "TRN", Name = "Training", Category = (int)PayCodeCategories.Training, Multiplier = 1m, CostingPayCode = (int)PayCodes.Regular, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 60 },
			new WorkforcePayCode { SystemKey = "leave", Code = "LV", Name = "Paid leave", Category = (int)PayCodeCategories.Leave, Multiplier = 1m, CostingPayCode = (int)PayCodes.PaidLeave, CountsAsHoursWorked = false, IsPaid = true, SortOrder = 70 },
			new WorkforcePayCode { SystemKey = "holiday", Code = "HOL", Name = "Holiday", Category = (int)PayCodeCategories.Holiday, Multiplier = 1m, CostingPayCode = (int)PayCodes.PaidLeave, CountsAsHoursWorked = false, IsPaid = true, SortOrder = 80 },
			new WorkforcePayCode { SystemKey = "stipend", Code = "STP", Name = "Stipend", Category = (int)PayCodeCategories.Stipend, Basis = (int)PayCodeBases.FlatPerUnit, Multiplier = 1m, FlatAmount = 0m, CostingPayCode = (int)PayCodes.Other, CountsAsHoursWorked = false, IsPaid = true, SortOrder = 90 },
			new WorkforcePayCode { SystemKey = "adjustment", Code = "ADJ", Name = "Adjustment", Category = (int)PayCodeCategories.Adjustment, Multiplier = 1m, CostingPayCode = (int)PayCodes.Regular, CountsAsHoursWorked = false, IsPaid = true, SortOrder = 100 }
		};

		/// <summary>The quick start's rule set name: the caller's (trimmed, at most the 100 a saved rule set allows), else the preset's name, never its key.</summary>
		public static string QuickStartRuleSetName(WorkforcePayQuickStartInput input)
		{
			var name = string.IsNullOrWhiteSpace(input?.RuleSetName) ? PayRulePresets.DisplayName(input?.PresetKey) : input.RuleSetName.Trim();
			return name.Length > 100 ? name.Substring(0, 100).TrimEnd() : name;
		}

		public async Task<WorkforcePaySetupView> QuickStartAsync(WorkforcePayActor actor, WorkforcePayQuickStartInput input)
		{
			if (input == null || !PayRulePresets.All.Contains(input.PresetKey ?? string.Empty) || !Enum.IsDefined(typeof(PayFrequencies), input.Frequency)) throw Fail(400, "InvalidInput");
			if (input.AnchorDate.Year < 2000 || input.AnchorDate.Year > 2200) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			await WriteAsync(ctx.DepartmentId, async after =>
			{
				var setup = await SetupAsync(ctx.DepartmentId);
				WorkforceRow Init(WorkforceRow row) { row.Id = NewId(); row.DepartmentId = ctx.DepartmentId; row.CreatedOn = Now; row.CreatedBy = ctx.UserId; Stamp(row, ctx.UserId, null); return row; }

				// Pay codes: only the standard ones the department does not have yet (an active code with the system key or the code).
				var codes = setup.PayCodes.ToList();
				var standardCodes = StandardCodes().ToList();
				foreach (var code in standardCodes)
				{
					if (codes.Any(c => !c.IsArchived && (Same(c.SystemKey, code.SystemKey) || Same(c.Code, code.Code)))) continue;
					Init(code);
					await _rows.InsertAsync(code);
					codes.Add(code);
				}
				// The code a rule set uses: the one with the system key, else the department's own active code that made the seed skip (a REG
				// entered by hand before the quick start has no system key). Only a code that pays like the standard one (paid, same category,
				// hourly) is taken: the first that fits of the system-key matches, then of the code matches. Only when there are candidates and none
				// fits (an unpaid or flat REG would price every regular hour at nothing) does the quick start stop with an error the administrator
				// can act on.
				string CodeId(string key)
				{
					var standard = standardCodes.First(c => c.SystemKey == key);
					var candidates = codes.Where(c => Same(c.SystemKey, key) && !c.IsArchived).Concat(codes.Where(c => Same(c.Code, standard.Code) && !c.IsArchived)).ToList();
					if (candidates.Count == 0) return null;
					var found = candidates.FirstOrDefault(c => QuickStartCodeFits(c, standard));
					if (found == null) throw Fail(409, "QuickStartPayCodeIncompatible");
					return found.Id;
				}

				string compBankId = null;
				var sevenK = input.PresetKey == PayRulePresets.Us7kFire || input.PresetKey == PayRulePresets.Us7kLawEnforcement;
				if (input.CreateCompBank || sevenK)
				{
					var bank = setup.Banks.FirstOrDefault(b => b.Kind == (int)AccrualBankKinds.Comp && !b.IsArchived);
					if (bank == null)
					{
						bank = (WorkforceAccrualBank)Init(new WorkforceAccrualBank { Name = "Comp time", Code = "COMP", Kind = (int)AccrualBankKinds.Comp, FiscalYearStartMonth = 1, SortOrder = 10,
							MaxBalanceHours = sevenK ? Flsa7kThresholds.PublicSafetyCompCap : Flsa7kThresholds.OtherCompCap });
						await _rows.InsertAsync(bank);
						var compCode = (WorkforcePayCode)Init(new WorkforcePayCode { SystemKey = "comp", Code = "COMP", Name = "Comp time earned", Category = (int)PayCodeCategories.CompEarned,
							Multiplier = 1.5m, CostingPayCode = (int)PayCodes.Overtime, CountsAsHoursWorked = true, IsPaid = false, AccrualBankId = bank.Id, SortOrder = 35 });
						if (!codes.Any(c => Same(c.Code, compCode.Code))) { await _rows.InsertAsync(compCode); codes.Add(compCode); }
					}
					compBankId = bank.Id;
				}

				var calendar = setup.DefaultCalendar;
				if (calendar == null)
				{
					calendar = (WorkforcePayCalendar)Init(new WorkforcePayCalendar { Name = "Payroll", Frequency = input.Frequency, AnchorDate = input.AnchorDate.Date, SecondPeriodStartDay = 16, IsDefault = true });
					await _rows.InsertAsync(calendar);
				}

				if (!setup.RuleSets.Any(r => !r.IsArchived && Same(r.PresetKey, input.PresetKey)))
				{
					var days = input.WorkPeriodDays ?? PayRulePresets.WorkPeriodDays(input.PresetKey);
					if (days < 1 || days > 28) throw Fail(400, "InvalidInput");
					// Never a preset rule set without its regular and overtime codes (a rerun would skip the preset and leave setup incomplete).
					if (CodeId("regular") == null || CodeId("overtime") == null) throw Fail(409, "PayCodesRequired");
					var ruleSet = (WorkforcePayRuleSet)Init(new WorkforcePayRuleSet
					{
						Name = QuickStartRuleSetName(input), PresetKey = input.PresetKey, Version = 1, EffectiveFrom = Now.Date, PayCalendarId = calendar.Id, WorkPeriodDays = days,
						WorkPeriodAnchor = (input.WorkPeriodAnchor ?? calendar.AnchorDate).Date, TimeClockMode = (int)TimeClockModes.RosterWithPunchExtensions,
						IsDefault = !setup.RuleSets.Any(r => r.IsDefault && !r.IsArchived), RulesJson = PayRuleJson.Write(PayRulePresets.Rules(input.PresetKey, days, compBankId)),
						RegularPayCodeId = CodeId("regular"), OvertimePayCodeId = CodeId("overtime"), DoubleTimePayCodeId = CodeId("doubletime")
					});
					await _rows.InsertAsync(ruleSet);
				}

				if ((await _rows.CountAsync<WorkforcePayrollExportProfile>(ctx.DepartmentId)) == 0)
				{
					var profile = PayrollExportPresets.Create(input.ExportPresetKey ?? PayrollExportPresets.CsvPerDay, "Payroll export");
					Init(profile);
					await _rows.InsertAsync(profile);
				}
				return true;
			});
			await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforcePaySetupChanged, "quick-start", new { input.PresetKey, input.Frequency, AnchorDate = input.AnchorDate.Date });
			return await GetSetupAsync(actor);
		}

		// ---------------------------------------------------------------- members and rates

		private async Task<WorkforcePayMember> PayMemberAsync(int departmentId, string userId) =>
			(await _rows.ListAsync<WorkforcePayMember>(departmentId, new { UserId = userId })).FirstOrDefault(m => Same(m.UserId, userId));

		public async Task<List<WorkforcePayMemberView>> GetMembersAsync(WorkforcePayActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.HoldsManagePay) throw Fail(403, "PermissionRequired");
			var setup = await SetupAsync(ctx.DepartmentId);
			var members = await ActiveMembersAsync(ctx.DepartmentId);
			var names = await NamesAsync(ctx.DepartmentId);
			var groups = await GroupsByUserAsync(ctx.DepartmentId);
			var roles = await RoleIdsByUserAsync(ctx.DepartmentId);
			var payMembers = (await _rows.ListAsync<WorkforcePayMember>(ctx.DepartmentId, null, 0, 5000)).GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			var withheld = await RevealAsync(ctx.Actor, payMembers.Values.ToList());
			var today = TodayLocal(ctx.Department);
			// A person reading pay: the rates resolve under the reader's grant (never the costing workload), as the member detail does.
			var rates = await _compensation.ResolveMemberProfilesForReadAsync(ctx.DepartmentId, members.Select(m => (m.UserId, roles.TryGetValue(m.UserId, out var r) ? r : (IReadOnlyCollection<int>)Array.Empty<int>())), today);
			return members.Select(m =>
			{
				payMembers.TryGetValue(m.UserId, out var pay);
				rates.TryGetValue(m.UserId, out var rate);
				var rateWithheld = rate?.Profile != null && (WorkforceProtectionSeam.IsUnavailable(rate.Profile.BaseAmount) || WorkforceProtectionSeam.IsUnavailable(rate.Profile.RegularHourlyEquivalent));
				var ruleSet = RuleSetFor(setup, pay, roles.TryGetValue(m.UserId, out var r) ? r : null, today);
				return new WorkforcePayMemberView
				{
					UserId = m.UserId, Name = NameOf(names, m.UserId), GroupName = groups.TryGetValue(m.UserId, out var g) ? g.Name : null, HoldsSeat = ctx.Access.HoldsSeat(m.UserId),
					RuleSetId = pay?.RuleSetId, RuleSetName = ruleSet?.Name, CostCenter = pay?.CostCenter, ServiceStartDate = pay?.ServiceStartDate,
					ExternalEmployeeId = pay == null ? null : Decode<WorkforcePayMemberContent>(pay.Content)?.ExternalEmployeeId,
					HourlyRate = rate?.Profile == null || rateWithheld ? null : Resgrid.Services.Workforce.FieldCostCalculator.HourlyRate(rate.Profile),
					RateSource = rate?.Source, Currency = rate?.Profile?.Currency, Withheld = rateWithheld || pay != null && withheld.Contains(pay), Revision = pay?.Revision ?? 0
				};
			}).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
		}

		public async Task<WorkforcePayMemberView> GetMemberAsync(WorkforcePayActor actor, string userId)
		{
			var ctx = await ReadGateAsync(actor);
			if (string.IsNullOrWhiteSpace(userId)) throw Fail(404, "MemberNotFound");
			if (!ctx.HoldsManagePay && !Same(userId, ctx.UserId)) throw Fail(403, "PermissionRequired");
			var member = await _departments.GetDepartmentMemberAsync(userId, ctx.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, ctx.DepartmentId)) throw Fail(404, "MemberNotFound");
			var setup = await SetupAsync(ctx.DepartmentId);
			var pay = await PayMemberAsync(ctx.DepartmentId, userId);
			var withheld = pay == null ? new HashSet<WorkforcePayMember>() : await RevealAsync(ctx.Actor, new[] { pay });
			var roleIds = ((await _roles.GetRolesForUserAsync(userId, ctx.DepartmentId)) ?? new List<PersonnelRole>()).Select(r => r.PersonnelRoleId).ToArray();
			// The member's own rate row under the reader's grant (never the workload lane: this is a person reading pay).
			var profiles = await _compensation.GetMemberProfilesAsync(ctx.DepartmentId, userId) ?? new List<EmployeeCompensationProfile>();
			var own = profiles.FirstOrDefault(p => p.Covers(Now.Date)) ?? profiles.FirstOrDefault();
			var rateWithheld = own != null && (WorkforceProtectionSeam.IsUnavailable(own.BaseAmount) || WorkforceProtectionSeam.IsUnavailable(own.RegularHourlyEquivalent));
			var ruleSet = RuleSetFor(setup, pay, roleIds, TodayLocal(ctx.Department));
			return new WorkforcePayMemberView
			{
				UserId = member.UserId, Name = NameOf(await NamesAsync(ctx.DepartmentId), member.UserId), HoldsSeat = ctx.Access.HoldsSeat(member.UserId), RuleSetId = pay?.RuleSetId,
				RuleSetName = ruleSet?.Name, CostCenter = pay?.CostCenter, ServiceStartDate = pay?.ServiceStartDate,
				ExternalEmployeeId = pay == null ? null : Decode<WorkforcePayMemberContent>(pay.Content)?.ExternalEmployeeId,
				HourlyRate = own == null || rateWithheld ? null : Resgrid.Services.Workforce.FieldCostCalculator.HourlyRate(own), PayBasis = own?.PayBasis,
				BaseAmount = rateWithheld ? null : own?.BaseAmountValue, Currency = own?.Currency, RateEffectiveOn = own?.EffectiveOn, RateSource = own == null ? null : MemberCompensation.SourceMember,
				Withheld = rateWithheld || pay != null && withheld.Contains(pay), Revision = pay?.Revision ?? 0
			};
		}

		public async Task<WorkforcePayMemberView> SaveMemberAsync(WorkforcePayActor actor, WorkforcePayMemberInput input)
		{
			if (input == null || string.IsNullOrWhiteSpace(input.UserId)) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			var member = await _departments.GetDepartmentMemberAsync(input.UserId, ctx.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, ctx.DepartmentId)) throw Fail(404, "MemberNotFound");
			if (!string.IsNullOrWhiteSpace(input.RuleSetId) && await _rows.GetAsync<WorkforcePayRuleSet>(ctx.DepartmentId, input.RuleSetId) == null) throw Fail(400, "RuleSetNotFound");
			var externalId = Text(input.ExternalEmployeeId, 64);
			var costCenter = Text(input.CostCenter, 100);
			// The rate is checked before anything is written: a bad rate never leaves the member row changed (and its revision moved on).
			if (input.BaseAmount.HasValue && (input.BaseAmount < 0 || !Enum.IsDefined(typeof(PayBases), input.PayBasis ?? (int)PayBases.Hourly))) throw Fail(400, "InvalidInput");
			// One transaction for the member row, the previous rate's expiry and the new rate (the compensation store joins it): a failed
			// rate write leaves all three as they were, never a gap in pay coverage.
			await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await PayMemberAsync(ctx.DepartmentId, member.UserId);
				var isNew = row == null;
				var expected = row?.Revision ?? 0;
				if (!isNew && input.Revision > 0 && input.Revision != expected) throw Fail(409, "Conflict");
				row ??= new WorkforcePayMember { Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = Now, CreatedBy = ctx.UserId, UserId = member.UserId };
				row.RuleSetId = string.IsNullOrWhiteSpace(input.RuleSetId) ? null : input.RuleSetId; row.CostCenter = costCenter; row.ServiceStartDate = input.ServiceStartDate?.Date;
				// Null leaves the sealed employee id as it is (a page that showed it withheld posts nothing); an empty value clears it.
				if (input.ExternalEmployeeId != null || isNew)
				{
					row.Content = externalId == null ? null : Encode(new WorkforcePayMemberContent { ExternalEmployeeId = externalId });
					row.IsProtected = false;
					await SealAsync(ctx.Actor, row);
				}
				Stamp(row, ctx.UserId, isNew ? (int?)null : expected);
				if (isNew) await _rows.InsertAsync(row);
				else if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");

				// The rate goes to the shared compensation store (member scope).
				if (input.BaseAmount.HasValue)
				{
					var effectiveOn = (input.RateEffectiveOn ?? Now).Date;
					var profiles = await _compensation.GetMemberProfilesAsync(ctx.DepartmentId, member.UserId);
					var current = profiles.FirstOrDefault(p => p.EffectiveOn.Date == effectiveOn);
					var previous = profiles.Where(p => p.EffectiveOn.Date < effectiveOn && !p.ExpiresOn.HasValue).OrderByDescending(p => p.EffectiveOn).FirstOrDefault();
					// The overlap the compensation store would refuse is refused here first, with the pay error code.
					var until = (current?.ExpiresOn ?? DateTime.MaxValue).Date;
					if (profiles.Any(p => !ReferenceEquals(p, current) && !ReferenceEquals(p, previous) && p.EffectiveOn.Date <= until && (p.ExpiresOn ?? DateTime.MaxValue).Date >= effectiveOn))
						throw Fail(400, "workforce_profile_overlap");
					// Both writes join this transaction and hand their audit events back instead of publishing them: they are published once it
					// commits, so a rate change that rolls back (the second write failing, a later step throwing) is never audited as made.
					var audits = new List<AuditEvent>();
					try
					{
						if (previous != null && current == null)
						{
							// A new rate from a date ends the open one the day before (profiles of one member never overlap).
							previous.ExpiresOn = effectiveOn.AddDays(-1);
							await _compensation.SaveProfileForTransactionAsync(previous, ctx.UserId, ctx.Actor.IpAddress, ctx.Actor.UserAgent, audits);
						}
						var profile = current ?? new EmployeeCompensationProfile { DepartmentId = ctx.DepartmentId, Scope = (int)CompensationScopes.Member, UserId = member.UserId, EffectiveOn = effectiveOn,
							StandardHoursPerDay = 8, StandardHoursPerWeek = 40, Source = "workforce-pro" };
						profile.Scope = (int)CompensationScopes.Member; profile.UserId = member.UserId; profile.PayBasis = input.PayBasis ?? (int)PayBases.Hourly;
						profile.BaseAmountValue = input.BaseAmount; profile.RegularHourlyEquivalent = null; profile.Currency = string.IsNullOrWhiteSpace(input.Currency) ? profile.Currency ?? "USD" : input.Currency;
						await _compensation.SaveProfileForTransactionAsync(profile, ctx.UserId, ctx.Actor.IpAddress, ctx.Actor.UserAgent, audits);
					}
					catch (InvalidOperationException ex) { throw Fail(400, ex.Message); }
					after.Add(() => { foreach (var audit in audits) _events.SendMessage<AuditEvent>(audit); return Task.CompletedTask; });
				}
				return row;
			});
			await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforceMemberPayChanged, member.UserId, new { member.UserId, input.RuleSetId, RateChanged = input.BaseAmount.HasValue });
			return await GetMemberAsync(actor, member.UserId);
		}
	}
}
