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

	/// <summary>Takes one line off a timecard (kept for the record, not paid) or puts it back; leaving a line out needs a reason.</summary>
	public sealed class TimeEntryExcludeApiInput
	{
		public string TimecardId { get; set; }
		public string EntryId { get; set; }
		public bool Excluded { get; set; } = true;
		public string Reason { get; set; }
	}

	/// <summary>The overtime hours the member takes as comp time on a card (0 takes none), where the card's rule set offers comp time.</summary>
	public sealed class CompElectionApiInput
	{
		public string TimecardId { get; set; }
		public decimal? Hours { get; set; }
	}

	/// <summary>A supervisor's override of one compliance finding (PayFinding.Key) on a card, with the reason (required).</summary>
	public sealed class FindingOverrideApiInput
	{
		public string TimecardId { get; set; }
		public string FindingKey { get; set; }
		public string Reason { get; set; }
	}

	/// <summary>The member's own punch (UserId empty), or a supervisor's correction (UserId, PunchedOnLocal, ReplacesPunchId or Void, Reason).
	/// A correction needs PunchedOnLocal unless it only voids a punch.</summary>
	public sealed class PunchApiInput
	{
		public string UserId { get; set; }
		public int Kind { get; set; }
		/// <summary>The member's own punch only: <c>TimePunchSources.Mobile</c> (1) from the Resgrid apps; anything else, or none, records an Api
		/// punch. A supervisor's correction is always a Supervisor punch.</summary>
		public int? Source { get; set; }
		public DateTime? PunchedOnLocal { get; set; }
		public decimal? Latitude { get; set; }
		public decimal? Longitude { get; set; }
		public decimal? AccuracyMeters { get; set; }
		public string ReplacesPunchId { get; set; }
		public bool Void { get; set; }
		public string Reason { get; set; }
		/// <summary>The code a station kiosk screen shows (changes every 30 seconds): the member's own punch is placed at that station.</summary>
		public string KioskCode { get; set; }
		/// <summary>Optional with <see cref="KioskCode"/>: the kiosk the code came from (a scanned link carries it).</summary>
		public string KioskId { get; set; }
	}

	/// <summary>Builds or locks the cards of the pay period containing PeriodDate (department local; required) on a calendar (empty: the default).</summary>
	public sealed class TimecardPeriodApiInput
	{
		public string PayCalendarId { get; set; }
		public DateTime? PeriodDate { get; set; }
	}

	/// <summary>Writes a payroll export batch of the locked cards of the pay period containing PeriodDate (department local; required) with an export profile.</summary>
	public sealed class ExportBatchApiInput
	{
		public string ProfileId { get; set; }
		public string PayCalendarId { get; set; }
		public DateTime? PeriodDate { get; set; }
	}
}
