using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Rotations;
using Resgrid.Model.ShiftBids;

namespace Resgrid.Services
{
	/// <summary>Bid rounds: setup, opening (the order is fixed), pausing, closing and cancelling, and a manager's turn and pick overrides.</summary>
	public sealed partial class ShiftBidService
	{
		public const int MaxPeriodDays = 731;
		public const int MaxExtendMinutes = 10080;

		// ---------------------------------------------------------------- reads

		public async Task<List<BidRoundSummaryView>> GetRoundsAsync(ShiftBidActor actor, bool includeFinished = true)
		{
			var ctx = await ReadGateAsync(actor);
			RequireManageRead(ctx);
			var rounds = (await _rows.ListAsync<WorkforceBidRound>(ctx.DepartmentId, null, 0, 1000, true) ?? new List<WorkforceBidRound>())
				.Where(r => includeFinished || !r.IsFinished).ToList();
			return await SummariesAsync(ctx, rounds, null);
		}

		private async Task<List<BidRoundSummaryView>> SummariesAsync(Ctx ctx, IReadOnlyList<WorkforceBidRound> rounds, string viewerUserId)
		{
			var list = new List<BidRoundSummaryView>();
			var now = Now;
			foreach (var round in rounds)
			{
				var bidders = round.IsDraft ? new List<WorkforceBidder>() : await BiddersAsync(ctx.DepartmentId, round.Id);
				var ledger = round.IsDraft ? new List<WorkforceBidPick>() : await LedgerAsync(ctx.DepartmentId, round.Id);
				var me = viewerUserId == null ? null : bidders.FirstOrDefault(b => Same(b.UserId, viewerUserId));
				list.Add(new BidRoundSummaryView
				{
					RoundId = round.Id, Name = round.Name, Kind = (ShiftBidRoundKinds)round.Kind, Status = (ShiftBidRoundStatuses)round.Status, OpensOn = round.OpensOn,
					ClosesOn = round.ClosesOn, Bidders = bidders.Count, Finished = bidders.Count(b => b.IsFinished), Picks = ShiftBidRules.LivePicks(ledger).Count,
					IsBidder = me != null, MyTurn = TurnOpen(round, me, now), MyTurnDueOn = me?.IsOnTurn == true ? me.TurnDueOn : null,
					MyPosition = me?.Position, MyState = me == null ? null : (ShiftBidderStates?)me.State
				});
			}
			return list;
		}

		public async Task<BidRoundView> GetRoundAsync(ShiftBidActor actor, string roundId)
		{
			var ctx = await ReadGateAsync(actor);
			RequireManageRead(ctx);
			var round = await RoundAsync(ctx.DepartmentId, roundId);
			var options = await OptionsAsync(ctx.DepartmentId, round.Id);
			var bidders = await BiddersAsync(ctx.DepartmentId, round.Id);
			var ledger = await LedgerAsync(ctx.DepartmentId, round.Id);
			var labels = await LabelsAsync(ctx.DepartmentId, round, options);
			var names = await NamesAsync(ctx.DepartmentId);
			var view = new BidRoundView
			{
				Access = AccessView(ctx), Round = round, CanManage = ctx.Licensed && ctx.Seated && ctx.HoldsManage, TimeOffTypeName = labels.TimeOffTypeName,
				ReliefRuleName = labels.ReliefRuleName
			};
			var live = ShiftBidRules.LivePicks(ledger);
			view.Options = options.Select(o => OptionView(o, labels, live, null)).ToList();
			if (round.IsDraft)
			{
				// The order the bidders would have if it opened now, from the live seniority list.
				view.OrderIsPreview = true;
				try { bidders = await PlaceAsync(ctx.DepartmentId, ctx.Department, round, options, NewId); }
				catch (ShiftBidException) { bidders = new List<WorkforceBidder>(); }
			}
			view.Bidders = bidders.Select(b => BidderView(round, b, names, labels)).ToList();
			view.Picks = PickViews(ledger, names, options, labels);
			return view;
		}

		// ---------------------------------------------------------------- setup

		public async Task<WorkforceBidRound> SaveRoundAsync(ShiftBidActor actor, BidRoundInput input)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			if (input == null) throw Fail(400, ShiftBidCodes.InvalidInput);
			var name = input.Name?.Trim();
			if (string.IsNullOrEmpty(name) || name.Length > WorkforceBidRound.MaxNameLength) throw Fail(400, ShiftBidCodes.InvalidInput);
			if (input.TurnMinutes < WorkforceBidRound.MinTurnMinutes || input.TurnMinutes > WorkforceBidRound.MaxTurnMinutes) throw Fail(400, ShiftBidCodes.InvalidInput);
			if (input.OpensOn.HasValue && input.ClosesOn.HasValue && input.ClosesOn.Value <= input.OpensOn.Value) throw Fail(400, ShiftBidCodes.InvalidInput);

			var existing = string.IsNullOrWhiteSpace(input.RoundId) ? null : await RoundAsync(ctx.DepartmentId, input.RoundId);
			if (existing != null && existing.IsFinished) throw Fail(409, ShiftBidCodes.NotDraft);
			var now = Now;

