using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Hiring;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Services
{
	// The ranking now: eligibility, the ledger sync (placements, removals, re-seeds), the ranked order, snapshots, outcomes, list matching and
	// the fallback chain.
	public partial class CallbackListService
	{
		/// <summary>Everything one list's ranking is computed from.</summary>
		internal sealed class ListState
		{
			public CallbackList List { get; set; }

			public CallbackListPolicy Policy { get; set; }

			public List<CallbackListCharge> Rows { get; set; } = new List<CallbackListCharge>();

			public CallbackFoldResult Fold { get; set; } = new CallbackFoldResult();

			public Dictionary<string, CallbackListMember> Config { get; set; } = new Dictionary<string, CallbackListMember>(StringComparer.OrdinalIgnoreCase);

			/// <summary>Members eligible now (current members matching roles, groups, labor classes and past probation).</summary>
			public HashSet<string> Eligible { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			/// <summary>Current members' seniority standing (<see cref="ICallbackSenioritySource"/>).</summary>
			public Dictionary<string, CallbackSeniorityStanding> Seniority { get; set; } =
				new Dictionary<string, CallbackSeniorityStanding>(StringComparer.OrdinalIgnoreCase);

			/// <summary>Live seed keys from the seniority order (<see cref="CallbackListEngine.SeedKeys"/>).</summary>
			public Dictionary<string, long> SeedKeys { get; set; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

			public Dictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			/// <summary>Eligible members in rank order (exempt ones included).</summary>
			public List<CallbackRankedEntry> Ranked { get; set; } = new List<CallbackRankedEntry>();

			public HashSet<string> Exempt { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			/// <summary>Callback and holdover hours worked this period (hours lists counting worked time; empty otherwise).</summary>
			public Dictionary<string, decimal> Worked { get; set; } = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
		}

		/// <summary>
		/// Reads a list's state. With <paramref name="sync"/> (licensed, active lists) the ledger is brought up to date first: eligible members
		/// not on it are placed by the policy's new-member placement, members no longer eligible are removed, and changed seed keys re-seeded.
		/// With <paramref name="preview"/> those rows are folded in memory only (nothing is written; the fold's tail stays the ledger's).
		/// </summary>
		internal async Task<ListState> StateAsync(CallbackList list, DateTime nowUtc, bool sync, string actorUserId, CancellationToken cancellationToken,
			bool preview = false)
		{
			var departmentId = list.DepartmentId;
			var state = new ListState { List = list, Policy = PolicyOf(list) };
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			state.Names = await NamesAsync(departmentId);
			var members = (await _departments.GetAllMembersForDepartmentAsync(departmentId) ?? new List<DepartmentMember>())
				.Where(m => DepartmentMemberStateHelper.IsCurrentMember(m, departmentId)).Select(m => m.UserId)
				.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			var order = members.Count == 0
				? new List<CallbackSeniorityStanding>()
				: (await _seniority.GetSeniorityOrderAsync(departmentId, members, state.Policy.RankFirst, cancellationToken) ?? new List<CallbackSeniorityStanding>())
				.Where(s => s != null && !string.IsNullOrWhiteSpace(s.UserId)).ToList();
			foreach (var standing in order)
				state.Seniority[standing.UserId] = standing;
			state.SeedKeys = CallbackListEngine.SeedKeys(order, state.Policy.RankFirst, (CallbackSeedSources)state.Policy.SeedSource);
			state.Eligible = await EligibleAsync(departmentId, state.Policy, members, state.Seniority, department, nowUtc);
			foreach (var row in await _members.GetForListAsync(departmentId, list.CallbackListId) ?? new List<CallbackListMember>())
				if (row != null && !string.IsNullOrWhiteSpace(row.UserId))
					state.Config[row.UserId] = row;
			state.Rows = await _ledger.GetForListAsync(departmentId, list.CallbackListId, cancellationToken) ?? new List<CallbackListCharge>();
			state.Fold = CallbackListLedger.Fold(state.Rows);

			if (sync && list.IsActive)
			{
				var pending = SyncRows(state, nowUtc, actorUserId);
				if (pending.Count > 0 && preview)
				{
					// What a start would append, folded in memory after the ledger's rows: the preview ranks the members a start ranks, and the
					// ledger is left as it is (its tail, not these stand-in sequences, is what the ranking reports).
					var tail = state.Fold.TailSequence;
					var sequence = tail;
					foreach (var row in pending)
						row.Sequence = ++sequence;
					state.Fold = CallbackListLedger.Fold(state.Rows.Concat(pending));
					state.Fold.TailSequence = tail;
				}
				else if (pending.Count > 0 && await AppendAllAsync(pending, cancellationToken) > 0)
				{
					state.Rows = await _ledger.GetForListAsync(departmentId, list.CallbackListId, cancellationToken) ?? new List<CallbackListCharge>();
					state.Fold = CallbackListLedger.Fold(state.Rows);
				}
			}

			if (state.Policy.Style == (int)CallbackListStyles.HoursBased && state.Policy.HoursBasis == (int)CallbackHoursBases.ChargedPlusWorked)
			{
				var fromUtc = state.Fold.PeriodStartedOn ?? list.CreatedOn;
				var fromLocal = LocalDate(fromUtc, department);
				var toLocal = LocalDate(nowUtc, department).AddDays(1);
				try
				{
					foreach (var pair in await _worked.GetWorkedHoursAsync(departmentId, fromLocal, toLocal, cancellationToken) ?? new Dictionary<string, decimal>())
						state.Worked[pair.Key] = pair.Value;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					// The caller stopped: not an outage of the hours source, so no ranking (or sync count) is made without them.
					throw;
				}
				catch (Exception ex)
				{
					// Ranking goes on from the ledger alone; the snapshot records the worked hours it used (none).
					Logging.LogException(ex, "Hiring assistant: worked hours could not be read for an hours list.");
				}
			}

			state.Ranked = Rank(state, state.Fold);
			foreach (var pair in state.Config)
				if (pair.Value.IsExempt)
					state.Exempt.Add(pair.Key);
			return state;
		}

		/// <summary>The eligible members of <paramref name="state"/> ranked over <paramref name="fold"/> (the state's own, or one with a pending row).</summary>
		private static List<CallbackRankedEntry> Rank(ListState state, CallbackFoldResult fold)
		{
			var inputs = state.Eligible.Select(userId => new CallbackRankInput
			{
				UserId = userId,
				Name = Lookup(state.Names, userId),
				Tier = Lookup(state.Config, userId)?.Tier ?? 1,
				SeedKey = SeedOf(state, userId),
				WorkedHours = Lookup(state.Worked, userId)
			});
			return CallbackListEngine.Rank(state.Policy, fold, inputs);
		}

		/// <summary>Appends <paramref name="rows"/> in order; returns how many were written (a failed append is logged and skipped).</summary>
		private async Task<int> AppendAllAsync(IEnumerable<CallbackListCharge> rows, CancellationToken cancellationToken)
		{
			var written = 0;
			foreach (var pending in rows)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (await AppendAsync(pending, cancellationToken) != null)
					written++;
			}
			return written;
		}

		/// <summary>
		/// The re-seeds, removals and placements that bring the ledger up to the eligible set, in the order they are appended. Re-seeds come first:
		/// a seniority placement compares the joiner's live key with the keys on the ledger, so those must already be live (a rank added to the
		/// department shifts every later rank's place, and a stale key would put a more senior joiner behind a less senior member).
		/// </summary>
		private static List<CallbackListCharge> SyncRows(ListState state, DateTime nowUtc, string actorUserId)
		{
			var list = state.List;
			var policy = state.Policy;
			var fold = state.Fold;
			var rows = new List<CallbackListCharge>();
			long SeedOf(string userId) => CallbackListService.SeedOf(state, userId);
			CallbackListCharge Row(string userId, CallbackChargeKinds kind) => new CallbackListCharge
			{
				DepartmentId = list.DepartmentId,
				CallbackListId = list.CallbackListId,
				ListVersion = list.Version,
				UserId = userId,
				Kind = (int)kind,
				ActorUserId = actorUserId,
				OccurredUtc = nowUtc
			};

			// A changed seniority (corrected start date, new rank) re-seeds the member for the next reset that does not keep order.
			foreach (var userId in fold.Order.Where(u => state.Eligible.Contains(u)).ToList())
			{
				var live = SeedOf(userId);
				if (fold.SeedKeys.TryGetValue(userId, out var stored) && stored == live)
					continue;
				var row = Row(userId, CallbackChargeKinds.Placed);
				row.SortValue = live;
				row.Flags = (int)CallbackChargeFlags.Reseed;
				rows.Add(row);
			}

			// Members no longer eligible leave the list (a return is a new placement). Exempt members are still eligible and keep their place.
			foreach (var userId in fold.Order.Where(u => !state.Eligible.Contains(u)).ToList())
				rows.Add(Row(userId, CallbackChargeKinds.Removed));

			// New members: in seed order, so several joining at once keep their seniority among themselves.
			var joining = state.Eligible.Where(u => !fold.IsPlaced(u)).OrderBy(SeedOf).ThenBy(u => u, StringComparer.OrdinalIgnoreCase).ToList();
			var placement = (CallbackNewMemberPlacements)policy.NewMemberPlacement;
			decimal average = 0m;
			if (placement == CallbackNewMemberPlacements.AverageHours && fold.Order.Count > 0)
				average = Math.Round(fold.Order.Select(fold.HoursOf).Average(), 2, MidpointRounding.AwayFromZero);
			if (placement == CallbackNewMemberPlacements.Top)
				joining.Reverse();
			foreach (var userId in joining)
			{
				var row = Row(userId, CallbackChargeKinds.Placed);
				row.SortValue = SeedOf(userId);
				row.Hours = placement == CallbackNewMemberPlacements.AverageHours && policy.Style == (int)CallbackListStyles.HoursBased ? average : 0m;
				row.ReasonCode = (int)placement;
				rows.Add(row);
			}
			return rows;
		}

		/// <summary>
		/// The members on a list now: current department members holding (or covering) one of the policy's roles, in one of its groups, in one of
		/// its labor classes today (department-local) and past probation. Empty filters match everyone.
		/// </summary>
		private async Task<HashSet<string>> EligibleAsync(int departmentId, CallbackListPolicy policy, List<string> members,
			Dictionary<string, CallbackSeniorityStanding> seniority, Department department, DateTime nowUtc)
		{
			var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (members == null || members.Count == 0)
				return result;

			HashSet<int> roleIds = null;
			Dictionary<string, List<PersonnelRole>> rolesByUser = null;
			if (policy.RoleIds != null && policy.RoleIds.Count > 0)
			{
				// Global ranking across qualifiers: a member holding any listed role, or a role that covers one (SM3 role coverage), is ranked once.
				roleIds = new HashSet<int>(policy.RoleIds);
				foreach (var coverage in await _positions.Value.GetCoveragesAsync(departmentId) ?? new List<PersonnelRoleCoverage>())
					if (coverage != null && coverage.DepartmentId == departmentId && policy.RoleIds.Contains(coverage.CoversRoleId))
						roleIds.Add(coverage.RoleId);
				rolesByUser = new Dictionary<string, List<PersonnelRole>>(await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId) ??
				                                                          new Dictionary<string, List<PersonnelRole>>(), StringComparer.OrdinalIgnoreCase);
			}

			Dictionary<string, int> groupOf = null;
			if (policy.GroupIds != null && policy.GroupIds.Count > 0)
				groupOf = new Dictionary<string, int>(await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>(),
					StringComparer.OrdinalIgnoreCase);

			var localToday = LocalDate(nowUtc, department);
			Dictionary<string, HashSet<int>> classesOf = null;
			if (policy.LaborClassKinds != null && policy.LaborClassKinds.Count > 0)
			{
				classesOf = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
				foreach (var row in await _availability.Value.GetLaborClassesOnAsync(departmentId, localToday) ?? new List<MemberLaborClass>())
				{
					if (row == null || string.IsNullOrWhiteSpace(row.UserId))
						continue;
					if (!classesOf.TryGetValue(row.UserId, out var set))
						classesOf[row.UserId] = set = new HashSet<int>();
					set.Add(row.ClassKind);
				}
			}

			foreach (var userId in members)
			{
				if (roleIds != null && !(Lookup(rolesByUser, userId) ?? new List<PersonnelRole>()).Any(r => r != null && roleIds.Contains(r.PersonnelRoleId)))
					continue;
				if (groupOf != null && !(groupOf.TryGetValue(userId, out var groupId) && policy.GroupIds.Contains(groupId)))
					continue;
				if (classesOf != null && !(classesOf.TryGetValue(userId, out var classes) && classes.Any(policy.LaborClassKinds.Contains)))
					continue;
				if (policy.ProbationDays > 0)
				{
					var since = Lookup(seniority, userId)?.SeniorityDate;
					if (!since.HasValue || since.Value.Date.AddDays(policy.ProbationDays) > localToday)
						continue;
				}
				result.Add(userId);
			}
			return result;
		}

		/// <summary>
		/// A member's live seed key; members the seniority source left out sort last whichever way the list seeds (least-senior-first keys are
		/// already negated, and every ordering compares keys ascending).
		/// </summary>
		private static long SeedOf(ListState state, string userId) =>
			state.SeedKeys.TryGetValue(userId, out var key) ? key : long.MaxValue - 1;

		private static DateTime LocalDate(DateTime utc, Department department) =>
			(department == null ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department)).Date;

		private static CallbackRanking Ranking(ListState state)
		{
			var ranking = new CallbackRanking
			{
				List = state.List,
				Policy = state.Policy,
				Entries = state.Ranked,
				ChargeSequence = state.Fold.TailSequence
			};
			foreach (var userId in state.Exempt.Where(state.Eligible.Contains))
			{
				ranking.Exempt.Add(userId);
				ranking.ExemptReasons[userId] = Lookup(state.Config, userId)?.ExemptReasonCode ?? 0;
			}
			return ranking;
		}

		public async Task<CallbackRanking> RankForVacancyAsync(int departmentId, int callbackListId, StaffingVacancy vacancy, string actorUserId,
			CancellationToken cancellationToken = default, bool preview = false)
		{
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId || !list.IsActive)
				return null;
			if (vacancy != null && vacancy.DepartmentId != departmentId)
				return null;
			var licensed = await IsLicensedAsync(departmentId);
			return Ranking(await StateAsync(list, DateTime.UtcNow, licensed, actorUserId, cancellationToken, preview));
		}

		public async Task<CallbackListSnapshot> SnapshotAsync(CallbackRanking ranking, CallbackSnapshotPurposes purpose, int? staffingVacancyId, int? vacancyCampaignId,
			string actorUserId, CancellationToken cancellationToken = default)
		{
			if (ranking?.List == null)
				return null;
			var snapshot = CallbackSnapshots.Build(ranking.List, ranking.Policy, ranking.Entries, purpose, ranking.ChargeSequence, DateTime.UtcNow, actorUserId,
				staffingVacancyId, vacancyCampaignId);
			return await _snapshots.AddAsync(snapshot, cancellationToken);
		}

		public async Task<CallbackListCharge> RecordOutcomeAsync(int departmentId, int callbackListId, string memberUserId, CallbackChargeKinds outcome,
			StaffingVacancy vacancy, int? vacancyCampaignId, int? vacancyOfferId, int? callbackListSnapshotId, int? reasonCode, string actorUserId,
			decimal highestOfferedHours = 0m, CallbackChargeFlags flags = CallbackChargeFlags.None, CancellationToken cancellationToken = default)
		{
			// No licence check: only ranked, posting and forced-hire work started while licensed reaches here, and a campaign that runs on
			// past a lapse keeps charging its outcomes so the ledger matches the offers that were made (lists stay read-only otherwise: no
			// edits, syncs or resets).
			if (string.IsNullOrWhiteSpace(memberUserId))
				return null;
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId)
				return null;
			var policy = PolicyOf(list);
			var actual = vacancy == null ? 0m : CallbackListEngine.HoursOf(vacancy.StartsOnUtc, vacancy.EndsOnUtc);
			var (moves, hours) = outcome == CallbackChargeKinds.Skipped || outcome == CallbackChargeKinds.Bypassed
				? (false, 0m)
				: CallbackListEngine.ChargeFor(policy, outcome, actual, highestOfferedHours);
			// Seniority and static lists record outcomes but never move anyone (their order is the seniority or the managers' order).
			if (policy.Style == (int)CallbackListStyles.Seniority || policy.Style == (int)CallbackListStyles.Static)
				moves = false;
			if (outcome == CallbackChargeKinds.ForcedHire)
				flags |= CallbackChargeFlags.Mandatory;
			return await AppendAsync(new CallbackListCharge
			{
				DepartmentId = departmentId,
				CallbackListId = callbackListId,
				ListVersion = list.Version,
				UserId = memberUserId,
				Kind = (int)outcome,
				Moves = moves,
				Hours = hours,
				Flags = (int)flags,
				StaffingVacancyId = vacancy?.StaffingVacancyId,
				VacancyCampaignId = vacancyCampaignId,
				VacancyOfferId = vacancyOfferId,
				CallbackListSnapshotId = callbackListSnapshotId,
				ReasonCode = reasonCode,
				ActorUserId = actorUserId,
				OccurredUtc = DateTime.UtcNow
			}, cancellationToken);
		}

		public async Task<CallbackList> FindListAsync(int departmentId, int callbackListId)
		{
			var list = callbackListId > 0 ? await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId) : null;
			return list != null && list.DepartmentId == departmentId ? list : null;
		}

		public async Task<List<CallbackList>> MatchListsAsync(StaffingVacancy vacancy, CallbackFillKinds fillKind)
		{
			var result = new List<CallbackList>();
			if (vacancy == null || fillKind == CallbackFillKinds.None)
				return result;
			var departmentId = vacancy.DepartmentId;
			var lists = (await _lists.GetForDepartmentAsync(departmentId, false) ?? new List<CallbackList>())
				.Where(l => l != null && l.DepartmentId == departmentId && l.IsActive && (l.FillKinds & (int)fillKind) != 0).ToList();
			if (lists.Count == 0)
				return result;

			var roleId = vacancy.RoleId;
			var groupId = vacancy.DepartmentGroupId;
			if ((!roleId.HasValue || !groupId.HasValue) && vacancy.ShiftPositionId.HasValue && vacancy.ShiftId.HasValue)
			{
				var position = (await _positions.Value.GetPositionsAsync(departmentId, vacancy.ShiftId.Value) ?? new List<ShiftPosition>())
					.FirstOrDefault(p => p != null && p.ShiftPositionId == vacancy.ShiftPositionId.Value);
				roleId ??= position?.RequiredRoleId;
				groupId ??= position?.DepartmentGroupId;
			}
			List<PersonnelRoleCoverage> coverages = null;
			foreach (var list in lists)
			{
				if (list.ShiftId.HasValue && vacancy.ShiftId.HasValue && list.ShiftId.Value != vacancy.ShiftId.Value)
					continue;
				var policy = PolicyOf(list);
				if (roleId.HasValue && policy.RoleIds != null && policy.RoleIds.Count > 0 && !policy.RoleIds.Contains(roleId.Value))
				{
					// A listed role that covers the seat's role (SM3) still matches.
					coverages ??= await _positions.Value.GetCoveragesAsync(departmentId) ?? new List<PersonnelRoleCoverage>();
					if (!coverages.Any(c => c != null && c.CoversRoleId == roleId.Value && policy.RoleIds.Contains(c.RoleId)))
						continue;
				}
				if (groupId.HasValue && policy.GroupIds != null && policy.GroupIds.Count > 0 && !policy.GroupIds.Contains(groupId.Value))
					continue;
				result.Add(list);
			}
			return result.OrderBy(l => l.Priority).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.CallbackListId).ToList();
		}

		public async Task<(List<CallbackList> Lists, bool ForcedHireLast)> ResolveChainAsync(CallbackList list, StaffingVacancy vacancy,
			CallbackFillKinds fillKind = CallbackFillKinds.None)
		{
			var chain = new List<CallbackList>();
			if (list == null)
				return (chain, false);
			chain.Add(list);
			var forcedHireLast = false;
			var all = (await _lists.GetForDepartmentAsync(list.DepartmentId, false) ?? new List<CallbackList>())
				.Where(l => l != null && l.DepartmentId == list.DepartmentId && l.IsActive).ToList();
			foreach (var step in (PolicyOf(list).Fallback ?? new List<CallbackFallbackStep>()).Where(s => s != null).Take(CallbackListPolicyRules.MaxFallbackSteps))
			{
				switch ((CallbackFallbackKinds)step.Kind)
				{
					case CallbackFallbackKinds.NextList:
					{
						var next = all.FirstOrDefault(l => l.CallbackListId == step.CallbackListId);
						if (next != null && chain.All(c => c.CallbackListId != next.CallbackListId))
							chain.Add(next);
						break;
					}
					case CallbackFallbackKinds.OncomingShiftList:
					{
						var next = await OncomingListAsync(list, vacancy, all, fillKind);
						if (next != null && chain.All(c => c.CallbackListId != next.CallbackListId))
							chain.Add(next);
						break;
					}
					case CallbackFallbackKinds.ForcedHire:
						forcedHireLast = true;
						break;
				}
			}
			return (chain, forcedHireLast);
		}

		/// <summary>
		/// The list bound to the shift whose next day starts first at or after the vacancy ends (the oncoming crew). It supports the campaign's
		/// fill kind (<paramref name="fillKind"/>; lists supporting both kinds count), or with None any fill kind of <paramref name="from"/>.
		/// </summary>
		private async Task<CallbackList> OncomingListAsync(CallbackList from, StaffingVacancy vacancy, List<CallbackList> all, CallbackFillKinds fillKind)
		{
			if (vacancy == null)
				return null;
			var kinds = fillKind == CallbackFillKinds.None ? from.FillKinds : (int)fillKind;
			var bound = all.Where(l => l.ShiftId.HasValue && l.CallbackListId != from.CallbackListId && (l.FillKinds & kinds) != 0).ToList();
			if (bound.Count == 0)
				return null;
			try
			{
				var days = await _shifts.GetShiftDaySchedulesOverlappingAsync(vacancy.DepartmentId, vacancy.EndsOnUtc.AddMinutes(-30), vacancy.EndsOnUtc.AddHours(48)) ??
				           new List<ShiftDaySchedule>();
				// A crew still on duty when the seat ends (its day started before the end) is not the oncoming crew.
				foreach (var day in days.Where(d => d?.Day != null && d.StartsOnUtc >= vacancy.EndsOnUtc &&
				                                    (!vacancy.ShiftId.HasValue || d.Day.ShiftId != vacancy.ShiftId.Value)).OrderBy(d => d.StartsOnUtc))
				{
					var list = bound.Where(l => l.ShiftId == day.Day.ShiftId).OrderBy(l => l.Priority).ThenBy(l => l.CallbackListId).FirstOrDefault();
					if (list != null)
						return list;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: the oncoming shift could not be read for a fallback.");
			}
			return null;
		}
	}
}
