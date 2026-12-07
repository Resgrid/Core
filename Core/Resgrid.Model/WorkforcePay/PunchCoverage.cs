using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>Interval arithmetic for punches against rostered time (roster-plus-punches mode).</summary>
	public static class PunchCoverage
	{
		/// <summary>
		/// The parts of [<paramref name="start"/>, <paramref name="end"/>) that no interval of <paramref name="cover"/> reaches, oldest first.
		/// Every covering interval is subtracted (overlapping or touching ones merge), so a punch across a split roster (08:00–12:00 and
		/// 13:00–17:00, punched 08:00–17:00) leaves only the unrostered 12:00–13:00.
		/// </summary>
		public static List<(DateTime Start, DateTime End)> Uncovered(DateTime start, DateTime end, IEnumerable<(DateTime Start, DateTime End)> cover)
		{
			var gaps = new List<(DateTime Start, DateTime End)>();
			if (end <= start) return gaps;
			var cursor = start;
			foreach (var (coverStart, coverEnd) in (cover ?? Enumerable.Empty<(DateTime Start, DateTime End)>())
				.Where(c => c.End > c.Start && c.End > start && c.Start < end).OrderBy(c => c.Start))
			{
				if (coverStart > cursor) gaps.Add((cursor, coverStart < end ? coverStart : end));
				if (coverEnd > cursor) cursor = coverEnd;
				if (cursor >= end) break;
			}
			if (cursor < end) gaps.Add((cursor, end));
			return gaps;
		}
	}
}