			if (existing != null && !existing.IsDraft)
			{
				// Scheduled or live: the name, the deadline, the turn length (new turns) and notices only.
				if (input.ClosesOn.HasValue && input.ClosesOn.Value <= now) throw Fail(400, ShiftBidCodes.InvalidInput);
				return await WriteAsync(ctx.DepartmentId, async after =>
				{
					var round = await RoundAsync(ctx.DepartmentId, existing.Id);
					// The stored round under the lock decides: one that finished since the read above is not edited (a revisionless save
					// skips the revision check), and a new deadline must fall after the stored opening time (OpensOn is not editable here).
					if (round.IsFinished) throw Fail(409, ShiftBidCodes.NotDraft);
					if (round.Revision != input.Revision && input.Revision > 0) throw Fail(409, ShiftBidCodes.Conflict);
					if (input.ClosesOn.HasValue && round.OpensOn.HasValue && Utc(input.ClosesOn).Value <= round.OpensOn.Value) throw Fail(400, ShiftBidCodes.InvalidInput);
					var before = Snapshot(round, null);
					round.Name = name;
					round.ClosesOn = Utc(input.ClosesOn);
					round.TurnMinutes = input.TurnMinutes;
					round.Notify = input.Notify;
					round.UpdatedOn = now;
					round.UpdatedBy = ctx.UserId;
					await UpdateAsync(round);
					await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidRoundChanged, round.Id, new { Before = before, After = Snapshot(round, null) });
					return round;
				});
			}

			if (!Enum.IsDefined(typeof(ShiftBidRoundKinds), input.Kind) || !Enum.IsDefined(typeof(ShiftBidOrderModes), input.OrderMode)
			    || !Enum.IsDefined(typeof(ShiftBidLaneModes), input.LaneMode) || !Enum.IsDefined(typeof(ShiftBidAudienceKinds), input.AudienceKind)
			    || !Enum.IsDefined(typeof(ShiftBidTimeoutBehaviors), input.TimeoutBehavior) || !Enum.IsDefined(typeof(ShiftBidSlotScopes), input.SlotScope))
				throw Fail(400, ShiftBidCodes.InvalidInput);
			var picks = input.Kind == ShiftBidRoundKinds.Vacation ? input.PicksPerMember : 1;
			if (picks < 1 || picks > WorkforceBidRound.MaxPicksPerMember) throw Fail(400, ShiftBidCodes.InvalidInput);

			var audience = await ValidAudienceAsync(ctx.DepartmentId, input.AudienceKind, input.AudienceIds);
			var draft = new WorkforceBidRound
			{
				Name = name, Kind = (int)input.Kind, OrderMode = (int)input.OrderMode, LaneMode = (int)input.LaneMode, AudienceKind = (int)input.AudienceKind,
				AudienceIds = audience, OpensOn = Utc(input.OpensOn), ClosesOn = Utc(input.ClosesOn), TurnMinutes = input.TurnMinutes,
				TimeoutBehavior = (int)input.TimeoutBehavior, PicksPerMember = picks, Notify = input.Notify
			};
			var options = new List<WorkforceBidOption>();
			switch (input.Kind)
			{
				case ShiftBidRoundKinds.Vacation:
					if (input.PeriodStart.HasValue && input.PeriodEnd.HasValue
					    && (input.PeriodEnd.Value.Date < input.PeriodStart.Value.Date || (input.PeriodEnd.Value.Date - input.PeriodStart.Value.Date).TotalDays > MaxPeriodDays))
						throw Fail(400, ShiftBidCodes.InvalidInput);
					if (input.MinDaysPerPick < 1 || input.MaxDaysPerPick < input.MinDaysPerPick || input.MaxDaysPerPick > MaxPeriodDays) throw Fail(400, ShiftBidCodes.InvalidInput);
					if (input.MaxDaysPerMember.HasValue && (input.MaxDaysPerMember.Value < 1 || input.MaxDaysPerMember.Value > MaxPeriodDays)) throw Fail(400, ShiftBidCodes.InvalidInput);
					if (input.SlotLimitPerDay.HasValue && input.SlotLimitPerDay.Value < 1) throw Fail(400, ShiftBidCodes.InvalidInput);
					if (input.TimeOffTypeId.HasValue)
					{
						var type = await _timeOff.Value.GetTypeAsync(ctx.DepartmentId, input.TimeOffTypeId.Value);
						// A type that needs a document is approved only with a completed file, which a bid pick never has.
						if (type == null || type.DepartmentId != ctx.DepartmentId || type.IsArchived || type.RequiresDocumentation) throw Fail(400, ShiftBidCodes.InvalidInput);
					}
					draft.PeriodStart = input.PeriodStart?.Date;
					draft.PeriodEnd = input.PeriodEnd?.Date;
					draft.TimeOffTypeId = input.TimeOffTypeId;
					draft.MinDaysPerPick = input.MinDaysPerPick;
					draft.MaxDaysPerPick = input.MaxDaysPerPick;
					draft.MaxDaysPerMember = input.MaxDaysPerMember;
					draft.SlotScope = (int)input.SlotScope;
					draft.SlotLimitPerDay = input.SlotLimitPerDay;
					draft.CountExistingTimeOff = input.CountExistingTimeOff;
					break;
				case ShiftBidRoundKinds.ShiftAssignment:
				case ShiftBidRoundKinds.Position:
					draft.ApplyFrom = input.ApplyFrom?.Date;
					options = await ValidOptionsAsync(ctx.DepartmentId, input.Kind, input.Options, null);
					break;
				case ShiftBidRoundKinds.ReliefDay:
					if (!input.ReliefRuleId.HasValue) throw Fail(400, ShiftBidCodes.InvalidInput);
					var rule = await _rotations.Value.GetReliefRuleAsync(ctx.DepartmentId, input.ReliefRuleId.Value);
					if (rule == null || !rule.IsActive) throw Fail(400, ShiftBidCodes.InvalidInput);
					draft.ReliefRuleId = rule.ReliefRuleId;
					options = await ValidOptionsAsync(ctx.DepartmentId, input.Kind, input.Options, rule);
					break;
			}

			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				WorkforceBidRound round;
				object before = null;
				if (existing == null)
				{
					round = draft;
					round.Id = NewId();
					round.DepartmentId = ctx.DepartmentId;
					round.CreatedOn = now;
					round.CreatedBy = ctx.UserId;
					round.Status = (int)ShiftBidRoundStatuses.Draft;
					round.UpdatedOn = now;
					round.UpdatedBy = ctx.UserId;
					await _rows.InsertAsync(round);
				}
				else
				{
					round = await RoundAsync(ctx.DepartmentId, existing.Id);
					if (!round.IsDraft) throw Fail(409, ShiftBidCodes.NotDraft);
					if (round.Revision != input.Revision && input.Revision > 0) throw Fail(409, ShiftBidCodes.Conflict);
					before = Snapshot(round, await OptionsAsync(ctx.DepartmentId, round.Id));
					draft.Id = round.Id;
					draft.DepartmentId = round.DepartmentId;
					draft.CreatedOn = round.CreatedOn;
					draft.CreatedBy = round.CreatedBy;
					draft.Status = round.Status;
					draft.Revision = round.Revision;
					draft.UpdatedOn = now;
					draft.UpdatedBy = ctx.UserId;
					round = draft;
					await UpdateAsync(round);
					foreach (var old in await OptionsAsync(ctx.DepartmentId, round.Id))
						await _rows.DeleteAsync<WorkforceBidOption>(ctx.DepartmentId, old.Id);
				}

