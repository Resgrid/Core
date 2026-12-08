using System;
using System.Collections.Generic;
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
using Resgrid.Model.ShiftBids;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority (shifts plan §4.16, SM8, §11.3, §12). The seniority list (D11: an entered seniority date, else the
	/// Business Ops employment start, else the Workforce Pro service start; rank order is the revived Ranks.SortWeight) and bid rounds whose
	/// picks apply as they are made: vacation picks become approved time off (SM4, owning the D45 leave period, checked against the SM7 leave
	/// bank), shift picks move the member's standing roster (SM2/SM3), position picks make them a seat's standing holder (SM3 §4.5) and relief
	/// picks set their relief group (SM3 §4.4). Rows ride the generic Workforce Pro store; the pick ledger is append-only, and every pass, skip
	/// and void is a ledger row with its reason. Every public method enforces the gate itself: Workforce.Pro offered and Workforce.Bids on to
	/// read, licensed to write (read-only after a lapse), and the acting member's seat and Manage bids and seniority (153) to run rounds or
	/// edit seniority (D33). Members bid on their own turn without either.
	/// </summary>
	public sealed partial class ShiftBidService : IShiftBidService
	{
		public const string SystemUserId = "system";

		private readonly IWorkforceRowRepository _rows;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IFeatureToggleService _flags;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IRanksRepository _ranks;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IEventAggregator _events;
		private readonly Lazy<ITimeOffService> _timeOff;
		private readonly Lazy<IShiftsService> _shifts;
		private readonly Lazy<IShiftRotationService> _rotations;
		private readonly Lazy<IShiftPositionsService> _positions;
		private readonly Lazy<ILaborRulesService> _labor;
		private readonly Lazy<IBusinessOperationsAccessService> _businessOps;
		private readonly IWorkforceWorkerRepository _workers;
		private readonly IWorkforceEmploymentRepository _employment;
		private readonly Lazy<ICommunicationService> _communication;
		private readonly IDepartmentSettingsService _settings;
		private readonly IUserProfileService _profiles;
		private readonly TimeProvider _clock;

		public ShiftBidService(IWorkforceRowRepository rows, IWorkforceProAccessService workforcePro, IFeatureToggleService flags, IPermissionsService permissions,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IRanksRepository ranks, IUnitOfWork uow,
			IAuditLogsRepository audit, IEventAggregator events, Lazy<ITimeOffService> timeOff, Lazy<IShiftsService> shifts, Lazy<IShiftRotationService> rotations,
			Lazy<IShiftPositionsService> positions, Lazy<ILaborRulesService> labor, Lazy<IBusinessOperationsAccessService> businessOps,
			IWorkforceWorkerRepository workers, IWorkforceEmploymentRepository employment, Lazy<ICommunicationService> communication,
			IDepartmentSettingsService settings, IUserProfileService profiles, TimeProvider clock = null)
		{
			_rows = rows; _workforcePro = workforcePro; _flags = flags; _permissions = permissions; _departments = departments; _groups = groups; _roles = roles;
			_ranks = ranks; _uow = uow; _audit = audit; _events = events; _timeOff = timeOff; _shifts = shifts; _rotations = rotations; _positions = positions;
			_labor = labor; _businessOps = businessOps; _workers = workers; _employment = employment; _communication = communication; _settings = settings;
			_profiles = profiles;
			_clock = clock ?? TimeProvider.System;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		private static ShiftBidException Fail(int status, string code, IReadOnlyList<DateTime> fullDays = null) => new ShiftBidException(status, code, fullDays);

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string NewId() => Guid.NewGuid().ToString("D");

		private static DateTime LocalToday(Department department, DateTime nowUtc) => Resgrid.Model.Roster.StandingRoster.LocalToday(department, nowUtc);

		// ---------------------------------------------------------------- gate

		private sealed class Ctx
		{
			public ShiftBidActor Actor { get; init; }
			public WorkforceProAccess Access { get; init; }
			public Department Department { get; init; }
			public bool IsAdmin { get; init; }
			public bool HoldsManage { get; init; }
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

		/// <summary>Bids are offered: Workforce.Pro offered and Workforce.Bids on.</summary>
		private async Task<(bool Offered, WorkforceProAccess Access)> OfferedAsync(int departmentId)
		{
			var access = await WorkforceProAsync(departmentId);
			return (access.Offered && await FlagAsync(FeatureFlagKeys.WorkforceBids, departmentId), access);
		}

		/// <summary>Reads: offered (404 BidsUnavailable) and an active member (403 MembershipRequired).</summary>
		private async Task<Ctx> ReadGateAsync(ShiftBidActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) throw Fail(403, ShiftBidCodes.MembershipRequired);
			var (offered, access) = await OfferedAsync(actor.DepartmentId);
			if (!offered) throw Fail(404, ShiftBidCodes.Unavailable);
			var member = await _departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, actor.DepartmentId)) throw Fail(403, ShiftBidCodes.MembershipRequired);

			var departmentId = actor.DepartmentId;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var isAdmin = member.IsAdmin == true || Same(department?.ManagingUserId, actor.UserId);
			var holds = isAdmin;
			if (!holds)
			{
				var group = await _groups.GetGroupForUserAsync(actor.UserId, departmentId);
				if (group != null && group.DepartmentId != departmentId) group = null;
				var isGroupAdmin = group?.IsUserGroupAdmin(actor.UserId) == true;
				var roles = ((await _roles.GetRolesForUserAsync(actor.UserId, departmentId)) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
				var rule = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageShiftBids);
				var descriptor = ShiftBidPermissionCatalog.Get(PermissionTypes.ManageShiftBids);
				var action = rule?.Action ?? (int)descriptor.NoRowDefault;
				holds = RecordPermissionEvaluation.IsSatisfied(action, rule?.Data, false, isGroupAdmin, roles);
			}

			return new Ctx { Actor = actor, Access = access, Department = department, IsAdmin = isAdmin, HoldsManage = holds };
		}

		/// <summary>Writes: the add-on licensed (402 WorkforceProRequired; read-only after a lapse, grace is licensed).</summary>
		private async Task<Ctx> WriteGateAsync(ShiftBidActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.Licensed) throw Fail(402, ShiftBidCodes.WorkforceProRequired);
			return ctx;
		}

		private static void RequireSeat(Ctx ctx)
		{
			try { ctx.Access.EnsureSeatedActor(ctx.UserId); }
			catch (WorkforceProAccessException ex)
			{
				if (ex.Code == WorkforceProCodes.Unavailable) throw Fail(404, ShiftBidCodes.Unavailable);
				if (ex.Code == WorkforceProCodes.Required) throw Fail(402, ShiftBidCodes.WorkforceProRequired);
				throw Fail(403, ShiftBidCodes.SeatRequired);
			}
		}

		/// <summary>Running rounds and editing seniority: the acting member's seat (D33) and Manage bids and seniority.</summary>
		private static void RequireManage(Ctx ctx)
		{
			RequireSeat(ctx);
			if (!ctx.HoldsManage) throw Fail(403, ShiftBidCodes.PermissionRequired);
		}

		/// <summary>Reading the admin pages: the permission (no seat needed to look).</summary>
		private static void RequireManageRead(Ctx ctx)
		{
			if (!ctx.HoldsManage) throw Fail(403, ShiftBidCodes.PermissionRequired);
		}

		private static ShiftBidModuleAccess AccessView(Ctx ctx) => new ShiftBidModuleAccess
		{
			Offered = true, Writable = ctx.Licensed, ReadOnly = !ctx.Licensed, InDunningGrace = ctx.Access.InDunningGrace, HoldsSeat = ctx.Seated,
			IsDepartmentAdmin = ctx.IsAdmin, HoldsManagePermission = ctx.HoldsManage
		};

		public async Task<ShiftBidModuleAccess> GetAccessAsync(ShiftBidActor actor)
		{
			try { return AccessView(await ReadGateAsync(actor)); }
			catch (ShiftBidException) { return new ShiftBidModuleAccess(); }
		}

		// ---------------------------------------------------------------- transactions, audit, workflow

		/// <summary>One transaction under the department's Workforce Pro lock; the after-commit steps (notices, workflow, relief days) run once it commits.</summary>
		private async Task<T> WriteAsync<T>(int departmentId, Func<List<Func<Task>>, Task<T>> command, CancellationToken cancellationToken = default)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Bid commands own their transaction.");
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
				catch (Exception ex) { Framework.Logging.LogException(ex); /* notices, workflows and relief days ahead are not the record */ }
			}
			return result;
		}

		private async Task AuditAsync(ShiftBidActor actor, int departmentId, AuditLogTypes type, string objectId, object data)
		{
			await _audit.InsertAsync(new AuditLog
			{
				DepartmentId = departmentId, ObjectDepartmentId = departmentId, UserId = actor?.UserId ?? SystemUserId, ObjectId = objectId, LogType = (int)type,
				LoggedOn = Now, Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName,
				IpAddress = actor?.IpAddress, UserAgent = actor?.UserAgent
			}, CancellationToken.None);
		}

		private void Publish(WorkforceProAccess access, ShiftBidWorkflowEvent workflowEvent)
		{
			if (access?.Licensed != true || workflowEvent == null) return;
			ContentWorkflowContext.Publish(_events, workflowEvent);
		}

		private ShiftBidWorkflowEvent Workflow(WorkforceBidRound round, ShiftBidWorkflowChanges change, string actorUserId) => new ShiftBidWorkflowEvent
		{
			DepartmentId = round.DepartmentId, Change = change, BidRoundId = round.Id, RoundKind = ((ShiftBidRoundKinds)round.Kind).ToString(),
			ActorUserId = actorUserId ?? string.Empty, OccurredOn = Now
		};

		// ---------------------------------------------------------------- reads shared by the partials

		private async Task<WorkforceBidRound> RoundAsync(int departmentId, string roundId)
		{
			if (string.IsNullOrWhiteSpace(roundId)) throw Fail(404, ShiftBidCodes.NotFound);
			var round = await _rows.GetAsync<WorkforceBidRound>(departmentId, roundId);
			if (round == null) throw Fail(404, ShiftBidCodes.NotFound);
			return round;
		}

		private async Task<List<WorkforceBidOption>> OptionsAsync(int departmentId, string roundId) =>
			((await _rows.ListAsync<WorkforceBidOption>(departmentId, new { RoundId = roundId }, 0, 1000)) ?? new List<WorkforceBidOption>())
			.OrderBy(o => o.SortOrder).ThenBy(o => o.CreatedOn).ToList();

		private async Task<List<WorkforceBidder>> BiddersAsync(int departmentId, string roundId) =>
			((await _rows.ListAsync<WorkforceBidder>(departmentId, new { RoundId = roundId }, 0, 10000)) ?? new List<WorkforceBidder>())
			.OrderBy(b => b.Lane, StringComparer.Ordinal).ThenBy(b => b.Position).ToList();

		private async Task<List<WorkforceBidPick>> LedgerAsync(int departmentId, string roundId) =>
			((await _rows.ListAsync<WorkforceBidPick>(departmentId, new { RoundId = roundId }, 0, 50000)) ?? new List<WorkforceBidPick>())
			.OrderBy(p => p.Sequence).ToList();

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var n in await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				if (n != null && !string.IsNullOrWhiteSpace(n.UserId) && !names.ContainsKey(n.UserId))
					names[n.UserId] = n.Name?.Trim();
			return names;
		}

		private static string NameOf(Dictionary<string, string> names, string userId) =>
			!string.IsNullOrWhiteSpace(userId) && names != null && names.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;

		private async Task UpdateAsync<T>(T row) where T : WorkforceRow
		{
			var revision = (int)typeof(T).GetProperty("Revision").GetValue(row);
			typeof(T).GetProperty("Revision").SetValue(row, revision + 1);
			if (!await _rows.UpdateAsync(row, revision)) throw Fail(409, ShiftBidCodes.Conflict);
		}
	}
}
