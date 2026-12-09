using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.ShiftBids
{
	/// <summary>
	/// What a shift pick did to the member's standing roster (<see cref="WorkforceBidPick.RosterUndo"/>, JSON): for each shift the pick changed,
	/// the member's rows from the pick's effective day on, before and after it. A shift the pick left as it was (the member already held the
	/// shift and group they picked) is not listed, so a void never takes away an assignment the pick did not add. A void restores the before rows
	/// from its own day on, with their end dates, and only while the after rows still stand (a later roster edit wins and the void is refused).
	/// </summary>
	public sealed class ShiftBidRosterUndo
	{
		/// <summary>The pick's effective day (department-local).</summary>
		public DateTime FromLocalDay { get; set; }

		/// <summary>The shifts the pick changed.</summary>
		public List<int> Shifts { get; set; } = new List<int>();

		/// <summary>The member's rows on those shifts from <see cref="FromLocalDay"/> on, before the pick.</summary>
		public List<ShiftBidRosterRow> Before { get; set; } = new List<ShiftBidRosterRow>();

		/// <summary>The same rows after the pick.</summary>
		public List<ShiftBidRosterRow> After { get; set; } = new List<ShiftBidRosterRow>();

		/// <summary>
		/// The member's assignment on <paramref name="shiftId"/> from <paramref name="fromLocalDay"/> on, as comparable segments: rows ending
		/// before the day dropped, starts clipped to the day, and back-to-back or overlapping rows of one group joined; ordered by start, then group.
		/// </summary>
		public static List<ShiftBidRosterRow> Segments(IEnumerable<ShiftBidRosterRow> rows, int shiftId, DateTime fromLocalDay)
		{
			var day = fromLocalDay.Date;
			var result = new List<ShiftBidRosterRow>();
			foreach (var group in (rows ?? Enumerable.Empty<ShiftBidRosterRow>())
				         .Where(r => r != null && r.ShiftId == shiftId && (!r.EffectiveTo.HasValue || r.EffectiveTo.Value.Date >= day))
				         .Select(r => new ShiftBidRosterRow
				         {
					         ShiftId = shiftId, GroupId = r.GroupId, EffectiveFrom = !r.EffectiveFrom.HasValue || r.EffectiveFrom.Value.Date < day ? day : r.EffectiveFrom.Value.Date,
					         EffectiveTo = r.EffectiveTo?.Date
				         })
				         .Where(r => !r.EffectiveTo.HasValue || r.EffectiveTo.Value >= r.EffectiveFrom.Value)
				         .GroupBy(r => r.GroupId))
			{
				ShiftBidRosterRow open = null;
				foreach (var row in group.OrderBy(r => r.EffectiveFrom))
				{
					if (open != null && (!open.EffectiveTo.HasValue || row.EffectiveFrom.Value <= open.EffectiveTo.Value.AddDays(1)))
					{
						if (open.EffectiveTo.HasValue && (!row.EffectiveTo.HasValue || row.EffectiveTo.Value > open.EffectiveTo.Value))
							open.EffectiveTo = row.EffectiveTo;
						continue;
					}
					open = row;
					result.Add(open);
				}
			}
			return result.OrderBy(r => r.EffectiveFrom).ThenBy(r => r.GroupId ?? 0).ToList();
		}

		/// <summary>The two lists hold the same segments (see <see cref="Segments"/>).</summary>
		public static bool SameSegments(IReadOnlyList<ShiftBidRosterRow> a, IReadOnlyList<ShiftBidRosterRow> b) =>
			(a?.Count ?? 0) == (b?.Count ?? 0) && (a == null || a.Zip(b, (x, y) => x.GroupId == y.GroupId && x.EffectiveFrom == y.EffectiveFrom && x.EffectiveTo == y.EffectiveTo).All(s => s));
	}

	/// <summary>One standing roster row of the member (a <see cref="ShiftPerson"/>'s shift, group and effective dates).</summary>
	public sealed class ShiftBidRosterRow
	{
		public int ShiftId { get; set; }
		public int? GroupId { get; set; }

		/// <summary>The first local day (null: since the row began).</summary>
		public DateTime? EffectiveFrom { get; set; }

		/// <summary>The last local day (null: open-ended).</summary>
		public DateTime? EffectiveTo { get; set; }

		public static ShiftBidRosterRow Of(ShiftPerson person) => new ShiftBidRosterRow
		{
			ShiftId = person.ShiftId, GroupId = person.GroupId, EffectiveFrom = person.EffectiveFrom?.Date, EffectiveTo = person.EffectiveTo?.Date
		};
	}
}
