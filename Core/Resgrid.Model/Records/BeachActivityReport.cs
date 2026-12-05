using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model
{
	/// <summary>
	/// Lifeguard use case G2a: beach attendance and activity over a period, read from the finalized Daily Tower / Beach Activity Logs
	/// (attendance estimates, hourly counts, flags, hazards and the USLA activity counts) and the Water Rescue Reports (cause, activity,
	/// flag, attendance level, how recognized, method). Counts only: no names, narratives or restricted values; attendance is what
	/// lifeguards counted, never sensors or cameras.
	/// </summary>
	public sealed class BeachActivityReport
	{
		/// <summary>The longest period one report covers, in days (two seasons side by side).</summary>
		public const int MaxPeriodDays = 731;

		/// <summary>The first department-local calendar day counted.</summary>
		public DateTime From { get; set; }
		/// <summary>The last department-local calendar day counted (inclusive).</summary>
		public DateTime To { get; set; }
		/// <summary>The beach (station group) the report is limited to, or null for every beach the runner can see.</summary>
		public int? StationGroupId { get; set; }
		public string StationName { get; set; }
		public DateTime GeneratedOnUtc { get; set; }
		/// <summary>False when the department has no definition cloned from the lifeguard daily log template; everything else is then empty.</summary>
		public bool Available { get; set; }
		public bool GroupScoped { get; set; }
		public bool Truncated { get; set; }
		/// <summary>Finalized daily logs counted.</summary>
		public int DailyLogs { get; set; }
		/// <summary>Daily logs dated in the period that are not finalized yet, so not counted.</summary>
		public int DraftLogs { get; set; }
		/// <summary>Finalized water rescue reports in the period (the breakdowns below).</summary>
		public int RescueReports { get; set; }
		/// <summary>Persons rescued in those reports (the victims count, else the victim rows, else one per report).</summary>
		public decimal PersonsRescued { get; set; }
		public BeachActivityGranularity Granularity { get; set; }

		public BeachActivityTotals Totals { get; set; } = new BeachActivityTotals();
		/// <summary>The day with the most attendance across the beaches counted, or null without attendance.</summary>
		public BeachActivityPeak PeakDay { get; set; }
		/// <summary>The single beach and day with the most attendance.</summary>
		public BeachActivityPeak PeakBeachDay { get; set; }
		/// <summary>The hour of day with the most people counted on average (beach + water), from the logs' attendance counts.</summary>
		public BeachActivityHour PeakHour { get; set; }

		public List<BeachActivityBeach> Beaches { get; set; } = new List<BeachActivityBeach>();
		/// <summary>The most beaches <see cref="Beaches"/> lists; the rest are still in the totals and counted in <see cref="BeachesOmitted"/>.</summary>
		public const int MaxBeaches = 200;
		/// <summary>Distinct beaches counted in the totals but left out of <see cref="Beaches"/> because it stops at <see cref="MaxBeaches"/>.</summary>
		public int BeachesOmitted { get; set; }
		/// <summary>The period by day, week or month (<see cref="Granularity"/>), oldest first, with empty buckets included.</summary>
		public List<BeachActivityBucket> Trend { get; set; } = new List<BeachActivityBucket>();
		/// <summary>Monday to Sunday.</summary>
		public List<BeachActivityWeekday> ByWeekday { get; set; } = new List<BeachActivityWeekday>();
		/// <summary>0 to 23, department-local: attendance counts from the logs and water rescues by the hour they happened.</summary>
		public List<BeachActivityHour> ByHour { get; set; } = new List<BeachActivityHour>();
		/// <summary>Weekday (0 = Monday) by hour: the average number of people counted.</summary>
		public List<BeachActivityHeatCell> AttendanceHeat { get; set; } = new List<BeachActivityHeatCell>();
		/// <summary>Logs by the flag flown, with their attendance and activity.</summary>
		public List<BeachActivityCondition> ByFlag { get; set; } = new List<BeachActivityCondition>();
		/// <summary>Logs by each hazard noted (a log with two hazards counts under both).</summary>
		public List<BeachActivityCondition> ByHazard { get; set; } = new List<BeachActivityCondition>();

		public List<BeachActivityCount> RescueCauses { get; set; } = new List<BeachActivityCount>();
		public List<BeachActivityCount> RescueActivities { get; set; } = new List<BeachActivityCount>();
		public List<BeachActivityCount> RescueFlags { get; set; } = new List<BeachActivityCount>();
		public List<BeachActivityCount> RescueAttendanceLevels { get; set; } = new List<BeachActivityCount>();
		public List<BeachActivityCount> RescueRecognizedBy { get; set; } = new List<BeachActivityCount>();
		public List<BeachActivityCount> RescueMethods { get; set; } = new List<BeachActivityCount>();

		/// <summary>Daily log definitions (name) that lack a field this report reads (key), so it counts nothing from them.</summary>
		public List<KeyValuePair<string, string>> MissingFields { get; set; } = new List<KeyValuePair<string, string>>();
		public List<string> DefinitionNames { get; set; } = new List<string>();

		/// <summary>Lifeguard use case G6: time from call to water, from the water rescue reports linked to a call.</summary>
		public BeachActivityTimeToWater TimeToWater { get; set; } = new BeachActivityTimeToWater();

		/// <summary>The longest period compared with the same dates a year earlier, in days (one season, or a leap year).</summary>
		public const int MaxComparisonDays = 366;

		/// <summary>
		/// Lifeguard use case G6: the same dates one year earlier, built the same way, for periods of up to <see cref="MaxComparisonDays"/>
		/// days; null for longer periods or without a daily log definition. Its own <see cref="PreviousYear"/> is null.
		/// </summary>
		public BeachActivityReport PreviousYear { get; set; }

		/// <summary>Each beach in this period or the year before, side by side; empty without <see cref="PreviousYear"/>.</summary>
		public List<BeachActivityYearRow> YearOverYear { get; set; } = new List<BeachActivityYearRow>();
	}

	/// <summary>
	/// Lifeguard use case G6: time from call to water. The clock starts when the call was dispatched (or logged, when that is later) and
	/// stops at the first status on the call with the On Scene base type, from a unit or a person: "In Water" in the lifeguard status
	/// templates, or On Scene for rescue craft. Measured once per call, on the finalized water rescue reports linked to a call.
	/// </summary>
	public sealed class BeachActivityTimeToWater
	{
		/// <summary>Times longer than this (two hours) are not a response to the call and are counted in <see cref="OverLimit"/> instead.</summary>
		public const int MaxSeconds = 2 * 60 * 60;
		/// <summary>The most calls one period reads; reports past it are counted in <see cref="CallsNotRead"/>.</summary>
		public const int MaxCalls = 2000;

		/// <summary>Finalized water rescue reports in the period linked to a call.</summary>
		public int ReportsWithCall { get; set; }
		/// <summary>Finalized water rescue reports in the period without a call, so without a time.</summary>
		public int ReportsWithoutCall { get; set; }
		/// <summary>Distinct calls those reports link to (several reports on one call are measured once).</summary>
		public int Calls { get; set; }
		/// <summary>Calls whose first in-water status came before the call's clock started: a lifeguard was already in the water when the call was entered.</summary>
		public int InWaterBeforeCall { get; set; }
		/// <summary>Calls with no On Scene / In Water status from any unit or person.</summary>
		public int NoInWaterStatus { get; set; }
		/// <summary>Calls whose first in-water status came more than <see cref="MaxSeconds"/> after the clock started.</summary>
		public int OverLimit { get; set; }
		/// <summary>Calls not read: deleted, in another department, not visible to the runner, or past <see cref="MaxCalls"/>.</summary>
		public int CallsNotRead { get; set; }

		public BeachActivityTimeStats Overall { get; set; } = new BeachActivityTimeStats();
		/// <summary>By the beach of the call's first report; the key is the station group id, or empty.</summary>
		public List<BeachActivityTimeGroup> ByBeach { get; set; } = new List<BeachActivityTimeGroup>();
		/// <summary>By "How recognized" on the call's first report; the key is the option key, or empty when not recorded.</summary>
		public List<BeachActivityTimeGroup> ByRecognized { get; set; } = new List<BeachActivityTimeGroup>();
	}

	/// <summary>Response times in whole seconds: how many were measured, the median and the 90th percentile.</summary>
	public sealed class BeachActivityTimeStats
	{
		public int Count { get; set; }
		/// <summary>The middle time (the mean of the two middle times for an even count, rounded down).</summary>
		public int? MedianSeconds { get; set; }
		/// <summary>The time 90 % of the calls were at or under (nearest rank).</summary>
		public int? Percentile90Seconds { get; set; }

		public static BeachActivityTimeStats Of(IEnumerable<int> seconds)
		{
			var sorted = (seconds ?? new List<int>()).OrderBy(s => s).ToList();
			var stats = new BeachActivityTimeStats { Count = sorted.Count };
			if (sorted.Count == 0) return stats;
			var middle = sorted.Count / 2;
			stats.MedianSeconds = sorted.Count % 2 == 1 ? sorted[middle] : (int)(((long)sorted[middle - 1] + sorted[middle]) / 2);
			stats.Percentile90Seconds = sorted[(int)Math.Ceiling(sorted.Count * 0.9m) - 1];
			return stats;
		}
	}

	public sealed class BeachActivityTimeGroup
	{
		public string Key { get; set; }
		/// <summary>The beach's or option's name; null for "no beach" or "not recorded".</summary>
		public string Label { get; set; }
		public BeachActivityTimeStats Stats { get; set; } = new BeachActivityTimeStats();
	}

	public enum BeachActivityMeasureKind
	{
		Amount = 0,
		Rate = 1,
		Seconds = 2
	}

	/// <summary>One row of the year-over-year summary: the period's value and the same dates a year earlier.</summary>
	public sealed class BeachActivityMeasure
	{
		public string Label { get; set; }
		public decimal? Current { get; set; }
		public decimal? Previous { get; set; }
		public BeachActivityMeasureKind Kind { get; set; }
	}

	/// <summary>One beach in the period and the same dates a year earlier.</summary>
	public sealed class BeachActivityYearRow
	{
		/// <summary>The station group id, or empty for logs and reports that name no beach.</summary>
		public string Key { get; set; }
		public string Name { get; set; }
		public BeachActivityTotals Current { get; set; } = new BeachActivityTotals();
		public BeachActivityTotals Previous { get; set; } = new BeachActivityTotals();
		/// <summary>
		/// False when this beach is not in the period's list by beach and that list may be incomplete: it stopped at
		/// <see cref="BeachActivityReport.MaxBeaches"/>, or the period's scan stopped at the record limit. Its counts in that period are not
		/// known, so they are shown as unknown, not as zero, and no change is computed.
		/// </summary>
		public bool CurrentKnown { get; set; } = true;
		public bool PreviousKnown { get; set; } = true;
		public int? CurrentMedianSeconds { get; set; }
		public int? PreviousMedianSeconds { get; set; }
	}

	public enum BeachActivityGranularity
	{
		Day = 0,
		Week = 1,
		Month = 2
	}

	/// <summary>Attendance and the USLA activity counts summed over a set of daily logs, with rates per 100,000 attendance.</summary>
	public sealed class BeachActivityTotals
	{
		public int Logs { get; set; }
		/// <summary>Distinct calendar days with at least one log.</summary>
		public int Days { get; set; }
		public decimal Attendance { get; set; }
		/// <summary>The five USLA rescue categories together (rip current, surf, swiftwater, scuba, other).</summary>
		public decimal Rescues { get; set; }
		public decimal PreventiveActions { get; set; }
		/// <summary>Minor and major together.</summary>
		public decimal MedicalAids { get; set; }
		/// <summary>Guarded and unguarded together.</summary>
		public decimal Drownings { get; set; }
		/// <summary>Drownings in a guarded area during guarded hours (USLA).</summary>
		public decimal DrowningsGuarded { get; set; }
		/// <summary>Drownings outside guarded areas or hours (USLA).</summary>
		public decimal DrowningsUnguarded { get; set; }
		public decimal LostFoundPersons { get; set; }
		public decimal EnforcementActions { get; set; }

		public decimal? AveragePerDay => Days > 0 ? Attendance / Days : null;
		public decimal? RescuesPer100k => Per100k(Rescues);
		public decimal? PreventiveActionsPer100k => Per100k(PreventiveActions);
		public decimal? MedicalAidsPer100k => Per100k(MedicalAids);
		public decimal? DrowningsPer100k => Per100k(Drownings);
		public decimal? GuardedDrowningsPer100k => Per100k(DrowningsGuarded);
		/// <summary>Preventive actions per rescue: how much of the work stops trouble before it starts.</summary>
		public decimal? PreventiveActionsPerRescue => Rescues > 0 ? PreventiveActions / Rescues : null;

		public decimal? Per100k(decimal value) => Attendance > 0 ? value * 100000m / Attendance : null;

		public void Add(BeachActivityTotals other)
		{
			Logs += other.Logs;
			Attendance += other.Attendance;
			Rescues += other.Rescues;
			PreventiveActions += other.PreventiveActions;
			MedicalAids += other.MedicalAids;
			Drownings += other.Drownings;
			DrowningsGuarded += other.DrowningsGuarded;
			DrowningsUnguarded += other.DrowningsUnguarded;
			LostFoundPersons += other.LostFoundPersons;
			EnforcementActions += other.EnforcementActions;
		}
	}

	public sealed class BeachActivityPeak
	{
		public DateTime Date { get; set; }
		public string BeachName { get; set; }
		public decimal Attendance { get; set; }
	}

	public sealed class BeachActivityBeach
	{
		/// <summary>The station group id, or empty when a log names no beach.</summary>
		public string Key { get; set; }
		public string Name { get; set; }
		public BeachActivityTotals Totals { get; set; } = new BeachActivityTotals();
		public BeachActivityPeak Peak { get; set; }
	}

	public sealed class BeachActivityBucket
	{
		public DateTime Start { get; set; }
		/// <summary>Inclusive; clipped to the report's period.</summary>
		public DateTime End { get; set; }
		public BeachActivityTotals Totals { get; set; } = new BeachActivityTotals();
	}

	public sealed class BeachActivityWeekday
	{
		public DayOfWeek Day { get; set; }
		public BeachActivityTotals Totals { get; set; } = new BeachActivityTotals();
	}

	public sealed class BeachActivityHour
	{
		public int Hour { get; set; }
		/// <summary>Attendance counts taken in this hour.</summary>
		public int Counts { get; set; }
		public decimal OnBeach { get; set; }
		public decimal InWater { get; set; }
		/// <summary>Water rescue reports that happened in this hour.</summary>
		public int Rescues { get; set; }

		public decimal? AverageOnBeach => Counts > 0 ? OnBeach / Counts : null;
		public decimal? AverageInWater => Counts > 0 ? InWater / Counts : null;
		public decimal? AveragePeople => Counts > 0 ? (OnBeach + InWater) / Counts : null;
	}

	public sealed class BeachActivityHeatCell
	{
		/// <summary>0 = Monday … 6 = Sunday.</summary>
		public int Weekday { get; set; }
		public int Hour { get; set; }
		public int Counts { get; set; }
		public decimal People { get; set; }
		public decimal? AveragePeople => Counts > 0 ? People / Counts : null;
	}

	public sealed class BeachActivityCondition
	{
		/// <summary>The option key (for example "red" or "rip-currents"), or empty for logs that name none.</summary>
		public string Key { get; set; }
		public string Label { get; set; }
		public BeachActivityTotals Totals { get; set; } = new BeachActivityTotals();
	}

	public sealed class BeachActivityCount
	{
		/// <summary>The option key, or empty when the report leaves the field blank.</summary>
		public string Key { get; set; }
		public string Label { get; set; }
		public int Reports { get; set; }
		public decimal Persons { get; set; }
		/// <summary>Share of the reports, 0 to 100.</summary>
		public decimal Percent { get; set; }
	}
}
