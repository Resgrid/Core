using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority (shifts plan §4.16): how many rounds are live (running or paused), how many of them are stalled
	/// (something the five-minute bid sweep, worker 103, should have moved long ago: see <see cref="StallGrace"/> and <see cref="PausedLimit"/>),
	/// and how many turns ran out in the last <see cref="TimedOutWindowDays"/> days (Skip ledger rows with reason TimedOut or MovedToEnd).
	/// Read department-wide from the Workforce Pro store, not through a member's access. Counts only; never a round name, member or user id.
	/// Bids not offered (Workforce.Pro or Workforce.Bids off) reads as no live rounds, so neither rule applies; a flag-store outage or a read
	/// past the row bound fails the source instead of reporting zeros.
	/// </summary>
	public sealed class ShiftBidsEvidenceSource(IWorkforceRowRepository rows, IFeatureToggleService flags) : IAdminAssistEvidenceSource
	{
		public const string Live = "bidRoundsLive";
		public const string Stalled = "bidRoundsStalled";
		public const string TimedOutRecent = "bidTurnsTimedOutRecent";

		/// <summary>How far past due a turn, a deadline or a lane with nobody on turn may sit before it counts as stalled (the sweep runs every five minutes).</summary>
		public static readonly TimeSpan StallGrace = TimeSpan.FromMinutes(30);

		/// <summary>A round paused for longer than this counts as stalled.</summary>
		public static readonly TimeSpan PausedLimit = TimeSpan.FromDays(3);

		/// <summary>The window of the timed-out turn count.</summary>
		public const int TimedOutWindowDays = 7;

		// The Workforce Pro store refuses a page larger than 5,000 rows; one more than the bound is read to detect an incomplete count.
		private const int MaxBound = 4999;

		public string SourceId => "ShiftBids";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { Live, Stalled, TimedOutRecent };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var live = 0;
			var stalled = 0;
			var timedOut = 0;
			if (await OfferedAsync(actor.DepartmentId))
			{
				ct.ThrowIfCancellationRequested();
				var departmentId = actor.DepartmentId;
				var bound = Math.Min(Math.Clamp(Config.AdminAssistConfig.MaxEvidenceRows, 1, 10000), MaxBound);
				var nowUtc = DateTime.SpecifyKind(now, DateTimeKind.Utc);
				var cutoff = nowUtc - StallGrace;

				var rounds = Bounded(await rows.ListAsync<WorkforceBidRound>(departmentId,
					new { Status = new[] { (int)ShiftBidRoundStatuses.Running, (int)ShiftBidRoundStatuses.Paused } }, 0, bound + 1, false, ct), departmentId, bound);
				live = rounds.Count;
				if (live > 0)
				{
					var running = rounds.Where(r => r.Status == (int)ShiftBidRoundStatuses.Running).ToList();
					var bidders = new List<WorkforceBidder>();
					if (running.Count > 0)
						bidders = Bounded(await rows.ListAsync<WorkforceBidder>(departmentId, new { RoundId = running.Select(r => r.Id).ToArray() }, 0, bound + 1, false, ct),
							departmentId, bound);
					ct.ThrowIfCancellationRequested();
					var byRound = bidders.GroupBy(b => b.RoundId ?? string.Empty, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

					foreach (var round in rounds)
					{
						if (round.Status == (int)ShiftBidRoundStatuses.Paused)
						{
							if ((round.PausedOn ?? round.UpdatedOn) < nowUtc - PausedLimit) stalled++;
							continue;
						}
						byRound.TryGetValue(round.Id ?? string.Empty, out var roundBidders);
						if (IsStalled(round, roundBidders ?? new List<WorkforceBidder>(), cutoff)) stalled++;
					}

					var windowStart = nowUtc.AddDays(-TimedOutWindowDays);
					var skips = Bounded(await rows.ListAsync<WorkforceBidPick>(departmentId, new
					{
						RoundId = rounds.Select(r => r.Id).ToArray(),
						Kind = (int)ShiftBidPickKinds.Skip,
						Reason = new[] { (int)ShiftBidReasons.TimedOut, (int)ShiftBidReasons.MovedToEnd }
					}, 0, bound + 1, true, ct), departmentId, int.MaxValue);
					// Newest first: a full page whose oldest row is still inside the window means the count would be cut short.
					if (skips.Count > bound && skips[bound].CreatedOn >= windowStart) throw new InvalidOperationException("Bid ledger bound exceeded.");
					timedOut = skips.Take(bound).Count(p => p.CreatedOn >= windowStart);
				}
			}

			ConfigurationEvidence Count(string id, int value) => new(id, EvidenceState.Known, SourceId, "shift-bids-v1", now, Number: value);
			return new[] { Count(Live, live), Count(Stalled, stalled), Count(TimedOutRecent, timedOut) };
		}

		/// <summary>
		/// A running round the sweep should have moved: a turn more than <see cref="StallGrace"/> past due, a deadline more than that past, or a lane
		/// with members still waiting and nobody on turn when nothing in that lane or the round changed within it.
		/// </summary>
		private static bool IsStalled(WorkforceBidRound round, List<WorkforceBidder> bidders, DateTime cutoff)
		{
			if (round.ClosesOn.HasValue && round.ClosesOn.Value < cutoff) return true;
			if (bidders.Any(b => b.IsOnTurn && b.TurnDueOn.HasValue && b.TurnDueOn.Value < cutoff)) return true;
			foreach (var lane in bidders.GroupBy(b => b.Lane ?? ShiftBidRules.AllLane, StringComparer.Ordinal))
			{
				if (lane.Any(b => b.IsOnTurn) || !lane.Any(b => b.IsWaiting)) continue;
				var lastChange = new[] { round.UpdatedOn, round.OpenedOn ?? DateTime.MinValue }
					.Concat(lane.Select(b => b.UpdatedOn)).Concat(lane.Select(b => b.FinishedOn ?? DateTime.MinValue)).Max();
				if (lastChange < cutoff) return true;
			}
			return false;
		}

		/// <summary>Bids are offered: Workforce.Pro and Workforce.Bids on. Fresh reads that throw on a flag-store failure, so an outage fails the
		/// source rather than reporting no live rounds (the bid service's own gate fails shut).</summary>
		private async Task<bool> OfferedAsync(int departmentId)
		{
			var pro = await flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforcePro, departmentId) ?? throw new InvalidOperationException("Workforce Pro flag unavailable.");
			if (!pro.IsEnabled) return false;
			var bids = await flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforceBids, departmentId) ?? throw new InvalidOperationException("Bids flag unavailable.");
			return bids.IsEnabled;
		}

		private static List<T> Bounded<T>(List<T> read, int departmentId, int bound) where T : WorkforceRow
		{
			if (read == null) throw new InvalidOperationException("Bids unavailable.");
			if (read.Count > bound) throw new InvalidOperationException("Bid evidence bound exceeded.");
			if (read.Any(r => r == null || r.DepartmentId != departmentId)) throw new InvalidOperationException("Invalid bid evidence scope.");
			return read;
		}
	}
}
