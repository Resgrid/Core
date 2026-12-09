using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>The EMS demand pack's settings (pack "ems-demand").</summary>
	public sealed class EmsDemandSettings
	{
		public const int MinWeeks = 1;
		public const int MaxWeeks = 52;

		/// <summary>Weeks of history the curve averages.</summary>
		public int Weeks { get; set; } = 8;
		/// <summary>Only calls of these types (empty: every call).</summary>
		public List<string> CallTypes { get; set; } = new List<string>();
		/// <summary>Only units of these types count toward committed time (empty: every unit).</summary>
		public List<string> UnitTypes { get; set; } = new List<string>();
		/// <summary>Units the department plans to staff in each hour of the week (168 values, Sunday 00:00 first). Empty: no plan, no UHU.</summary>
		public List<int> PlannedUnits { get; set; } = new List<int>();
		/// <summary>The unit hour utilization above which an hour is flagged (0-1).</summary>
		public decimal UhuHighWater { get; set; } = 0.40m;

		public List<string> Validate()
		{
			var errors = new List<string>();
			if (Weeks < MinWeeks || Weeks > MaxWeeks) errors.Add("Weeks");
			if (PlannedUnits != null && PlannedUnits.Count != 0 && (PlannedUnits.Count != ShiftPackMath.HoursPerWeek || PlannedUnits.Any(u => u < 0 || u > 500))) errors.Add("PlannedUnits");
			if (UhuHighWater <= 0 || UhuHighWater > 1) errors.Add("UhuHighWater");
			if ((CallTypes?.Count ?? 0) > 100 || (UnitTypes?.Count ?? 0) > 100) errors.Add("TooMany");
			return errors;
		}

		/// <summary>A flat plan of <paramref name="units"/> every hour, with <paramref name="peakUnits"/> from <paramref name="peakStartHour"/> to
		/// <paramref name="peakEndHour"/> (local, end exclusive) every day: the shape most systems start from.</summary>
		public static List<int> FlatPlan(int units, int peakUnits = 0, int peakStartHour = 0, int peakEndHour = 0)
		{
			var plan = new List<int>(ShiftPackMath.HoursPerWeek);
			for (var i = 0; i < ShiftPackMath.HoursPerWeek; i++)
			{
				var hour = i % 24;
				var peak = peakUnits > units && peakEndHour > peakStartHour && hour >= peakStartHour && hour < peakEndHour;
				plan.Add(peak ? peakUnits : units);
			}
			return plan;
		}
	}

	/// <summary>A unit's commitment to a call: [start, end) in department-local time, and as instants when known.</summary>
	public sealed class UnitCommitment
	{
		public int UnitId { get; set; }
		public DateTime StartLocal { get; set; }
		public DateTime EndLocal { get; set; }
		/// <summary>The commitment's instants (UTC). With them the curve counts elapsed time, so a daylight-saving change neither drops nor adds an hour.</summary>
		public DateTime? StartUtc { get; set; }
		public DateTime? EndUtc { get; set; }
	}

	public sealed class DemandHour
	{
		/// <summary>0-167, Sunday 00:00 first.</summary>
		public int HourOfWeek { get; set; }
		public int DayOfWeek => HourOfWeek / 24;
		public int Hour => HourOfWeek % 24;
		/// <summary>Average calls starting in the hour, per week.</summary>
		public double AverageCalls { get; set; }
		/// <summary>The most calls in that hour in any one week.</summary>
		public int PeakCalls { get; set; }
		/// <summary>Average unit-hours committed in the hour, per week.</summary>
		public double CommittedUnitHours { get; set; }
		public int? PlannedUnits { get; set; }
		/// <summary>Committed ÷ planned unit-hours (null without a plan or with 0 units planned).</summary>
		public double? Uhu { get; set; }
		public bool OverHighWater { get; set; }
		/// <summary>Units the committed time would need at the high-water UHU (committed ÷ high water, rounded up).</summary>
		public int? SuggestedUnits { get; set; }
	}

	public sealed class DemandCurve
	{
		public DateTime FromLocal { get; set; }
		public DateTime ToLocal { get; set; }
		public int Weeks { get; set; }
		public int Calls { get; set; }
		public List<DemandHour> Hours { get; set; } = new List<DemandHour>();
		/// <summary>Committed ÷ planned over the whole week (null without a plan).</summary>
		public double? OverallUhu { get; set; }
		public double TotalCommittedUnitHours { get; set; }
		public double? TotalPlannedUnitHours { get; set; }
	}

	/// <summary>
	/// Hourly and weekday demand curves, planned units and unit hour utilization (R18; pure). Call starts are counted per hour of the week and
	/// averaged over the weeks of history; each unit commitment is split across the hours it spans; UHU is committed over planned unit-hours.
	/// </summary>
	public static class DemandCurveCalculator
	{
		private static readonly long QuarterHourTicks = TimeSpan.FromMinutes(15).Ticks;

		public static DemandCurve Build(EmsDemandSettings settings, DateTime fromLocal, DateTime toLocal, IEnumerable<DateTime> callStartsLocal,
			IEnumerable<UnitCommitment> commitments) =>
			Build(settings, fromLocal, toLocal, callStartsLocal, commitments, default, default, null);

		/// <summary>
		/// The curve with commitments counted as elapsed time: a commitment with instants (<see cref="UnitCommitment.StartUtc"/>,
		/// <see cref="UnitCommitment.EndUtc"/>) is clipped to [<paramref name="fromUtc"/>, <paramref name="toUtc"/>) and split at the local hours
		/// <paramref name="utcToLocal"/> gives, so the hour a fall-back repeats is counted in full and the hour a spring-forward skips gets none.
		/// Without <paramref name="utcToLocal"/> (or without instants) the local endpoints are used.
		/// </summary>
		public static DemandCurve Build(EmsDemandSettings settings, DateTime fromLocal, DateTime toLocal, IEnumerable<DateTime> callStartsLocal,
			IEnumerable<UnitCommitment> commitments, DateTime fromUtc, DateTime toUtc, Func<DateTime, DateTime> utcToLocal)
		{
			settings ??= new EmsDemandSettings();
			var weeks = Math.Max(1, (int)Math.Round((toLocal - fromLocal).TotalDays / 7d));
			var counts = new int[ShiftPackMath.HoursPerWeek];
			var perWeek = new Dictionary<(int Week, int Hour), int>();
			var calls = 0;
			foreach (var start in callStartsLocal ?? Enumerable.Empty<DateTime>())
			{
				if (start < fromLocal || start >= toLocal) continue;
				var hour = ShiftPackMath.HourOfWeek(start);
				counts[hour]++;
				calls++;
				var key = ((int)((start - fromLocal).TotalDays / 7d), hour);
				perWeek[key] = (perWeek.TryGetValue(key, out var c) ? c : 0) + 1;
			}

			var committed = new double[ShiftPackMath.HoursPerWeek];
			foreach (var commitment in commitments ?? Enumerable.Empty<UnitCommitment>())
			{
				if (commitment == null) continue;
				if (utcToLocal != null && commitment.StartUtc.HasValue && commitment.EndUtc.HasValue)
				{
					AddElapsed(committed, commitment.StartUtc.Value, commitment.EndUtc.Value, fromUtc, toUtc, utcToLocal);
					continue;
				}
				var start = commitment.StartLocal < fromLocal ? fromLocal : commitment.StartLocal;
				var end = commitment.EndLocal > toLocal ? toLocal : commitment.EndLocal;
				if (end <= start) continue;
				var cursor = start;
				while (cursor < end)
				{
					var hourEnd = new DateTime(cursor.Year, cursor.Month, cursor.Day, cursor.Hour, 0, 0).AddHours(1);
					var sliceEnd = hourEnd < end ? hourEnd : end;
					committed[ShiftPackMath.HourOfWeek(cursor)] += (sliceEnd - cursor).TotalHours;
					cursor = sliceEnd;
				}
			}

			var plan = settings.PlannedUnits != null && settings.PlannedUnits.Count == ShiftPackMath.HoursPerWeek ? settings.PlannedUnits : null;
			var curve = new DemandCurve { FromLocal = fromLocal, ToLocal = toLocal, Weeks = weeks, Calls = calls };
			double planned = 0d;
			for (var hour = 0; hour < ShiftPackMath.HoursPerWeek; hour++)
			{
				var committedAverage = committed[hour] / weeks;
				var row = new DemandHour
				{
					HourOfWeek = hour, AverageCalls = ShiftPackMath.Round((double)counts[hour] / weeks, 2),
					PeakCalls = perWeek.Where(p => p.Key.Hour == hour).Select(p => p.Value).DefaultIfEmpty(0).Max(),
					CommittedUnitHours = ShiftPackMath.Round(committedAverage, 3), PlannedUnits = plan?[hour]
				};
				if (plan != null && plan[hour] > 0)
				{
					row.Uhu = ShiftPackMath.Round(committedAverage / plan[hour], 3);
					row.OverHighWater = row.Uhu > (double)settings.UhuHighWater;
				}
				if (settings.UhuHighWater > 0)
					row.SuggestedUnits = (int)Math.Ceiling(ShiftPackMath.Round(committedAverage / (double)settings.UhuHighWater, 6));
				if (plan != null) planned += plan[hour];
				curve.Hours.Add(row);
			}
			curve.TotalCommittedUnitHours = ShiftPackMath.Round(committed.Sum() / weeks, 2);
			if (plan != null)
			{
				curve.TotalPlannedUnitHours = planned;
				curve.OverallUhu = planned > 0 ? ShiftPackMath.Round(curve.TotalCommittedUnitHours / planned, 3) : null;
			}
			return curve;
		}

		/// <summary>
		/// Adds [start, end) (UTC, clipped to the window) to the local hours of the week it covers. Every zone's offset is a whole number of quarter
		/// hours, so a local hour, and a daylight-saving change, begins on a UTC quarter hour: within one UTC quarter hour the local hour never
		/// changes, and each slice is counted at its elapsed length in the local hour it falls in.
		/// </summary>
		private static void AddElapsed(double[] committed, DateTime startUtc, DateTime endUtc, DateTime fromUtc, DateTime toUtc, Func<DateTime, DateTime> utcToLocal)
		{
			var start = startUtc < fromUtc ? fromUtc : startUtc;
			var end = endUtc > toUtc ? toUtc : endUtc;
			var cursor = start;
			while (cursor < end)
			{
				var next = new DateTime(cursor.Ticks - cursor.Ticks % QuarterHourTicks + QuarterHourTicks, cursor.Kind);
				if (next > end) next = end;
				committed[ShiftPackMath.HourOfWeek(utcToLocal(cursor))] += (next - cursor).TotalHours;
				cursor = next;
			}
		}
	}
}
