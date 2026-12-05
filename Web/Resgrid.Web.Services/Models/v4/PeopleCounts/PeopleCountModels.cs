using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.PeopleCounts
{
	/// <summary>Counts to store: at most 1000. Only these fields are read; anything else in the body is ignored and never stored.</summary>
	public class SubmitPeopleCountsInput
	{
		public List<PeopleCountReadingInput> Counts { get; set; }
	}

	/// <summary>
	/// One count for one area. Occupancy = people in the area at <see cref="Time"/>. Entries / Exits = people who came in / went out during
	/// the <see cref="Minutes"/> starting at <see cref="Time"/> (1, 5, 10, 15, 20, 30 or 60, starting on a multiple of that past the hour).
	/// </summary>
	public class PeopleCountReadingInput
	{
		/// <summary>The area's code (People Counts → Areas).</summary>
		public string Area { get; set; }

		/// <summary>ISO 8601 with Z or an offset; stored to the minute in UTC.</summary>
		public DateTimeOffset? Time { get; set; }

		public int? Occupancy { get; set; }

		public int? Entries { get; set; }

		public int? Exits { get; set; }

		public int? Minutes { get; set; }
	}

	public class SubmitPeopleCountsResult : StandardApiResponseV4Base
	{
		public SubmitPeopleCountsResultData Data { get; set; }
	}

	public class SubmitPeopleCountsResultData
	{
		/// <summary>Counts stored. A count for an area and minute already stored replaces part of it: an occupancy count replaces the occupancy; an entries/exits count replaces entries, exits and minutes together, so one that leaves out entries or exits clears the stored value. Two counts for the same area and minute in one request are both counted here, the later one applied over the earlier the same way. A count for an area deleted while the request ran is rejected (unknown area), not counted.</summary>
		public int Accepted { get; set; }

		public List<PeopleCountRejectionResultData> Rejected { get; set; } = new List<PeopleCountRejectionResultData>();
	}

	public class PeopleCountRejectionResultData
	{
		/// <summary>The count's position in the request (0-based).</summary>
		public int Index { get; set; }

		public string Area { get; set; }

		/// <summary>unknown-area, inactive-area, no-time, too-old, in-future, no-count, out-of-range, bad-interval or misaligned-interval.</summary>
		public string Code { get; set; }

		public string Message { get; set; }
	}

	public class GetCurrentPeopleCountsResult : StandardApiResponseV4Base
	{
		public List<CurrentPeopleCountResultData> Data { get; set; } = new List<CurrentPeopleCountResultData>();
	}

	/// <summary>An active area with its newest occupancy count and today's (department time) totals.</summary>
	public class CurrentPeopleCountResultData
	{
		public string Code { get; set; }

		public string Name { get; set; }

		/// <summary>The area's station or venue group id (empty when none).</summary>
		public string StationId { get; set; }

		public string StationName { get; set; }

		public int? Occupancy { get; set; }

		/// <summary>When the newest occupancy count was taken (UTC).</summary>
		public DateTime? CountedOn { get; set; }

		/// <summary>The newest occupancy count is older than 30 minutes.</summary>
		public bool Stale { get; set; }

		public int? Capacity { get; set; }

		public decimal? PercentOfCapacity { get; set; }

		/// <summary>Normal, NearlyFull or Full; empty without a capacity or a fresh count.</summary>
		public string Level { get; set; }

		public int? EntriesToday { get; set; }

		public int? ExitsToday { get; set; }

		public int? PeakToday { get; set; }
	}
}
