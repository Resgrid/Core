using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Services
{
	/// <summary>
	/// Bidding: a member's rounds and turn page, a pick (applied as it is recorded, in the pick's transaction: time off, the standing roster, a
	/// seat holder or a relief group) and finishing a turn early. A manager may record a pick or finish a turn on a bidder's behalf.
	/// </summary>
	public sealed partial class ShiftBidService
	{
		public const int MaxRequestIdLength = 64;

		/// <summary>The labor rule check of a shift pick looks at this many shift days from the apply date.</summary>
		private const int LaborCheckDays = 3;

		// ---------------------------------------------------------------- reads

		public async Task<List<BidRoundSummaryView>> GetMyRoundsAsync(ShiftBidActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			var mine = (await _rows.ListAsync<WorkforceBidder>(ctx.DepartmentId, new { UserId = ctx.UserId }, 0, 1000) ?? new List<WorkforceBidder>())
				.Select(b => b.RoundId).ToHashSet(StringComparer.Ordinal);
			if (mine.Count == 0) return new List<BidRoundSummaryView>();
			var rounds = new List<WorkforceBidRound>();
			foreach (var id in mine)
			{
				var round = await _rows.GetAsync<WorkforceBidRound>(ctx.DepartmentId, id);
				if (round != null && !round.IsDraft) rounds.Add(round);
			}
			var list = await SummariesAsync(ctx, rounds, ctx.UserId);
			// My turn first, then rounds still running or about to, then finished ones (newest first).
			return list.OrderByDescending(r => r.MyTurn)
				.ThenBy(r => r.Status == ShiftBidRoundStatuses.Closed || r.Status == ShiftBidRoundStatuses.Cancelled)
				.ThenByDescending(r => r.OpensOn ?? DateTime.MinValue).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		public async Task<BidTurnView> GetTurnAsync(ShiftBidActor actor, string roundId)
		{
			var ctx = await ReadGateAsync(actor);
			var round = await RoundAsync(ctx.DepartmentId, roundId);
			if (round.IsDraft) throw Fail(404, ShiftBidCodes.NotFound);
			var bidders = await BiddersAsync(ctx.DepartmentId, round.Id);
			var me = bidders.FirstOrDefault(b => Same(b.UserId, ctx.UserId)) ?? throw Fail(404, ShiftBidCodes.NotFound);
			var ledger = await LedgerAsync(ctx.DepartmentId, round.Id);
			var options = await OptionsAsync(ctx.DepartmentId, round.Id);
			var labels = await LabelsAsync(ctx.DepartmentId, round, options);
			var names = await NamesAsync(ctx.DepartmentId);
			var live = ShiftBidRules.LivePicks(ledger);
			var myTurn = me.IsOnTurn && round.Status == (int)ShiftBidRoundStatuses.Running && !ShiftBidRules.IsOverdue(me, Now);
			var lane = bidders.Where(b => string.Equals(b.Lane, me.Lane, StringComparison.Ordinal)).ToList();
			var now = lane.FirstOrDefault(b => b.IsOnTurn && b.Id != me.Id);

			var view = new BidTurnView
			{
				Access = AccessView(ctx), Round = round, TimeOffTypeName = labels.TimeOffTypeName, Me = BidderView(round, me, names, labels),
				AheadOfMe = me.IsFinished ? 0 : lane.Count(b => !b.IsFinished && b.Id != me.Id && b.Position < me.Position),
				NowBidding = now == null ? null : NameOf(names, now.UserId) ?? now.UserId, MyTurn = myTurn,
				MyPicks = PickViews(ledger.Where(p => p.BidderId == me.Id), names, options, labels)
			};
			var mineLive = live.Where(p => p.BidderId == me.Id).ToList();
			view.DaysPicked = mineLive.Where(p => p.StartDate.HasValue && p.EndDate.HasValue).Sum(p => (int)(p.EndDate.Value.Date - p.StartDate.Value.Date).TotalDays + 1);

			if (round.Kind == (int)ShiftBidRoundKinds.Vacation)
			{
				if (round.SlotLimitPerDay.HasValue && round.PeriodStart.HasValue && round.PeriodEnd.HasValue)
				{
					var taken = await SlotTakenAsync(ctx.Department, round, me.UserId, round.PeriodStart.Value, round.PeriodEnd.Value, live);
					foreach (var day in ShiftBidRules.Days(round.PeriodStart.Value, round.PeriodEnd.Value))
					{
						var left = Math.Max(0, round.SlotLimitPerDay.Value - (taken.TryGetValue(day, out var count) ? count : 0));
						view.PlacesLeft[day] = left;
						if (left == 0) view.FullDays.Add(day);
					}
				}
				return view;
			}

			var canPick = myTurn && ShiftBidRules.PicksRemaining(round, me) > 0;
			HashSet<string> eligible = null;
			if (canPick && round.Kind == (int)ShiftBidRoundKinds.Position)
				eligible = await EligibleSeatsAsync(ctx.DepartmentId, round, options, me.UserId);
			view.Options = options.Select(o => OptionView(o, labels, live, x => canPick && (eligible == null || eligible.Contains(x.Id)))).ToList();
			return view;
		}

		// ---------------------------------------------------------------- picking

		/// <summary>Who the pick or finish is for: the actor, or (a manager, seat and permission) the bidder named.</summary>
		private static (string UserId, bool OnBehalf) BidderOf(Ctx ctx, string onBehalfOfUserId)
		{
			if (string.IsNullOrWhiteSpace(onBehalfOfUserId) || Same(onBehalfOfUserId.Trim(), ctx.UserId)) return (ctx.UserId, false);
			RequireManage(ctx);
			return (onBehalfOfUserId.Trim(), true);
		}

		public async Task<BidPickResult> PickAsync(ShiftBidActor actor, BidPickInput input)
		{
			var ctx = await WriteGateAsync(actor);
			if (input == null || string.IsNullOrWhiteSpace(input.RoundId)) throw Fail(400, ShiftBidCodes.InvalidInput);
			var (userId, onBehalf) = BidderOf(ctx, input.OnBehalfOfUserId);
			var requestId = string.IsNullOrWhiteSpace(input.RequestId) ? null : input.RequestId.Trim();
			if (requestId != null && requestId.Length > MaxRequestIdLength) throw Fail(400, ShiftBidCodes.InvalidInput);

			// Reads that come from other stores, before the lock.
			var round = await RoundAsync(ctx.DepartmentId, input.RoundId);
			var options = await OptionsAsync(ctx.DepartmentId, round.Id);
			var names = await NamesAsync(ctx.DepartmentId);
			var replay = requestId == null ? null : (await LedgerAsync(ctx.DepartmentId, round.Id)).FirstOrDefault(p => p.RequestId == requestId);
			if (replay != null) return await ReplayAsync(ctx, round, replay, userId, names);
			var active = await ActiveMembersAsync(ctx.DepartmentId);
			var option = round.Kind == (int)ShiftBidRoundKinds.Vacation ? null
				: options.FirstOrDefault(o => o.Id == input.OptionId) ?? throw Fail(400, ShiftBidCodes.OptionNotFound);
			DateTime start = default, end = default;
			if (round.Kind == (int)ShiftBidRoundKinds.Vacation)
			{
				if (!input.StartDate.HasValue || !input.EndDate.HasValue) throw Fail(400, ShiftBidCodes.InvalidInput);
				start = input.StartDate.Value.Date;
				end = input.EndDate.Value.Date;
			}
			var laborWarnings = 0;
			if (round.Kind == (int)ShiftBidRoundKinds.ShiftAssignment)
				laborWarnings = await LaborCheckAsync(ctx.DepartmentId, option, round.ApplyFrom, userId);
			if (round.Kind == (int)ShiftBidRoundKinds.Position && !(await EligibleSeatsAsync(ctx.DepartmentId, round, new[] { option }, userId)).Contains(option.Id))
				throw Fail(409, ShiftBidCodes.NotEligible);

			var reliefRules = new List<int>();
			var result = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var current = await RoundAsync(ctx.DepartmentId, round.Id);
				var now = Now;
				var step = new Step(current, await BiddersAsync(ctx.DepartmentId, current.Id), await LedgerAsync(ctx.DepartmentId, current.Id), now, ctx.UserId);
				// A retry that raced the first: the key is unique per round, so return the first.
				var raced = requestId == null ? null : step.Ledger.FirstOrDefault(p => p.RequestId == requestId);
				if (raced != null) return (Replay: raced, Bidder: (WorkforceBidder)null, Row: (WorkforceBidPick)null);
				if (current.Status != (int)ShiftBidRoundStatuses.Running) throw Fail(409, ShiftBidCodes.NotRunning);
				var bidder = step.Bidders.FirstOrDefault(b => Same(b.UserId, userId)) ?? throw Fail(404, ShiftBidCodes.NotFound);
				// A turn that already ran out cannot pick (the sweep passes it on).
				if (!bidder.IsOnTurn || ShiftBidRules.IsOverdue(bidder, now)) throw Fail(409, ShiftBidCodes.NotYourTurn);
				if (ShiftBidRules.PicksRemaining(current, bidder) <= 0) throw Fail(409, ShiftBidCodes.NoPicksLeft);
				var live = ShiftBidRules.LivePicks(step.Ledger);
				var row = new WorkforceBidPick
				{
					Id = NewId(), BidderId = bidder.Id, UserId = bidder.UserId, Kind = (int)ShiftBidPickKinds.Pick, Reason = (int)ShiftBidReasons.None, OptionId = option?.Id,
					OnBehalf = onBehalf, ActorUserId = ctx.UserId, RequestId = requestId
				};

				switch ((ShiftBidRoundKinds)current.Kind)
				{
					case ShiftBidRoundKinds.Vacation:
						await ApplyVacationAsync(ctx, current, bidder, row, start, end, live);
						break;
					case ShiftBidRoundKinds.ShiftAssignment:
						CheckPlaces(option, live);
						await ApplyShiftAsync(ctx, current, options, option, bidder, row);
						break;
					case ShiftBidRoundKinds.Position:
						CheckPlaces(option, live);
						await ApplySeatAsync(ctx, current, option, bidder, row, now);
						break;
					case ShiftBidRoundKinds.ReliefDay:
						CheckPlaces(option, live);
						await ApplyReliefAsync(ctx, current, option, bidder, row);
						reliefRules.Add(current.ReliefRuleId.Value);
						break;
					default:
						throw Fail(400, ShiftBidCodes.InvalidInput);
				}

				step.Add(row);
				bidder.PicksMade++;
				bidder.LastReason = (int)ShiftBidReasons.None;
				bidder.UpdatedOn = now;
				if (ShiftBidRules.PicksRemaining(current, bidder) == 0)
					Finish(step, bidder, ShiftBidReasons.PicksUsed, null);
				step.Changed.Add(bidder);
				await AdvanceAsync(step, active);
				await SaveStepAsync(step);
				if (onBehalf)
					await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidPickOverridden, current.Id,
						new { current.Id, PickId = row.Id, row.UserId, Action = "PickOnBehalf", Kind = ((ShiftBidApplyKinds)row.AppliedKind).ToString(), row.AppliedRef });
				After(after, ctx.Access, step);
				return (Replay: (WorkforceBidPick)null, Bidder: bidder, Row: row);
			});
			if (result.Replay != null) return await ReplayAsync(ctx, round, result.Replay, userId, names);
			foreach (var ruleId in reliefRules)
				await ReapplyReliefSafeAsync(ctx.DepartmentId, ruleId, ctx.UserId);
			return new BidPickResult
			{
				Pick = PickViews(new[] { result.Row }, names, options, null).First(), Bidder = BidderView(round, result.Bidder, names, null), LaborWarnings = laborWarnings
			};
		}

		/// <summary>A resubmitted pick (same request id) answers with the first one; a key used for another bidder is a conflict.</summary>
		private async Task<BidPickResult> ReplayAsync(Ctx ctx, WorkforceBidRound round, WorkforceBidPick prior, string userId, Dictionary<string, string> names)
		{
			if (!Same(prior.UserId, userId)) throw Fail(409, ShiftBidCodes.Conflict);
			var bidder = (await BiddersAsync(ctx.DepartmentId, round.Id)).FirstOrDefault(b => b.Id == prior.BidderId);
			return new BidPickResult
			{
				Pick = PickViews(new[] { prior }, names, await OptionsAsync(ctx.DepartmentId, round.Id), null).First(),
				Bidder = bidder == null ? null : BidderView(round, bidder, names, null)
			};
		}

		private static void CheckPlaces(WorkforceBidOption option, IReadOnlyList<WorkforceBidPick> live)
		{
			if (option == null) throw Fail(400, ShiftBidCodes.OptionNotFound);
			if (ShiftBidRules.PlacesLeft(option, live.Count(p => p.OptionId == option.Id)) == 0) throw Fail(409, ShiftBidCodes.OptionFull);
		}

		/// <summary>Ends a bidder's turns: done with <paramref name="reason"/> and, for a pass, a ledger row saying so.</summary>
		private static void Finish(Step step, WorkforceBidder bidder, ShiftBidReasons reason, ShiftBidPickKinds? row)
		{
			if (row.HasValue)
				step.Add(new WorkforceBidPick { BidderId = bidder.Id, UserId = bidder.UserId, Kind = (int)row.Value, Reason = (int)reason, ActorUserId = step.ActorUserId,
					OnBehalf = reason == ShiftBidReasons.FinishedByManager });
			bidder.State = (int)ShiftBidderStates.Done;
			bidder.LastReason = (int)reason;
			bidder.FinishedOn = step.Now;
			bidder.TurnDueOn = null;
			bidder.UpdatedOn = step.Now;
			step.Changed.Add(bidder);
		}

		// ---------------------------------------------------------------- apply: vacation

		private async Task ApplyVacationAsync(Ctx ctx, WorkforceBidRound round, WorkforceBidder bidder, WorkforceBidPick row, DateTime start, DateTime end,
			IReadOnlyList<WorkforceBidPick> live)
		{
			var mine = live.Where(p => p.BidderId == bidder.Id && p.StartDate.HasValue && p.EndDate.HasValue).ToList();
			var soFar = mine.Sum(p => (int)(p.EndDate.Value.Date - p.StartDate.Value.Date).TotalDays + 1);
			var check = ShiftBidRules.CheckVacation(round, start, end, soFar);
			if (check != null) throw Fail(check == ShiftBidCodes.MemberLimitReached ? 409 : 400, check);
			if (mine.Any(p => p.StartDate.Value.Date <= end && start <= p.EndDate.Value.Date)) throw Fail(409, ShiftBidCodes.Overlaps);
			if (round.SlotLimitPerDay.HasValue)
			{
				var taken = await SlotTakenAsync(ctx.Department, round, bidder.UserId, start, end, live);
				var full = ShiftBidRules.FullDays(round.SlotLimitPerDay, start, end, taken);
				if (full.Count > 0) throw Fail(409, ShiftBidCodes.SlotsFull, full);
			}

			var granted = await _timeOff.Value.GrantBidAsync(ctx.DepartmentId, bidder.UserId, round.TimeOffTypeId ?? 0, start, end, WorkforceBidPick.ApplyKey(row.Id), ctx.UserId);
			if (granted == null || !granted.Success || granted.Request == null)
			{
				switch (granted?.Refusal)
				{
					case TimeOffRefusals.InsufficientBalance: throw Fail(409, ShiftBidCodes.InsufficientBalance);
					case TimeOffRefusals.Overlaps: throw Fail(409, ShiftBidCodes.Overlaps);
					default: throw Fail(409, ShiftBidCodes.TimeOffRefused);
				}
			}
			row.StartDate = start;
			row.EndDate = end;
			row.AppliedKind = (int)ShiftBidApplyKinds.TimeOff;
			row.AppliedRef = granted.Request.TimeOffRequestId.ToString();
		}

		/// <summary>
		/// Members off per local day in the bidder's slot scope (the department, their group or their standing shift): this round's live picks, and
		/// approved time off from outside the round when it counts it. Each member counts once a day.
		/// </summary>
		private async Task<Dictionary<DateTime, int>> SlotTakenAsync(Department department, WorkforceBidRound round, string userId, DateTime from, DateTime to,
			IReadOnlyList<WorkforceBidPick> live)
		{
			var departmentId = round.DepartmentId;
			Func<string, bool> inScope = _ => true;
			switch ((ShiftBidSlotScopes)round.SlotScope)
			{
				case ShiftBidSlotScopes.Group:
					var groups = new Dictionary<string, int>(await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>(),
						StringComparer.OrdinalIgnoreCase);
					int? mineGroup = groups.TryGetValue(userId, out var g) ? g : (int?)null;
					inScope = u => (groups.TryGetValue(u, out var x) ? x : (int?)null) == mineGroup;
					break;
				case ShiftBidSlotScopes.Shift:
					var today = LocalToday(department, Now);
					var standing = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
					foreach (var shift in (await _shifts.Value.GetAllShiftsByDepartmentAsync(departmentId) ?? new List<Shift>())
					         .Where(s => s.AssignmentType == (int)ShiftAssignmentTypes.Assigned))
					{
						var full = shift.Personnel == null ? await _shifts.Value.GetShiftByIdAsync(shift.ShiftId) : shift;
						foreach (var person in StandingRoster.OnOrAfter(full?.Personnel ?? new List<ShiftPerson>(), today).Where(p => !string.IsNullOrWhiteSpace(p.UserId)))
						{
							if (!standing.TryGetValue(person.UserId, out var set)) standing[person.UserId] = set = new HashSet<int>();
							set.Add(shift.ShiftId);
						}
					}
					var mineShifts = standing.TryGetValue(userId, out var s) ? s : new HashSet<int>();
					inScope = u => standing.TryGetValue(u, out var x) ? x.Overlaps(mineShifts) : mineShifts.Count == 0;
					break;
			}

			var off = new Dictionary<DateTime, HashSet<string>>();
			void Mark(string u, DateTime first, DateTime last)
			{
				if (string.IsNullOrWhiteSpace(u) || !inScope(u)) return;
				var a = first.Date < from.Date ? from.Date : first.Date;
				var b = last.Date > to.Date ? to.Date : last.Date;
				foreach (var day in ShiftBidRules.Days(a, b))
				{
					if (!off.TryGetValue(day, out var set)) off[day] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					set.Add(u);
				}
			}

			var keys = new HashSet<string>(StringComparer.Ordinal);
			foreach (var pick in live.Where(p => p.StartDate.HasValue && p.EndDate.HasValue))
			{
				keys.Add(WorkforceBidPick.ApplyKey(pick.Id));
				Mark(pick.UserId, pick.StartDate.Value, pick.EndDate.Value);
			}
			if (round.CountExistingTimeOff)
				foreach (var span in await _timeOff.Value.GetApprovedDaysAsync(departmentId, from, to) ?? new List<TimeOffDaySpan>())
					if (span.SourceKey == null || !keys.Contains(span.SourceKey))
						Mark(span.UserId, span.FirstLocalDate, span.LastLocalDate);
			return off.ToDictionary(x => x.Key, x => x.Value.Count);
		}

		// ---------------------------------------------------------------- apply: a shift (crew)

		/// <summary>
		/// The member joins the picked shift (in the option's group) from the apply date, and leaves the round's other shifts; the shift (and group)
		/// they leave is kept on the pick so a void can put them back.
		/// </summary>
		private async Task ApplyShiftAsync(Ctx ctx, WorkforceBidRound round, IReadOnlyList<WorkforceBidOption> options, WorkforceBidOption option, WorkforceBidder bidder,
			WorkforceBidPick row)
		{
			var shiftId = option.ShiftId ?? throw Fail(400, ShiftBidCodes.OptionNotFound);
			var from = ApplyDay(ctx, round);
			int? previousShift = null, previousGroup = null;
			foreach (var other in options.Where(o => o.ShiftId.HasValue).Select(o => o.ShiftId.Value).Distinct().OrderBy(x => x))
			{
				var shift = await _shifts.Value.GetShiftByIdAsync(other);
				var on = StandingRoster.On(shift?.Personnel ?? new List<ShiftPerson>(), from).Where(p => Same(p.UserId, bidder.UserId)).ToList();
				if (on.Count == 0) continue;
				if (other == shiftId)
				{
					if (on.Any(p => p.GroupId == option.GroupId)) continue;
					previousShift ??= other;
					previousGroup ??= on[0].GroupId;
					await RosterAsync(other, from, RosterChange.Move(bidder.UserId, on[0].GroupId, option.GroupId), ctx.UserId);
					continue;
				}
				if (!previousShift.HasValue)
				{
					previousShift = other;
					previousGroup = on[0].GroupId;
				}
				await RosterAsync(other, from, RosterChange.Remove(bidder.UserId, null), ctx.UserId);
			}
			var target = await _shifts.Value.GetShiftByIdAsync(shiftId);
			if (!StandingRoster.On(target?.Personnel ?? new List<ShiftPerson>(), from).Any(p => Same(p.UserId, bidder.UserId) && p.GroupId == option.GroupId))
				await RosterAsync(shiftId, from, RosterChange.Add(bidder.UserId, option.GroupId), ctx.UserId);
			row.ShiftId = shiftId;
			row.PreviousShiftId = previousShift;
			row.PreviousGroupId = previousGroup;
			row.AppliedKind = (int)ShiftBidApplyKinds.StandingRoster;
			row.AppliedRef = shiftId.ToString();
		}

		/// <summary>The day a shift or seat pick takes effect: the round's apply date, or today when that has passed.</summary>
		private DateTime ApplyDay(Ctx ctx, WorkforceBidRound round)
		{
			var today = LocalToday(ctx.Department, Now);
			return round.ApplyFrom.HasValue && round.ApplyFrom.Value.Date > today ? round.ApplyFrom.Value.Date : today;
		}

		/// <summary>
		/// Labor rules on a shift pick (the first shift days of the picked shift from the apply date): a blocking finding, or one that needs an
		/// override reason, refuses the pick (a manager sets the roster by hand to override). Warnings are counted, never block. A check that
		/// cannot run never blocks.
		/// </summary>
		private async Task<int> LaborCheckAsync(int departmentId, WorkforceBidOption option, DateTime? applyFrom, string userId)
		{
			if (option?.ShiftId == null) return 0;
			var warnings = 0;
			try
			{
				if (!await _labor.Value.IsEnabledAsync(departmentId)) return 0;
				var shift = await _shifts.Value.GetShiftByIdAsync(option.ShiftId.Value);
				var from = (applyFrom ?? DateTime.MinValue).Date;
				foreach (var day in (shift?.Days ?? new List<ShiftDay>()).Where(d => d.Day.Date >= from).OrderBy(d => d.Day).Take(LaborCheckDays))
				{
					var input = await _labor.Value.BuildShiftDayInputAsync(departmentId, day.ShiftDayId, userId, LaborRulePoints.Assign);
					if (input == null) continue;
					var check = await _labor.Value.CheckAsync(input);
					if (check == null) continue;
					if (check.IsBlocked || check.NeedsReason) throw Fail(409, ShiftBidCodes.LaborRuleBlocked);
					warnings += check.Findings?.Count ?? 0;
				}
			}
			catch (ShiftBidException) { throw; }
			catch (Exception ex) { Framework.Logging.LogException(ex, "Shift bids: a labor rule check could not run; the pick goes on without it."); }
			return warnings;
		}

		// ---------------------------------------------------------------- apply: a seat

		/// <summary>
		/// The seats of <paramref name="options"/> the member may hold: on the seat's shift on the apply date (standing roster) and able to sit in
		/// it through their roles or a covering role.
		/// </summary>
		private async Task<HashSet<string>> EligibleSeatsAsync(int departmentId, WorkforceBidRound round, IEnumerable<WorkforceBidOption> options, string userId)
		{
			var eligible = new HashSet<string>(StringComparer.Ordinal);
			var list = (options ?? Enumerable.Empty<WorkforceBidOption>()).Where(o => o?.ShiftId != null && o.ShiftPositionId.HasValue).ToList();
			if (list.Count == 0) return eligible;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var today = LocalToday(department, Now);
			var day = round.ApplyFrom.HasValue && round.ApplyFrom.Value.Date > today ? round.ApplyFrom.Value.Date : today;
			var roleIds = ((await _roles.GetRolesForUserAsync(userId, departmentId)) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId)
				.Select(r => r.PersonnelRoleId).ToList();
			var coverages = await _positions.Value.GetCoveragesAsync(departmentId) ?? new List<PersonnelRoleCoverage>();
			foreach (var group in list.GroupBy(o => o.ShiftId.Value))
			{
				var shift = await _shifts.Value.GetShiftByIdAsync(group.Key);
				var on = StandingRoster.On(shift?.Personnel ?? new List<ShiftPerson>(), day).FirstOrDefault(p => Same(p.UserId, userId));
				if (on == null) continue;
				var candidate = new SeatCandidate { UserId = userId, GroupId = on.GroupId, RoleIds = roleIds };
				var positions = await _positions.Value.GetPositionsAsync(departmentId, group.Key) ?? new List<ShiftPosition>();
				foreach (var option in group)
				{
					var position = positions.FirstOrDefault(p => p.ShiftPositionId == option.ShiftPositionId.Value && !p.IsDeleted);
					if (position != null && ShiftPositionEvaluator.ViaRole(position, candidate, coverages).HasValue)
						eligible.Add(option.Id);
				}
			}
			return eligible;
		}

		/// <summary>The member becomes the seat's standing holder from the apply date (earlier rounds' holds end when this round closes).</summary>
		private async Task ApplySeatAsync(Ctx ctx, WorkforceBidRound round, WorkforceBidOption option, WorkforceBidder bidder, WorkforceBidPick row, DateTime now)
		{
			var holder = new WorkforcePositionHolder
			{
				Id = NewId(), DepartmentId = ctx.DepartmentId, ShiftId = option.ShiftId ?? 0, ShiftPositionId = option.ShiftPositionId ?? 0, UserId = bidder.UserId,
				EffectiveFrom = ApplyDay(ctx, round), SourcePickId = row.Id, CreatedOn = now, CreatedBy = ctx.UserId, UpdatedOn = now, UpdatedBy = ctx.UserId
			};
			await _rows.InsertAsync(holder);
			row.ShiftId = holder.ShiftId;
			row.ShiftPositionId = holder.ShiftPositionId;
			row.AppliedKind = (int)ShiftBidApplyKinds.PositionHolder;
			row.AppliedRef = holder.Id;
		}

		// ---------------------------------------------------------------- apply: a relief group

		private async Task ApplyReliefAsync(Ctx ctx, WorkforceBidRound round, WorkforceBidOption option, WorkforceBidder bidder, WorkforceBidPick row)
		{
			if (!round.ReliefRuleId.HasValue || !option.ReliefGroup.HasValue) throw Fail(400, ShiftBidCodes.SetupIncomplete);
			var outcome = await _rotations.Value.SetReliefGroupAsync(ctx.DepartmentId, round.ReliefRuleId.Value, bidder.UserId, option.ReliefGroup, ctx.UserId);
			if (outcome == null || !outcome.Succeeded)
				throw Fail(409, outcome?.Error == RotationErrors.InvalidGroups ? ShiftBidCodes.NotEligible : ShiftBidCodes.ReliefRefused);
			row.ReliefRuleId = round.ReliefRuleId;
			row.ReliefGroup = option.ReliefGroup;
			row.PreviousReliefGroup = outcome.Value;
			row.AppliedKind = (int)ShiftBidApplyKinds.ReliefGroup;
			row.AppliedRef = round.ReliefRuleId.Value.ToString();
		}

		// ---------------------------------------------------------------- finishing a turn

		public async Task<BidderView> FinishTurnAsync(ShiftBidActor actor, string roundId, string onBehalfOfUserId = null)
		{
			var ctx = await WriteGateAsync(actor);
			var (userId, onBehalf) = BidderOf(ctx, onBehalfOfUserId);
			var active = await ActiveMembersAsync(ctx.DepartmentId);
			var names = await NamesAsync(ctx.DepartmentId);
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var round = await RoundAsync(ctx.DepartmentId, roundId);
				if (round.Status != (int)ShiftBidRoundStatuses.Running) throw Fail(409, ShiftBidCodes.NotRunning);
				var step = new Step(round, await BiddersAsync(ctx.DepartmentId, round.Id), await LedgerAsync(ctx.DepartmentId, round.Id), Now, ctx.UserId);
				var bidder = step.Bidders.FirstOrDefault(b => Same(b.UserId, userId)) ?? throw Fail(404, ShiftBidCodes.NotFound);
				if (!bidder.IsOnTurn) throw Fail(409, ShiftBidCodes.NotYourTurn);
				Finish(step, bidder, onBehalf ? ShiftBidReasons.FinishedByManager : ShiftBidReasons.MemberFinished, ShiftBidPickKinds.Pass);
				await AdvanceAsync(step, active);
				await SaveStepAsync(step);
				if (onBehalf)
					await AuditAsync(actor, ctx.DepartmentId, AuditLogTypes.WorkforceBidPickOverridden, round.Id,
						new { round.Id, BidderId = bidder.Id, bidder.UserId, Action = "Finish", Reason = ShiftBidReasons.FinishedByManager.ToString() });
				After(after, ctx.Access, step);
				return BidderView(round, bidder, names, null);
			});
		}

		// ---------------------------------------------------------------- the worker pass (103)

		public async Task<ShiftBidSweepResult> SweepAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var result = new ShiftBidSweepResult();
			if (departmentId <= 0) return result;
			var (offered, access) = await OfferedAsync(departmentId);
			if (!offered || !access.Licensed) return result;
			var rounds = await _rows.ListAsync<WorkforceBidRound>(departmentId,
				new { Status = new[] { (int)ShiftBidRoundStatuses.Scheduled, (int)ShiftBidRoundStatuses.Running } }, 0, 1000) ?? new List<WorkforceBidRound>();
			if (rounds.Count == 0) return result;
			HashSet<string> active = null;

			foreach (var candidate in rounds.OrderBy(r => r.CreatedOn))
			{
				cancellationToken.ThrowIfCancellationRequested();
				// Only rounds with something due take the lock: one that opens, a turn that ran out, the deadline, a lane with nobody on turn.
				if (candidate.Status == (int)ShiftBidRoundStatuses.Scheduled ? !(candidate.OpensOn.HasValue && candidate.OpensOn.Value <= nowUtc)
				    : !IsDue(candidate, await BiddersAsync(departmentId, candidate.Id), nowUtc))
					continue;
				active ??= await ActiveMembersAsync(departmentId);
				try
				{
					var step = await WriteAsync(departmentId, async after =>
					{
						var round = await _rows.GetAsync<WorkforceBidRound>(departmentId, candidate.Id);
						if (round == null) return null;
						var s = new Step(round, await BiddersAsync(departmentId, round.Id), await LedgerAsync(departmentId, round.Id), nowUtc, SystemUserId);
						if (round.Status == (int)ShiftBidRoundStatuses.Scheduled)
						{
							if (!round.OpensOn.HasValue || round.OpensOn.Value > nowUtc) return s;
							round.Status = (int)ShiftBidRoundStatuses.Running;
							round.UpdatedOn = nowUtc;
							round.UpdatedBy = SystemUserId;
							s.Opened = true;
							s.RoundChanged = true;
						}
						else if (round.Status != (int)ShiftBidRoundStatuses.Running) return s;
						await AdvanceAsync(s, active);
						if (!s.HasChanges) return s;
						await SaveStepAsync(s);
						if (s.Opened)
							await AuditAsync(null, departmentId, AuditLogTypes.WorkforceBidRoundOpened, round.Id,
								new { round.Id, Status = ((ShiftBidRoundStatuses)round.Status).ToString(), Bidders = s.Bidders.Count, By = "Schedule" });
						if (s.Closed)
							await AuditAsync(null, departmentId, AuditLogTypes.WorkforceBidRoundClosed, round.Id,
								new { round.Id, Status = ((ShiftBidRoundStatuses)round.Status).ToString(), Reason = ((ShiftBidReasons)round.CloseReason).ToString(), Skipped = s.Skipped.Count });
						After(after, access, s);
						return s;
					}, cancellationToken);
					if (step == null) continue;
					if (step.Opened) result.RoundsOpened++;
					result.TurnsStarted += step.Started.Count;
					result.TimedOut += step.TimedOut.Count;
					if (step.Closed) result.RoundsClosed++;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
				catch (Exception ex)
				{
					// One round's failure never stops the department's others; the next pass tries again.
					Framework.Logging.LogException(ex, "Shift bids: a round could not be moved on by the sweep.");
				}
			}
			return result;
		}

		/// <summary>A running round has something for the sweep: a turn ran out, the deadline passed, a lane can start a turn, or everyone finished.</summary>
		private static bool IsDue(WorkforceBidRound round, IReadOnlyList<WorkforceBidder> bidders, DateTime nowUtc) =>
			round.Status == (int)ShiftBidRoundStatuses.Running
			&& ((round.ClosesOn.HasValue && round.ClosesOn.Value <= nowUtc) || bidders.Any(b => ShiftBidRules.IsOverdue(b, nowUtc))
			    || ShiftBidRules.TurnsToStart(bidders).Count > 0 || ShiftBidRules.IsFinished(bidders));
	}
}
