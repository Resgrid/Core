using System;

namespace Resgrid.Model.Inventories
{
	/// <summary>
	/// "Now" for expiry and expected-return dates. Those are typed as a calendar day and stored at midnight UTC, so they take effect when
	/// that day begins in the department, not when it begins in UTC (the afternoon before in the Americas). A value that carries a time of
	/// day is an exact moment and is compared in UTC.
	/// </summary>
	public readonly record struct InventoryDay(DateTime NowUtc, DateTime LocalNow)
	{
		/// <summary>True once the date has come, or will within <paramref name="days"/> days. A missing date never comes.</summary>
		public bool Reached(DateTime? value, int days = 0) => value is { } date
			&& (date.TimeOfDay == TimeSpan.Zero ? date.Date <= LocalNow.Date.AddDays(days) : date <= NowUtc.AddDays(days));
	}
}
