using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Localization.Areas.User.ContentNotices;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.ShiftBids;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Services
{
	/// <summary>
	/// The round engine inside a transaction: timeouts, the deadline, starting turns (skipping members who left), closing, and what runs after the
	/// commit (F11 workflow events and the "your turn" notices, push code prefix "BT:").
	/// </summary>
	public sealed partial class ShiftBidService
	{
		/// <summary>Push event code prefix of bid notices (the apps open the round's "my turn" page).</summary>
		public const string EventCodePrefix = "BT:";

		/// <summary>One command's work on a round: the rows it read, what it changed and what to announce once it commits.</summary>
		private sealed class Step
		{
			private int _sequence;

			public Step(WorkforceBidRound round, List<WorkforceBidder> bidders, List<WorkforceBidPick> ledger, DateTime nowUtc, string actorUserId)
			{
				Round = round;
				Bidders = bidders ?? new List<WorkforceBidder>();
				Ledger = ledger ?? new List<WorkforceBidPick>();
				Now = nowUtc;
				ActorUserId = actorUserId;
				_sequence = Ledger.Count == 0 ? 0 : Ledger.Max(p => p.Sequence);
			}

			public WorkforceBidRound Round { get; }
			public List<WorkforceBidder> Bidders { get; }
			public List<WorkforceBidPick> Ledger { get; }
			public DateTime Now { get; }
			public string ActorUserId { get; }
			public HashSet<WorkforceBidder> Changed { get; } = new HashSet<WorkforceBidder>();
			public List<WorkforceBidPick> NewRows { get; } = new List<WorkforceBidPick>();
			public List<WorkforceBidder> Started { get; } = new List<WorkforceBidder>();
			public List<(WorkforceBidder Bidder, ShiftBidReasons Reason)> TimedOut { get; } = new List<(WorkforceBidder, ShiftBidReasons)>();
			public List<WorkforceBidder> Skipped { get; } = new List<WorkforceBidder>();
			public bool Opened { get; set; }
			public bool Closed { get; set; }
			public bool RoundChanged { get; set; }
			public bool HasChanges => RoundChanged || Opened || Closed || Changed.Count > 0 || NewRows.Count > 0;

			/// <summary>Appends a ledger row with the round's next sequence number.</summary>
			public WorkforceBidPick Add(WorkforceBidPick row)
			{
				row.Id ??= NewId();
				row.DepartmentId = Round.DepartmentId;
				row.RoundId = Round.Id;
				row.Sequence = ++_sequence;
				row.CreatedOn = Now;
				row.CreatedBy = ActorUserId ?? SystemUserId;
				Ledger.Add(row);
				NewRows.Add(row);
				return row;
			}

			public int LaneLast(string lane) => Bidders.Where(b => string.Equals(b.Lane, lane, StringComparison.Ordinal)).Select(b => b.Position).DefaultIfEmpty(0).Max();
		}

		private async Task<HashSet<string>> ActiveMembersAsync(int departmentId) =>
			new HashSet<string>((await _departments.GetAllMembersForDepartmentAsync(departmentId) ?? new List<DepartmentMember>())
				.Where(m => m != null && !string.IsNullOrWhiteSpace(m.UserId) && DepartmentMemberStateHelper.IsActiveMember(m, departmentId)).Select(m => m.UserId),
				StringComparer.OrdinalIgnoreCase);

		/// <summary>Passes a bidder over with a recorded reason (fairness: every skip has a ledger row saying why).</summary>
		private static void Skip(Step step, WorkforceBidder bidder, ShiftBidReasons reason)
		{
			step.Add(new WorkforceBidPick { BidderId = bidder.Id, UserId = bidder.UserId, Kind = (int)ShiftBidPickKinds.Skip, Reason = (int)reason, ActorUserId = step.ActorUserId });
			bidder.State = (int)ShiftBidderStates.Skipped;
			bidder.LastReason = (int)reason;
			bidder.FinishedOn = step.Now;
			bidder.TurnDueOn = null;
			bidder.UpdatedOn = step.Now;
			step.Changed.Add(bidder);
			step.Skipped.Add(bidder);
		}

		/// <summary>
		/// Moves a running round on: turns that ran out time out (skipped, or moved to the end of the lane once), the deadline closes it, each lane
		/// with nobody on turn starts its next bidder (one who is no longer an active member is skipped with NotAMember), and a round whose bidders
		/// have all finished closes. <paramref name="active"/> null skips the membership check.
		/// </summary>
		private async Task AdvanceAsync(Step step, HashSet<string> active)
		{
			var round = step.Round;
			if (round.Status != (int)ShiftBidRoundStatuses.Running)
				return;
			var now = step.Now;

			foreach (var bidder in step.Bidders.Where(b => ShiftBidRules.IsOverdue(b, now)).OrderBy(b => b.Lane, StringComparer.Ordinal).ThenBy(b => b.Position).ToList())
			{
				var (state, reason, position) = ShiftBidRules.OnTimeout(bidder, (ShiftBidTimeoutBehaviors)round.TimeoutBehavior, step.LaneLast(bidder.Lane));
				// The turn that passed is a ledger row either way: Skip with TimedOut, or with MovedToEnd when the bidder goes again later.
				step.Add(new WorkforceBidPick { BidderId = bidder.Id, UserId = bidder.UserId, Kind = (int)ShiftBidPickKinds.Skip, Reason = (int)reason, ActorUserId = step.ActorUserId });
				bidder.State = (int)state;
				bidder.LastReason = (int)reason;
				bidder.Position = position;
				bidder.TurnDueOn = null;
				bidder.UpdatedOn = now;
				if (reason == ShiftBidReasons.MovedToEnd)
					bidder.MovedToEnd = true;
				else
				{
					bidder.FinishedOn = now;
					step.Skipped.Add(bidder);
				}
				step.Changed.Add(bidder);
				step.TimedOut.Add((bidder, reason));
			}

			if (round.ClosesOn.HasValue && round.ClosesOn.Value <= now)
			{
				await CloseAsync(step, ShiftBidReasons.RoundClosed, false);
				return;
			}

			bool again;
			do
			{
				again = false;
				foreach (var next in ShiftBidRules.TurnsToStart(step.Bidders))
				{
					if (active != null && !active.Contains(next.UserId))
					{
						Skip(step, next, ShiftBidReasons.NotAMember);
						again = true;
						continue;
					}
					next.State = (int)ShiftBidderStates.OnTurn;
					next.TurnStartedOn = now;
					next.TurnDueOn = ShiftBidRules.DueOn(now, round.TurnMinutes, round.ClosesOn);
					next.TurnsTaken++;
					next.UpdatedOn = now;
					step.Changed.Add(next);
					step.Started.Add(next);
				}
			} while (again);

			if (ShiftBidRules.IsFinished(step.Bidders))
				await CloseAsync(step, ShiftBidReasons.PicksUsed, false);
		}

		/// <summary>Closes or cancels the round: every bidder still waiting or on turn is skipped with the reason.</summary>
		private async Task CloseAsync(Step step, ShiftBidReasons reason, bool cancel)
		{
			var round = step.Round;
			foreach (var bidder in step.Bidders.Where(b => !b.IsFinished).ToList())
				Skip(step, bidder, cancel ? ShiftBidReasons.RoundCancelled : ShiftBidReasons.RoundClosed);
			round.Status = (int)(cancel ? ShiftBidRoundStatuses.Cancelled : ShiftBidRoundStatuses.Closed);
			round.ClosedOn = step.Now;
			round.ClosedBy = step.ActorUserId;
			round.CloseReason = (int)(cancel ? ShiftBidReasons.RoundCancelled : reason);
			round.PausedOn = null;
			round.UpdatedOn = step.Now;
			round.UpdatedBy = step.ActorUserId ?? SystemUserId;
			step.RoundChanged = true;
			step.Closed = true;
			if (!cancel && round.Kind == (int)ShiftBidRoundKinds.Position)
				await EndEarlierHoldsAsync(step);
		}

		/// <summary>
		/// A position round that closes re-awards its seats: holds from earlier rounds on the same shifts end the day before the apply date for the
		/// seats this round offered and for the members who won a seat in it (a hold starting on or after that day is removed).
		/// </summary>
		private async Task EndEarlierHoldsAsync(Step step)
		{
			var round = step.Round;
			if (!round.ApplyFrom.HasValue) return;
			var applyFrom = round.ApplyFrom.Value.Date;
			var won = ShiftBidRules.LivePicks(step.Ledger).Where(p => p.AppliedKind == (int)ShiftBidApplyKinds.PositionHolder).ToList();
			var options = await OptionsAsync(round.DepartmentId, round.Id);
			var seats = options.Where(o => o.ShiftPositionId.HasValue).Select(o => o.ShiftPositionId.Value).ToHashSet();
			var shiftIds = options.Where(o => o.ShiftId.HasValue).Select(o => o.ShiftId.Value).Distinct().ToArray();
			if (shiftIds.Length == 0) return;
			var thisRound = won.Select(p => p.AppliedRef).Where(r => r != null).ToHashSet(StringComparer.Ordinal);
			var winners = won.Select(p => (p.ShiftId ?? 0, (p.UserId ?? string.Empty).ToUpperInvariant())).ToHashSet();
			foreach (var hold in await _rows.ListAsync<WorkforcePositionHolder>(round.DepartmentId, new { ShiftId = shiftIds }, 0, 10000) ?? new List<WorkforcePositionHolder>())
			{
				if (thisRound.Contains(hold.Id) || (hold.EffectiveTo.HasValue && hold.EffectiveTo.Value.Date < applyFrom)) continue;
				if (!seats.Contains(hold.ShiftPositionId) && !winners.Contains((hold.ShiftId, (hold.UserId ?? string.Empty).ToUpperInvariant()))) continue;
				if (hold.EffectiveFrom.Date >= applyFrom)
					await _rows.DeleteAsync<WorkforcePositionHolder>(round.DepartmentId, hold.Id);
				else
				{
					hold.EffectiveTo = applyFrom.AddDays(-1);
					hold.UpdatedOn = step.Now;
					hold.UpdatedBy = step.ActorUserId ?? SystemUserId;
					await UpdateAsync(hold);
				}
			}
		}

		/// <summary>Writes the step: new ledger rows, changed bidders (revision checked) and the round.</summary>
		private async Task SaveStepAsync(Step step)
		{
			foreach (var row in step.NewRows)
				await _rows.InsertAsync(row);
			foreach (var bidder in step.Changed)
				await UpdateAsync(bidder);
			if (step.RoundChanged || step.Opened || step.Closed)
				await UpdateAsync(step.Round);
		}

		/// <summary>What runs once the step commits: F11 events (licensed only) and, when the round notifies, the turn and timeout notices.</summary>
		private void After(List<Func<Task>> after, WorkforceProAccess access, Step step)
		{
			var round = step.Round;
			var events = new List<ShiftBidWorkflowEvent>();
			if (step.Opened)
			{
				var e = Workflow(round, ShiftBidWorkflowChanges.RoundOpened, step.ActorUserId);
				e.Bidders = step.Bidders.Count;
				events.Add(e);
			}
			foreach (var row in step.NewRows)
			{
				var bidder = step.Bidders.FirstOrDefault(b => b.Id == row.BidderId);
				var e = Workflow(round, ShiftBidWorkflowChanges.Picked, step.ActorUserId);
				e.MemberUserId = row.UserId;
				e.PickKind = ((ShiftBidPickKinds)row.Kind).ToString();
				e.PickReason = ((ShiftBidReasons)row.Reason).ToString();
				e.StartDate = row.StartDate;
				e.EndDate = row.EndDate;
				e.PicksMade = bidder?.PicksMade ?? 0;
				e.PicksRemaining = bidder == null ? 0 : ShiftBidRules.PicksRemaining(round, bidder);
				events.Add(e);
			}
			foreach (var bidder in step.Started)
			{
				var e = Workflow(round, ShiftBidWorkflowChanges.TurnStarted, step.ActorUserId);
				e.MemberUserId = bidder.UserId;
				e.TurnDueOn = bidder.TurnDueOn;
				e.PicksMade = bidder.PicksMade;
				e.PicksRemaining = ShiftBidRules.PicksRemaining(round, bidder);
				events.Add(e);
			}
			if (step.Closed)
			{
				var e = Workflow(round, ShiftBidWorkflowChanges.RoundClosed, step.ActorUserId);
				e.Status = ((ShiftBidRoundStatuses)round.Status).ToString();
				e.Bidders = step.Bidders.Count;
				e.Finished = step.Bidders.Count(b => b.IsFinished);
				events.Add(e);
			}
			if (events.Count > 0)
				after.Add(() =>
				{
					foreach (var e in events)
						Publish(access, e);
					return Task.CompletedTask;
				});

			if (!round.Notify || access?.Licensed != true) return;
			var started = step.Started.Select(b => (b.UserId, b.TurnDueOn)).ToList();
			var timedOut = step.TimedOut.Select(t => (t.Bidder.UserId, t.Reason)).ToList();
			// When the round opens, every bidder whose turn is not starting now hears that it opened and where they are in their order.
			var opened = step.Opened
				? step.Bidders.Where(b => b.IsWaiting && !step.Started.Contains(b)).Select(b => b.UserId).ToList()
				: new List<string>();
			if (started.Count > 0 || timedOut.Count > 0 || opened.Count > 0)
				after.Add(() => NotifyAsync(round, started, timedOut, opened));
		}

		private static string Link(string roundId) =>
			(Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/') + "/User/ShiftBids/Turn?id=" + Uri.EscapeDataString(roundId ?? string.Empty);

		/// <summary>"Your turn" (with when it ends) to each member whose turn started; "your turn ran out" to each who timed out. Failures are logged.</summary>
		private async Task NotifyAsync(WorkforceBidRound round, IReadOnlyList<(string UserId, DateTime? DueOn)> started, IReadOnlyList<(string UserId, ShiftBidReasons Reason)> timedOut,
			IReadOnlyList<string> opened)
		{
			var code = EventCodePrefix + round.Id;
			if (opened.Count > 0)
			{
				try
				{
					// One notice for everyone waiting (their place is on the turn page).
					await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, round.DepartmentId, opened, (culture, department) =>
							new ContentNoticeDelivery.Notice(ContentNoticeText.Get("ShiftBids.Opened.Title", culture),
								ContentNoticeText.Format("ShiftBids.Opened.Message", culture, round.Name, Link(round.Id))),
						code, "Shift bid notification", CancellationToken.None);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					Framework.Logging.LogException(ex, "Shift bids: an opening notice could not be sent.");
				}
			}
			foreach (var (userId, dueOn) in started)
			{
				try
				{
					await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, round.DepartmentId, new[] { userId }, (culture, department) =>
							new ContentNoticeDelivery.Notice(ContentNoticeText.Get("ShiftBids.Turn.Title", culture),
								ContentNoticeText.Format("ShiftBids.Turn.Message", culture, round.Name, DueText(dueOn, department, culture), Link(round.Id))),
						code, "Shift bid notification", CancellationToken.None);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					Framework.Logging.LogException(ex, "Shift bids: a turn notice could not be sent.");
				}
			}
			foreach (var (userId, reason) in timedOut)
			{
				try
				{
					var key = reason == ShiftBidReasons.MovedToEnd ? "ShiftBids.MovedToEnd.Message" : "ShiftBids.TimedOut.Message";
					await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, round.DepartmentId, new[] { userId }, (culture, department) =>
							new ContentNoticeDelivery.Notice(ContentNoticeText.Get("ShiftBids.Turn.Title", culture), ContentNoticeText.Format(key, culture, round.Name, Link(round.Id))),
						code, "Shift bid notification", CancellationToken.None);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					Framework.Logging.LogException(ex, "Shift bids: a timeout notice could not be sent.");
				}
			}
		}

		/// <summary>When a turn ends, in the department's time and the reader's culture ("g").</summary>
		private static string DueText(DateTime? dueOnUtc, Department department, CultureInfo culture)
		{
			if (!dueOnUtc.HasValue) return string.Empty;
			var value = DateTime.SpecifyKind(dueOnUtc.Value, DateTimeKind.Utc);
			var local = department == null ? value : value.TimeConverter(department);
			return local.ToString("g", culture ?? ContentNoticeText.English);
		}

		// ---------------------------------------------------------------- undo (a voided pick)

		/// <summary>Undoes what a pick applied, in the void's transaction; a refusal stops the void (409).</summary>
		private async Task UndoAsync(Ctx ctx, WorkforceBidRound round, WorkforceBidPick pick)
		{
			switch ((ShiftBidApplyKinds)pick.AppliedKind)
			{
				case ShiftBidApplyKinds.TimeOff:
					if (!await _timeOff.Value.RevokeBidAsync(ctx.DepartmentId, WorkforceBidPick.ApplyKey(pick.Id), ctx.UserId))
						throw Fail(409, ShiftBidCodes.CannotVoid);
					break;
				case ShiftBidApplyKinds.StandingRoster:
					var today = LocalToday(ctx.Department, Now);
					var from = round.ApplyFrom.HasValue && round.ApplyFrom.Value.Date > today ? round.ApplyFrom.Value.Date : today;
					if (pick.ShiftId.HasValue && pick.PreviousShiftId == pick.ShiftId)
					{
						// The pick moved the member between groups of one shift: move them back.
						await RosterAsync(pick.ShiftId.Value, from, RosterChange.Move(pick.UserId, null, pick.PreviousGroupId), ctx.UserId);
						break;
					}
					if (pick.ShiftId.HasValue)
						await RosterAsync(pick.ShiftId.Value, from, RosterChange.Remove(pick.UserId, null), ctx.UserId);
					if (pick.PreviousShiftId.HasValue)
						await RosterAsync(pick.PreviousShiftId.Value, from, RosterChange.Add(pick.UserId, pick.PreviousGroupId), ctx.UserId);
					break;
				case ShiftBidApplyKinds.PositionHolder:
					if (!string.IsNullOrWhiteSpace(pick.AppliedRef))
						await _rows.DeleteAsync<WorkforcePositionHolder>(ctx.DepartmentId, pick.AppliedRef);
					break;
				case ShiftBidApplyKinds.ReliefGroup:
					if (pick.ReliefRuleId.HasValue)
					{
						var outcome = await _rotations.Value.SetReliefGroupAsync(ctx.DepartmentId, pick.ReliefRuleId.Value, pick.UserId, pick.PreviousReliefGroup, ctx.UserId);
						if (outcome == null || !outcome.Succeeded) throw Fail(409, ShiftBidCodes.ReliefRefused);
					}
					break;
			}
		}

		/// <summary>One standing roster change from <paramref name="fromLocalDay"/> (joins the transaction); a refusal is 409 RosterRefused.</summary>
		private async Task RosterAsync(int shiftId, DateTime fromLocalDay, RosterChange change, string actorUserId)
		{
			var result = await _shifts.Value.ChangeStandingRosterAsync(shiftId, fromLocalDay, new List<RosterChange> { change }, actorUserId);
			if (result == null || !result.Success) throw Fail(409, ShiftBidCodes.RosterRefused);
		}

		private async Task ReapplyReliefSafeAsync(int departmentId, int reliefRuleId, string actorUserId)
		{
			try { await _rotations.Value.ReapplyReliefAsync(departmentId, reliefRuleId, actorUserId); }
			catch (Exception ex) { Framework.Logging.LogException(ex, "Shift bids: the relief days ahead could not be rewritten; the rotation sweep will."); }
		}
	}
}
