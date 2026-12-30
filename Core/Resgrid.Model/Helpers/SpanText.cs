using System;
using System.Globalization;

namespace Resgrid.Model.Helpers
{
	/// <summary>
	/// A span of time as people read it, in the two largest units: "45 min", "3 h 5 min", "16 d 2 h". The Omni apps write
	/// spans the same way (formatSpan in @resgrid/core).
	/// </summary>
	public static class SpanText
	{
		public static string Format(TimeSpan span)
		{
			var minutes = (long)Math.Floor(Math.Abs(span.TotalMinutes));

			if (minutes < 60)
				return Unit(minutes, "min");

			if (minutes < 24 * 60)
				return $"{Unit(minutes / 60, "h")} {Unit(minutes % 60, "min")}";

			var hours = minutes / 60;
			return $"{Unit(hours / 24, "d")} {Unit(hours % 24, "h")}";
		}

		private static string Unit(long value, string unit) => value.ToString(CultureInfo.InvariantCulture) + " " + unit;
	}
}
