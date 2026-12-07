using System;
using System.Collections.Generic;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>A pay or work period: department local dates, both inclusive.</summary>
	public readonly struct PayPeriod : IEquatable<PayPeriod>
	{
		public PayPeriod(DateTime start, DateTime end)
		{
			Start = start.Date;
			End = end.Date;
		}

		public DateTime Start { get; }
		/// <summary>The last day, inclusive.</summary>
		public DateTime End { get; }
		/// <summary>The day after the last day (the exclusive bound for instants).</summary>
		public DateTime EndExclusive => End.AddDays(1);
		public int Days => (int)(End - Start).TotalDays + 1;
		public bool Contains(DateTime date) => date.Date >= Start && date.Date <= End;
		public bool Equals(PayPeriod other) => Start == other.Start && End == other.End;
		public override bool Equals(object obj) => obj is PayPeriod other && Equals(other);
		public override int GetHashCode() => HashCode.Combine(Start, End);
		public override string ToString() => $"{Start:yyyy-MM-dd}..{End:yyyy-MM-dd}";
	}

	/// <summary>Pure pay-period and work-period arithmetic (no clock, no zone: callers pass department local dates).</summary>
	public static class PayPeriodCalculator
	{
		/// <summary>The pay period of <paramref name="calendar"/> that contains <paramref name="date"/>.</summary>
		public static PayPeriod For(WorkforcePayCalendar calendar, DateTime date)
		{
			if (calendar == null) throw new ArgumentNullException(nameof(calendar));
			return For((PayFrequencies)calendar.Frequency, calendar.AnchorDate, calendar.SecondPeriodStartDay, date);
		}

		public static PayPeriod For(PayFrequencies frequency, DateTime anchor, int secondPeriodStartDay, DateTime date)
		{
			var day = date.Date;
			switch (frequency)
			{
				case PayFrequencies.Weekly:
					return Cycle(anchor, 7, day);
				case PayFrequencies.Biweekly:
					return Cycle(anchor, 14, day);
				case PayFrequencies.SemiMonthly:
				{
					var split = Math.Max(2, Math.Min(28, secondPeriodStartDay <= 0 ? 16 : secondPeriodStartDay));
					var first = new DateTime(day.Year, day.Month, 1);
					var second = new DateTime(day.Year, day.Month, split);
					return day < second ? new PayPeriod(first, second.AddDays(-1)) : new PayPeriod(second, first.AddMonths(1).AddDays(-1));
				}
				case PayFrequencies.Monthly:
				{
					var first = new DateTime(day.Year, day.Month, 1);
					return new PayPeriod(first, first.AddMonths(1).AddDays(-1));
				}
				default:
					throw new ArgumentOutOfRangeException(nameof(frequency));
			}
		}

		/// <summary>A fixed-length cycle counted from an anchor (weekly, biweekly, FLSA work periods): works before the anchor too.</summary>
		public static PayPeriod Cycle(DateTime anchor, int lengthDays, DateTime date)
		{
			if (lengthDays < 1) throw new ArgumentOutOfRangeException(nameof(lengthDays));
			var offset = (int)Math.Floor((date.Date - anchor.Date).TotalDays / lengthDays);
			var start = anchor.Date.AddDays((double)offset * lengthDays);
			return new PayPeriod(start, start.AddDays(lengthDays - 1));
		}

		/// <summary>The period after <paramref name="period"/>.</summary>
		public static PayPeriod Next(WorkforcePayCalendar calendar, PayPeriod period) => For(calendar, period.EndExclusive);

		/// <summary>The period before <paramref name="period"/>.</summary>
		public static PayPeriod Previous(WorkforcePayCalendar calendar, PayPeriod period) => For(calendar, period.Start.AddDays(-1));

		/// <summary>The pay periods that overlap [from, to] (inclusive dates), oldest first.</summary>
		public static List<PayPeriod> Between(WorkforcePayCalendar calendar, DateTime from, DateTime to)
		{
			var periods = new List<PayPeriod>();
			if (to.Date < from.Date) return periods;
			var period = For(calendar, from);
			while (period.Start <= to.Date && periods.Count < 1000)
			{
				periods.Add(period);
				period = Next(calendar, period);
			}
			return periods;
		}

		/// <summary>The FLSA work periods ([anchor + k·days]) that overlap [from, to], oldest first.</summary>
		public static List<PayPeriod> WorkPeriods(DateTime anchor, int lengthDays, DateTime from, DateTime to)
		{
			var periods = new List<PayPeriod>();
			if (to.Date < from.Date) return periods;
			var period = Cycle(anchor, lengthDays, from);
			while (period.Start <= to.Date && periods.Count < 1000)
			{
				periods.Add(period);
				period = Cycle(anchor, lengthDays, period.EndExclusive);
			}
			return periods;
		}
	}
}
