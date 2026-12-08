using System;

namespace Resgrid.Web.Services.Models.v4.ShiftLogs
{
	/// <summary>The Workforce Pro shift log v4 envelope: the standard response fields plus the payload and the contract version Omni checks.</summary>
	public sealed class ShiftLogsApiResult<T> : StandardApiResponseV4Base
	{
		public T Data { get; set; }
		public int ContractVersion { get; set; } = 1;
	}

	/// <summary>Add a timestamped entry to a log (a crew member or a seated manager). TimeUtc empty is now; Category is an option key.</summary>
	public sealed class ShiftLogEntryApiInput
	{
		public string LogId { get; set; }
		public DateTime? TimeUtc { get; set; }
		public string Category { get; set; }
		/// <summary>The entry text (protected under Advanced Data Protection).</summary>
		public string Text { get; set; }
	}

	/// <summary>The handover summary of a log (protected text); empty clears it.</summary>
	public sealed class ShiftLogSummaryApiInput
	{
		public string LogId { get; set; }
		public string Summary { get; set; }
	}

	/// <summary>A command on one log (sign the handover, acknowledge it, finalize, reopen).</summary>
	public sealed class ShiftLogCommandApiInput
	{
		public string LogId { get; set; }
		/// <summary>Sign only: the statement shown to the signer; empty uses the default statement.</summary>
		public string Statement { get; set; }
	}

	/// <summary>Mark a finalized log reviewed: the log and its Revision as read (ShiftLogSummary.Revision), required.</summary>
	public sealed class ShiftLogReviewApiInput
	{
		public string LogId { get; set; }
		public int? Revision { get; set; }
	}

	/// <summary>Create (no AnchorId) or edit an anchor: Kind 1 ShiftGroup (ShiftId + GroupId) or 2 DailyGroup (GroupId + DailyStartMinute).</summary>
	public sealed class ShiftLogAnchorApiInput
	{
		public string AnchorId { get; set; }
		public int Kind { get; set; } = 1;
		public int? ShiftId { get; set; }
		public int GroupId { get; set; }
		public int? DailyStartMinute { get; set; }
		/// <summary>A Crew anchor's (Kind 3) SM3 crew label (GetCrews lists them).</summary>
		public string Crew { get; set; }
		public bool IsActive { get; set; } = true;
		public int Revision { get; set; }
	}
}
