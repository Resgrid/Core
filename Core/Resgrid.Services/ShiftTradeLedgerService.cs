using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM4 trade ledger (free tier, shifts plan §4.9, R06, VS37, §12.3 rule 4). A completed trade writes one Worked row per side (the
	/// requester's day and, for a swap, the taker's day): who worked for whom, when and how many hours, with the department's due date.
	/// Rows are only ever appended: a trade that no longer stands is Reversed, a creditor (or a ledger manager, audited) Forgives, a ledger
	/// manager records an Adjusted row with a reason code (audited), and the sweep marks a debt OverdueNotified once and raises
	/// TradeLedgerOverdue (337). Balances are computed (<see cref="ShiftTradeLedgerCalculator"/>), never stored. Every write that decides from the
	/// rows it read (recording or reversing a trade's sides, forgiving, adjusting) reads and appends under the department's lock in one transaction,
	/// so two writes never decide from the same history.
	/// </summary>
	public class ShiftTradeLedgerService : IShiftTradeLedgerService
	{
		/// <summary>How far back (days) the sweep brings trades and ledger rows in line.</summary>
		internal const int ReconcileDays = 45;

		/// <summary>How far back (days) the sweep looks for due debts that have no notice yet.</summary>
		internal const int OverdueLookbackDays = 3700;

		private readonly IShiftTradeLedgerEntriesRepository _entries;
		private readonly IShiftTradePoliciesRepository _policies;
		private readonly IShiftSignupTradeRepository _trades;
		private readonly Lazy<IShiftsService> _shifts;
		private readonly Lazy<IShiftStaffingService> _staffing;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IFeatureToggleService _flags;
		private readonly IEventAggregator _events;
		private readonly IUnitOfWork _unitOfWork;

		public ShiftTradeLedgerService(IShiftTradeLedgerEntriesRepository entries, IShiftTradePoliciesRepository policies, IShiftSignupTradeRepository trades,
			Lazy<IShiftsService> shifts, Lazy<IShiftStaffingService> staffing, IDepartmentsService departments, IDepartmentGroupsService groups,
			IPersonnelRolesService roles, IPermissionsService permissions, IFeatureToggleService flags, IEventAggregator events, IUnitOfWork unitOfWork)
		{
			_entries = entries;
			_policies = policies;
			_trades = trades;
			_shifts = shifts;
			_staffing = staffing;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_flags = flags;
			_events = events;
			_unitOfWork = unitOfWork;
		}

		#region Flag, rules and access

		public async Task<bool> IsEnabledAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsTradeLedger, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts trade ledger: the feature flag could not be read; the ledger stays off.");
				return false;
			}
		}

		public async Task<ShiftTradePolicy> GetPolicyAsync(int departmentId)
		{
			if (departmentId <= 0)
				return ShiftTradePolicy.Default(departmentId);
			return await _policies.GetForDepartmentAsync(departmentId) ?? ShiftTradePolicy.Default(departmentId);
		}

		public async Task<ShiftTradeLedgerOutcome<ShiftTradePolicy>> SavePolicyAsync(ShiftTradePolicy policy, string userId, CancellationToken cancellationToken = default)
		{
			if (policy == null || policy.DepartmentId <= 0)
				return ShiftTradeLedgerOutcome<ShiftTradePolicy>.Fail("policy_required");
			if (!await IsEnabledAsync(policy.DepartmentId))
				return ShiftTradeLedgerOutcome<ShiftTradePolicy>.Fail(ShiftTradeLedgerErrors.Disabled);

			var access = await GetAccessAsync(policy.DepartmentId, userId);
			if (!access.CanEditRules)
				return ShiftTradeLedgerOutcome<ShiftTradePolicy>.Fail(ShiftTradeLedgerErrors.NotAllowed);

			var errors = ShiftTradeRules.Validate(policy);
			if (errors.Any())
				return ShiftTradeLedgerOutcome<ShiftTradePolicy>.Fail(errors);

			var nowUtc = DateTime.UtcNow;
			var existing = await _policies.GetForDepartmentAsync(policy.DepartmentId);
			var before = existing == null ? null : JsonConvert.SerializeObject(PolicySnapshot(existing));

			ShiftTradePolicy saved;
			if (existing == null)
			{
				var row = new ShiftTradePolicy { DepartmentId = policy.DepartmentId, CreatedOn = nowUtc };
				CopyRules(policy, row, userId, nowUtc);
				try
				{
					saved = await _policies.InsertAsync(row, cancellationToken);
				}
				catch (Exception ex) when (IsUniqueViolation(ex))
				{
					// Two first saves raced: the other one created the row; this one updates it.
					existing = await _policies.GetForDepartmentAsync(policy.DepartmentId);
					if (existing == null)
						throw;
					before = JsonConvert.SerializeObject(PolicySnapshot(existing));
					CopyRules(policy, existing, userId, nowUtc);
					saved = await _policies.UpdateAsync(existing, cancellationToken);
				}
			}
			else
			{
				CopyRules(policy, existing, userId, nowUtc);
				saved = await _policies.UpdateAsync(existing, cancellationToken);
			}

			Audit(saved.DepartmentId, userId, AuditLogTypes.ShiftTradeRulesChanged, before, JsonConvert.SerializeObject(PolicySnapshot(saved)));
			return ShiftTradeLedgerOutcome<ShiftTradePolicy>.Ok(saved);
		}

		public async Task<ShiftTradeLedgerAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new ShiftTradeLedgerAccess { UserId = userId, Enabled = await IsEnabledAsync(departmentId) };
			if (!access.Enabled || string.IsNullOrWhiteSpace(userId))
				return access;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
				return access;

			access.IsMember = true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			access.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;
			access.GroupOfUser = new Dictionary<string, int>(await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>(),
				StringComparer.OrdinalIgnoreCase);

			var adminOf = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
				.Where(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId))
				.Select(a => a.DepartmentGroupId).Distinct().ToList();
			if (access.GroupOfUser.TryGetValue(userId, out var own) && own > 0)
				access.GroupIds.Add(own);
			foreach (var group in adminOf)
				access.GroupIds.Add(group);

			if (access.IsDepartmentAdmin)
			{
				access.CanManage = true;
				return access;
			}

			var roles = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageShiftTradeLedger);
			var descriptor = ShiftTradePermissionCatalog.Get(PermissionTypes.ManageShiftTradeLedger);
			access.CanManage = RecordPermissionEvaluation.IsSatisfied(permission?.Action ?? (int)descriptor.NoRowDefault, permission?.Data, false, adminOf.Count > 0, roles);
			access.LockedToGroup = permission?.LockToGroup ?? descriptor.NoRowLockToGroup;
			return access;
		}

		#endregion Flag, rules and access

		#region Reads

		public async Task<ShiftTradeMemberLedger> GetMemberLedgerAsync(int departmentId, string userId, string actingUserId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return null;
			var access = await GetAccessAsync(departmentId, actingUserId);
			if (!access.Enabled)
				return null;
			var self = Same(userId, actingUserId);
			if (self ? !access.IsMember : !access.CanManageMember(userId))
				return null;

			return await BuildMemberLedgerAsync(departmentId, userId);
		}

		public async Task<ShiftTradeMemberLedger> GetMemberLedgerForExportAsync(int departmentId, string userId)
		{
			// The GDPR archive is a legal duty and never gated: no feature flag and no membership check (a member who has left still gets the rows
			// naming them). The export pipeline chose the member and the department; the read is scoped to both and holds only rows naming the member.
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return null;
			return await BuildMemberLedgerAsync(departmentId, userId);
		}

		private async Task<ShiftTradeMemberLedger> BuildMemberLedgerAsync(int departmentId, string userId)
		{
			var rows = await _entries.GetForMemberAsync(departmentId, userId) ?? new List<ShiftTradeLedgerEntry>();
			var view = ShiftTradeLedgerCalculator.Build(rows, await LocalTodayAsync(departmentId));
			var debts = view.DebtsFor(userId);
			return new ShiftTradeMemberLedger
			{
				UserId = userId,
				Policy = await GetPolicyAsync(departmentId),
				Balances = view.BalancesFor(userId),
				Debts = debts,
				History = rows.OrderByDescending(r => r.OccurredOn).ThenByDescending(r => r.ShiftTradeLedgerEntryId).ToList(),
				HoursOwed = view.HoursOwedBy(userId),
				HoursOwedToMember = view.HoursOwedTo(userId),
				OverdueHours = debts.Where(d => Same(d.OwedByUserId, userId) && d.State == ShiftTradeDebtStates.Overdue).Sum(d => d.RemainingHours)
			};
		}

		public async Task<ShiftTradeDepartmentLedger> GetDepartmentLedgerAsync(int departmentId, string actingUserId)
		{
			var access = await GetAccessAsync(departmentId, actingUserId);
			if (!access.Enabled || !access.CanManage)
				return null;

			var rows = await _entries.GetForDepartmentAsync(departmentId) ?? new List<ShiftTradeLedgerEntry>();
			var view = ShiftTradeLedgerCalculator.Build(rows, await LocalTodayAsync(departmentId));
			var result = new ShiftTradeDepartmentLedger
			{
				Policy = await GetPolicyAsync(departmentId),
				Pairs = view.Pairs.Where(p => access.CanManagePair(p.UserId, p.OtherUserId)).ToList(),
				Debts = view.Debts.Where(d => access.CanManagePair(d.OwedByUserId, d.OwedToUserId)).ToList()
			};

			var members = view.Debts.SelectMany(d => new[] { d.OwedByUserId, d.OwedToUserId })
				.Where(id => !string.IsNullOrWhiteSpace(id) && access.CanManageMember(id))
				.Distinct(StringComparer.OrdinalIgnoreCase);
			foreach (var member in members)
			{
				var owing = view.Debts.Where(d => Same(d.OwedByUserId, member)).ToList();
				result.Members.Add(new ShiftTradeMemberTotal
				{
					UserId = member,
					Owes = view.HoursOwedBy(member),
					IsOwed = view.HoursOwedTo(member),
					OverdueHours = owing.Where(d => d.State == ShiftTradeDebtStates.Overdue).Sum(d => d.RemainingHours),
					OpenDebts = owing.Count(d => d.RemainingHours > 0)
				});
			}
			result.Members = result.Members.OrderByDescending(m => m.OverdueHours).ThenByDescending(m => m.Owes).ThenBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).ToList();
			return result;
		}

		public async Task<List<ShiftTradeLedgerEntry>> GetTradeEntriesAsync(int departmentId, int shiftSignupTradeId, string actingUserId)
		{
			var access = await GetAccessAsync(departmentId, actingUserId);
			if (!access.Enabled || !access.IsMember)
				return new List<ShiftTradeLedgerEntry>();

			// Row by row, as the pair and debt reads: a former taker of a re-picked trade sees their own (reversed) row, not the new pair's.
			var rows = await _entries.GetForTradeAsync(departmentId, shiftSignupTradeId) ?? new List<ShiftTradeLedgerEntry>();
			return rows.Where(r => Same(r.OwedByUserId, actingUserId) || Same(r.OwedToUserId, actingUserId) || access.CanManagePair(r.OwedByUserId, r.OwedToUserId)).ToList();
		}

		public async Task<decimal> GetHoursOwedAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return 0m;
			var rows = await _entries.GetForMemberAsync(departmentId, userId) ?? new List<ShiftTradeLedgerEntry>();
			return ShiftTradeLedgerCalculator.Build(rows, await LocalTodayAsync(departmentId)).HoursOwedBy(userId);
		}

		public async Task<List<ShiftTradeLeg>> GetTradeLegsAsync(ShiftSignupTrade trade)
		{
			var legs = new List<ShiftTradeLeg>();
			var departmentId = trade?.GetDepartmentId();
			if (trade == null || !departmentId.HasValue)
				return legs;

			var department = await _departments.GetDepartmentByIdAsync(departmentId.Value, false);

			if (trade.IsWorkshiftTrade())
			{
				var requester = trade.SourceUserId;
				var taker = trade.UserId;
				if (string.IsNullOrWhiteSpace(requester) || string.IsNullOrWhiteSpace(taker) || Same(requester, taker))
					return legs;
				var staffing = await _staffing.Value.GetWorkshiftDayStaffingAsync(trade.WorkshiftDayId);
				if (staffing == null)
					return legs;
				// The stored UTC window when there is one: two local endpoints in a fall-back hour are the same wall time but not the same instant.
				legs.Add(staffing.StartUtc.HasValue && staffing.EndUtc.HasValue
					? UtcLeg(ShiftTradeLedgerLegs.Source, requester, taker, null, null, trade.WorkshiftDayId, staffing.Day, staffing.StartUtc.Value, staffing.EndUtc.Value)
					: MakeLeg(ShiftTradeLedgerLegs.Source, requester, taker, null, null, trade.WorkshiftDayId, staffing.Day, staffing.Start, staffing.End, department));
				return legs;
			}

			var source = trade.SourceShiftSignup != null && trade.SourceShiftSignup.ShiftSignupId == trade.SourceShiftSignupId
				? trade.SourceShiftSignup
				: trade.SourceShiftSignupId.HasValue ? await _shifts.Value.GetShiftSignupByIdAsync(trade.SourceShiftSignupId.Value) : null;
			if (source == null)
				return legs;

			var requesterId = !string.IsNullOrWhiteSpace(source.UserId) ? source.UserId : trade.SourceUserId;
			ShiftSignup target = null;
			string takerId;
			if (trade.TargetShiftSignupId.HasValue && trade.TargetShiftSignupId.Value > 0)
			{
				target = trade.TargetShiftSignup != null && trade.TargetShiftSignup.ShiftSignupId == trade.TargetShiftSignupId
					? trade.TargetShiftSignup
					: await _shifts.Value.GetShiftSignupByIdAsync(trade.TargetShiftSignupId.Value);
				takerId = target?.UserId;
			}
			else
			{
				takerId = trade.UserId;
			}

			if (string.IsNullOrWhiteSpace(requesterId) || string.IsNullOrWhiteSpace(takerId) || Same(requesterId, takerId))
				return legs;

			var sourceShift = source.Shift ?? await _shifts.Value.GetShiftByIdAsync(source.ShiftId);
			if (sourceShift != null)
				legs.Add(ShiftLeg(ShiftTradeLedgerLegs.Source, requesterId, takerId, sourceShift, source, await SavedDayAsync(sourceShift, source), department));

			if (target != null)
			{
				var targetShift = target.Shift ?? await _shifts.Value.GetShiftByIdAsync(target.ShiftId);
				if (targetShift != null)
					legs.Add(ShiftLeg(ShiftTradeLedgerLegs.SwapBack, takerId, requesterId, targetShift, target, await SavedDayAsync(targetShift, target), department));
			}

			return legs;
		}

		#endregion Reads

		#region Writes

		public async Task<int> SyncTradeAsync(int departmentId, int shiftSignupTradeId, string actorUserId, CancellationToken cancellationToken = default)
		{
			if (shiftSignupTradeId <= 0 || !await IsEnabledAsync(departmentId))
				return 0;

			var trade = await LoadTradeAsync(departmentId, shiftSignupTradeId);
			var existing = await _entries.GetForTradeAsync(departmentId, shiftSignupTradeId) ?? new List<ShiftTradeLedgerEntry>();

			// A trade of another department never writes here; a missing one only reverses rows this department already has.
			if (trade == null && !existing.Any())
				return 0;

			return (await ReconcileAsync(departmentId, shiftSignupTradeId, trade, existing, actorUserId, cancellationToken)).Added;
		}

		public async Task<ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>> ForgiveAsync(int departmentId, int debtEntryId, decimal? hours, string actingUserId,
			CancellationToken cancellationToken = default)
		{
			if (!await IsEnabledAsync(departmentId))
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.Disabled);

			var debt = await _entries.GetByIdForDepartmentAsync(departmentId, debtEntryId);
			if (debt == null || !debt.IsDebt())
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.NotFound);

			var access = await GetAccessAsync(departmentId, actingUserId);
			var isCreditor = access.IsMember && Same(debt.OwedToUserId, actingUserId);
			if (!isCreditor && !access.CanManagePair(debt.OwedByUserId, debt.OwedToUserId))
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.NotAllowed);

			var today = await LocalTodayAsync(departmentId);
			var outcome = await UnderLedgerLockAsync(departmentId, async () =>
			{
				// Read, checked and appended under the lock: a repayment, reversal or other forgiveness that committed first is in these rows, so the
				// amount is checked against what is owed now and the calculator never forgives hours that were already repaid.
				var rows = await _entries.GetForMemberAsync(departmentId, debt.OwedByUserId) ?? new List<ShiftTradeLedgerEntry>();
				var view = ShiftTradeLedgerCalculator.Build(rows, today);
				var state = view.Debts.FirstOrDefault(d => d.Entry.ShiftTradeLedgerEntryId == debtEntryId);
				if (state == null || state.RemainingHours <= 0)
					return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.NothingOwed);

				var amount = Round(hours ?? state.RemainingHours);
				if (amount <= 0 || amount > state.RemainingHours)
					return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.HoursInvalid);

				var generation = rows.Count(r => r.Kind == (int)ShiftTradeLedgerEntryKinds.Forgiven && r.RelatedEntryId == debtEntryId);
				var entry = Derived(debt, ShiftTradeLedgerEntryKinds.Forgiven, "f:" + debtEntryId + ":" + generation, amount, actingUserId, DateTime.UtcNow);
				var (saved, inserted) = await _entries.AppendAsync(entry, cancellationToken);

				// Another write holds this key: nothing was recorded, and its row is never reported as this one.
				return inserted
					? ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Ok(saved)
					: ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.Changed);
			}, cancellationToken);

			// The creditor forgiving their own hours is theirs to do; anyone else doing it for them is audited (after the row is committed).
			if (outcome.Succeeded && !isCreditor)
				Audit(departmentId, actingUserId, AuditLogTypes.ShiftTradeLedgerAdjusted, null, JsonConvert.SerializeObject(EntrySnapshot(outcome.Value)));
			return outcome;
		}

		public async Task<ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>> AdjustAsync(int departmentId, string owedByUserId, string owedToUserId, decimal hours,
			ShiftTradeAdjustmentReasons reason, DateTime? workDate, string actingUserId, CancellationToken cancellationToken = default)
		{
			if (!await IsEnabledAsync(departmentId))
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.Disabled);
			if (!Enum.IsDefined(typeof(ShiftTradeAdjustmentReasons), reason))
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.ReasonInvalid);
			var amount = Round(hours);
			if (amount <= 0 || amount > ShiftTradePolicy.MaxHoursLimit)
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.HoursInvalid);
			if (string.IsNullOrWhiteSpace(owedByUserId) || string.IsNullOrWhiteSpace(owedToUserId) || Same(owedByUserId, owedToUserId))
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.MembersInvalid);

			var access = await GetAccessAsync(departmentId, actingUserId);
			if (!access.CanManagePair(owedByUserId, owedToUserId))
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.NotAllowed);

			foreach (var id in new[] { owedByUserId, owedToUserId })
			{
				var member = await _departments.GetDepartmentMemberAsync(id, departmentId, false);
				if (member == null || member.DepartmentId != departmentId || member.IsDeleted)
					return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.MembersInvalid);
			}

			var nowUtc = DateTime.UtcNow;
			var today = await LocalTodayAsync(departmentId);
			var day = (workDate ?? today).Date;
			var policy = await GetPolicyAsync(departmentId);
			var entry = new ShiftTradeLedgerEntry
			{
				DepartmentId = departmentId,
				EntryKey = "a:" + Guid.NewGuid().ToString("N"),
				Kind = (int)ShiftTradeLedgerEntryKinds.Adjusted,
				Leg = (int)ShiftTradeLedgerLegs.None,
				OwedByUserId = owedByUserId,
				OwedToUserId = owedToUserId,
				WorkDate = day,
				Hours = amount,
				DueOn = ShiftTradeRules.DueOn(policy, day),
				ReasonCode = (int)reason,
				ActorUserId = actingUserId,
				OccurredOn = nowUtc
			};
			var (saved, _) = await UnderLedgerLockAsync(departmentId, () => _entries.AppendAsync(entry, cancellationToken), cancellationToken);
			Audit(departmentId, actingUserId, AuditLogTypes.ShiftTradeLedgerAdjusted, null, JsonConvert.SerializeObject(EntrySnapshot(saved)));
			return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Ok(saved);
		}

		public async Task<ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>> ReverseAdjustmentAsync(int departmentId, int adjustmentEntryId, string actingUserId,
			CancellationToken cancellationToken = default)
		{
			if (!await IsEnabledAsync(departmentId))
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.Disabled);

			var adjustment = await _entries.GetByIdForDepartmentAsync(departmentId, adjustmentEntryId);
			if (adjustment == null || adjustment.Kind != (int)ShiftTradeLedgerEntryKinds.Adjusted)
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.NotFound);

			var access = await GetAccessAsync(departmentId, actingUserId);
			if (!access.CanManagePair(adjustment.OwedByUserId, adjustment.OwedToUserId))
				return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Fail(ShiftTradeLedgerErrors.NotAllowed);

			var entry = Derived(adjustment, ShiftTradeLedgerEntryKinds.Reversed, "r:" + adjustmentEntryId, 0m, actingUserId, DateTime.UtcNow);
			var (saved, inserted) = await UnderLedgerLockAsync(departmentId, () => _entries.AppendAsync(entry, cancellationToken), cancellationToken);
			if (inserted)
				Audit(departmentId, actingUserId, AuditLogTypes.ShiftTradeLedgerAdjusted, JsonConvert.SerializeObject(EntrySnapshot(adjustment)), JsonConvert.SerializeObject(EntrySnapshot(saved)));
			return ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry>.Ok(saved);
		}

		#endregion Writes

		#region Trade rules

		public async Task<ShiftActionErrors> CheckRequestAsync(int departmentId, string userId, DateTime? shiftStartUtc, int openRequests)
		{
			if (!await IsEnabledAsync(departmentId))
				return ShiftActionErrors.None;
			var policy = await GetPolicyAsync(departmentId);
			var owed = policy.MaxHoursOwed.HasValue ? await GetHoursOwedAsync(departmentId, userId) : 0m;
			return ShiftTradeRules.CheckRequest(policy, DateTime.UtcNow, shiftStartUtc, openRequests, owed);
		}

		public async Task<bool> NeedsApprovalAsync(ShiftSignupTrade trade, bool shiftRequiresApproval)
		{
			if (shiftRequiresApproval)
				return true;
			var departmentId = trade?.GetDepartmentId();
			if (!departmentId.HasValue || !await IsEnabledAsync(departmentId.Value))
				return false;

			var policy = await GetPolicyAsync(departmentId.Value);
			if (policy.ApprovalMode == (int)ShiftTradeApprovalModes.Always)
				return true;
			if (!policy.ApprovalAboveHoursOwed.HasValue)
				return false;

			var requester = trade.GetSourceUserId();
			if (string.IsNullOrWhiteSpace(requester))
				return false;
			var legs = await GetTradeLegsAsync(trade);
			var rows = await ProjectedRowsAsync(departmentId.Value, requester, trade.ShiftSignupTradeId, legs, policy);
			return ShiftTradeRules.NeedsApproval(policy, false, ShiftTradeLedgerCalculator.Build(rows, await LocalTodayAsync(departmentId.Value)).HoursOwedBy(requester));
		}

		/// <summary>
		/// The requester's rows as the ledger would hold them once this trade is recorded: its sides as Worked rows (negative ids, never saved) in
		/// place of anything the trade recorded before (a re-pick reverses that). The calculator then offsets a credit only against a debt to the
		/// same member, as the ledger does: a swap leaving B owing the requester never cancels the requester's debt to C.
		/// </summary>
		private async Task<List<ShiftTradeLedgerEntry>> ProjectedRowsAsync(int departmentId, string requester, int tradeId, List<ShiftTradeLeg> legs, ShiftTradePolicy policy)
		{
			var rows = ((await _entries.GetForMemberAsync(departmentId, requester)) ?? new List<ShiftTradeLedgerEntry>())
				.Where(r => r.ShiftSignupTradeId != tradeId).ToList();
			var nowUtc = DateTime.UtcNow;
			var id = 0;
			foreach (var leg in legs)
			{
				rows.Add(new ShiftTradeLedgerEntry
				{
					ShiftTradeLedgerEntryId = --id,
					DepartmentId = departmentId,
					EntryKey = "projected:" + tradeId + ":" + (int)leg.Leg,
					Kind = (int)ShiftTradeLedgerEntryKinds.Worked,
					ShiftSignupTradeId = tradeId,
					Leg = (int)leg.Leg,
					OwedByUserId = leg.OwedByUserId,
					OwedToUserId = leg.OwedToUserId,
					WorkDate = leg.WorkDate.Date,
					StartsOnUtc = leg.StartsOnUtc,
					EndsOnUtc = leg.EndsOnUtc,
					Hours = leg.Hours,
					DueOn = ShiftTradeRules.DueOn(policy, leg.WorkDate),
					OccurredOn = nowUtc
				});
			}
			return rows;
		}

		#endregion Trade rules

		#region Sweep

		public async Task<ShiftTradeLedgerSweepResult> SweepAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var result = new ShiftTradeLedgerSweepResult();
			var fromDate = nowUtc.Date.AddDays(-ReconcileDays);

			var reconcile = new HashSet<int>((await _policies.GetDepartmentsWithTradesSinceAsync(fromDate, cancellationToken)) ?? new List<int>());
			foreach (var departmentId in (await _entries.GetDepartmentsWithWorkedSinceAsync(fromDate, cancellationToken)) ?? new List<int>())
				reconcile.Add(departmentId);
			var due = new HashSet<int>((await _entries.GetDepartmentsWithDueDebtsAsync(nowUtc.AddDays(-OverdueLookbackDays), nowUtc, cancellationToken)) ?? new List<int>());

			foreach (var departmentId in reconcile.Union(due).OrderBy(d => d))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					if (!await IsEnabledAsync(departmentId))
						continue;
					result.Departments++;
					if (reconcile.Contains(departmentId))
						await ReconcileDepartmentAsync(departmentId, fromDate, result, cancellationToken);
					if (due.Contains(departmentId))
						await NotifyOverdueAsync(departmentId, nowUtc, result, cancellationToken);
				}
				catch (OperationCanceledException)
				{
					throw;
				}
				catch (Exception ex)
				{
					result.Errors++;
					Logging.LogException(ex, $"Shifts trade ledger sweep: department {departmentId} failed; the next run retries.");
				}
			}

			return result;
		}

		private async Task ReconcileDepartmentAsync(int departmentId, DateTime fromDate, ShiftTradeLedgerSweepResult result, CancellationToken cancellationToken)
		{
			var trades = ((await _trades.GetShiftSignupTradesByDepartmentIdAsync(departmentId, fromDate)) ?? Enumerable.Empty<ShiftSignupTrade>()).Where(t => t != null).ToList();
			var rows = await _entries.GetForDepartmentAsync(departmentId) ?? new List<ShiftTradeLedgerEntry>();
			var byTrade = rows.Where(r => r.ShiftSignupTradeId.HasValue).GroupBy(r => r.ShiftSignupTradeId.Value).ToDictionary(g => g.Key, g => g.ToList());
			var seen = new HashSet<int>();

			// Completed trades in the window, and any trade the ledger already has rows for.
			foreach (var raw in trades.Where(t => t.IsTradeComplete() || byTrade.ContainsKey(t.ShiftSignupTradeId)))
			{
				cancellationToken.ThrowIfCancellationRequested();
				seen.Add(raw.ShiftSignupTradeId);
				var trade = await _shifts.Value.GetShiftTradeByIdAsync(raw.ShiftSignupTradeId);
				if (trade != null && trade.GetDepartmentId() != departmentId)
					continue;
				result.TradesChecked++;
				byTrade.TryGetValue(raw.ShiftSignupTradeId, out var existing);
				var outcome = await ReconcileAsync(departmentId, raw.ShiftSignupTradeId, trade, existing ?? new List<ShiftTradeLedgerEntry>(), null, cancellationToken);
				result.RowsAdded += outcome.Added;
				result.Reversed += outcome.Reversed;
			}

			// Recent Worked rows whose trade is not in the window's list: the trade may be gone (its day or shift removed).
			var reversed = new HashSet<int>(rows.Where(r => r.Kind == (int)ShiftTradeLedgerEntryKinds.Reversed && r.RelatedEntryId.HasValue).Select(r => r.RelatedEntryId.Value));
			var orphans = rows.Where(r => r.Kind == (int)ShiftTradeLedgerEntryKinds.Worked && r.ShiftSignupTradeId.HasValue && !reversed.Contains(r.ShiftTradeLedgerEntryId)
			                              && (r.WorkDate ?? r.OccurredOn) >= fromDate && !seen.Contains(r.ShiftSignupTradeId.Value))
				.Select(r => r.ShiftSignupTradeId.Value).Distinct().ToList();
			foreach (var tradeId in orphans)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var trade = await LoadTradeAsync(departmentId, tradeId);
				result.TradesChecked++;
				var outcome = await ReconcileAsync(departmentId, tradeId, trade, byTrade[tradeId], null, cancellationToken);
				result.RowsAdded += outcome.Added;
				result.Reversed += outcome.Reversed;
			}
		}

		private async Task NotifyOverdueAsync(int departmentId, DateTime nowUtc, ShiftTradeLedgerSweepResult result, CancellationToken cancellationToken)
		{
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var today = department != null ? nowUtc.TimeConverter(department).Date : nowUtc.Date;
			var policy = await GetPolicyAsync(departmentId);
			var rows = await _entries.GetForDepartmentAsync(departmentId) ?? new List<ShiftTradeLedgerEntry>();
			var view = ShiftTradeLedgerCalculator.Build(rows, today);

			foreach (var debt in ShiftTradeLedgerCalculator.NoticesDue(view))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var marker = Derived(debt.Entry, ShiftTradeLedgerEntryKinds.OverdueNotified, "o:" + debt.Entry.ShiftTradeLedgerEntryId, debt.RemainingHours, null, nowUtc);
				var (_, inserted) = await _entries.AppendAsync(marker, cancellationToken);
				if (!inserted)
					continue;

				result.OverdueNotices++;
				result.RowsAdded++;
				if (!policy.NotifyOverdue)
					continue;

				try
				{
					ContentWorkflowContext.Publish(_events, new ShiftTradeLedgerWorkflowEvent
					{
						DepartmentId = departmentId,
						Change = ShiftTradeLedgerWorkflowChanges.Overdue,
						ShiftSignupTradeId = debt.Entry.ShiftSignupTradeId ?? 0,
						LedgerEntryId = debt.Entry.ShiftTradeLedgerEntryId,
						OwedByUserId = debt.OwedByUserId,
						OwedToUserId = debt.OwedToUserId,
						HoursOwed = debt.RemainingHours,
						DaysOverdue = debt.DaysOverdue,
						WorkDate = (debt.Entry.WorkDate ?? debt.Entry.OccurredOn).Date,
						DueOn = debt.DueOn.Value.Date,
						OccurredOn = nowUtc
					});
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "Shifts trade ledger: the overdue workflow event could not be published.");
				}
			}
		}

		#endregion Sweep

		#region Helpers

		/// <summary>
		/// Reverses the trade's rows it no longer backs and records the sides it does that have no row yet. <paramref name="trade"/> and
		/// <paramref name="existing"/> are an unlocked first look: when they agree nothing is written and no lock is taken (a sweep over settled
		/// trades). Otherwise the trade and its rows are read again under the department's lock and the writes decided from that read, so a sync
		/// and a sweep (or two syncs) never both decide from the same history: a re-picked trade's new taker is never lost to a stale write of the
		/// old one, and the call that loses the race sees the winner's rows.
		/// </summary>
		private async Task<(int Added, int Reversed)> ReconcileAsync(int departmentId, int tradeId, ShiftSignupTrade trade, List<ShiftTradeLedgerEntry> existing, string actorUserId,
			CancellationToken cancellationToken)
		{
			if (!NeedsReconcile(existing, await DesiredLegsAsync(trade)))
				return (0, 0);

			return await UnderLedgerLockAsync(departmentId, async () =>
			{
				var current = await LoadTradeAsync(departmentId, tradeId);
				var rows = await _entries.GetForTradeAsync(departmentId, tradeId) ?? new List<ShiftTradeLedgerEntry>();
				return await ApplyReconcileAsync(departmentId, tradeId, rows, await DesiredLegsAsync(current), actorUserId, cancellationToken);
			}, cancellationToken);
		}

		private async Task<List<ShiftTradeLeg>> DesiredLegsAsync(ShiftSignupTrade trade) =>
			trade != null && trade.IsTradeComplete() ? await GetTradeLegsAsync(trade) : new List<ShiftTradeLeg>();

		/// <summary>The trade as stored now; null when it is gone or belongs to another department (its rows here are then reversed).</summary>
		private async Task<ShiftSignupTrade> LoadTradeAsync(int departmentId, int tradeId)
		{
			var trade = await _shifts.Value.GetShiftTradeByIdAsync(tradeId);
			return trade != null && trade.GetDepartmentId() == departmentId ? trade : null;
		}

		private static List<ShiftTradeLedgerEntry> ActiveWorked(List<ShiftTradeLedgerEntry> existing)
		{
			var reversed = new HashSet<int>(existing.Where(e => e.Kind == (int)ShiftTradeLedgerEntryKinds.Reversed && e.RelatedEntryId.HasValue).Select(e => e.RelatedEntryId.Value));
			return existing.Where(e => e.Kind == (int)ShiftTradeLedgerEntryKinds.Worked && !reversed.Contains(e.ShiftTradeLedgerEntryId)).ToList();
		}

		/// <summary>Whether a row would be reversed or a side recorded.</summary>
		private static bool NeedsReconcile(List<ShiftTradeLedgerEntry> existing, List<ShiftTradeLeg> desired)
		{
			var active = ActiveWorked(existing);
			return active.Any(row => !desired.Any(l => (int)l.Leg == row.Leg && Matches(row, l)))
			       || desired.Any(leg => !active.Any(row => row.Leg == (int)leg.Leg && Matches(row, leg)));
		}

		private async Task<(int Added, int Reversed)> ApplyReconcileAsync(int departmentId, int tradeId, List<ShiftTradeLedgerEntry> existing, List<ShiftTradeLeg> desired,
			string actorUserId, CancellationToken cancellationToken)
		{
			var active = ActiveWorked(existing);
			var nowUtc = DateTime.UtcNow;
			int added = 0, reversals = 0;

			foreach (var row in active)
			{
				var leg = desired.FirstOrDefault(l => (int)l.Leg == row.Leg);
				if (leg != null && Matches(row, leg))
					continue;
				var (_, inserted) = await _entries.AppendAsync(Derived(row, ShiftTradeLedgerEntryKinds.Reversed, "r:" + row.ShiftTradeLedgerEntryId, 0m, actorUserId, nowUtc), cancellationToken);
				if (inserted)
				{
					added++;
					reversals++;
				}
			}

			if (desired.Any())
			{
				var policy = await GetPolicyAsync(departmentId);
				foreach (var leg in desired)
				{
					if (active.Any(row => row.Leg == (int)leg.Leg && Matches(row, leg)))
						continue;
					// One key per recording of a side: a re-pick after a reversal records again, a retried or concurrent write records once.
					var generation = existing.Count(e => e.Kind == (int)ShiftTradeLedgerEntryKinds.Worked && e.Leg == (int)leg.Leg);
					var entry = new ShiftTradeLedgerEntry
					{
						DepartmentId = departmentId,
						EntryKey = "w:" + tradeId + ":" + (int)leg.Leg + ":" + generation,
						Kind = (int)ShiftTradeLedgerEntryKinds.Worked,
						ShiftSignupTradeId = tradeId,
						Leg = (int)leg.Leg,
						OwedByUserId = leg.OwedByUserId,
						OwedToUserId = leg.OwedToUserId,
						ShiftId = leg.ShiftId,
						ShiftSignupId = leg.ShiftSignupId,
						WorkshiftDayId = leg.WorkshiftDayId,
						WorkDate = leg.WorkDate.Date,
						StartsOnUtc = leg.StartsOnUtc,
						EndsOnUtc = leg.EndsOnUtc,
						Hours = leg.Hours,
						DueOn = ShiftTradeRules.DueOn(policy, leg.WorkDate),
						ActorUserId = actorUserId,
						OccurredOn = nowUtc
					};
					var (_, inserted) = await _entries.AppendAsync(entry, cancellationToken);
					if (inserted)
						added++;
				}
			}

			return (added, reversals);
		}

		/// <summary>
		/// Runs <paramref name="write"/> in a transaction holding the department's lock (its Departments row, UPDLOCK/HOLDLOCK or FOR UPDATE), so
		/// ledger writes for a department run one at a time and each reads what the previous one committed. Joins a caller's transaction (which
		/// then commits or discards it); otherwise commits on success and discards on any failure.
		/// </summary>
		private async Task<T> UnderLedgerLockAsync<T>(int departmentId, Func<Task<T>> write, CancellationToken cancellationToken)
		{
			var owns = _unitOfWork.Transaction == null;
			await _unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await _entries.LockDepartmentAsync(departmentId, cancellationToken);
				var result = await write();
				if (owns)
					_unitOfWork.CommitChanges();
				return result;
			}
			catch
			{
				if (owns)
					_unitOfWork.DiscardChanges();
				throw;
			}
		}

		/// <summary>
		/// The row records this side: the same members and hours, or the same members and the same day once that day is over. A finished day keeps
		/// the hours it was recorded with whatever happens to the shift's times later; a supervisor's adjustment is how it is corrected.
		/// </summary>
		private static bool Matches(ShiftTradeLedgerEntry row, ShiftTradeLeg leg)
		{
			if (!Same(row.OwedByUserId, leg.OwedByUserId) || !Same(row.OwedToUserId, leg.OwedToUserId))
				return false;
			if (row.Hours == leg.Hours && row.StartsOnUtc.HasValue && Math.Abs((row.StartsOnUtc.Value - leg.StartsOnUtc).TotalMinutes) < 1)
				return true;
			var sameDay = row.ShiftSignupId.HasValue
				? row.ShiftSignupId == leg.ShiftSignupId
				: !string.IsNullOrWhiteSpace(row.WorkshiftDayId) && Same(row.WorkshiftDayId, leg.WorkshiftDayId);
			return sameDay && row.EndsOnUtc.HasValue && row.EndsOnUtc.Value <= DateTime.UtcNow;
		}

		/// <summary>A Reversed, Forgiven or OverdueNotified row about <paramref name="source"/>: it carries the same trade, side and members.</summary>
		private static ShiftTradeLedgerEntry Derived(ShiftTradeLedgerEntry source, ShiftTradeLedgerEntryKinds kind, string key, decimal hours, string actorUserId, DateTime nowUtc) =>
			new ShiftTradeLedgerEntry
			{
				DepartmentId = source.DepartmentId,
				EntryKey = key,
				Kind = (int)kind,
				ShiftSignupTradeId = source.ShiftSignupTradeId,
				Leg = source.Leg,
				OwedByUserId = source.OwedByUserId,
				OwedToUserId = source.OwedToUserId,
				ShiftId = source.ShiftId,
				ShiftSignupId = source.ShiftSignupId,
				WorkshiftDayId = source.WorkshiftDayId,
				WorkDate = source.WorkDate,
				Hours = hours,
				RelatedEntryId = source.ShiftTradeLedgerEntryId,
				ActorUserId = actorUserId,
				OccurredOn = nowUtc
			};

		/// <summary>The shift's saved day the signup is on (it holds the hours that day really has), or null.</summary>
		private async Task<ShiftDay> SavedDayAsync(Shift shift, ShiftSignup signup)
		{
			ShiftDay On(Shift candidate) => candidate?.Days?.FirstOrDefault(d => d != null && d.Day.Date == signup.ShiftDay.Date);
			// The shift hanging off a loaded trade carries no days.
			return On(shift) ?? On(await _shifts.Value.GetShiftByIdAsync(signup.ShiftId));
		}

		private static ShiftTradeLeg ShiftLeg(ShiftTradeLedgerLegs side, string owedBy, string owedTo, Shift shift, ShiftSignup signup, ShiftDay day, Department department)
		{
			// Hours in order: the part of the day the member was assigned, the day's own stored window (kept when the shift's times are edited
			// later), and only without either the shift's times as they are now.
			if (signup.AssignedStartsOnUtc.HasValue && signup.AssignedEndsOnUtc > signup.AssignedStartsOnUtc)
				return UtcLeg(side, owedBy, owedTo, shift.ShiftId, signup.ShiftSignupId, null, signup.ShiftDay, signup.AssignedStartsOnUtc.Value, signup.AssignedEndsOnUtc.Value);
			if (day?.StartsOnUtc != null && day.EndsOnUtc > day.StartsOnUtc)
				return UtcLeg(side, owedBy, owedTo, shift.ShiftId, signup.ShiftSignupId, null, signup.ShiftDay, day.StartsOnUtc.Value, day.EndsOnUtc.Value);

			var window = ShiftTimeWindow.GetWindow(signup.ShiftDay, shift);
			return MakeLeg(side, owedBy, owedTo, shift.ShiftId, signup.ShiftSignupId, null, signup.ShiftDay, window.Start, window.End, department);
		}

		private static ShiftTradeLeg MakeLeg(ShiftTradeLedgerLegs side, string owedBy, string owedTo, int? shiftId, int? signupId, string workshiftDayId, DateTime day,
			DateTime localStart, DateTime localEnd, Department department) =>
			UtcLeg(side, owedBy, owedTo, shiftId, signupId, workshiftDayId, day, ToUtc(localStart, department), ToUtc(localEnd, department));

		/// <summary>A side from its UTC window; <paramref name="day"/> (the department-local start date) is its work date.</summary>
		private static ShiftTradeLeg UtcLeg(ShiftTradeLedgerLegs side, string owedBy, string owedTo, int? shiftId, int? signupId, string workshiftDayId, DateTime day,
			DateTime startUtc, DateTime endUtc)
		{
			startUtc = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
			endUtc = DateTime.SpecifyKind(endUtc, DateTimeKind.Utc);
			return new ShiftTradeLeg
			{
				Leg = side,
				OwedByUserId = owedBy,
				OwedToUserId = owedTo,
				ShiftId = shiftId,
				ShiftSignupId = signupId,
				WorkshiftDayId = workshiftDayId,
				WorkDate = day.Date,
				StartsOnUtc = startUtc,
				EndsOnUtc = endUtc,
				// Real elapsed hours (a DST night is 23 or 25), never below zero.
				Hours = Round(Math.Max(0m, (decimal)(endUtc - startUtc).TotalHours))
			};
		}

		internal static DateTime ToUtc(DateTime local, Department department)
		{
			var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
			return department == null
				? DateTime.SpecifyKind(unspecified, DateTimeKind.Utc)
				: DateTime.SpecifyKind(unspecified.DepartmentLocalToUtc(department), DateTimeKind.Utc);
		}

		private async Task<DateTime> LocalTodayAsync(int departmentId)
		{
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			return department != null ? DateTime.UtcNow.TimeConverter(department).Date : DateTime.UtcNow.Date;
		}

		private static void CopyRules(ShiftTradePolicy from, ShiftTradePolicy to, string userId, DateTime nowUtc)
		{
			to.ApprovalMode = from.ApprovalMode;
			to.ApprovalAboveHoursOwed = from.ApprovalAboveHoursOwed.HasValue ? Round(from.ApprovalAboveHoursOwed.Value) : (decimal?)null;
			to.MaxOpenRequests = from.MaxOpenRequests;
			to.MaxHoursOwed = from.MaxHoursOwed.HasValue ? Round(from.MaxHoursOwed.Value) : (decimal?)null;
			to.LeadTimeHours = from.LeadTimeHours > 0 ? from.LeadTimeHours : null;
			to.RepaymentDays = from.RepaymentDays;
			to.NotifyOverdue = from.NotifyOverdue;
			to.UpdatedOn = nowUtc;
			to.UpdatedByUserId = userId;
		}

		private static object PolicySnapshot(ShiftTradePolicy p) => new
		{
			p.ShiftTradePolicyId,
			p.DepartmentId,
			ApprovalMode = ((ShiftTradeApprovalModes)p.ApprovalMode).ToString(),
			p.ApprovalAboveHoursOwed,
			p.MaxOpenRequests,
			p.MaxHoursOwed,
			p.LeadTimeHours,
			p.RepaymentDays,
			p.NotifyOverdue
		};

		private static object EntrySnapshot(ShiftTradeLedgerEntry e) => new
		{
			e.ShiftTradeLedgerEntryId,
			e.DepartmentId,
			Kind = ((ShiftTradeLedgerEntryKinds)e.Kind).ToString(),
			e.ShiftSignupTradeId,
			Leg = ((ShiftTradeLedgerLegs)e.Leg).ToString(),
			e.OwedByUserId,
			e.OwedToUserId,
			e.WorkDate,
			e.Hours,
			e.RelatedEntryId,
			e.DueOn,
			Reason = e.ReasonCode.HasValue ? ((ShiftTradeAdjustmentReasons)e.ReasonCode.Value).ToString() : null
		};

		private void Audit(int departmentId, string userId, AuditLogTypes type, string before, string after)
		{
			_events?.SendMessage(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = userId,
				Type = type,
				Before = before,
				After = after,
				Successful = true
			});
		}

		private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		/// <summary>PostgreSQL 23505 or SQL Server 2601/2627 (also when wrapped).</summary>
		private static bool IsUniqueViolation(Exception ex)
		{
			for (var e = ex; e != null; e = e.InnerException)
			{
				if (e is Npgsql.PostgresException postgres && postgres.SqlState == "23505")
					return true;
				if (e is Microsoft.Data.SqlClient.SqlException sql && (sql.Number == 2601 || sql.Number == 2627))
					return true;
			}
			return false;
		}

		#endregion Helpers
	}
}
