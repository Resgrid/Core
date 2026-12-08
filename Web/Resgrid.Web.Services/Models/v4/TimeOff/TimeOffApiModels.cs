using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.TimeOff
{
	// Shifts SM4 time off (v4). Department-local dates are "yyyy-MM-dd" strings and local times "HH:mm"; moments are UTC. A request's
	// type, reason, notes and files are shown only to the member, their approvers and Approve Time Off holders (D14): elsewhere the
	// type fields are null and the files empty, and no list ever carries the reason.

	/// <summary>A time-off request as asked (PreviewTimeOff and SubmitTimeOff).</summary>
	public class TimeOffRequestInput
	{
		public int TimeOffTypeId { get; set; }

		/// <summary>First department-local date, yyyy-MM-dd.</summary>
		public string StartDate { get; set; }

		/// <summary>Last department-local date (inclusive), yyyy-MM-dd; empty is <see cref="StartDate"/>. Ignored for partial requests.</summary>
		public string EndDate { get; set; }

		/// <summary>Hours within <see cref="StartDate"/> rather than whole days.</summary>
		public bool IsPartial { get; set; }

		/// <summary>Partial: local time the time off starts, HH:mm.</summary>
		public string FromTime { get; set; }

		/// <summary>Partial: local time it ends, HH:mm (24:00 for the end of the day).</summary>
		public string ToTime { get; set; }

		/// <summary>Private (D14); required by some types.</summary>
		public string Reason { get; set; }

		/// <summary>A supervisor recording time off for another member (a sick call); empty for the caller's own request.</summary>
		public string ForUserId { get; set; }
	}

	/// <summary>Withdraw a pending request or cancel approved time off.</summary>
	public class CancelTimeOffInput
	{
		public int TimeOffRequestId { get; set; }

		public string Note { get; set; }
	}

	/// <summary>End running approved time off now (the member came back).</summary>
	public class EndTimeOffEarlyInput
	{
		public int TimeOffRequestId { get; set; }
	}

	/// <summary>Approve or deny a pending request.</summary>
	public class DecideTimeOffInput
	{
		public int TimeOffRequestId { get; set; }

		public bool Approve { get; set; }

		public string Note { get; set; }
	}

	public class GetTimeOffTypesResult : StandardApiResponseV4Base
	{
		public List<TimeOffTypeResultData> Data { get; set; } = new List<TimeOffTypeResultData>();
	}

	/// <summary>An active time-off type the member can request.</summary>
	public class TimeOffTypeResultData
	{
		public int TimeOffTypeId { get; set; }

		public string Name { get; set; }

		public string Code { get; set; }

		/// <summary>#rrggbb, or null for the default.</summary>
		public string Color { get; set; }

		/// <summary>TimeOffCategories: 0 Other, 1 Vacation, 2 Sick, 3 Holiday, 4 Comp, 5 FamilyMedical, 6 InjuryOnDuty, 7 Bereavement, 8 Military,
		/// 9 Union, 10 Training, 11 ReliefKelly, 12 Personal.</summary>
		public int Category { get; set; }

		public bool RequiresReason { get; set; }

		/// <summary>A document must be attached (AttachTimeOffFile) before the request can be approved.</summary>
		public bool RequiresDocumentation { get; set; }

		public bool AllowPartialDay { get; set; }

		/// <summary>Hours between submission and the start; 0 for none.</summary>
		public int MinNoticeHours { get; set; }

		/// <summary>
		/// False: approved on submission, except that a member's own request for a type that requires documentation
		/// (<see cref="RequiresDocumentation"/>) still waits for the approvers so the document can be checked. The preview's
		/// <c>AutoApproves</c> and the submitted request's <c>State</c> give the outcome.
		/// </summary>
		public bool RequiresApproval { get; set; }
	}

	public class GetMyTimeOffResult : StandardApiResponseV4Base
	{
		public List<TimeOffRequestResultData> Data { get; set; } = new List<TimeOffRequestResultData>();
	}

	/// <summary>One time-off request.</summary>
	public class TimeOffRequestResultData
	{
		public int TimeOffRequestId { get; set; }

		/// <summary>Null when the caller may not see the type (D14).</summary>
		public int? TimeOffTypeId { get; set; }

		/// <summary>Null when the caller may not see the type (D14).</summary>
		public string TypeName { get; set; }

		/// <summary>Null when the caller may not see the type, or the type uses the default colour.</summary>
		public string TypeColor { get; set; }

		public DateTime StartsOnUtc { get; set; }

		/// <summary>Exclusive: the start of the local day after the last day, or the end of the partial hours.</summary>
		public DateTime EndsOnUtc { get; set; }

		/// <summary>yyyy-MM-dd (department-local).</summary>
		public string FirstLocalDate { get; set; }

		/// <summary>yyyy-MM-dd (department-local, inclusive).</summary>
		public string LastLocalDate { get; set; }

		public bool IsPartial { get; set; }

		/// <summary>Hours taken out of the member's rostered shifts (the window's own length when rostered on none).</summary>
		public decimal Hours { get; set; }

		/// <summary>Rostered shift days the time off covers.</summary>
		public int ShiftDays { get; set; }

		/// <summary>TimeOffRequestStates: 0 Draft, 1 Pending, 2 Approved, 3 Denied, 4 Cancelled, 5 Withdrawn.</summary>
		public int State { get; set; }

		/// <summary>TimeOffRequestSources: 0 a member's request (or one a supervisor recorded), 1 a relief (Kelly) day a rotation's relief rule
		/// granted. A relief request changes only from Shifts → Rotations: cancel and end early are refused (not_allowed).</summary>
		public int Source { get; set; }

		public string StateName { get; set; }

		/// <summary>A document is attached (false when the caller may not see the request's details).</summary>
		public bool HasDocument { get; set; }

		public DateTime SubmittedOn { get; set; }

		public DateTime? DecidedOn { get; set; }

		/// <summary>The caller may cancel this approved time off (CancelTimeOff).</summary>
		public bool CanCancel { get; set; }

		/// <summary>The caller may withdraw this pending request (CancelTimeOff).</summary>
		public bool CanWithdraw { get; set; }

		/// <summary>The time off is running and the caller may end it now (EndTimeOffEarly).</summary>
		public bool CanEndEarly { get; set; }
	}

	public class GetTimeOffApprovalQueueResult : StandardApiResponseV4Base
	{
		public List<TimeOffApprovalQueueResultData> Data { get; set; } = new List<TimeOffApprovalQueueResultData>();
	}

	/// <summary>A pending request the caller may decide.</summary>
	public class TimeOffApprovalQueueResultData : TimeOffRequestResultData
	{
		public string UserId { get; set; }

		public string MemberName { get; set; }
	}

	public class GetTimeOffRequestResult : StandardApiResponseV4Base
	{
		public TimeOffRequestDetailResultData Data { get; set; }
	}

	/// <summary>One request as the caller may see it, with what the caller may do to it.</summary>
	public class TimeOffRequestDetailResultData : TimeOffRequestResultData
	{
		public string UserId { get; set; }

		public string MemberName { get; set; }

		/// <summary>The caller sees the type, reason, notes and files (the member, their approvers, Approve Time Off holders).</summary>
		public bool SeesDetails { get; set; }

		/// <summary>Null unless <see cref="SeesDetails"/>; the redaction text when Advanced Data Protection withheld it.</summary>
		public string Reason { get; set; }

		public bool CanApprove { get; set; }

		/// <summary>Deciding would be outside the approver chain (audited).</summary>
		public bool DecidesOutsideChain { get; set; }

		public bool CanAttach { get; set; }

		/// <summary>The approvals engine request, when the department's approval chain routes it.</summary>
		public int? ApprovalRequestId { get; set; }

		public List<TimeOffHistoryResultData> History { get; set; } = new List<TimeOffHistoryResultData>();

		/// <summary>Empty unless <see cref="SeesDetails"/>. Download with GetTimeOffFile.</summary>
		public List<TimeOffFileResultData> Files { get; set; } = new List<TimeOffFileResultData>();
	}

	/// <summary>One step in a request's history.</summary>
	public class TimeOffHistoryResultData
	{
		/// <summary>TimeOffDecisionOutcomes: 0 Submitted, 1 Approved, 2 Denied, 3 Withdrawn, 4 Cancelled, 5 AutoApproved, 6 Escalated,
		/// 7 SentToChain, 8 RecordedBySupervisor, 9 Edited (ended early).</summary>
		public int Outcome { get; set; }

		public string OutcomeName { get; set; }

		public string ActorName { get; set; }

		/// <summary>Null unless the caller sees the request's details.</summary>
		public string Note { get; set; }

		public DateTime OccurredOn { get; set; }

		/// <summary>Decided by an Approve Time Off holder outside the approver chain.</summary>
		public bool OutsideChain { get; set; }
	}

	/// <summary>A document attached to a request (no content; download with GetTimeOffFile).</summary>
	public class TimeOffFileResultData
	{
		public int TimeOffRequestFileId { get; set; }

		public string FileName { get; set; }

		public string ContentType { get; set; }

		public int Size { get; set; }

		public DateTime UploadedOn { get; set; }
	}

	public class PreviewTimeOffResult : StandardApiResponseV4Base
	{
		public TimeOffPreviewResultData Data { get; set; }
	}

	/// <summary>What a request would do, before it is sent (the review step).</summary>
	public class TimeOffPreviewResultData
	{
		/// <summary>TimeOffRefusals (0 None: it can be sent). See <see cref="RefusalName"/>.</summary>
		public int Refusal { get; set; }

		/// <summary>None, InvalidRequest, TypeNotFound, NotAMember, NotEnoughNotice, Blackout, TooFarAhead, SlotsFull, Overlaps, ReasonRequired,
		/// NotAllowed, NotPending, SelfApproval, TooLate, TooLong, PartialNotAllowed or DocumentRequired.</summary>
		public string RefusalName { get; set; }

		/// <summary>The request's first moment (UTC), when the dates were valid.</summary>
		public DateTime? StartsOnUtc { get; set; }

		/// <summary>The request's end (UTC, exclusive), when the dates were valid.</summary>
		public DateTime? EndsOnUtc { get; set; }

		public decimal Hours { get; set; }

		public int ShiftDays { get; set; }

		/// <summary>Approved on submission (never for a member's own request whose type requires documentation).</summary>
		public bool AutoApproves { get; set; }

		/// <summary>Routed to the department's approval chain.</summary>
		public bool UsesApprovalChain { get; set; }

		/// <summary>Local dates (yyyy-MM-dd) whose limit is already full; submission is refused when any.</summary>
		public List<string> FullDates { get; set; } = new List<string>();

		/// <summary>Local dates with places left under a limit.</summary>
		public List<TimeOffPlacesLeftResultData> PlacesLeft { get; set; } = new List<TimeOffPlacesLeftResultData>();

		/// <summary>Shift days the member is rostered on in the window.</summary>
		public List<TimeOffRosteredDayResultData> RosteredDays { get; set; } = new List<TimeOffRosteredDayResultData>();

		/// <summary>The type needs a document attached before approval.</summary>
		public bool DocumentRequired { get; set; }
	}

	public class TimeOffPlacesLeftResultData
	{
		/// <summary>yyyy-MM-dd (department-local).</summary>
		public string Date { get; set; }

		public int Places { get; set; }
	}

	public class TimeOffRosteredDayResultData
	{
		public int ShiftDayId { get; set; }

		public string ShiftName { get; set; }

		/// <summary>Department-local start, yyyy-MM-ddTHH:mm:ss (no offset).</summary>
		public string LocalStart { get; set; }

		/// <summary>Department-local end, yyyy-MM-ddTHH:mm:ss (no offset).</summary>
		public string LocalEnd { get; set; }
	}

	/// <summary>The result of SubmitTimeOff, AttachTimeOffFile, CancelTimeOff, EndTimeOffEarly and DecideTimeOff.</summary>
	public class TimeOffActionResult : StandardApiResponseV4Base
	{
		public TimeOffActionResultData Data { get; set; }
	}

	public class TimeOffActionResultData
	{
		public bool Success { get; set; }

		/// <summary>TimeOffRefusals (0 None). See <see cref="TimeOffPreviewResultData.RefusalName"/> for the names.</summary>
		public int Refusal { get; set; }

		public string RefusalName { get; set; }

		/// <summary>The request acted on; null when refused before one existed.</summary>
		public int? TimeOffRequestId { get; set; }

		/// <summary>The request's state afterwards (TimeOffRequestStates); null when no request came back.</summary>
		public int? State { get; set; }

		public string StateName { get; set; }

		/// <summary>SlotsFull: the local dates (yyyy-MM-dd) that were full.</summary>
		public List<string> FullDates { get; set; } = new List<string>();
	}

	public class GetEmployeesOffResult : StandardApiResponseV4Base
	{
		public List<TimeOffEmployeeOffResultData> Data { get; set; } = new List<TimeOffEmployeeOffResultData>();
	}

	/// <summary>A member off in the range: approved time off for everyone; pending and the type only where the caller sees details.</summary>
	public class TimeOffEmployeeOffResultData
	{
		public int TimeOffRequestId { get; set; }

		public string UserId { get; set; }

		public string MemberName { get; set; }

		public int? GroupId { get; set; }

		public string GroupName { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary>yyyy-MM-dd (department-local).</summary>
		public string FirstLocalDate { get; set; }

		/// <summary>yyyy-MM-dd (department-local, inclusive).</summary>
		public string LastLocalDate { get; set; }

		public bool IsPartial { get; set; }

		/// <summary>1 Pending (shown to approvers only) or 2 Approved.</summary>
		public int State { get; set; }

		public string StateName { get; set; }

		/// <summary>Null unless the caller sees the request's details (D14).</summary>
		public string TypeName { get; set; }

		/// <summary>Null unless the caller sees the request's details (D14).</summary>
		public string TypeColor { get; set; }
	}
}