				var order = 0;
				foreach (var option in options)
				{
					option.Id = NewId();
					option.DepartmentId = ctx.DepartmentId;
					option.RoundId = round.Id;
					option.SortOrder = order++;
					option.CreatedOn = now;
					option.CreatedBy = ctx.UserId;
					option.UpdatedOn = now;
					await _rows.InsertAsync(option);
				}
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidRoundChanged, round.Id, new { Before = before, After = Snapshot(round, options) });
				return round;
			});
		}

		private static DateTime? Utc(DateTime? value) => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : (DateTime?)null;

		private static object Snapshot(WorkforceBidRound r, IEnumerable<WorkforceBidOption> options) => new
		{
			r.Id, r.Name, r.Kind, r.Status, r.OrderMode, r.LaneMode, r.AudienceKind, r.AudienceIds, r.OpensOn, r.ClosesOn, r.TurnMinutes, r.TimeoutBehavior,
			r.PicksPerMember, r.PeriodStart, r.PeriodEnd, r.ApplyFrom, r.TimeOffTypeId, r.MinDaysPerPick, r.MaxDaysPerPick, r.MaxDaysPerMember, r.SlotScope,
			r.SlotLimitPerDay, r.CountExistingTimeOff, r.ReliefRuleId, r.Notify,
			Options = options?.Select(o => new { o.ShiftId, o.GroupId, o.ShiftPositionId, o.ReliefGroup, o.Capacity }).ToList()
		};

		private async Task<string> ValidAudienceAsync(int departmentId, ShiftBidAudienceKinds kind, IEnumerable<int> ids)
		{
			var list = (ids ?? Enumerable.Empty<int>()).Where(i => i > 0).Distinct().OrderBy(i => i).ToList();
			switch (kind)
			{
				case ShiftBidAudienceKinds.Department:
					return null;
				case ShiftBidAudienceKinds.Groups:
					var groups = (await _groups.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>()).Select(g => g.DepartmentGroupId).ToHashSet();
					if (list.Count == 0 || list.Any(i => !groups.Contains(i))) throw Fail(400, ShiftBidCodes.InvalidInput);
					break;
				case ShiftBidAudienceKinds.Shifts:
					var shifts = (await _shifts.Value.GetAllShiftsByDepartmentAsync(departmentId) ?? new List<Shift>()).Select(s => s.ShiftId).ToHashSet();
					if (list.Count == 0 || list.Any(i => !shifts.Contains(i))) throw Fail(400, ShiftBidCodes.InvalidInput);
					break;
				case ShiftBidAudienceKinds.Roles:
					var roles = (await _roles.GetRolesForDepartmentAsync(departmentId) ?? new List<PersonnelRole>()).Select(r => r.PersonnelRoleId).ToHashSet();
					if (list.Count == 0 || list.Any(i => !roles.Contains(i))) throw Fail(400, ShiftBidCodes.InvalidInput);
					break;
			}
			return string.Join(",", list);
		}

		private async Task<List<WorkforceBidOption>> ValidOptionsAsync(int departmentId, ShiftBidRoundKinds kind, IEnumerable<BidOptionInput> inputs, ReliefRule rule)
		{
			var list = new List<WorkforceBidOption>();
			var given = (inputs ?? Enumerable.Empty<BidOptionInput>()).Where(o => o != null).ToList();
			if (given.Any(o => o.Capacity.HasValue && (o.Capacity.Value < 1 || o.Capacity.Value > 1000))) throw Fail(400, ShiftBidCodes.InvalidInput);
			var shifts = new Dictionary<int, Shift>();
			async Task<Shift> ShiftOf(int? shiftId)
			{
				if (!shiftId.HasValue || shiftId.Value <= 0) throw Fail(400, ShiftBidCodes.InvalidInput);
				if (shifts.TryGetValue(shiftId.Value, out var cached)) return cached;
				var shift = await _shifts.Value.GetShiftByIdAsync(shiftId.Value);
				if (shift == null || shift.DepartmentId != departmentId || shift.AssignmentType != (int)ShiftAssignmentTypes.Assigned) throw Fail(400, ShiftBidCodes.InvalidInput);
				return shifts[shiftId.Value] = shift;
			}

			switch (kind)
			{
				case ShiftBidRoundKinds.ShiftAssignment:
					foreach (var o in given)
					{
						var shift = await ShiftOf(o.ShiftId);
						var groupIds = (shift.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId).ToHashSet();
						int? groupId = o.GroupId.HasValue && o.GroupId.Value > 0 ? o.GroupId : null;
						// A shift with groups is joined in one of them (the standing roster needs it); a shift without takes none.
						if (groupIds.Count > 0 ? !groupId.HasValue || !groupIds.Contains(groupId.Value) : groupId.HasValue) throw Fail(400, ShiftBidCodes.InvalidInput);
						if (list.Any(x => x.ShiftId == shift.ShiftId && x.GroupId == groupId)) continue;
						list.Add(new WorkforceBidOption { ShiftId = shift.ShiftId, GroupId = groupId, Capacity = o.Capacity });
					}
					break;
				case ShiftBidRoundKinds.Position:
					foreach (var o in given)
					{
						var shift = await ShiftOf(o.ShiftId);
						var position = (await _positions.Value.GetPositionsAsync(departmentId, shift.ShiftId) ?? new List<ShiftPosition>())
							.FirstOrDefault(p => p.ShiftPositionId == o.ShiftPositionId && !p.IsDeleted);
						if (position == null) throw Fail(400, ShiftBidCodes.InvalidInput);
						if (list.Any(x => x.ShiftPositionId == position.ShiftPositionId)) continue;
						list.Add(new WorkforceBidOption
						{
							ShiftId = shift.ShiftId, ShiftPositionId = position.ShiftPositionId, Capacity = o.Capacity ?? Math.Max(1, position.MinimumCount)
						});
					}
					break;
				case ShiftBidRoundKinds.ReliefDay:
					// No groups listed: every group of the rule is open.
					var groups = given.Count == 0 ? Enumerable.Range(1, rule.EveryNthTour).Select(g => new BidOptionInput { ReliefGroup = g }).ToList() : given;
					foreach (var o in groups)
					{
						if (!o.ReliefGroup.HasValue || o.ReliefGroup.Value < 1 || o.ReliefGroup.Value > rule.EveryNthTour) throw Fail(400, ShiftBidCodes.InvalidInput);
						if (list.Any(x => x.ReliefGroup == o.ReliefGroup)) continue;
						list.Add(new WorkforceBidOption { ShiftId = rule.ShiftId, ReliefGroup = o.ReliefGroup, Capacity = o.Capacity });
					}
					break;
			}
			return list;
		}

		public async Task DeleteDraftAsync(ShiftBidActor actor, string roundId)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (!round.IsDraft) throw Fail(409, ShiftBidCodes.NotDraft);
				var options = await OptionsAsync(ctx.DepartmentId, round.Id);
				foreach (var option in options)
					await _rows.DeleteAsync<WorkforceBidOption>(ctx.DepartmentId, option.Id);
				await _rows.DeleteAsync<WorkforceBidRound>(ctx.DepartmentId, round.Id);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidRoundChanged, round.Id, new { Before = Snapshot(round, options), After = (object)null });
				return true;
			});
		}

		// ---------------------------------------------------------------- opening: who bids, in which lane, in what order

		/// <summary>The bidders a draft would get now: the audience's active members, in lanes, most senior first.</summary>
		private async Task<List<WorkforceBidder>> PlaceAsync(int departmentId, Department department, WorkforceBidRound round, IReadOnlyList<WorkforceBidOption> options,
			Func<string> newId)
		{
			var members = (await _departments.GetAllMembersForDepartmentAsync(departmentId) ?? new List<DepartmentMember>())
				.Where(m => m != null && !string.IsNullOrWhiteSpace(m.UserId) && DepartmentMemberStateHelper.IsActiveMember(m, departmentId))
				.Select(m => m.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			var today = LocalToday(department, Now);
			var ids = new HashSet<int>(round.AudienceIdList());
			Dictionary<string, int> groupOf = null;
			async Task<Dictionary<string, int>> GroupsAsync() =>
				groupOf ??= new Dictionary<string, int>(await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>(), StringComparer.OrdinalIgnoreCase);

			// Standing shifts by member (from today on), for the Shifts audience and the shift lanes.
			List<Shift> shifts = null;
			async Task<List<Shift>> ShiftsAsync() =>
				shifts ??= (await _shifts.Value.GetAllShiftsByDepartmentAsync(departmentId) ?? new List<Shift>())
				.Where(s => s.AssignmentType == (int)ShiftAssignmentTypes.Assigned).OrderBy(s => s.ShiftId).ToList();
			async Task<Dictionary<string, List<int>>> StandingAsync()
			{
				var map = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
				foreach (var shift in await ShiftsAsync())
				{
					var full = shift.Personnel == null ? await _shifts.Value.GetShiftByIdAsync(shift.ShiftId) : shift;
					foreach (var person in Resgrid.Model.Roster.StandingRoster.OnOrAfter(full?.Personnel ?? new List<ShiftPerson>(), today))
					{
						if (string.IsNullOrWhiteSpace(person.UserId)) continue;
						if (!map.TryGetValue(person.UserId, out var list)) map[person.UserId] = list = new List<int>();
						if (!list.Contains(shift.ShiftId)) list.Add(shift.ShiftId);
					}
				}
				return map;
			}

			Dictionary<string, List<int>> standing = null;
			switch ((ShiftBidAudienceKinds)round.AudienceKind)
			{
				case ShiftBidAudienceKinds.Groups:
					var groups = await GroupsAsync();
					members = members.Where(u => groups.TryGetValue(u, out var g) && ids.Contains(g)).ToList();
					break;
				case ShiftBidAudienceKinds.Shifts:
					standing = await StandingAsync();
					members = members.Where(u => standing.TryGetValue(u, out var s) && s.Any(ids.Contains)).ToList();
					break;
				case ShiftBidAudienceKinds.Roles:
					var roles = await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>();
					var byUser = new Dictionary<string, List<PersonnelRole>>(roles, StringComparer.OrdinalIgnoreCase);
					members = members.Where(u => byUser.TryGetValue(u, out var r) && (r ?? new List<PersonnelRole>()).Any(x => ids.Contains(x.PersonnelRoleId))).ToList();
					break;
			}
			if (members.Count == 0)
				throw Fail(400, ShiftBidCodes.NoBidders);

			var data = await LoadSeniorityAsync(departmentId, members);
			var seeds = new List<BidderSeed>();
			var optionShifts = (options ?? new List<WorkforceBidOption>()).Where(o => o.ShiftId.HasValue).Select(o => o.ShiftId.Value).Distinct().ToList();
			foreach (var key in data.Keys)
			{
				string lane;
				switch ((ShiftBidLaneModes)round.LaneMode)
				{
					case ShiftBidLaneModes.ByShift:
						standing ??= await StandingAsync();
						int? shiftId = null;
						if (standing.TryGetValue(key.UserId, out var on) && on.Count > 0)
							shiftId = on.Where(optionShifts.Contains).OrderBy(s => s).Cast<int?>().FirstOrDefault() ?? on.OrderBy(s => s).First();
						lane = ShiftBidRules.LaneKey(ShiftBidLaneModes.ByShift, shiftId, null);
						break;
					case ShiftBidLaneModes.ByGroup:
						var g = await GroupsAsync();
						lane = ShiftBidRules.LaneKey(ShiftBidLaneModes.ByGroup, null, g.TryGetValue(key.UserId, out var groupId) ? groupId : (int?)null);
						break;
					default:
						lane = ShiftBidRules.AllLane;
						break;
				}
				seeds.Add(new BidderSeed { Key = key, Lane = lane });
			}
			return ShiftBidRules.Place(round, seeds, data.TieBreaks, newId, Now);
		}

		public async Task<WorkforceBidRound> OpenRoundAsync(ShiftBidActor actor, string roundId)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var now = Now;
			var today = LocalToday(ctx.Department, now);
			// Read before the transaction (the audience, rosters and seniority come from other stores).
			var draft = await RoundAsync(ctx.DepartmentId, roundId);
			if (!draft.IsDraft) throw Fail(409, ShiftBidCodes.NotDraft);
			var options = await OptionsAsync(ctx.DepartmentId, draft.Id);
			var setup = ShiftBidRules.CheckSetup(draft, options, today);
			if (setup != null) throw Fail(400, setup);
			if (draft.ClosesOn.HasValue && draft.ClosesOn.Value <= now) throw Fail(400, ShiftBidCodes.InvalidInput);
			var placed = await PlaceAsync(ctx.DepartmentId, ctx.Department, draft, options, NewId);

			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (!round.IsDraft || round.Revision != draft.Revision) throw Fail(409, ShiftBidCodes.Conflict);
				foreach (var bidder in placed)
					await _rows.InsertAsync(bidder);
				round.OpenedOn = now;
				round.OpenedBy = ctx.UserId;
				round.UpdatedOn = now;
				round.UpdatedBy = ctx.UserId;
				var scheduled = round.OpensOn.HasValue && round.OpensOn.Value > now;
				round.Status = (int)(scheduled ? ShiftBidRoundStatuses.Scheduled : ShiftBidRoundStatuses.Running);
				// The round row changes either way (Scheduled or Running, and who opened it); Opened only when turns begin now.
				var step = new Step(round, placed, new List<WorkforceBidPick>(), now, ctx.UserId) { RoundChanged = true };
				if (!scheduled)
				{
					step.Opened = true;
					await AdvanceAsync(step, await ActiveMembersAsync(ctx.DepartmentId));
				}
				await SaveStepAsync(step);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidRoundOpened, round.Id,
					new { round.Id, Status = ((ShiftBidRoundStatuses)round.Status).ToString(), Bidders = placed.Count, Lanes = placed.Select(b => b.Lane).Distinct().Count() });
				After(after, ctx.Access, step);
				return round;
			});
		}

		public async Task<WorkforceBidRound> PauseRoundAsync(ShiftBidActor actor, string roundId)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (round.Status != (int)ShiftBidRoundStatuses.Running) throw Fail(409, ShiftBidCodes.NotRunning);
				round.Status = (int)ShiftBidRoundStatuses.Paused;
				round.PausedOn = Now;
				round.UpdatedOn = Now;
				round.UpdatedBy = ctx.UserId;
				await UpdateAsync(round);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidRoundChanged, round.Id, new { round.Id, Status = "Paused" });
				return round;
			});
		}

		public async Task<WorkforceBidRound> ResumeRoundAsync(ShiftBidActor actor, string roundId)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var active = await ActiveMembersAsync(ctx.DepartmentId);
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (round.Status != (int)ShiftBidRoundStatuses.Paused) throw Fail(409, ShiftBidCodes.NotRunning);
				var now = Now;
				var bidders = await BiddersAsync(ctx.DepartmentId, round.Id);
				var step = new Step(round, bidders, await LedgerAsync(ctx.DepartmentId, round.Id), now, ctx.UserId);
				// The time a turn spent paused is given back.
				var paused = round.PausedOn.HasValue && now > round.PausedOn.Value ? now - round.PausedOn.Value : TimeSpan.Zero;
				foreach (var bidder in bidders.Where(b => b.IsOnTurn && b.TurnDueOn.HasValue))
				{
					bidder.TurnDueOn = round.ClosesOn.HasValue && bidder.TurnDueOn.Value + paused > round.ClosesOn.Value ? round.ClosesOn.Value : bidder.TurnDueOn.Value + paused;
					step.Changed.Add(bidder);
				}
				round.Status = (int)ShiftBidRoundStatuses.Running;
				round.PausedOn = null;
				round.UpdatedOn = now;
				round.UpdatedBy = ctx.UserId;
				// Saved even when no turn starts or ends (a bidder still on turn with time left).
				step.RoundChanged = true;
				await AdvanceAsync(step, active);
				await SaveStepAsync(step);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidRoundChanged, round.Id, new { round.Id, Status = ((ShiftBidRoundStatuses)round.Status).ToString() });
				After(after, ctx.Access, step);
				return round;
			});
		}

		public Task<WorkforceBidRound> CloseRoundAsync(ShiftBidActor actor, string roundId) => FinishRoundAsync(actor, roundId, false);

		public Task<WorkforceBidRound> CancelRoundAsync(ShiftBidActor actor, string roundId) => FinishRoundAsync(actor, roundId, true);

		private async Task<WorkforceBidRound> FinishRoundAsync(ShiftBidActor actor, string roundId, bool cancel)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (round.IsFinished || (!cancel && round.IsDraft)) throw Fail(409, ShiftBidCodes.NotRunning);
				var now = Now;
				var step = new Step(round, await BiddersAsync(ctx.DepartmentId, round.Id), await LedgerAsync(ctx.DepartmentId, round.Id), now, ctx.UserId);
				await CloseAsync(step, cancel ? ShiftBidReasons.RoundCancelled : ShiftBidReasons.RoundClosed, cancel);
				await SaveStepAsync(step);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidRoundClosed, round.Id,
					new { round.Id, Status = ((ShiftBidRoundStatuses)round.Status).ToString(), Reason = ((ShiftBidReasons)round.CloseReason).ToString(), Skipped = step.Skipped.Count });
				After(after, ctx.Access, step);
				return round;
			});
		}

		public async Task<BidderView> SkipBidderAsync(ShiftBidActor actor, string roundId, string bidderId)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var active = await ActiveMembersAsync(ctx.DepartmentId);
			var names = await NamesAsync(ctx.DepartmentId);
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (!round.IsLive && round.Status != (int)ShiftBidRoundStatuses.Scheduled) throw Fail(409, ShiftBidCodes.NotRunning);
				var step = new Step(round, await BiddersAsync(ctx.DepartmentId, round.Id), await LedgerAsync(ctx.DepartmentId, round.Id), Now, ctx.UserId);
				var bidder = step.Bidders.FirstOrDefault(b => b.Id == bidderId) ?? throw Fail(404, ShiftBidCodes.NotFound);
				if (bidder.IsFinished) throw Fail(409, ShiftBidCodes.Conflict);
				Skip(step, bidder, ShiftBidReasons.SkippedByManager);
				await AdvanceAsync(step, active);
				await SaveStepAsync(step);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidPickOverridden, round.Id,
					new { round.Id, BidderId = bidder.Id, bidder.UserId, Action = "Skip", Reason = ShiftBidReasons.SkippedByManager.ToString() });
				After(after, ctx.Access, step);
				return BidderView(round, bidder, names, null);
			});
		}

		public async Task<BidderView> ExtendTurnAsync(ShiftBidActor actor, string roundId, string bidderId, int minutes)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			if (minutes < 1 || minutes > MaxExtendMinutes) throw Fail(400, ShiftBidCodes.InvalidInput);
			var names = await NamesAsync(ctx.DepartmentId);
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (!round.IsLive) throw Fail(409, ShiftBidCodes.NotRunning);
				var bidder = (await BiddersAsync(ctx.DepartmentId, round.Id)).FirstOrDefault(b => b.Id == bidderId) ?? throw Fail(404, ShiftBidCodes.NotFound);
				if (!bidder.IsOnTurn || !bidder.TurnDueOn.HasValue) throw Fail(409, ShiftBidCodes.NotYourTurn);
				var before = bidder.TurnDueOn;
				bidder.TurnDueOn = bidder.TurnDueOn.Value.AddMinutes(minutes);
				if (round.ClosesOn.HasValue && bidder.TurnDueOn.Value > round.ClosesOn.Value) bidder.TurnDueOn = round.ClosesOn.Value;
				bidder.UpdatedOn = Now;
				await UpdateAsync(bidder);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidPickOverridden, round.Id,
					new { round.Id, BidderId = bidder.Id, bidder.UserId, Action = "Extend", Before = before, After = bidder.TurnDueOn });
				return BidderView(round, bidder, names, null);
			});
		}

		public async Task<BidPickView> VoidPickAsync(ShiftBidActor actor, string roundId, string pickId)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManage(ctx);
			var active = await ActiveMembersAsync(ctx.DepartmentId);
			var names = await NamesAsync(ctx.DepartmentId);
			WorkforceBidRound refresh = null;
			var result = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (round.IsDraft || round.Status == (int)ShiftBidRoundStatuses.Scheduled) throw Fail(409, ShiftBidCodes.CannotVoid);
				var step = new Step(round, await BiddersAsync(ctx.DepartmentId, round.Id), await LedgerAsync(ctx.DepartmentId, round.Id), Now, ctx.UserId);
				var pick = ShiftBidRules.LivePicks(step.Ledger).FirstOrDefault(p => p.Id == pickId) ?? throw Fail(409, ShiftBidCodes.CannotVoid);
				await UndoAsync(ctx, round, pick);
				if (pick.AppliedKind == (int)ShiftBidApplyKinds.ReliefGroup && pick.ReliefRuleId.HasValue && round.ReliefRuleId == pick.ReliefRuleId)
				{
					MarkReliefRefresh(step, LocalToday(ctx.Department, step.Now).AddDays(1));
					refresh = round;
				}

				var voidRow = step.Add(new WorkforceBidPick
				{
					BidderId = pick.BidderId, UserId = pick.UserId, Kind = (int)ShiftBidPickKinds.Void, Reason = (int)ShiftBidReasons.VoidedByManager, OptionId = pick.OptionId,
					StartDate = pick.StartDate, EndDate = pick.EndDate, ShiftId = pick.ShiftId, ShiftPositionId = pick.ShiftPositionId, ReliefRuleId = pick.ReliefRuleId,
					ReliefGroup = pick.ReliefGroup, VoidsPickId = pick.Id, OnBehalf = true, ActorUserId = ctx.UserId, AppliedKind = pick.AppliedKind, AppliedRef = pick.AppliedRef
				});
				var bidder = step.Bidders.FirstOrDefault(b => b.Id == pick.BidderId);
				if (bidder != null)
				{
					bidder.PicksMade = Math.Max(0, bidder.PicksMade - 1);
					bidder.LastReason = (int)ShiftBidReasons.VoidedByManager;
					// While the round runs the bidder gets a turn again, at the end of their lane.
					if (round.IsLive && bidder.IsFinished)
					{
						bidder.State = (int)ShiftBidderStates.Waiting;
						bidder.FinishedOn = null;
						bidder.Position = step.LaneLast(bidder.Lane) + 1;
					}
					step.Changed.Add(bidder);
				}
				if (round.Status == (int)ShiftBidRoundStatuses.Running)
					await AdvanceAsync(step, active);
				await SaveStepAsync(step);
				await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidPickOverridden, round.Id,
					new { round.Id, PickId = pick.Id, pick.UserId, Action = "Void", Kind = ((ShiftBidApplyKinds)pick.AppliedKind).ToString(), pick.AppliedRef });
				After(after, ctx.Access, step);
				return PickViews(new[] { voidRow }, names, null, null).First();
			});
			if (refresh != null)
				await RefreshReliefAsync(refresh, ctx.UserId);
			return result;
		}

		// ---------------------------------------------------------------- labels and views

		private sealed class Labels
		{
			public Dictionary<int, string> Shifts { get; } = new Dictionary<int, string>();
			public Dictionary<int, string> Groups { get; } = new Dictionary<int, string>();
			public Dictionary<int, string> Positions { get; } = new Dictionary<int, string>();
			public string TimeOffTypeName { get; set; }
			public string ReliefRuleName { get; set; }
		}

		private async Task<Labels> LabelsAsync(int departmentId, WorkforceBidRound round, IReadOnlyList<WorkforceBidOption> options)
		{
			var labels = new Labels();
			foreach (var s in await _shifts.Value.GetAllShiftsByDepartmentAsync(departmentId) ?? new List<Shift>())
				labels.Shifts[s.ShiftId] = s.Name;
			foreach (var g in await _groups.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>())
				labels.Groups[g.DepartmentGroupId] = g.Name;
			foreach (var shiftId in (options ?? new List<WorkforceBidOption>()).Where(o => o.ShiftPositionId.HasValue && o.ShiftId.HasValue).Select(o => o.ShiftId.Value).Distinct())
				foreach (var p in await _positions.Value.GetPositionsAsync(departmentId, shiftId) ?? new List<ShiftPosition>())
					labels.Positions[p.ShiftPositionId] = p.Name;
			if (round?.TimeOffTypeId is int typeId)
			{
				try { labels.TimeOffTypeName = (await _timeOff.Value.GetTypeAsync(departmentId, typeId))?.Name; }
				catch (Exception ex) { Framework.Logging.LogException(ex); }
			}
			if (round?.ReliefRuleId is int ruleId)
				labels.ReliefRuleName = (await _rotations.Value.GetReliefRuleAsync(departmentId, ruleId))?.Name;
			return labels;
		}

		private static string OptionLabel(WorkforceBidOption o, Labels labels)
		{
			if (o == null || labels == null) return null;
			var shift = o.ShiftId.HasValue && labels.Shifts.TryGetValue(o.ShiftId.Value, out var s) ? s : null;
			if (o.ShiftPositionId.HasValue)
				return (labels.Positions.TryGetValue(o.ShiftPositionId.Value, out var p) ? p : "#" + o.ShiftPositionId.Value) + (shift != null ? " (" + shift + ")" : string.Empty);
			if (o.ReliefGroup.HasValue)
				return null; // the page composes "Relief group N" in the reader's language
			var group = o.GroupId.HasValue && labels.Groups.TryGetValue(o.GroupId.Value, out var g) ? g : null;
			return group != null ? shift + " · " + group : shift;
		}

		private static string LaneLabel(string lane, Labels labels)
		{
			if (labels == null || string.IsNullOrWhiteSpace(lane)) return null;
			var target = ShiftBidRules.LaneTarget(lane);
			if (!target.HasValue) return null;
			if (lane.StartsWith("shift:", StringComparison.Ordinal)) return labels.Shifts.TryGetValue(target.Value, out var s) ? s : null;
			if (lane.StartsWith("group:", StringComparison.Ordinal)) return labels.Groups.TryGetValue(target.Value, out var g) ? g : null;
			return null;
		}

		private static BidOptionView OptionView(WorkforceBidOption o, Labels labels, IReadOnlyList<WorkforceBidPick> live, Func<WorkforceBidOption, bool> canPick)
		{
			var taken = live.Count(p => p.OptionId == o.Id);
			var left = ShiftBidRules.PlacesLeft(o, taken);
			return new BidOptionView
			{
				OptionId = o.Id, Label = OptionLabel(o, labels), ShiftId = o.ShiftId, GroupId = o.GroupId, ShiftPositionId = o.ShiftPositionId, ReliefGroup = o.ReliefGroup,
				Capacity = o.Capacity, Taken = taken, PlacesLeft = left, CanPick = canPick != null && (left ?? 1) > 0 && canPick(o)
			};
		}

		private static BidderView BidderView(WorkforceBidRound round, WorkforceBidder b, Dictionary<string, string> names, Labels labels) => new BidderView
		{
			BidderId = b.Id, UserId = b.UserId, Name = NameOf(names, b.UserId) ?? b.UserId, Lane = b.Lane, LaneLabel = LaneLabel(b.Lane, labels), Position = b.Position,
			State = (ShiftBidderStates)b.State, PicksMade = b.PicksMade, PicksRemaining = ShiftBidRules.PicksRemaining(round, b), TurnStartedOn = b.TurnStartedOn,
			TurnDueOn = b.TurnDueOn, LastReason = (ShiftBidReasons)b.LastReason, SeniorityDate = b.SeniorityDate, RankOrder = b.RankOrder, ListNumber = b.ListNumber,
			Revision = b.Revision
		};

		private static List<BidPickView> PickViews(IEnumerable<WorkforceBidPick> ledger, Dictionary<string, string> names, IReadOnlyList<WorkforceBidOption> options, Labels labels)
		{
			var rows = (ledger ?? Enumerable.Empty<WorkforceBidPick>()).ToList();
			var voided = rows.Where(p => p.Kind == (int)ShiftBidPickKinds.Void && p.VoidsPickId != null).Select(p => p.VoidsPickId).ToHashSet(StringComparer.Ordinal);
			var byId = (options ?? new List<WorkforceBidOption>()).ToDictionary(o => o.Id, StringComparer.Ordinal);
			return rows.OrderBy(p => p.Sequence).Select(p => new BidPickView
			{
				PickId = p.Id, Sequence = p.Sequence, BidderId = p.BidderId, UserId = p.UserId, Name = NameOf(names, p.UserId) ?? p.UserId, Kind = (ShiftBidPickKinds)p.Kind,
				Reason = (ShiftBidReasons)p.Reason, OptionId = p.OptionId,
				OptionLabel = p.OptionId != null && byId.TryGetValue(p.OptionId, out var o) ? OptionLabel(o, labels) : null, StartDate = p.StartDate, EndDate = p.EndDate,
				OnBehalf = p.OnBehalf, Voided = voided.Contains(p.Id), VoidsPickId = p.VoidsPickId, AppliedKind = (ShiftBidApplyKinds)p.AppliedKind, AppliedRef = p.AppliedRef,
				CreatedOn = p.CreatedOn
			}).ToList();
		}
	}
}
