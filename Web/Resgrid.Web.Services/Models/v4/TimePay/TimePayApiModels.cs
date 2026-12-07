using System;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Web.Services.Models.v4.TimePay
{
	/// <summary>The Workforce Pro time and pay v4 envelope: the standard response fields plus the payload and the contract version clients check.</summary>
	public sealed class TimePayApiResult<T> : StandardApiResponseV4Base
	{
		public T Data { get; set; }
		public int ContractVersion { get; set; } = 1;
	}

	/// <summary>A sign-off command on one timecard: the card, the Revision the caller read (WorkforceTimecard.Revision; required for Submit,
	/// Approve and Return) and the reason (Return, Reopen).</summary>
	public sealed class TimecardCommandApiInput
	{
		public string TimecardId { get; set; }
		public int? Revision { get; set; }
		public string Reason { get; set; }
	}

	/// <summary>Adds (Entry.Id empty) or changes a manual line on a timecard. Times are department local.</summary>
	public sealed class TimeEntryApiInput
	{
		public string TimecardId { get; set; }
		public WorkforceTimeEntryInput Entry { get; set; }
	}

	/// <summary>The member's own punch (UserId empty), or a supervisor's correction (UserId, PunchedOnLocal, ReplacesPunchId or Void, Reason).</summary>
	public sealed class PunchApiInput
	{
		public string UserId { get; set; }
		public int Kind { get; set; }
		public DateTime? PunchedOnLocal { get; set; }
		public decimal? Latitude { get; set; }
		public decimal? Longitude { get; set; }
		public decimal? AccuracyMeters { get; set; }
		public string ReplacesPunchId { get; set; }
		public bool Void { get; set; }
		public string Reason { get; set; }
	}

	/// <summary>Builds or locks the cards of the pay period containing PeriodDate (department local) on a calendar (empty: the default).</summary>
	public sealed class TimecardPeriodApiInput
	{
		public string PayCalendarId { get; set; }
		public DateTime PeriodDate { get; set; }
	}

	/// <summary>Writes a payroll export batch of the period's locked cards with an export profile.</summary>
	public sealed class ExportBatchApiInput
	{
		public string ProfileId { get; set; }
		public string PayCalendarId { get; set; }
		public DateTime PeriodDate { get; set; }
	}
}
