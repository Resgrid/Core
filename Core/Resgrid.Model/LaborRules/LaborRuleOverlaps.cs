using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Model.LaborRules
{
	/// <summary>
	/// The built-in overlap check (<see cref="LaborRuleBuiltInKinds.OverlappingShift"/>): a sign-up, assignment or trade that puts a member on a
	/// shift day while they are already on another one at the same time. It runs with or without a rule set, as a warning: some departments
	/// staff a standby day on top of a tour on purpose, so it never refuses.
	/// </summary>
	public static class LaborRuleOverlaps
	{
		/// <summary>
		/// One finding per other shift day (or static crew day) of the member's <paramref name="work"/> that overlaps the proposed window: the
		/// overlapping hours (rounded to the quarter hour, at least a quarter), the overlap window and the other shift's name. The caller
		/// passes only the member's work, without the proposal's own day and the day a trade gives up.
		/// </summary>
		public static List<LaborRuleFinding> Find(IEnumerable<RosterSegment> work, DateTime startUtc, DateTime endUtc)
		{
			var findings = new List<LaborRuleFinding>();
			if (work == null || endUtc <= startUtc)
				return findings;

			var overlapping = work
				.Where(s => s != null && !s.OnLeave && s.EndsOnUtc > s.StartsOnUtc && s.StartsOnUtc < endUtc && s.EndsOnUtc > startUtc)
				.GroupBy(DayKey, StringComparer.Ordinal);

			foreach (var day in overlapping)
			{
				// The day's segments clipped to the proposal and merged, so split positions on one day are counted once.
				var pieces = day.Select(s => (Start: s.StartsOnUtc > startUtc ? s.StartsOnUtc : startUtc, End: s.EndsOnUtc < endUtc ? s.EndsOnUtc : endUtc))
					.OrderBy(p => p.Start).ToList();
				var total = TimeSpan.Zero;
				var currentStart = pieces[0].Start;
				var currentEnd = pieces[0].End;
				foreach (var piece in pieces.Skip(1))
				{
					if (piece.Start <= currentEnd)
					{
						if (piece.End > currentEnd)
							currentEnd = piece.End;
						continue;
					}
					total += currentEnd - currentStart;
					currentStart = piece.Start;
					currentEnd = piece.End;
				}
				total += currentEnd - currentStart;

				var first = day.OrderBy(s => s.StartsOnUtc).First();
				findings.Add(new LaborRuleFinding
				{
					Kind = LaborRuleBuiltInKinds.OverlappingShift,
					Severity = (int)LaborRuleSeverities.Warn,
					Measured = Math.Max(0.25m, Math.Round((decimal)total.TotalHours * 4m, MidpointRounding.AwayFromZero) / 4m),
					Limit = 0m,
					WindowStartUtc = pieces.Min(p => p.Start),
					WindowEndUtc = pieces.Max(p => p.End),
					Detail = string.IsNullOrWhiteSpace(first.ShiftName) ? null : first.ShiftName.Trim()
				});
			}

			return findings.OrderBy(f => f.WindowStartUtc).ToList();
		}

		/// <summary>A shift day, a static crew day, or (neither known) the segment itself.</summary>
		private static string DayKey(RosterSegment s) =>
			s.ShiftDayId.HasValue ? "s:" + s.ShiftDayId.Value
			: !string.IsNullOrWhiteSpace(s.WorkshiftDayId) ? "w:" + s.WorkshiftDayId
			: "x:" + s.ShiftName + "|" + s.StartsOnUtc.Ticks + "|" + s.EndsOnUtc.Ticks;
	}
}
