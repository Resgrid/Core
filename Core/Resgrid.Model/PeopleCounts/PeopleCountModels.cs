using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace Resgrid.Model.PeopleCounts
{
	/// <summary>
	/// A place whose people are counted (M0437): a beach zone, a convention hall, an arena entrance, a festival field. Counts arrive from
	/// sensors or camera systems through the v4 API (department API key scope peoplecounts.write) or as head counts entered by staff.
	/// Counts only: Resgrid never receives images, video or anything that identifies a person or a person's device.
	/// </summary>
	public class PeopleCountArea : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int PeopleCountAreaId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>The station or venue group (DepartmentGroups) the area belongs to; null = none.</summary>
		public int? DepartmentGroupId { get; set; }

		[MaxLength(PeopleCountFormat.NameMaxLength)]
		public string Name { get; set; }

		/// <summary>The department's own code for the area, which counting systems send (lower case, unique in the department).</summary>
		[MaxLength(PeopleCountFormat.CodeMaxLength)]
		public string Code { get; set; }

		/// <summary>Most people the area may hold (its occupancy limit); null = no limit set, so no capacity levels.</summary>
		public int? Capacity { get; set; }

		/// <summary>Percent of <see cref="Capacity"/> at which the area is "nearly full" (50-100).</summary>
		public int WarningPercent { get; set; }

		public int SortOrder { get; set; }

		/// <summary>An inactive area refuses counts and is left off the live page; its history stays in reports.</summary>
		public bool IsActive { get; set; }

		/// <summary>The area's capacity level (<see cref="PeopleCountLevels"/>) after the newest occupancy count, kept for crossing alerts.</summary>
		public int AlertLevel { get; set; }

		public DateTime? AlertLevelChangedOn { get; set; }

		/// <summary>UTC time of the newest count of any kind.</summary>
		public DateTime? LastReadingOn { get; set; }

		/// <summary>The newest occupancy count and its UTC time.</summary>
		public int? LastOccupancy { get; set; }

		public DateTime? LastOccupancyOn { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return PeopleCountAreaId; }
			set { PeopleCountAreaId = (int)value; }
		}

		[NotMapped]
		public string TableName => "PeopleCountAreas";

		[NotMapped]
		public string IdName => "PeopleCountAreaId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// One count as received (PeopleCountReadings, key area + minute). Occupancy = people in the area at <see cref="ObservedOn"/>;
	/// Entries / Exits = people who came in / went out during the <see cref="IntervalMinutes"/> starting at <see cref="ObservedOn"/>.
	/// Kept <see cref="PeopleCountFormat.ReadingRetentionDays"/> days; the hourly rows (<see cref="PeopleCountHour"/>) stay.
	/// </summary>
	public class PeopleCountReading
	{
		public int PeopleCountAreaId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>UTC, whole minute.</summary>
		public DateTime ObservedOn { get; set; }

		public int? Occupancy { get; set; }

		public int? Entries { get; set; }

		public int? Exits { get; set; }

		/// <summary>Length of the entries/exits interval (0 when the count has none).</summary>
		public int IntervalMinutes { get; set; }

		/// <summary><see cref="PeopleCountSources"/>.</summary>
		public int Source { get; set; }

		public DateTime ReceivedOn { get; set; }

		/// <summary>The member who entered a head count by hand; null for counts from a counting system.</summary>
		public string EnteredByUserId { get; set; }
	}

	/// <summary>An area's counts for one UTC hour (PeopleCountHours, key area + hour), recomputed from its readings whenever one arrives.</summary>
	public class PeopleCountHour
	{
		public int PeopleCountAreaId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>UTC, whole hour.</summary>
		public DateTime HourStart { get; set; }

		/// <summary>Occupancy counts in the hour.</summary>
		public int Samples { get; set; }

		public int? OccupancyPeak { get; set; }

		public decimal? OccupancyAverage { get; set; }

		/// <summary>Null when the hour has no entries/exits counts.</summary>
		public int? Entries { get; set; }

		public int? Exits { get; set; }

		public DateTime UpdatedOn { get; set; }
	}

	public enum PeopleCountSources
	{
		Api = 1,
		Manual = 2
	}

	/// <summary>An area's occupancy against its capacity. Stored on <see cref="PeopleCountArea.AlertLevel"/>; never renumber.</summary>
	public enum PeopleCountLevels
	{
		Normal = 0,
		NearlyFull = 1,
		Full = 2
	}

	/// <summary>Limits of the people count data. Part of the public API contract (docs: People Counts and the v4 API page).</summary>
	public static class PeopleCountFormat
	{
		public const int NameMaxLength = 100;
		public const int CodeMaxLength = 50;
		public const int MaxAreasPerDepartment = 500;
		public const int MaxCount = 1_000_000;
		public const int MinWarningPercent = 50;
		public const int MaxWarningPercent = 100;
		public const int DefaultWarningPercent = 85;

		/// <summary>Most counts in one request.</summary>
		public const int MaxReadingsPerRequest = 1000;

		/// <summary>Counts may be sent up to this many days late (a counting system catching up after an outage).</summary>
		public const int MaxAgeDays = 30;

		/// <summary>How far ahead of the server clock a count may be stamped (clock drift).</summary>
		public const int MaxFutureMinutes = 5;

		/// <summary>Readings are kept this long; the hourly rows built from them are kept with the department.</summary>
		public const int ReadingRetentionDays = 35;

		/// <summary>An occupancy count older than this is shown as out of date and no longer drives the capacity level.</summary>
		public const int FreshMinutes = 30;

		/// <summary>Leaving a level needs the count to fall this many points of capacity below its threshold (no alert flapping).</summary>
		public const int HysteresisPercent = 5;

		/// <summary>Lengths an entries/exits interval may have. Each starts on a multiple of its length past the hour, so none crosses an hour.</summary>
		public static readonly IReadOnlyList<int> IntervalMinutes = new[] { 1, 5, 10, 15, 20, 30, 60 };

		private static readonly Regex CodePattern = new Regex("^[a-z0-9][a-z0-9_.-]{0,49}$", RegexOptions.CultureInvariant);

		/// <summary>Trimmed, lower case; null when blank.</summary>
		public static string NormalizeCode(string code) => string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToLowerInvariant();

		public static bool IsValidCode(string code) => code != null && CodePattern.IsMatch(code);
	}

	/// <summary>One count to store, from the API or a head count entered by staff.</summary>
	public class PeopleCountInput
	{
		/// <summary>The area's code.</summary>
		public string Area { get; set; }

		/// <summary>UTC. Occupancy: when counted. Entries/exits: start of the interval.</summary>
		public DateTime? Time { get; set; }

		public int? Occupancy { get; set; }

		public int? Entries { get; set; }

		public int? Exits { get; set; }

		/// <summary>Length of the entries/exits interval (<see cref="PeopleCountFormat.IntervalMinutes"/>); required with entries or exits.</summary>
		public int? Minutes { get; set; }
	}

	/// <summary>Why one count was refused. <see cref="Code"/> is part of the API contract.</summary>
	public class PeopleCountRejection
	{
		/// <summary>Position in the request (0-based).</summary>
		public int Index { get; set; }

		public string Area { get; set; }

		/// <summary>unknown-area, inactive-area, no-time, too-old, in-future, no-count, out-of-range, bad-interval, misaligned-interval.</summary>
		public string Code { get; set; }

		public string Message { get; set; }
	}

	public static class PeopleCountRejectionCodes
	{
		public const string UnknownArea = "unknown-area";
		public const string InactiveArea = "inactive-area";
		public const string NoTime = "no-time";
		public const string TooOld = "too-old";
		public const string InFuture = "in-future";
		public const string NoCount = "no-count";
		public const string OutOfRange = "out-of-range";
		public const string BadInterval = "bad-interval";
		public const string MisalignedInterval = "misaligned-interval";
	}

	public class PeopleCountSubmitResult
	{
		public int Accepted { get; set; }

		public List<PeopleCountRejection> Rejected { get; set; } = new List<PeopleCountRejection>();
	}

	/// <summary>An area as edited on the Areas screen.</summary>
	public class PeopleCountAreaInput
	{
		/// <summary>0 = new.</summary>
		public int PeopleCountAreaId { get; set; }

		public string Name { get; set; }

		public string Code { get; set; }

		public int? DepartmentGroupId { get; set; }

		public int? Capacity { get; set; }

		public int? WarningPercent { get; set; }

		public int SortOrder { get; set; }

		public bool IsActive { get; set; } = true;
	}

	/// <summary>Outcome of saving or deleting an area: <see cref="Error"/> is a PeopleCounts string key (null = saved).</summary>
	public class PeopleCountSaveResult
	{
		public string Error { get; set; }

		public PeopleCountArea Area { get; set; }

		public bool Success => Error == null;
	}

	/// <summary>One area on the live page.</summary>
	public class PeopleCountLiveArea
	{
		public PeopleCountArea Area { get; set; }

		public string StationName { get; set; }

		/// <summary>The newest occupancy count (null = none yet).</summary>
		public int? Occupancy { get; set; }

		public DateTime? OccupancyOn { get; set; }

		/// <summary>The newest occupancy count is older than <see cref="PeopleCountFormat.FreshMinutes"/>.</summary>
		public bool Stale { get; set; }

		/// <summary>Null without a capacity or a fresh count.</summary>
		public PeopleCountLevels? Level { get; set; }

		public decimal? PercentOfCapacity { get; set; }

		/// <summary>Today (department time). Null when the area sent no entries/exits today.</summary>
		public int? EntriesToday { get; set; }

		public int? ExitsToday { get; set; }

		public int? PeakToday { get; set; }
	}

	public class PeopleCountLiveStation
	{
		public int? DepartmentGroupId { get; set; }

		public string Name { get; set; }

		public List<PeopleCountLiveArea> Areas { get; set; } = new List<PeopleCountLiveArea>();

		/// <summary>Sum of the fresh occupancy counts (null when none is fresh).</summary>
		public int? Occupancy => Areas.Any(a => a.Occupancy.HasValue && !a.Stale) ? Areas.Where(a => a.Occupancy.HasValue && !a.Stale).Sum(a => a.Occupancy.Value) : (int?)null;

		public int? EntriesToday => Areas.Any(a => a.EntriesToday.HasValue) ? Areas.Sum(a => a.EntriesToday ?? 0) : (int?)null;
	}

	public class PeopleCountLiveView
	{
		public DateTime GeneratedOnUtc { get; set; }

		public List<PeopleCountLiveStation> Stations { get; set; } = new List<PeopleCountLiveStation>();

		public IEnumerable<PeopleCountLiveArea> Areas => Stations.SelectMany(s => s.Areas);
	}

	public enum PeopleCountGranularity
	{
		Day = 0,
		Week = 1,
		Month = 2
	}

	/// <summary>Sums over a set of hourly rows.</summary>
	public class PeopleCountTotals
	{
		public int? Entries { get; set; }

		public int? Exits { get; set; }

		/// <summary>The highest hourly occupancy (the areas' hourly averages added up), and when (department time).</summary>
		public decimal? BusiestHourOccupancy { get; set; }

		public DateTime? BusiestHourAt { get; set; }

		public int DaysWithCounts { get; set; }
	}

	public class PeopleCountReportArea
	{
		public PeopleCountArea Area { get; set; }

		public string StationName { get; set; }

		public int HoursWithCounts { get; set; }

		public int DaysWithCounts { get; set; }

		/// <summary>The highest single occupancy count, and the hour it fell in (department time).</summary>
		public int? Peak { get; set; }

		public DateTime? PeakAt { get; set; }

		/// <summary>Average of the area's occupancy counts.</summary>
		public decimal? AverageOccupancy { get; set; }

		public int? Entries { get; set; }

		public int? Exits { get; set; }

		/// <summary>Hours whose peak reached the area's capacity (null without a capacity).</summary>
		public int? HoursAtCapacity { get; set; }
	}

	public class PeopleCountReportBucket
	{
		public DateTime Start { get; set; }

		public DateTime End { get; set; }

		public PeopleCountTotals Totals { get; set; } = new PeopleCountTotals();
	}

	public class PeopleCountReportHour
	{
		/// <summary>0-23, department time.</summary>
		public int Hour { get; set; }

		/// <summary>Days with an occupancy figure at this hour.</summary>
		public int Days { get; set; }

		public decimal? AverageOccupancy { get; set; }

		public int? Entries { get; set; }

		/// <summary>Entries at this hour divided by the days with entries counted at this hour.</summary>
		public decimal? AverageEntriesPerDay { get; set; }
	}

	public class PeopleCountHeatCell
	{
		/// <summary>0 = Monday.</summary>
		public int Weekday { get; set; }

		public int Hour { get; set; }

		public int Days { get; set; }

		public decimal AverageOccupancy { get; set; }
	}

	public class PeopleCountReport
	{
		public const int MaxPeriodDays = 731;

		public DateTime From { get; set; }

		public DateTime To { get; set; }

		public int? StationGroupId { get; set; }

		public string StationName { get; set; }

		public int? AreaId { get; set; }

		public string AreaName { get; set; }

		public DateTime GeneratedOnUtc { get; set; }

		public PeopleCountGranularity Granularity { get; set; }

		public PeopleCountTotals Totals { get; set; } = new PeopleCountTotals();

		public List<PeopleCountReportArea> Areas { get; set; } = new List<PeopleCountReportArea>();

		public List<PeopleCountReportBucket> Trend { get; set; } = new List<PeopleCountReportBucket>();

		/// <summary>Every day of the period (the CSV's daily section).</summary>
		public List<PeopleCountReportBucket> Days { get; set; } = new List<PeopleCountReportBucket>();

		public List<PeopleCountReportHour> ByHour { get; set; } = new List<PeopleCountReportHour>();

		public List<PeopleCountHeatCell> Heat { get; set; } = new List<PeopleCountHeatCell>();

		public bool HasOccupancy => Areas.Any(a => a.Peak.HasValue);

		public bool HasFlow => Areas.Any(a => a.Entries.HasValue || a.Exits.HasValue);
	}

	/// <summary>The arithmetic of people counts, kept free of storage so it can be tested on its own.</summary>
	public static class PeopleCountMath
	{
		public static DateTime ToMinute(DateTime utc) => new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

		public static DateTime ToHour(DateTime utc) => new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);

		/// <summary>Occupancy that makes the area nearly full: <paramref name="warningPercent"/> of the capacity, rounded up.</summary>
		public static int NearlyFullAt(int capacity, int warningPercent) => (int)Math.Ceiling((decimal)capacity * warningPercent / 100m);

		/// <summary>The level an occupancy count means on its own.</summary>
		public static PeopleCountLevels Level(int occupancy, int? capacity, int warningPercent)
		{
			if (!capacity.HasValue || capacity.Value <= 0)
				return PeopleCountLevels.Normal;
			if (occupancy >= capacity.Value)
				return PeopleCountLevels.Full;
			return occupancy >= NearlyFullAt(capacity.Value, warningPercent) ? PeopleCountLevels.NearlyFull : PeopleCountLevels.Normal;
		}

		/// <summary>
		/// The level after <paramref name="occupancy"/>, starting from <paramref name="current"/>. Rising takes effect at once; leaving Full
		/// needs the count below capacity less <see cref="PeopleCountFormat.HysteresisPercent"/> points, and leaving nearly full needs it below
		/// the warning threshold less the same, so a count wavering around a threshold raises one alert, not one per count.
		/// </summary>
		public static PeopleCountLevels NextLevel(PeopleCountLevels current, int occupancy, int? capacity, int warningPercent)
		{
			var raw = Level(occupancy, capacity, warningPercent);
			if (raw >= current || !capacity.HasValue || capacity.Value <= 0)
				return raw;

			var margin = capacity.Value * PeopleCountFormat.HysteresisPercent / 100m;
			if (current == PeopleCountLevels.Full && occupancy >= capacity.Value - margin)
				return PeopleCountLevels.Full;
			if (raw == PeopleCountLevels.Normal && occupancy >= NearlyFullAt(capacity.Value, warningPercent) - margin)
				return PeopleCountLevels.NearlyFull;
			return raw;
		}

		/// <summary>The hourly row of <paramref name="readings"/> (all in one hour of one area).</summary>
		public static PeopleCountHour Hour(int departmentId, int areaId, DateTime hourStart, IEnumerable<PeopleCountReading> readings, DateTime nowUtc)
		{
			var list = (readings ?? Enumerable.Empty<PeopleCountReading>()).ToList();
			var occupancy = list.Where(r => r.Occupancy.HasValue).Select(r => r.Occupancy.Value).ToList();
			var flow = list.Where(r => r.Entries.HasValue || r.Exits.HasValue).ToList();
			return new PeopleCountHour
			{
				DepartmentId = departmentId,
				PeopleCountAreaId = areaId,
				HourStart = hourStart,
				Samples = occupancy.Count,
				OccupancyPeak = occupancy.Count == 0 ? (int?)null : occupancy.Max(),
				OccupancyAverage = occupancy.Count == 0 ? (decimal?)null : Math.Round((decimal)occupancy.Sum(x => (long)x) / occupancy.Count, 2),
				Entries = flow.Count == 0 || flow.All(r => !r.Entries.HasValue) ? (int?)null : flow.Sum(r => r.Entries ?? 0),
				Exits = flow.Count == 0 || flow.All(r => !r.Exits.HasValue) ? (int?)null : flow.Sum(r => r.Exits ?? 0),
				UpdatedOn = nowUtc
			};
		}

		public static PeopleCountGranularity GranularityFor(DateTime from, DateTime to)
		{
			var days = (to.Date - from.Date).Days + 1;
			return days <= 62 ? PeopleCountGranularity.Day : days <= 210 ? PeopleCountGranularity.Week : PeopleCountGranularity.Month;
		}

		/// <summary>Days, ISO weeks (Monday start) or calendar months covering the period, clipped to it.</summary>
		public static List<PeopleCountReportBucket> Buckets(DateTime from, DateTime to, PeopleCountGranularity granularity)
		{
			var buckets = new List<PeopleCountReportBucket>();
			var cursor = from.Date;
			while (cursor <= to.Date)
			{
				DateTime end;
				switch (granularity)
				{
					case PeopleCountGranularity.Day: end = cursor; break;
					case PeopleCountGranularity.Week: end = cursor.AddDays(6 - ((int)cursor.DayOfWeek + 6) % 7); break;
					default: end = new DateTime(cursor.Year, cursor.Month, 1).AddMonths(1).AddDays(-1); break;
				}
				if (end > to.Date) end = to.Date;
				buckets.Add(new PeopleCountReportBucket { Start = cursor, End = end });
				cursor = end.AddDays(1);
			}
			return buckets;
		}
	}
}
