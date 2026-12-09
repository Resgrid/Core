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
using Resgrid.Model.Hiring;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM6 ranking lists (shifts plan §4.11): list configuration, the ranking now, the append-only charge ledger every position is
	/// derived from (<see cref="CallbackListLedger.Fold"/>), resets, corrections, snapshots and replay, and the member picklist. Gate:
	/// Workforce.Pro + Workforce.HiringAssistant; writes need the add-on in force (a lapse leaves lists read-only, D34), and managing lists needs
	/// the acting member's seat (D33) and Manage Callback Lists (156). The vacancy service drives ranked campaigns and forced hire through the
	/// ranking, snapshot and outcome methods.
	/// </summary>
	public partial class CallbackListService : ICallbackListService
	{
		/// <summary>Most departments whose charge ledger one pass verifies.</summary>
		public const int VerifyDepartmentsPerPass = 25;

		/// <summary>Rows read per verify page.</summary>
		public const int VerifyPageSize = 1000;

		/// <summary>
		/// Most times a write validated against the list's ledger (a move, a correction, a reset and its snapshot) or a verify's checkpoint is
		/// decided again after another write reached the list (or the checkpoint) first.
		/// </summary>
		public const int WriteAttempts = 5;

		private readonly ICallbackListsRepository _lists;
		private readonly ICallbackListMembersRepository _members;
		private readonly ICallbackListChargesRepository _ledger;
		private readonly ICallbackChargeChainCheckpointsRepository _checkpoints;
		private readonly ICallbackListSnapshotsRepository _snapshots;
		private readonly IStaffingVacanciesRepository _vacancies;
		private readonly IVacancyOffersRepository _offers;
		private readonly IVacancyCampaignsRepository _campaigns;
		private readonly IWorkforceProAccessService _access;
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IShiftsService _shifts;
		private readonly IEventAggregator _events;
		private readonly ICallbackSenioritySource _seniority;
		private readonly ICallbackHoursSource _worked;
		private readonly Lazy<IShiftPositionsService> _positions;
		private readonly Lazy<IMemberAvailabilityService> _availability;

		public CallbackListService(ICallbackListsRepository lists, ICallbackListMembersRepository members, ICallbackListChargesRepository ledger,
			ICallbackChargeChainCheckpointsRepository checkpoints, ICallbackListSnapshotsRepository snapshots, IStaffingVacanciesRepository vacancies,
			IVacancyOffersRepository offers, IVacancyCampaignsRepository campaigns, IWorkforceProAccessService access, IFeatureToggleService flags, IDepartmentsService departments,
			IDepartmentGroupsService groups, IPersonnelRolesService roles, IPermissionsService permissions, IShiftsService shifts, IEventAggregator events,
			ICallbackSenioritySource seniority, ICallbackHoursSource worked, Lazy<IShiftPositionsService> positions, Lazy<IMemberAvailabilityService> availability)
		{
			_lists = lists;
			_members = members;
			_ledger = ledger;
			_checkpoints = checkpoints;
			_snapshots = snapshots;
			_vacancies = vacancies;
			_offers = offers;
			_campaigns = campaigns;
			_access = access;
			_flags = flags;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_shifts = shifts;
			_events = events;
			_seniority = seniority;
			_worked = worked;
			_positions = positions;
			_availability = availability;
		}

		#region Gate and access

		/// <summary>The add-on's access and whether the child flag is on (fresh evaluation, like every Workforce Pro module).</summary>
		private async Task<(WorkforceProAccess Access, bool Offered)> GateAsync(int departmentId)
		{
			if (departmentId <= 0)
				return (WorkforceProAccess.NotOffered(departmentId), false);
			try
			{
				var access = await _access.GetAccessAsync(departmentId) ?? WorkforceProAccess.NotOffered(departmentId);
				if (!access.Offered)
					return (access, false);
				var on = (await _flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforceHiringAssistant, departmentId))?.IsEnabled == true;
				return (access, on);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: the Workforce Pro access or flag could not be read; lists stay off.");
				return (WorkforceProAccess.NotOffered(departmentId), false);
			}
		}

		public async Task<bool> IsLicensedAsync(int departmentId)
		{
			var (access, offered) = await GateAsync(departmentId);
			return offered && access.Licensed;
		}

		public async Task<CallbackListAccess> GetAccessAsync(int departmentId, string userId)
		{
			var (access, offered) = await GateAsync(departmentId);
			var result = new CallbackListAccess { Offered = offered, Licensed = offered && access.Licensed };
			if (!offered || string.IsNullOrWhiteSpace(userId))
				return result;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return result;
			result.IsMember = true;
			result.HoldsSeat = access.HoldsSeat(userId);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			result.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;
			if (result.IsDepartmentAdmin)
			{
				result.HasPermission = true;
				return result;
			}

			var isGroupAdmin = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
				.Any(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId));
			var roles = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageCallbackLists);
			var descriptor = WorkforceProPermissionCatalog.Get(PermissionTypes.ManageCallbackLists);
			result.HasPermission = RecordPermissionEvaluation.IsSatisfied(permission?.Action ?? (int)descriptor.NoRowDefault, permission?.Data, false, isGroupAdmin, roles);
			return result;
		}

		/// <summary>A manager's read: offered and permitted (read-only after a lapse).</summary>
		private async Task<(HiringErrors Error, CallbackListAccess Access)> ViewerAsync(int departmentId, string userId)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.Offered)
				return (HiringErrors.Unavailable, access);
			if (!access.HasPermission)
				return (HiringErrors.NotAllowed, access);
			return (HiringErrors.None, access);
		}

		/// <summary>A manager's write: licensed, permitted and seated.</summary>
		private async Task<(HiringErrors Error, CallbackListAccess Access)> ManagerAsync(int departmentId, string userId)
		{
			var access = await GetAccessAsync(departmentId, userId);
			return (access.CanManage ? HiringErrors.None : access.ManageRefusal, access);
		}

		#endregion Gate and access

		#region Lists

		public async Task<HiringOutcome<List<CallbackListSummary>>> GetListsAsync(int departmentId, string userId, bool includeArchived = false)
		{
			var (error, _) = await ViewerAsync(departmentId, userId);
			if (error != HiringErrors.None)
				return HiringOutcome<List<CallbackListSummary>>.Fail(error);
			var lists = await _lists.GetForDepartmentAsync(departmentId, includeArchived) ?? new List<CallbackList>();
			var shiftNames = await ShiftNamesAsync(departmentId);
			var result = new List<CallbackListSummary>();
			foreach (var list in lists.Where(l => l != null && l.DepartmentId == departmentId))
			{
				var rows = await _ledger.GetForListAsync(departmentId, list.CallbackListId) ?? new List<CallbackListCharge>();
				var fold = CallbackListLedger.Fold(rows);
				var config = await _members.GetForListAsync(departmentId, list.CallbackListId) ?? new List<CallbackListMember>();
				result.Add(new CallbackListSummary
				{
					List = list,
					Policy = PolicyOf(list),
					Members = fold.Order.Count,
					Exempt = config.Count(m => m.IsExempt && fold.IsPlaced(m.UserId)),
					ShiftName = list.ShiftId.HasValue && shiftNames.TryGetValue(list.ShiftId.Value, out var name) ? name : null,
					LastChargedOn = fold.LastChargedOn.Count == 0 ? (DateTime?)null : fold.LastChargedOn.Values.Max()
				});
			}
			return HiringOutcome<List<CallbackListSummary>>.Ok(result);
		}

		public async Task<HiringOutcome<CallbackListDetail>> GetListAsync(int departmentId, int callbackListId, string userId,
			CancellationToken cancellationToken = default)
		{
			var (error, access) = await ViewerAsync(departmentId, userId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackListDetail>.Fail(error);
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId)
				return HiringOutcome<CallbackListDetail>.Fail(HiringErrors.NotFound);

			var now = DateTime.UtcNow;
			var state = await StateAsync(list, now, access.Licensed && list.IsActive, userId, cancellationToken);
			var detail = new CallbackListDetail
			{
				List = list,
				Policy = state.Policy,
				PeriodStartedOn = state.Fold.PeriodStartedOn,
				Access = access,
				Chain = ChainStatus(departmentId, await _checkpoints.GetAsync(departmentId), null)
			};
			var position = 0;
			foreach (var entry in state.Ranked)
			{
				var line = Line(state, entry);
				if (line.IsExempt)
					detail.Others.Add(line);
				else
				{
					line.Position = ++position;
					detail.Ranking.Add(line);
				}
			}
			// On the ledger but no longer eligible (the sync removes them while licensed; read-only shows them as they stand).
			foreach (var userIdOnLedger in state.Fold.Order.Where(u => !state.Eligible.Contains(u)))
				detail.Others.Add(new CallbackListLine
				{
					UserId = userIdOnLedger,
					Name = Lookup(state.Names, userIdOnLedger) ?? userIdOnLedger,
					Hours = state.Fold.HoursOf(userIdOnLedger),
					ChargedHours = state.Fold.HoursOf(userIdOnLedger),
					IsIneligible = true
				});
			var recent = await _ledger.GetPageForListAsync(departmentId, list.CallbackListId, null, 0, 50) ?? new List<CallbackListCharge>();
			detail.Recent = Views(recent, state.Rows, state.Names);
			return HiringOutcome<CallbackListDetail>.Ok(detail);
		}

		public List<CallbackPolicyErrors> ValidatePolicy(CallbackListPolicy policy, int callbackListId = 0) =>
			CallbackListPolicyRules.Validate(policy, callbackListId);

		public IReadOnlyList<CallbackListPreset> GetPresets() => CallbackListPresets.All;

		public async Task<HiringOutcome<CallbackList>> SaveListAsync(int departmentId, CallbackListInput input, VacancyActor actor,
			CancellationToken cancellationToken = default)
		{
			if (input == null)
				return HiringOutcome<CallbackList>.Fail(HiringErrors.NotFound);
			var (error, _) = await ManagerAsync(departmentId, actor?.UserId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackList>.Fail(error);

			var name = (input.Name ?? string.Empty).Trim();
			if (name.Length == 0 || name.Length > CallbackList.MaxNameLength)
				return HiringOutcome<CallbackList>.Fail(HiringErrors.InvalidName);
			var policy = input.Policy?.Clone() ?? CallbackListPresets.Get(input.PresetKey)?.Policy?.Clone() ?? new CallbackListPolicy();
			var errors = CallbackListPolicyRules.Validate(policy, input.CallbackListId);
			var departmentLists = await _lists.GetForDepartmentAsync(departmentId, true) ?? new List<CallbackList>();
			var ids = new HashSet<int>(departmentLists.Where(l => l.DepartmentId == departmentId).Select(l => l.CallbackListId));
			if ((policy.Fallback ?? new List<CallbackFallbackStep>()).Any(s => s != null && s.CallbackListId.HasValue && !ids.Contains(s.CallbackListId.Value)) ||
			    (policy.MandatoryListId.HasValue && !ids.Contains(policy.MandatoryListId.Value)))
				errors.Add(CallbackPolicyErrors.UnknownList);
			if (input.ShiftId.HasValue)
			{
				var shift = await _shifts.GetShiftByIdAsync(input.ShiftId.Value);
				if (shift == null || shift.DepartmentId != departmentId)
					errors.Add(CallbackPolicyErrors.UnknownShift);
			}
			if (errors.Count > 0)
				return HiringOutcome<CallbackList>.Invalid(errors.Distinct());

			var now = DateTime.UtcNow;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			CallbackList list;
			object before = null;
			if (input.CallbackListId <= 0)
			{
				list = new CallbackList
				{
					DepartmentId = departmentId,
					Name = name,
					Priority = input.Priority,
					ShiftId = input.ShiftId,
					IsActive = true,
					Version = 1,
					CreatedOn = now,
					CreatedByUserId = actor?.UserId
				};
				Apply(list, policy, department, now);
				list = await _lists.InsertAsync(list, cancellationToken, true);
			}
			else
			{
				list = await _lists.GetByIdForDepartmentAsync(departmentId, input.CallbackListId);
				if (list == null || list.DepartmentId != departmentId)
					return HiringOutcome<CallbackList>.Fail(HiringErrors.NotFound);
				if (list.Version != input.Version)
					return HiringOutcome<CallbackList>.Fail(HiringErrors.Conflict);
				before = Snapshot(list);
				var expected = list.Version;
				var scheduleChanged = PolicyOf(list).ResetSchedule != policy.ResetSchedule || PolicyOf(list).ResetMonth != policy.ResetMonth;
				list.Name = name;
				list.Priority = input.Priority;
				list.ShiftId = input.ShiftId;
				var nextReset = list.NextResetOnUtc;
				Apply(list, policy, department, now);
				if (!scheduleChanged && nextReset.HasValue && policy.ResetSchedule != (int)CallbackResetSchedules.Never)
					list.NextResetOnUtc = nextReset;
				list.UpdatedOn = now;
				list.UpdatedByUserId = actor?.UserId;
				if (!await _lists.TryUpdateAsync(list, expected, cancellationToken))
					return HiringOutcome<CallbackList>.Fail(HiringErrors.Conflict);
			}

			Audit(departmentId, actor, AuditLogTypes.CallbackListChanged, before, Snapshot(list));
			Publish(list, CallbackWorkflowChanges.CallbackListChanged, null, null, 0, actor?.UserId, now);
			try
			{
				await StateAsync(list, now, true, actor?.UserId, cancellationToken);
			}
			catch (Exception ex)
			{
				// The worker places the members on its next pass.
				Logging.LogException(ex, "Hiring assistant: a saved list's members could not be placed now.");
			}
			return HiringOutcome<CallbackList>.Ok(list);
		}

		public async Task<HiringOutcome<CallbackList>> SetActiveAsync(int departmentId, int callbackListId, bool active, VacancyActor actor,
			CancellationToken cancellationToken = default)
		{
			var (error, _) = await ManagerAsync(departmentId, actor?.UserId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackList>.Fail(error);
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId)
				return HiringOutcome<CallbackList>.Fail(HiringErrors.NotFound);
			if (list.IsActive == active)
				return HiringOutcome<CallbackList>.Ok(list);
			var before = Snapshot(list);
			var now = DateTime.UtcNow;
			list.IsActive = active;
			list.UpdatedOn = now;
			list.UpdatedByUserId = actor?.UserId;
			if (!await _lists.TryUpdateAsync(list, list.Version, cancellationToken))
				return HiringOutcome<CallbackList>.Fail(HiringErrors.Conflict);
			Audit(departmentId, actor, AuditLogTypes.CallbackListChanged, before, Snapshot(list));
			Publish(list, CallbackWorkflowChanges.CallbackListChanged, null, null, 0, actor?.UserId, now);
			return HiringOutcome<CallbackList>.Ok(list);
		}

		public async Task<HiringOutcome<CallbackListMember>> SetMemberAsync(int departmentId, int callbackListId, string memberUserId, int tier, bool exempt,
			int exemptReasonCode, VacancyActor actor, CancellationToken cancellationToken = default)
		{
			var (error, _) = await ManagerAsync(departmentId, actor?.UserId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackListMember>.Fail(error);
			if (tier < 1 || tier > CallbackListPolicyRules.MaxTier)
				return HiringOutcome<CallbackListMember>.Fail(HiringErrors.InvalidPosition);
			if (exempt && (exemptReasonCode == 0 || !Enum.IsDefined(typeof(CallbackExemptReasons), exemptReasonCode)))
				return HiringOutcome<CallbackListMember>.Fail(HiringErrors.InvalidReason);
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId)
				return HiringOutcome<CallbackListMember>.Fail(HiringErrors.NotFound);
			var member = await _departments.GetDepartmentMemberAsync(memberUserId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return HiringOutcome<CallbackListMember>.Fail(HiringErrors.InvalidMember);

			var row = await _members.GetForListAndUserAsync(departmentId, callbackListId, member.UserId);
			var before = row == null ? null : MemberSnapshot(row);
			var now = DateTime.UtcNow;
			row ??= new CallbackListMember { DepartmentId = departmentId, CallbackListId = callbackListId, UserId = member.UserId };
			row.Tier = tier;
			row.IsExempt = exempt;
			row.ExemptReasonCode = exempt ? exemptReasonCode : 0;
			row.UpdatedOn = now;
			row.UpdatedByUserId = actor?.UserId;
			row = row.CallbackListMemberId > 0
				? await _members.UpdateAsync(row, cancellationToken, true)
				: await _members.InsertAsync(row, cancellationToken, true);
			Audit(departmentId, actor, AuditLogTypes.CallbackListChanged, before, MemberSnapshot(row), row.UserId);
			return HiringOutcome<CallbackListMember>.Ok(row);
		}

		public async Task<HiringOutcome<CallbackListCharge>> MoveMemberAsync(int departmentId, int callbackListId, string memberUserId, int position,
			int reasonCode, VacancyActor actor, CancellationToken cancellationToken = default)
		{
			var (error, _) = await ManagerAsync(departmentId, actor?.UserId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackListCharge>.Fail(error);
			if (reasonCode == 0 || !Enum.IsDefined(typeof(CallbackOverrideReasons), reasonCode))
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidReason);
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId)
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.NotFound);
			if (!list.IsActive)
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.Inactive);
			var policy = PolicyOf(list);
			// Hours and seniority lists are ordered by their numbers; only fold-ordered lists take a manual place.
			if (policy.Style != (int)CallbackListStyles.Rotating && policy.Style != (int)CallbackListStyles.Static)
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);

			// The position is the one the list page shows (exempt and ineligible members take no place there); the ManualMove row carries the
			// fold place that puts the member there, decided against the list's rows and committed only while they are still the last ones.
			for (var attempt = 0; attempt < WriteAttempts; attempt++)
			{
				var now = DateTime.UtcNow;
				var state = await StateAsync(list, now, true, actor?.UserId, cancellationToken);
				var at = state.Fold.IndexOf(memberUserId);
				if (at < 0 || !state.Eligible.Contains(memberUserId))
					return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidMember);
				var userId = state.Fold.Order[at];
				var shown = Shown(state, state.Ranked, userId);
				if (position < 1 || position > shown.Count)
					return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);
				var others = shown.Where(u => !Same(u, userId)).ToList();
				var order = state.Fold.Order.Where(u => !Same(u, userId)).ToList();
				// In the fold without the member: just before the member shown at that place, or just after the last one shown.
				var target = others.Count == 0 ? Math.Min(at, order.Count)
					: position <= others.Count ? order.FindIndex(u => Same(u, others[position - 1]))
					: order.FindIndex(u => Same(u, others[others.Count - 1])) + 1;
				if (target < 0)
					return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);

				var row = new CallbackListCharge
				{
					DepartmentId = departmentId,
					CallbackListId = callbackListId,
					ListVersion = list.Version,
					UserId = userId,
					Kind = (int)CallbackChargeKinds.ManualMove,
					SortValue = target + 1,
					ReasonCode = reasonCode,
					ActorUserId = actor?.UserId,
					OccurredUtc = now,
					Sequence = state.Fold.TailSequence + 1
				};
				// A place the ordering cannot give (tiers keep their own blocks) is refused, never reported as done.
				var after = Shown(state, Rank(state, CallbackListLedger.Fold(state.Rows.Concat(new[] { row }))), userId);
				if (after.FindIndex(u => Same(u, userId)) + 1 != position)
					return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);

				var (written, moved) = await AppendAfterAsync(row, state.Fold.TailSequence, cancellationToken);
				if (moved)
					continue;
				if (written == null)
					return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.Conflict);
				Audit(departmentId, actor, AuditLogTypes.CallbackListChanged,
					new { list.CallbackListId, UserId = written.UserId, Position = shown.FindIndex(u => Same(u, userId)) + 1 },
					new { list.CallbackListId, written.CallbackListChargeId, UserId = written.UserId, Position = position, FoldPosition = target + 1, ReasonCode = reasonCode },
					written.UserId);
				return HiringOutcome<CallbackListCharge>.Ok(written);
			}
			return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.Conflict);
		}

		/// <summary>The members the list page ranks in <paramref name="ranked"/> order (exempt ones take no place), with <paramref name="userId"/> kept.</summary>
		private static List<string> Shown(ListState state, IEnumerable<CallbackRankedEntry> ranked, string userId) =>
			ranked.Where(e => Same(e.UserId, userId) || !state.Exempt.Contains(e.UserId)).Select(e => e.UserId).ToList();

		public async Task<HiringOutcome<CallbackListCharge>> ResetListAsync(int departmentId, int callbackListId, VacancyActor actor,
			CancellationToken cancellationToken = default)
		{
			var (error, _) = await ManagerAsync(departmentId, actor?.UserId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackListCharge>.Fail(error);
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId)
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.NotFound);
			var (row, _) = await ResetAsync(list, CallbackResetReasons.Manual, actor?.UserId, DateTime.UtcNow, actor, cancellationToken);
			return row == null ? HiringOutcome<CallbackListCharge>.Fail(HiringErrors.Conflict) : HiringOutcome<CallbackListCharge>.Ok(row);
		}

		/// <summary>
		/// The reset: a snapshot of the order before it (evidence), then one Reset row (hours zeroed; KeepOrder keeps the rotation, otherwise
		/// the order is re-seeded) that names the snapshot and commits only while the list's last row is still the one the snapshot read, so the
		/// snapshot is the order just before the reset (another row first: snapshot again). Audited CallbackListReset; raises CallbackListReset.
		/// A manual reset records LastResetOn here (the schedule stays); a scheduled one passes <paramref name="period"/> (the next reset's
		/// ticks, on the row's SortValue) and finds the row it already wrote for that period instead of writing a second (Appended false).
		/// </summary>
		private async Task<(CallbackListCharge Row, bool Appended)> ResetAsync(CallbackList list, CallbackResetReasons reason, string actorUserId, DateTime nowUtc,
			VacancyActor actor, CancellationToken cancellationToken, long? period = null)
		{
			var policy = PolicyOf(list);
			for (var attempt = 0; attempt < WriteAttempts; attempt++)
			{
				var state = await StateAsync(list, nowUtc, false, actorUserId, cancellationToken);
				if (period.HasValue)
				{
					var done = state.Rows.LastOrDefault(r => r.Kind == (int)CallbackChargeKinds.Reset && r.ReasonCode == (int)CallbackResetReasons.Scheduled &&
					                                         r.SortValue == period.Value);
					if (done != null)
						return (done, false);
				}
				var snapshot = await SnapshotAsync(Ranking(state), CallbackSnapshotPurposes.Reset, null, null, actorUserId, cancellationToken);
				var (row, moved) = await AppendAfterAsync(new CallbackListCharge
				{
					DepartmentId = list.DepartmentId,
					CallbackListId = list.CallbackListId,
					ListVersion = list.Version,
					Kind = (int)CallbackChargeKinds.Reset,
					SortValue = period,
					Flags = policy.ResetKeepsOrder ? (int)CallbackChargeFlags.KeepOrder : 0,
					CallbackListSnapshotId = snapshot?.CallbackListSnapshotId,
					ReasonCode = (int)reason,
					ActorUserId = actorUserId,
					OccurredUtc = nowUtc
				}, state.Fold.TailSequence, cancellationToken);
				if (moved)
					continue;
				if (row == null)
					return (null, false);
				if (reason != CallbackResetReasons.Scheduled)
				{
					try
					{
						await _lists.SetLastResetAsync(list.DepartmentId, list.CallbackListId, row.OccurredUtc, cancellationToken);
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						// The reset stands (the ledger is the record); only the list page's "last reset" date lags.
						Logging.LogException(ex, "Hiring assistant: a manual reset's date could not be recorded on the list.");
					}
				}
				Audit(list.DepartmentId, actor ?? new VacancyActor(actorUserId), AuditLogTypes.CallbackListReset, null, new
				{
					list.CallbackListId,
					row.CallbackListChargeId,
					Members = state.Fold.Order.Count,
					KeepOrder = policy.ResetKeepsOrder,
					ReasonCode = (int)reason
				});
				Publish(list, CallbackWorkflowChanges.CallbackListReset, null, null, state.Fold.Order.Count, actorUserId, nowUtc);
				return (row, true);
			}
			return (null, false);
		}

		public async Task<HiringOutcome<CallbackListCharge>> CorrectChargeAsync(int departmentId, int callbackListChargeId, bool voidCharge, decimal hoursDelta,
			int reasonCode, VacancyActor actor, CancellationToken cancellationToken = default)
		{
			var (error, _) = await ManagerAsync(departmentId, actor?.UserId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackListCharge>.Fail(error);
			if (reasonCode == 0 || !Enum.IsDefined(typeof(CallbackCorrectionReasons), reasonCode))
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidReason);
			var charge = await _ledger.GetByIdForDepartmentAsync(departmentId, callbackListChargeId);
			if (charge == null || charge.DepartmentId != departmentId)
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.NotFound);
			var kind = (CallbackChargeKinds)charge.Kind;
			if (kind == CallbackChargeKinds.Correction || kind == CallbackChargeKinds.Reset || string.IsNullOrWhiteSpace(charge.UserId))
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);
			// A member never corrects their own charge (separation of duties, §12.3).
			if (Same(charge.UserId, actor?.UserId))
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.OwnCharge);
			hoursDelta = Math.Round(hoursDelta, 2, MidpointRounding.AwayFromZero);
			if (!voidCharge && (hoursDelta == 0m || Math.Abs(hoursDelta) > 9999m))
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);
			// Hours count only on rows the fold charges (outcomes and first placements); a skip, bypass, move, removal or re-seed takes a void
			// (it leaves the evidence) but never an hours adjustment, which would be saved and then ignored.
			if (!voidCharge && !CarriesHours(charge))
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, charge.CallbackListId);
			if (list == null)
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.NotFound);

			CallbackListCharge row = null;
			for (var attempt = 0; attempt < WriteAttempts && row == null; attempt++)
			{
				// Earlier corrections count: a voided charge takes no more corrections, and the corrected hours never go below zero. The check is
				// made against the list's rows and the correction commits only while they are still the last ones, so two managers correcting the
				// same row at once are decided one after the other (the second against the first).
				var rows = await _ledger.GetForListAsync(departmentId, charge.CallbackListId, cancellationToken) ?? new List<CallbackListCharge>();
				var earlier = rows.Where(r => r != null && r.Kind == (int)CallbackChargeKinds.Correction && r.CorrectsChargeId == charge.CallbackListChargeId).ToList();
				if (earlier.Any(r => (r.Flags & (int)CallbackChargeFlags.Void) != 0))
					return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);
				if (!voidCharge && charge.Hours + earlier.Sum(r => r.Hours) + hoursDelta < 0m)
					return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.InvalidPosition);

				var (written, moved) = await AppendAfterAsync(new CallbackListCharge
				{
					DepartmentId = departmentId,
					CallbackListId = charge.CallbackListId,
					ListVersion = list.Version,
					UserId = charge.UserId,
					Kind = (int)CallbackChargeKinds.Correction,
					Hours = voidCharge ? 0m : hoursDelta,
					Flags = voidCharge ? (int)CallbackChargeFlags.Void : 0,
					CorrectsChargeId = charge.CallbackListChargeId,
					StaffingVacancyId = charge.StaffingVacancyId,
					VacancyCampaignId = charge.VacancyCampaignId,
					ReasonCode = reasonCode,
					ActorUserId = actor?.UserId,
					OccurredUtc = DateTime.UtcNow
				}, rows.Count == 0 ? 0 : rows.Max(r => r.Sequence), cancellationToken);
				if (!moved && written == null)
					return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.Conflict);
				row = written;
			}
			if (row == null)
				return HiringOutcome<CallbackListCharge>.Fail(HiringErrors.Conflict);
			Audit(departmentId, actor, AuditLogTypes.CallbackChargeCorrected, new { charge.CallbackListChargeId, charge.UserId, charge.Kind, charge.Hours }, new
			{
				CallbackListChargeId = row.CallbackListChargeId,
				CorrectsChargeId = charge.CallbackListChargeId,
				charge.CallbackListId,
				charge.UserId,
				Void = voidCharge,
				HoursDelta = row.Hours,
				ReasonCode = reasonCode
			}, charge.UserId);
			return HiringOutcome<CallbackListCharge>.Ok(row);
		}

		public async Task<HiringOutcome<List<CallbackChargeView>>> GetChargesAsync(int departmentId, int callbackListId, string userId, string memberUserId, int skip,
			int take)
		{
			var (error, _) = await ViewerAsync(departmentId, userId);
			if (error != HiringErrors.None)
				return HiringOutcome<List<CallbackChargeView>>.Fail(error);
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId)
				return HiringOutcome<List<CallbackChargeView>>.Fail(HiringErrors.NotFound);
			var page = await _ledger.GetPageForListAsync(departmentId, callbackListId, memberUserId, skip, take) ?? new List<CallbackListCharge>();
			// Only the corrections of the page's rows (wherever they sit in the ledger), not the list's whole history.
			var corrections = page.Count == 0 ? new List<CallbackListCharge>()
				: await _ledger.GetCorrectionsForAsync(departmentId, page.Select(r => r.CallbackListChargeId).ToList()) ?? new List<CallbackListCharge>();
			return HiringOutcome<List<CallbackChargeView>>.Ok(Views(page, corrections, await NamesAsync(departmentId)));
		}

		#endregion Lists

		#region Member picklist and history

		public async Task<List<MyCallbackPosition>> GetMyListsAsync(int departmentId, string userId, CancellationToken cancellationToken = default)
		{
			var result = new List<MyCallbackPosition>();
			var (_, offered) = await GateAsync(departmentId);
			if (!offered || string.IsNullOrWhiteSpace(userId))
				return result;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return result;

			var now = DateTime.UtcNow;
			var charges = await _ledger.GetForUserAsync(departmentId, member.UserId, 500) ?? new List<CallbackListCharge>();
			foreach (var list in (await _lists.GetForDepartmentAsync(departmentId, false) ?? new List<CallbackList>()).Where(l => l.DepartmentId == departmentId))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var state = await StateAsync(list, now, false, null, cancellationToken);
				if (!state.Eligible.Contains(member.UserId) && !state.Fold.IsPlaced(member.UserId))
					continue;
				var ranked = state.Ranked.Where(e => !state.Exempt.Contains(e.UserId)).ToList();
				var own = ranked.FindIndex(e => Same(e.UserId, member.UserId));
				var config = Lookup(state.Config, member.UserId);
				result.Add(new MyCallbackPosition
				{
					CallbackListId = list.CallbackListId,
					ListName = list.Name,
					Style = state.Policy.Style,
					FillKinds = state.Policy.FillKinds,
					Position = own < 0 ? 0 : own + 1,
					RankedMembers = ranked.Count,
					Tier = config?.Tier ?? 1,
					Hours = own < 0 ? state.Fold.HoursOf(member.UserId) : ranked[own].RankHours,
					IsExempt = config?.IsExempt == true,
					PeriodStartedOn = state.Fold.PeriodStartedOn,
					// Their own rows only (§4.11: members see their own position and history, never others').
					Charges = charges.Where(c => c.CallbackListId == list.CallbackListId).Take(50).ToList()
				});
			}
			return result;
		}

		public async Task<List<MyOfferHistoryItem>> GetMyOfferHistoryAsync(int departmentId, string userId, int take = 50)
		{
			var result = new List<MyOfferHistoryItem>();
			var (_, offered) = await GateAsync(departmentId);
			if (!offered || string.IsNullOrWhiteSpace(userId))
				return result;
			// The member picklist is for current members only (removed, deleted or disabled members read nothing).
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return result;
			var lists = (await _lists.GetForDepartmentAsync(departmentId, true) ?? new List<CallbackList>()).ToDictionary(l => l.CallbackListId);
			var vacancies = new Dictionary<int, StaffingVacancy>();
			var offers = new Dictionary<int, VacancyOffer>();
			foreach (var row in (await _ledger.GetForUserAsync(departmentId, userId, Math.Max(1, Math.Min(200, take)) * 2) ?? new List<CallbackListCharge>())
				         .Where(r => r.StaffingVacancyId.HasValue && r.Kind != (int)CallbackChargeKinds.Correction).Take(Math.Max(1, Math.Min(200, take))))
			{
				var vacancyId = row.StaffingVacancyId.Value;
				if (!vacancies.TryGetValue(vacancyId, out var vacancy))
					vacancies[vacancyId] = vacancy = await _vacancies.GetByIdForDepartmentAsync(departmentId, vacancyId);
				VacancyOffer offer = null;
				if (row.VacancyOfferId.HasValue && !offers.TryGetValue(row.VacancyOfferId.Value, out offer))
				{
					offer = await _offers.GetByIdAsync(row.VacancyOfferId.Value);
					if (offer != null && (offer.DepartmentId != departmentId || !Same(offer.UserId, userId)))
						offer = null;
					offers[row.VacancyOfferId.Value] = offer;
				}
				result.Add(new MyOfferHistoryItem
				{
					Charge = row,
					Offer = offer,
					Vacancy = vacancy,
					ListName = lists.TryGetValue(row.CallbackListId, out var list) ? list.Name : null
				});
			}
			return result;
		}

		#endregion Member picklist and history

		#region Snapshots, replay and the chain

		public async Task<HiringOutcome<List<CallbackListSnapshot>>> GetSnapshotsForVacancyAsync(int departmentId, int staffingVacancyId, string userId)
		{
			var (error, _) = await ViewerAsync(departmentId, userId);
			if (error != HiringErrors.None)
				return HiringOutcome<List<CallbackListSnapshot>>.Fail(error);
			return HiringOutcome<List<CallbackListSnapshot>>.Ok(await _snapshots.GetForVacancyAsync(departmentId, staffingVacancyId) ?? new List<CallbackListSnapshot>());
		}

		public async Task<HiringOutcome<CallbackOfferReplay>> ReplayAsync(int departmentId, int callbackListSnapshotId, string userId,
			CancellationToken cancellationToken = default)
		{
			var (error, _) = await ViewerAsync(departmentId, userId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackOfferReplay>.Fail(error);
			var snapshot = await _snapshots.GetByIdForDepartmentAsync(departmentId, callbackListSnapshotId);
			if (snapshot == null || snapshot.DepartmentId != departmentId)
				return HiringOutcome<CallbackOfferReplay>.Fail(HiringErrors.NotFound);

			var rows = await _ledger.GetForListAsync(departmentId, snapshot.CallbackListId, cancellationToken) ?? new List<CallbackListCharge>();
			var replay = new CallbackOfferReplay { Snapshot = snapshot, Result = CallbackSnapshots.Replay(snapshot, rows) };
			var names = await NamesAsync(departmentId);
			foreach (var entry in replay.Result.Entries)
				replay.Lines.Add(new CallbackListLine
				{
					Position = entry.Position,
					UserId = entry.UserId,
					Name = Lookup(names, entry.UserId) ?? entry.UserId,
					Tier = entry.Tier,
					Hours = entry.RankHours,
					ChargedHours = entry.ChargedHours,
					WorkedHours = entry.WorkedHours
				});

			// The campaign's (or forced hire's) rows on this list, and the fairness property against the member who took the seat. A batch's
			// campaigns share the member's one offer and one refusal, so every campaign of the batch counts.
			var campaignIds = new HashSet<int>();
			if (snapshot.VacancyCampaignId.HasValue)
			{
				campaignIds.Add(snapshot.VacancyCampaignId.Value);
				var campaign = await _campaigns.GetByIdForDepartmentAsync(departmentId, snapshot.VacancyCampaignId.Value);
				if (!string.IsNullOrWhiteSpace(campaign?.BatchKey))
					foreach (var sibling in await _campaigns.GetForBatchAsync(departmentId, campaign.BatchKey) ?? new List<VacancyCampaign>())
						campaignIds.Add(sibling.VacancyCampaignId);
			}
			var related = rows.Where(r => r.CallbackListSnapshotId == snapshot.CallbackListSnapshotId ||
			                              (r.VacancyCampaignId.HasValue && campaignIds.Contains(r.VacancyCampaignId.Value)) ||
			                              (!snapshot.VacancyCampaignId.HasValue && snapshot.StaffingVacancyId.HasValue && r.StaffingVacancyId == snapshot.StaffingVacancyId))
				.Where(r => r.Kind != (int)CallbackChargeKinds.Placed && r.Kind != (int)CallbackChargeKinds.Removed).ToList();
			replay.Charges = Views(related, rows, names);
			if (snapshot.StaffingVacancyId.HasValue)
			{
				var vacancy = await _vacancies.GetByIdForDepartmentAsync(departmentId, snapshot.StaffingVacancyId.Value);
				if (vacancy != null && vacancy.Status == (int)VacancyStatuses.Filled && !string.IsNullOrWhiteSpace(vacancy.FilledByUserId))
				{
					replay.FilledByUserId = vacancy.FilledByUserId;
					replay.Gaps = CallbackFairness.Check(replay.Result.Entries, related, vacancy.FilledByUserId);
				}
			}
			return HiringOutcome<CallbackOfferReplay>.Ok(replay);
		}

		public async Task<HiringOutcome<CallbackChainStatus>> VerifyChainAsync(int departmentId, string userId, CancellationToken cancellationToken = default)
		{
			var (error, _) = await ViewerAsync(departmentId, userId);
			if (error != HiringErrors.None)
				return HiringOutcome<CallbackChainStatus>.Fail(error);
			return HiringOutcome<CallbackChainStatus>.Ok(await VerifyDepartmentChainAsync(departmentId, DateTime.UtcNow, cancellationToken));
		}

		/// <summary>
		/// Reads the department's whole charge ledger page by page and checks every link and hash against the checkpoint. Intact: the checkpoint
		/// moves to the tail. Broken: the checkpoint keeps its last good mark and IsBroken is set (logged once). The checkpoint is written only
		/// while it is still the one this run read: when another verify committed first (perhaps to a later mark), this one verifies again from
		/// that checkpoint, so a slower run never moves the mark back.
		/// </summary>
		public async Task<CallbackChainStatus> VerifyDepartmentChainAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			for (var attempt = 1; ; attempt++)
			{
				var checkpoint = await _checkpoints.GetAsync(departmentId);
				var verdict = new VacancyChainVerdict { TailSequence = 0, TailHash = CallbackChargeChain.Genesis };
				long after = 0;
				while (true)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var page = await _ledger.ReadAsync(departmentId, after, VerifyPageSize, cancellationToken) ?? new List<CallbackListCharge>();
					if (page.Count == 0 || !CallbackChargeChain.VerifyPage(departmentId, page, checkpoint, verdict))
						break;
					after = page[page.Count - 1].Sequence;
					if (page.Count < VerifyPageSize)
						break;
				}
				CallbackChargeChain.FinishVerify(verdict, checkpoint);
				var next = verdict.IsBroken
					? new CallbackChargeChainCheckpoint
					{
						DepartmentId = departmentId,
						Sequence = checkpoint?.Sequence ?? 0,
						Hash = checkpoint?.Hash ?? CallbackChargeChain.Genesis,
						VerifiedOn = nowUtc,
						IsBroken = true
					}
					: new CallbackChargeChainCheckpoint
					{
						DepartmentId = departmentId,
						Sequence = verdict.TailSequence,
						Hash = verdict.TailHash,
						VerifiedOn = nowUtc,
						IsBroken = false
					};
				if (await _checkpoints.TryUpsertAsync(next, checkpoint, cancellationToken))
				{
					if (verdict.IsBroken && checkpoint?.IsBroken != true)
						Logging.LogError($"Hiring assistant: the charge ledger of department {departmentId} failed verification at sequence {verdict.BrokenAtSequence}.");
					return ChainStatus(departmentId, next, verdict);
				}
				// Another verify kept committing first: its checkpoint stands (this run's result is never written over it).
				if (attempt >= WriteAttempts)
					return ChainStatus(departmentId, await _checkpoints.GetAsync(departmentId), null);
			}
		}

		private static CallbackChainStatus ChainStatus(int departmentId, CallbackChargeChainCheckpoint checkpoint, VacancyChainVerdict verdict) =>
			new CallbackChainStatus
			{
				DepartmentId = departmentId,
				Verified = checkpoint != null,
				IsBroken = checkpoint?.IsBroken == true,
				BrokenAtSequence = verdict?.BrokenAtSequence,
				Sequence = checkpoint?.Sequence ?? 0,
				Hash = checkpoint?.Hash,
				VerifiedOn = checkpoint?.VerifiedOn,
				RowsChecked = verdict?.RowsChecked ?? 0
			};

		#endregion Snapshots, replay and the chain

		#region Helpers

		internal static CallbackListPolicy PolicyOf(CallbackList list) => CallbackListPolicy.FromJson(list?.Policy);

		/// <summary>Copies the policy onto the list row (the searchable mirrors) and schedules the next reset.</summary>
		private static void Apply(CallbackList list, CallbackListPolicy policy, Department department, DateTime nowUtc)
		{
			list.Style = policy.Style;
			list.SeedSource = policy.SeedSource;
			list.FillKinds = policy.FillKinds;
			list.Policy = policy.ToJson();
			list.NextResetOnUtc = NextResetUtc(policy, department, nowUtc);
		}

		/// <summary>The next scheduled reset in UTC (department-local midnight of the 1st), or null for Never.</summary>
		internal static DateTime? NextResetUtc(CallbackListPolicy policy, Department department, DateTime nowUtc)
		{
			var localNow = department == null ? nowUtc : DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc).TimeConverter(department);
			var next = CallbackListPolicyRules.NextResetLocal(policy, localNow);
			if (!next.HasValue)
				return null;
			return department == null ? next.Value : DateTime.SpecifyKind(next.Value, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
		}

		private static CallbackListLine Line(ListState state, CallbackRankedEntry entry)
		{
			var config = Lookup(state.Config, entry.UserId);
			var seniority = Lookup(state.Seniority, entry.UserId);
			return new CallbackListLine
			{
				UserId = entry.UserId,
				Name = entry.Name ?? Lookup(state.Names, entry.UserId) ?? entry.UserId,
				Tier = entry.Tier,
				Hours = entry.RankHours,
				ChargedHours = entry.ChargedHours,
				WorkedHours = entry.WorkedHours,
				IsExempt = config?.IsExempt == true,
				ExemptReasonCode = config?.IsExempt == true ? config.ExemptReasonCode : 0,
				LastChargedOn = entry.LastChargedOn,
				SeniorityDate = seniority?.SeniorityDate,
				SeniorityPosition = seniority?.Position,
				RankName = seniority?.RankName
			};
		}

		private static List<CallbackChargeView> Views(IEnumerable<CallbackListCharge> page, IEnumerable<CallbackListCharge> all, Dictionary<string, string> names)
		{
			var corrections = (all ?? Enumerable.Empty<CallbackListCharge>()).Where(r => r.Kind == (int)CallbackChargeKinds.Correction && r.CorrectsChargeId.HasValue)
				.ToList();
			var corrected = new HashSet<int>(corrections.Select(r => r.CorrectsChargeId.Value));
			var voided = new HashSet<int>(corrections.Where(r => (r.Flags & (int)CallbackChargeFlags.Void) != 0).Select(r => r.CorrectsChargeId.Value));
			return (page ?? Enumerable.Empty<CallbackListCharge>()).Select(r => new CallbackChargeView
			{
				Charge = r,
				MemberName = string.IsNullOrWhiteSpace(r.UserId) ? null : Lookup(names, r.UserId) ?? r.UserId,
				ActorName = string.IsNullOrWhiteSpace(r.ActorUserId) ? null : Lookup(names, r.ActorUserId) ?? r.ActorUserId,
				IsCorrected = corrected.Contains(r.CallbackListChargeId),
				IsVoided = voided.Contains(r.CallbackListChargeId)
			}).ToList();
		}

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var person in await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId))
					names[person.UserId] = person.Name;
			return names;
		}

		private async Task<Dictionary<int, string>> ShiftNamesAsync(int departmentId)
		{
			var names = new Dictionary<int, string>();
			try
			{
				foreach (var shift in await _shifts.GetAllShiftsByDepartmentAsync(departmentId) ?? new List<Shift>())
					if (shift != null)
						names[shift.ShiftId] = shift.Name;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: the department's shifts could not be read.");
			}
			return names;
		}

		/// <summary>Appends a ledger row; a failed append is logged and returns null (the ledger is evidence and never undoes the action).</summary>
		private async Task<CallbackListCharge> AppendAsync(CallbackListCharge row, CancellationToken cancellationToken)
		{
			try
			{
				return await _ledger.AppendAsync(row, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Hiring assistant: a ledger row ({(CallbackChargeKinds)row.Kind}) for list {row.CallbackListId} could not be appended.");
				return null;
			}
		}

		/// <summary>
		/// <see cref="ICallbackListChargesRepository.AppendAfterAsync"/>: the written row; or Moved when another row reached the list after
		/// <paramref name="expectedListTail"/> (decide again); or neither when the append failed (logged; the ledger never undoes the action).
		/// </summary>
		private async Task<(CallbackListCharge Row, bool Moved)> AppendAfterAsync(CallbackListCharge row, long expectedListTail, CancellationToken cancellationToken)
		{
			try
			{
				var written = await _ledger.AppendAfterAsync(row, expectedListTail, cancellationToken);
				return (written, written == null);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Hiring assistant: a ledger row ({(CallbackChargeKinds)row.Kind}) for list {row.CallbackListId} could not be appended.");
				return (null, false);
			}
		}

		/// <summary>Rows whose hours the fold counts: outcomes, and placements other than re-seeds (an average-hours start).</summary>
		private static bool CarriesHours(CallbackListCharge row)
		{
			switch ((CallbackChargeKinds)row.Kind)
			{
				case CallbackChargeKinds.Offered:
				case CallbackChargeKinds.Accepted:
				case CallbackChargeKinds.Declined:
				case CallbackChargeKinds.NoAnswer:
				case CallbackChargeKinds.ContactError:
				case CallbackChargeKinds.ForcedHire:
					return true;
				case CallbackChargeKinds.Placed:
					return (row.Flags & (int)CallbackChargeFlags.Reseed) == 0;
				default:
					return false;
			}
		}

		private void Audit(int departmentId, VacancyActor actor, AuditLogTypes type, object before, object after, string targetUserId = null)
		{
			try
			{
				_events?.SendMessage(new AuditEvent
				{
					DepartmentId = departmentId,
					UserId = actor?.UserId,
					Type = type,
					Before = before == null ? null : JsonConvert.SerializeObject(before),
					After = after == null ? null : JsonConvert.SerializeObject(after),
					Successful = true,
					IpAddress = actor?.IpAddress,
					UserAgent = actor?.UserAgent,
					ServerName = Environment.MachineName,
					TargetUserId = targetUserId
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: the audit event could not be raised.");
			}
		}

		/// <summary>Raises the F9 event (ids and counts only). Callers raise it only while the add-on is in force.</summary>
		private void Publish(CallbackList list, CallbackWorkflowChanges change, int? vacancyId, string memberUserId, int membersReset, string actorUserId,
			DateTime nowUtc)
		{
			if (list == null)
				return;
			try
			{
				_events?.SendMessage(new CallbackWorkflowEvent
				{
					DepartmentId = list.DepartmentId,
					Change = change,
					CallbackListId = list.CallbackListId,
					ListVersion = list.Version,
					Ordering = ((CallbackListStyles)list.Style).ToString(),
					VacancyId = vacancyId,
					MemberUserId = memberUserId,
					MembersReset = membersReset,
					ActorUserId = actorUserId,
					OccurredOn = nowUtc
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: the workflow event could not be raised.");
			}
		}

		public void PublishForcedHire(CallbackList list, StaffingVacancy vacancy, string memberUserId, string actorUserId, DateTime nowUtc) =>
			Publish(list, CallbackWorkflowChanges.ForcedHireAssigned, vacancy?.StaffingVacancyId, memberUserId, 0, actorUserId, nowUtc);

		private static object Snapshot(CallbackList list) => new
		{
			list.CallbackListId,
			list.Name,
			list.Style,
			list.SeedSource,
			list.FillKinds,
			list.Priority,
			list.ShiftId,
			list.IsActive,
			list.Version,
			list.Policy,
			list.NextResetOnUtc
		};

		private static object MemberSnapshot(CallbackListMember row) => new
		{
			row.CallbackListMemberId,
			row.CallbackListId,
			row.UserId,
			row.Tier,
			row.IsExempt,
			row.ExemptReasonCode
		};

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static T Lookup<T>(IDictionary<string, T> map, string userId)
		{
			if (map == null || string.IsNullOrWhiteSpace(userId))
				return default;
			if (map.TryGetValue(userId, out var direct))
				return direct;
			foreach (var pair in map)
				if (Same(pair.Key, userId))
					return pair.Value;
			return default;
		}

		#endregion Helpers
	}
}
