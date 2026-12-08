using System;
using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>A member's time-off request as asked (whole days, or hours within one local day).</summary>
	public sealed class TimeOffSubmitInput
	{
		public int DepartmentId { get; set; }

		/// <summary>The member the time off is for.</summary>
		public string UserId { get; set; }

		/// <summary>Who submits: the member, or a supervisor recording it for them.</summary>
		public string ActingUserId { get; set; }

		public int TimeOffTypeId { get; set; }

		/// <summary>First department-local date.</summary>
		public DateTime StartLocalDate { get; set; }

		/// <summary>Last department-local date (inclusive); ignored for partial requests.</summary>
		public DateTime EndLocalDate { get; set; }

		public bool IsPartial { get; set; }

		/// <summary>Partial: local time of day the time off starts.</summary>
		public TimeSpan? FromTime { get; set; }

		/// <summary>Partial: local time of day it ends.</summary>
		public TimeSpan? ToTime { get; set; }

		public string Reason { get; set; }
	}

	/// <summary>What a request would do, before it is sent (the wizard's review step).</summary>
	public sealed class TimeOffPreview
	{
		public TimeOffRefusals Refusal { get; set; }

		public TimeOffWindow Window { get; set; }

		public decimal Hours { get; set; }

		public int ShiftDays { get; set; }

		/// <summary>Approved on submission (no approval needed, or under the auto-approve hours).</summary>
		public bool AutoApproves { get; set; }

		/// <summary>Routed to the department's approval chain.</summary>
		public bool UsesApprovalChain { get; set; }

		/// <summary>Local dates whose slot limit is already full (submission is refused when any).</summary>
		public List<DateTime> FullDates { get; set; } = new List<DateTime>();

		/// <summary>With a <see cref="TimeOffRefusals.Blackout"/> refusal: the requested local dates a blackout of the policy covers.</summary>
		public List<DateTime> BlackoutDates { get; set; } = new List<DateTime>();

		/// <summary>Local dates with places left under a limit: date to places left (the lowest of the scopes).</summary>
		public Dictionary<DateTime, int> PlacesLeft { get; set; } = new Dictionary<DateTime, int>();

		/// <summary>Shift days the member is rostered on in the window (names and local starts), for the review step.</summary>
		public List<TimeOffRosteredDay> RosteredDays { get; set; } = new List<TimeOffRosteredDay>();

		public bool DocumentRequired { get; set; }
	}

	public sealed class TimeOffRosteredDay
	{
		public int ShiftDayId { get; set; }
		public string ShiftName { get; set; }
		public DateTime LocalStart { get; set; }
		public DateTime LocalEnd { get; set; }
	}

	/// <summary>An approve or deny.</summary>
	public sealed class TimeOffDecideInput
	{
		public int DepartmentId { get; set; }
		public int TimeOffRequestId { get; set; }
		public string ActingUserId { get; set; }
		public bool Approve { get; set; }
		public string Note { get; set; }
	}

	/// <summary>Approved time off as local days (who is off, which days, and the request's source key) for counting places.</summary>
	public sealed class TimeOffDaySpan
	{
		public string UserId { get; set; }
		public DateTime FirstLocalDate { get; set; }
		public DateTime LastLocalDate { get; set; }
		public string SourceKey { get; set; }
	}

	/// <summary>The outcome of a write.</summary>
	public sealed class TimeOffResult
	{
		public bool Success => Refusal == TimeOffRefusals.None;

		public TimeOffRefusals Refusal { get; set; }

		public TimeOffRequest Request { get; set; }

		/// <summary>Local dates that were full (SlotsFull).</summary>
		public List<DateTime> FullDates { get; set; } = new List<DateTime>();
		/// <summary><see cref="TimeOffRefusals.InsufficientBalance"/>: the hours the request is over the leave balance.</summary>
		public decimal? ShortHours { get; set; }

		public static TimeOffResult Refused(TimeOffRefusals refusal) => new TimeOffResult { Refusal = refusal };

		public static TimeOffResult Ok(TimeOffRequest request) => new TimeOffResult { Refusal = TimeOffRefusals.None, Request = request };
	}

	/// <summary>One request as a reader may see it. Type, reason, notes and files are filled only for the member, their approvers and
	/// Approve Time Off holders (D14); everyone else gets "Off" and the dates.</summary>
	public sealed class TimeOffRequestView
	{
		public TimeOffRequest Request { get; set; }

		public string MemberName { get; set; }

		/// <summary>Null when the reader may not see it.</summary>
		public TimeOffType Type { get; set; }

		/// <summary>Null when the reader may not see it; the redaction value when ADP withheld it.</summary>
		public string Reason { get; set; }

		public bool SeesDetails { get; set; }

		public bool CanApprove { get; set; }

		/// <summary>Deciding would be outside the approver chain (audited).</summary>
		public bool DecidesOutsideChain { get; set; }

		public bool CanCancel { get; set; }

		public bool CanWithdraw { get; set; }

		public bool CanEndEarly { get; set; }

		public bool CanAttach { get; set; }

		public List<TimeOffDecisionView> History { get; set; } = new List<TimeOffDecisionView>();

		public List<TimeOffRequestFile> Files { get; set; } = new List<TimeOffRequestFile>();

		/// <summary>The approvals engine request, when the chain routes it.</summary>
		public int? ApprovalRequestId { get; set; }
	}

	public sealed class TimeOffDecisionView
	{
		public TimeOffDecision Decision { get; set; }
		public string ActorName { get; set; }
	}

	/// <summary>One member off on a day (employees-off view, roster badge).</summary>
	public sealed class TimeOffOffEntry
	{
		public int TimeOffRequestId { get; set; }
		public string UserId { get; set; }
		public string MemberName { get; set; }
		public int? GroupId { get; set; }
		public string GroupName { get; set; }
		public DateTime StartsOnUtc { get; set; }
		public DateTime EndsOnUtc { get; set; }
		public DateTime FirstLocalDate { get; set; }
		public DateTime LastLocalDate { get; set; }
		public bool IsPartial { get; set; }

		/// <summary>Pending (shown to approvers only) or approved.</summary>
		public int State { get; set; }

		/// <summary>Null unless the reader sees details (D14).</summary>
		public string TypeName { get; set; }

		public string TypeColor { get; set; }
	}
}
