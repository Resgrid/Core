using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Helpers;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services.Workforce;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM9 labor analytics (see <see cref="ILaborAnalyticsService"/>). Figures come from SM7 pay through
	/// <see cref="IWorkforcePayService.GetLaborAnalyticsFactsAsync"/> (which owns the pay reveal), SM3 shift days and positions, SM4 approved
	/// time off and SM5 vacancies; budgets, funding sources, tags and saved report definitions ride the generic Workforce Pro store. Budget
	/// figures are wholly private (ADP catalog 44): sealed and revealed here under the acting member's grant, never for an hours-only reader.
	/// Audits carry ids and counts only.
	/// </summary>
	public sealed partial class LaborAnalyticsService : ILaborAnalyticsService
	{
		/// <summary>Equalization flags a member this many percent above their rank's mean when the filter names no threshold.</summary>
		public const decimal DefaultThresholdPercent = 20m;
		/// <summary>Past years the leave and vacancy forecasts average the same weeks over.</summary>
		public const int ForecastHistoryYears = 3;
		/// <summary>Shift days whose seats or roster one overtime spend run looks up for position and station (the rest read "unknown").</summary>
		public const int MaxDayLookups = 200;
		private const int MaxSavedReportFilterLength = 4000;

		private readonly Lazy<IWorkforcePayService> _pay;
		private readonly IWorkforceRowRepository _rows;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IFeatureToggleService _flags;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IUserProfileService _profiles;
		private readonly Lazy<ITimeOffService> _timeOff;
		private readonly Lazy<IRosterService> _roster;
		private readonly Lazy<IShiftPositionsService> _positions;
		private readonly IStaffingVacanciesRepository _vacancies;
		private readonly IAuditLogsRepository _audit;
		private readonly IUnitOfWork _uow;
		private readonly Lazy<IProtectedReadService> _read;
		private readonly Lazy<IProtectedWriteService> _write;
		private readonly TimeProvider _clock;

		public LaborAnalyticsService(Lazy<IWorkforcePayService> pay, IWorkforceRowRepository rows, IWorkforceProAccessService workforcePro, IFeatureToggleService flags,
			IPermissionsService permissions, IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IUserProfileService profiles,
			Lazy<ITimeOffService> timeOff, Lazy<IRosterService> roster, Lazy<IShiftPositionsService> positions, IStaffingVacanciesRepository vacancies,
			IAuditLogsRepository audit, IUnitOfWork uow, Lazy<IProtectedReadService> read, Lazy<IProtectedWriteService> write, TimeProvider clock = null)
		{
			_pay = pay; _rows = rows; _workforcePro = workforcePro; _flags = flags; _permissions = permissions; _departments = departments; _groups = groups;
			_roles = roles; _profiles = profiles; _timeOff = timeOff; _roster = roster; _positions = positions; _vacancies = vacancies; _audit = audit; _uow = uow;
			_read = read; _write = write;
			_clock = clock ?? TimeProvider.System;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		private static LaborAnalyticsException Fail(int status, string code, IReadOnlyList<string> errors = null) => new LaborAnalyticsException(status, code, errors);

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string NewId() => Guid.NewGuid().ToString("D");

		// ---------------------------------------------------------------- gate

		private sealed class Gate
		{
			public WorkforcePayActor Actor { get; init; }
			public WorkforceProAccess WorkforcePro { get; init; }
			public Department Department { get; init; }
			public bool IsAdmin { get; init; }
			public int? GroupId { get; init; }
			public bool HoldsAnalytics { get; init; }
			public bool HoldsManagePay { get; init; }
			public bool HoldsExport { get; init; }
			public bool HoldsApprove { get; init; }
			public bool ApproveLocked { get; init; }
			public int DepartmentId => Actor.DepartmentId;
			public string UserId => Actor.UserId;
			public bool CanRead => HoldsAnalytics || HoldsManagePay || HoldsExport || HoldsApprove;
			/// <summary>Amounts, rates and budget figures (the SM7 precedent: pay setup managers; plus 155).</summary>
			public bool Money => HoldsAnalytics || HoldsManagePay;
			public bool Wide => HoldsAnalytics || HoldsManagePay || HoldsExport || !ApproveLocked;
			public bool Manager => HoldsAnalytics || HoldsManagePay;
			public bool Licensed => WorkforcePro.Licensed;
			public bool Seated => WorkforcePro.HoldsSeat(Actor.UserId);
			public int? ScopeGroupId => Wide ? null : GroupId;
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

		/// <summary>Offered and both flags on (404), an active member (403 MembershipRequired) and the member's permissions; no read right checked.</summary>
		private async Task<Gate> BuildGateAsync(WorkforcePayActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) throw Fail(403, "MembershipRequired");
			var departmentId = actor.DepartmentId;
			var access = await WorkforceProAsync(departmentId);
			if (!access.Offered || !await FlagAsync(FeatureFlagKeys.WorkforceTimecards, departmentId) || !await FlagAsync(FeatureFlagKeys.WorkforceLaborAnalytics, departmentId))
				throw Fail(404, "LaborAnalyticsUnavailable");
			var member = await _departments.GetDepartmentMemberAsync(actor.UserId, departmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) throw Fail(403, "MembershipRequired");

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var isAdmin = member.IsAdmin == true || Same(department?.ManagingUserId, actor.UserId);
			var group = await _groups.GetGroupForUserAsync(actor.UserId, departmentId);
			if (group != null && group.DepartmentId != departmentId) group = null;
			var isGroupAdmin = group?.IsUserGroupAdmin(actor.UserId) == true;
			var roles = ((await _roles.GetRolesForUserAsync(actor.UserId, departmentId)) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();

			async Task<(bool Holds, bool Locked)> Holds(PermissionTypes type, RecordPermissionDescriptor descriptor)
			{
				var rule = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, type);
				var action = rule?.Action ?? (int)descriptor.NoRowDefault;
				var holds = isAdmin || RecordPermissionEvaluation.IsSatisfied(action, rule?.Data, isAdmin, isGroupAdmin, roles);
				var locked = !isAdmin && (rule != null ? rule.LockToGroup : descriptor.NoRowLockToGroup);
				return (holds, locked);
			}

			var analytics = await Holds(PermissionTypes.ViewLaborAnalytics, LaborAnalyticsPermissionCatalog.Get(PermissionTypes.ViewLaborAnalytics));
			var manage = await Holds(PermissionTypes.ManagePaySetup, WorkforcePayPermissionCatalog.Get(PermissionTypes.ManagePaySetup));
			var approve = await Holds(PermissionTypes.ApproveTimecards, WorkforcePayPermissionCatalog.Get(PermissionTypes.ApproveTimecards));
			var export = await Holds(PermissionTypes.ExportPayroll, WorkforcePayPermissionCatalog.Get(PermissionTypes.ExportPayroll));
			return new Gate
			{
				Actor = actor, WorkforcePro = access, Department = department, IsAdmin = isAdmin, GroupId = group?.DepartmentGroupId,
				HoldsAnalytics = analytics.Holds, HoldsManagePay = manage.Holds, HoldsApprove = approve.Holds, ApproveLocked = approve.Locked, HoldsExport = export.Holds
			};
		}

		/// <summary>Reads and exports: the gate plus a read right (403 PermissionRequired). Stays open after a lapse (read-only).</summary>
		private async Task<Gate> ReadGateAsync(WorkforcePayActor actor)
		{
			var gate = await BuildGateAsync(actor);
			if (!gate.CanRead) throw Fail(403, "PermissionRequired");
			return gate;
		}

		/// <summary>Writes that need the add-on licensed only (a member's own private saved report): 402 WorkforceProRequired after a lapse.</summary>
		private async Task<Gate> LicensedGateAsync(WorkforcePayActor actor)
		{
			var gate = await ReadGateAsync(actor);
			if (!gate.Licensed) throw Fail(402, "WorkforceProRequired");
			return gate;
		}

		/// <summary>Department writes (§11.3): licensed (402), the acting member's seat (403 SeatRequired), and 155 or Manage pay setup (403).</summary>
		private async Task<Gate> ManageGateAsync(WorkforcePayActor actor)
		{
			var gate = await LicensedGateAsync(actor);
			RequireManager(gate);
			return gate;
		}

		private static void RequireManager(Gate gate)
		{
			try { gate.WorkforcePro.EnsureSeatedActor(gate.UserId); }
			catch (WorkforceProAccessException ex)
			{
				if (ex.Code == WorkforceProCodes.Unavailable) throw Fail(404, "LaborAnalyticsUnavailable");
				if (ex.Code == WorkforceProCodes.Required) throw Fail(402, "WorkforceProRequired");
				throw Fail(403, "SeatRequired");
			}
			if (!gate.Manager) throw Fail(403, "PermissionRequired");
		}

		public async Task<LaborAnalyticsAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new LaborAnalyticsAccess();
			Gate gate;
			try { gate = await BuildGateAsync(new WorkforcePayActor { DepartmentId = departmentId, UserId = userId }); }
			catch (LaborAnalyticsException ex)
			{
				access.Offered = ex.StatusCode != 404;
				return access;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Labor analytics: the access could not be read; the module stays hidden.");
				return access;
			}
			access.Offered = true;
			access.IsMember = true;
			access.CanRead = gate.CanRead;
			access.CanSeeMoney = gate.CanRead && gate.Money;
			access.DepartmentWide = gate.CanRead && gate.Wide;
			access.ScopeGroupId = gate.CanRead ? gate.ScopeGroupId : null;
			access.Licensed = gate.Licensed;
			access.ReadOnly = !gate.Licensed;
			access.HoldsSeat = gate.Seated;
			access.CanManage = gate.Licensed && gate.Seated && gate.Manager;
			access.IsDepartmentAdmin = gate.IsAdmin;
			access.HoldsViewLaborAnalytics = gate.HoldsAnalytics;
			access.HoldsManagePay = gate.HoldsManagePay;
			access.HoldsExportPayroll = gate.HoldsExport;
			access.HoldsApproveTimecards = gate.HoldsApprove;
			return access;
		}

		// ---------------------------------------------------------------- transactions and audit

		/// <summary>One transaction under the department's Workforce Pro lock (tags: one source per entry, checked under the lock).</summary>
		private async Task<T> WriteAsync<T>(int departmentId, Func<Task<T>> command)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Labor analytics commands own their transaction.");
			try
			{
				await _uow.CreateOrGetConnectionAsync(CancellationToken.None);
				await _rows.LockDepartmentAsync(departmentId);
				var result = await command();
				_uow.CommitChanges();
				return result;
			}
			catch
			{
				_uow.DiscardChanges();
				throw;
			}
		}

		/// <summary>An audit row. A write audits inside its <see cref="WriteAsync{T}"/> command, so the row commits (or rolls back) with the change:
		/// a failed audit never leaves a committed create behind an error that a retry would repeat.</summary>
		private async Task AuditAsync(Gate gate, AuditLogTypes type, string objectId, object data)
		{
			await _audit.InsertAsync(new AuditLog
			{
				DepartmentId = gate.DepartmentId, ObjectDepartmentId = gate.DepartmentId, UserId = gate.UserId, ObjectId = objectId, LogType = (int)type,
				LoggedOn = Now, Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName,
				IpAddress = gate.Actor.IpAddress, UserAgent = gate.Actor.UserAgent
			}, CancellationToken.None);
		}

		// ---------------------------------------------------------------- helpers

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
			if (trimmed == null && required) throw Fail(400, "NameRequired");
			if (trimmed != null && trimmed.Length > max) throw Fail(400, "TextTooLong");
			return trimmed;
		}

		private DateTime Today(Gate gate) => gate.Department != null ? Now.TimeConverter(gate.Department).Date : Now.Date;

		private DateTime ToUtc(Gate gate, DateTime local) => gate.Department != null ? local.DepartmentLocalToUtc(gate.Department) : DateTime.SpecifyKind(local, DateTimeKind.Utc);

		private DateTime ToLocal(Gate gate, DateTime utc) => gate.Department != null ? utc.TimeConverter(gate.Department) : utc;

		private static bool IsValidDate(DateTime date) => date.Year >= 1900 && date.Year <= 2200;

		/// <summary>Every row of a table for the department (page by page).</summary>
		private async Task<List<T>> ListAllAsync<T>(int departmentId, object filter = null) where T : WorkforceRow
		{
			const int page = 500;
			var rows = new List<T>();
			for (var skip = 0; ; skip += page)
			{
				var batch = await _rows.ListAsync<T>(departmentId, filter, skip, page) ?? new List<T>();
				rows.AddRange(batch);
				if (batch.Count < page) return rows;
			}
		}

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

		private static string NameOf(Dictionary<string, string> names, string userId) => userId != null && names != null && names.TryGetValue(userId, out var name) ? name : userId;

		/// <summary>The department's groups and each member's (first) group.</summary>
		private sealed class GroupBook
		{
			public List<DepartmentGroup> Groups { get; init; } = new List<DepartmentGroup>();
			public Dictionary<string, (int Id, string Name)> ByUser { get; init; } = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
			public int? GroupOf(string userId) => userId != null && ByUser.TryGetValue(userId, out var group) ? group.Id : (int?)null;
			public string NameOf(int? groupId) => groupId.HasValue ? Groups.FirstOrDefault(g => g.DepartmentGroupId == groupId.Value)?.Name : null;
		}

		private async Task<GroupBook> GroupsAsync(int departmentId)
		{
			var groups = ((await _groups.GetAllGroupsForDepartmentAsync(departmentId)) ?? new List<DepartmentGroup>()).Where(g => g != null && g.DepartmentId == departmentId).ToList();
			var byUser = new Dictionary<string, (int, string)>(StringComparer.OrdinalIgnoreCase);
			foreach (var group in groups)
				foreach (var member in group.Members ?? new List<DepartmentGroupMember>())
					if (member != null && !string.IsNullOrWhiteSpace(member.UserId) && !byUser.ContainsKey(member.UserId)) byUser[member.UserId] = (group.DepartmentGroupId, group.Name);
			return new GroupBook { Groups = groups, ByUser = byUser };
		}

		private static List<LaborOption> GroupOptions(Gate gate, GroupBook groups) =>
			groups.Groups.Where(g => gate.Wide || gate.GroupId == g.DepartmentGroupId).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(g => new LaborOption(g.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), g.Name)).ToList();

		/// <summary>The department's active members by user id (rank lives on the membership).</summary>
		private async Task<Dictionary<string, DepartmentMember>> MembersAsync(int departmentId) =>
			((await _departments.GetAllMembersForDepartmentAsync(departmentId)) ?? new List<DepartmentMember>())
				.Where(m => DepartmentMemberStateHelper.IsActiveMember(m, departmentId)).GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

		/// <summary>The filter, checked (400 InvalidFilter with the field codes) and defaulted.</summary>
		private static LaborReportFilter Checked(LaborReportFilter filter)
		{
			filter ??= new LaborReportFilter();
			var errors = filter.Validate();
			if (filter.From.HasValue && !IsValidDate(filter.From.Value) || filter.To.HasValue && !IsValidDate(filter.To.Value)) errors.Add("Range");
			if (errors.Count > 0) throw Fail(400, "InvalidFilter", errors.Distinct().ToList());
			if (string.IsNullOrWhiteSpace(filter.GroupBy)) filter.GroupBy = LaborDimensions.Member;
			return filter;
		}

		private async Task<LaborFactsResult> FactsAsync(Gate gate, DateTime from, DateTime to, bool money)
		{
			try { return await _pay.Value.GetLaborAnalyticsFactsAsync(gate.Actor, from, to, money && gate.Money) ?? new LaborFactsResult { From = from, To = to }; }
			catch (WorkforcePayException ex) { throw Fail(ex.StatusCode, ex.Code, ex.Errors); }
		}

		private static TReport Base<TReport>(TReport report, string view, Gate gate, LaborReportFilter filter, LaborFactsResult facts, DateTime today, GroupBook groups)
			where TReport : LaborReportBase
		{
			report.View = view;
			report.From = facts?.From ?? today;
			report.To = facts?.To ?? today;
			report.Filter = filter;
			report.MoneyIncluded = facts?.MoneyIncluded == true;
			report.MoneyWithheld = gate.Money && facts?.MoneyWithheld == true;
			report.MixedCurrencies = facts?.MixedCurrencies == true;
			report.Currency = facts?.Currency;
			report.DepartmentWide = gate.Wide;
			report.ScopeGroupId = gate.ScopeGroupId;
			report.TimecardCount = facts?.TimecardCount ?? 0;
			report.Groups = GroupOptions(gate, groups);
			report.Today = today;
			return report;
		}
	}
}
