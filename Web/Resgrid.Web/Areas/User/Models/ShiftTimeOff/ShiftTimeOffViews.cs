using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.ShiftTimeOff
{
	/// <summary>Small display rules shared by the time-off views.</summary>
	public static class TimeOffDisplay
	{
		/// <summary>The type's colour when it is a plain #rrggbb (it goes into a style attribute); null otherwise.</summary>
		public static string SafeColor(string color)
		{
			var c = color?.Trim();
			if (string.IsNullOrEmpty(c) || c.Length != 7 || c[0] != '#')
				return null;
			for (var i = 1; i < c.Length; i++)
			{
				if (!Uri.IsHexDigit(c[i]))
					return null;
			}
			return c;
		}

		/// <summary>The label class of a request state's badge.</summary>
		public static string StateClass(int state) => state switch
		{
			(int)TimeOffRequestStates.Pending => "label-warning",
			(int)TimeOffRequestStates.Approved => "label-primary",
			(int)TimeOffRequestStates.Denied => "label-danger",
			_ => "label-default"
		};

		/// <summary>
		/// The category to show beside a type's name, or null when it would only repeat it (the seeded types are named after their
		/// category, which read "Vacation Vacation").
		/// </summary>
		public static string CategoryBesideName(string typeName, string categoryName)
		{
			if (string.IsNullOrWhiteSpace(categoryName))
				return null;
			return string.Equals(typeName?.Trim(), categoryName.Trim(), StringComparison.CurrentCultureIgnoreCase) ? null : categoryName;
		}
	}

	/// <summary>Heading, section strip and banners of the time-off pages (Shifts SM4), built once per request by the controller.</summary>
	public sealed class TimeOffShellView
	{
		public bool IsDepartmentAdmin { get; set; }

		/// <summary>The member decides time off for someone (Approve Time Off, department admin, a policy approver) or has requests waiting.</summary>
		public bool ShowApprovals { get; set; }

		public int PendingApprovals { get; set; }

		public string Message { get; set; }

		public string Error { get; set; }
	}

	/// <summary>One request in a list (My time off, the approval queue).</summary>
	public sealed class TimeOffRequestRow
	{
		public int TimeOffRequestId { get; set; }
		public string MemberName { get; set; }

		/// <summary>Null when the reader may not see the type (D14).</summary>
		public string TypeName { get; set; }

		public string TypeColor { get; set; }
		public string Dates { get; set; }
		public string Days { get; set; }
		public string Hours { get; set; }
		public int ShiftDays { get; set; }
		public int State { get; set; }
		public string SubmittedOn { get; set; }
		public bool Escalated { get; set; }
		public bool HasDocument { get; set; }
		public bool CanWithdraw { get; set; }
		public bool CanCancel { get; set; }

		/// <summary>Approval queue: deciding would be outside the approver chain (audited).</summary>
		public bool OutsideChain { get; set; }

		/// <summary>Routed to the department's approval chain (approvals engine).</summary>
		public int? ApprovalRequestId { get; set; }

		/// <summary>
		/// The reader may open the chain request (Approvals/View): a department admin, or someone the approvals engine shows it to (submitter,
		/// step holder, signer). An approver outside the chain sees the request here but gets no link the engine would answer with a 404.
		/// </summary>
		public bool CanOpenApproval { get; set; }

		public bool IsUpcoming { get; set; }
	}

	public sealed class TimeOffIndexView
	{
		public List<TimeOffRequestRow> Upcoming { get; set; } = new List<TimeOffRequestRow>();
		public List<TimeOffRequestRow> Past { get; set; } = new List<TimeOffRequestRow>();
		public int PastDays { get; set; }
		public string MemberCancelRule { get; set; }
	}

	/// <summary>What the request form posts (strings for dates and times: parsed invariant, never with the UI culture).</summary>
	public sealed class TimeOffRequestInput
	{
		/// <summary>The member the time off is for; blank for yourself.</summary>
		public string UserId { get; set; }

		public int TimeOffTypeId { get; set; }

		/// <summary>yyyy-MM-dd.</summary>
		public string StartDate { get; set; }

		/// <summary>yyyy-MM-dd.</summary>
		public string EndDate { get; set; }

		public bool IsPartial { get; set; }

		/// <summary>yyyy-MM-dd.</summary>
		public string PartialDate { get; set; }

		/// <summary>HH:mm.</summary>
		public string FromTime { get; set; }

		/// <summary>HH:mm.</summary>
		public string ToTime { get; set; }

		public string Reason { get; set; }
	}

	/// <summary>A type as the request form offers it, with its rules spelled out.</summary>
	public sealed class TimeOffTypeChoice
	{
		public TimeOffType Type { get; set; }
		public string CategoryName { get; set; }
		public List<string> Rules { get; set; } = new List<string>();
	}

	public sealed class TimeOffNewView
	{
		public TimeOffRequestInput Input { get; set; } = new TimeOffRequestInput();
		public List<TimeOffTypeChoice> Types { get; set; } = new List<TimeOffTypeChoice>();

		/// <summary>Members the user may record time off for (themselves first); empty when they may record only their own.</summary>
		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();

		public string Today { get; set; }
		public string Error { get; set; }
	}

	public sealed class TimeOffReviewView
	{
		public TimeOffRequestInput Input { get; set; }
		public TimeOffType Type { get; set; }
		public string CategoryName { get; set; }
		public string MemberName { get; set; }
		public bool ForSomeoneElse { get; set; }
		public string Dates { get; set; }
		public string Days { get; set; }
		public string Hours { get; set; }
		public int ShiftDays { get; set; }
		public List<string> RosteredDays { get; set; } = new List<string>();
		public List<string> FullDates { get; set; } = new List<string>();
		public List<KeyValuePair<string, int>> PlacesLeft { get; set; } = new List<KeyValuePair<string, int>>();
		public bool AutoApproves { get; set; }
		public bool UsesApprovalChain { get; set; }
		public bool DocumentRequired { get; set; }

		/// <summary>Null when the request can be sent.</summary>
		public string Refusal { get; set; }

		/// <summary>
		/// The chosen document could not be taken (too big, wrong kind, unreadable): shown beside the file picker. The request itself can
		/// still be sent, so this is not a <see cref="Refusal"/>.
		/// </summary>
		public string UploadError { get; set; }

		public int MaxFileMegabytes { get; set; }
	}

	public sealed class TimeOffHistoryRow
	{
		public string When { get; set; }
		public string Outcome { get; set; }
		public string ActorName { get; set; }
		public string Note { get; set; }
		public bool OutsideChain { get; set; }
	}

	public sealed class TimeOffFileRow
	{
		public int TimeOffRequestFileId { get; set; }
		public string FileName { get; set; }
		public string Size { get; set; }
		public string UploadedOn { get; set; }
	}

	public sealed class TimeOffDetailView
	{
		public TimeOffRequestView View { get; set; }
		public string MemberName { get; set; }
		public bool IsOwn { get; set; }
		public string Dates { get; set; }
		public string Days { get; set; }
		public string Hours { get; set; }
		public int ShiftDays { get; set; }
		public int State { get; set; }
		public string SubmittedOn { get; set; }
		public string SubmittedBy { get; set; }
		public string DecidedOn { get; set; }
		public string TypeName { get; set; }
		public string TypeColor { get; set; }
		public string CategoryName { get; set; }
		public bool DocumentRequired { get; set; }
		public List<TimeOffHistoryRow> History { get; set; } = new List<TimeOffHistoryRow>();
		public List<TimeOffFileRow> Files { get; set; } = new List<TimeOffFileRow>();
		public int MaxFileMegabytes { get; set; }

		/// <summary>The reader may open the chain request (see <see cref="TimeOffRequestRow.CanOpenApproval"/>).</summary>
		public bool ShowApprovalLink { get; set; }
	}

	public sealed class TimeOffApprovalsView
	{
		public List<TimeOffRequestRow> Rows { get; set; } = new List<TimeOffRequestRow>();
	}

	public sealed class TimeOffOffRow
	{
		public int TimeOffRequestId { get; set; }
		public string MemberName { get; set; }
		public string GroupName { get; set; }

		/// <summary>Partial: the hours that day; null for a whole day.</summary>
		public string Hours { get; set; }

		public bool Pending { get; set; }

		/// <summary>Null unless the reader sees details (D14): everyone else sees "Off".</summary>
		public string TypeName { get; set; }

		public string TypeColor { get; set; }
	}

	public sealed class TimeOffOffDay
	{
		public string Label { get; set; }
		public bool IsToday { get; set; }
		public bool IsWeekend { get; set; }
		public List<TimeOffOffRow> Entries { get; set; } = new List<TimeOffOffRow>();
	}

	public sealed class TimeOffOffView
	{
		/// <summary>yyyy-MM-dd.</summary>
		public string From { get; set; }

		/// <summary>yyyy-MM-dd.</summary>
		public string To { get; set; }

		public int MaxRangeDays { get; set; }
		public List<TimeOffOffDay> Days { get; set; } = new List<TimeOffOffDay>();
		public string Error { get; set; }
	}

	/// <summary>The type form. PayCodeId and AccrualBankTypeId belong to Workforce Pro SM7 and are never posted here.</summary>
	public sealed class TimeOffTypeInput
	{
		public int TimeOffTypeId { get; set; }
		public string Name { get; set; }
		public string Code { get; set; }
		public string Color { get; set; }
		public int Category { get; set; }
		public bool IsPaid { get; set; }
		public bool CountsAsHoursWorked { get; set; }
		public bool RequiresApproval { get; set; } = true;
		public int MinNoticeHours { get; set; }
		public bool RequiresDocumentation { get; set; }
		public bool RequiresReason { get; set; }
		public bool PausesTraining { get; set; }
		public bool ExemptFromLimits { get; set; }
		public bool AllowPartialDay { get; set; } = true;
		public int? StaffingLevel { get; set; }
		public int? ReturnStaffingLevel { get; set; }
		public int SortOrder { get; set; }

		public static TimeOffTypeInput From(TimeOffType type) => type == null ? new TimeOffTypeInput() : new TimeOffTypeInput
		{
			TimeOffTypeId = type.TimeOffTypeId, Name = type.Name, Code = type.Code, Color = type.Color, Category = type.Category, IsPaid = type.IsPaid,
			CountsAsHoursWorked = type.CountsAsHoursWorked, RequiresApproval = type.RequiresApproval, MinNoticeHours = type.MinNoticeHours,
			RequiresDocumentation = type.RequiresDocumentation, RequiresReason = type.RequiresReason, PausesTraining = type.PausesTraining,
			ExemptFromLimits = type.ExemptFromLimits, AllowPartialDay = type.AllowPartialDay, StaffingLevel = type.StaffingLevel,
			ReturnStaffingLevel = type.ReturnStaffingLevel, SortOrder = type.SortOrder
		};
	}

	public sealed class TimeOffTypeRow
	{
		public TimeOffType Type { get; set; }
		public string CategoryName { get; set; }
		public string StaffingName { get; set; }
		public string ReturnStaffingName { get; set; }
	}

	public sealed class TimeOffTypesView
	{
		public List<TimeOffTypeRow> Types { get; set; } = new List<TimeOffTypeRow>();

		/// <summary>The form: a type being edited, or a new one (TimeOffTypeId 0) prefilled from its category's defaults.</summary>
		public TimeOffTypeInput Edit { get; set; }

		public List<SelectListItem> Categories { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> StaffingLevels { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> ReturnStaffingLevels { get; set; } = new List<SelectListItem>();
		public string Error { get; set; }
	}

	/// <summary>The policy form. Numbers are strings so a blank means "no limit" and a decimal never binds with the UI culture.</summary>
	public sealed class TimeOffPolicyInput
	{
		public int TimeOffPolicyId { get; set; }

		/// <summary>Null (or 0) for the department default.</summary>
		public int? DepartmentGroupId { get; set; }

		public int ApprovalMode { get; set; }
		public bool GroupAdminsApprove { get; set; } = true;
		public List<int> ApproverRoleIds { get; set; } = new List<int>();
		public string EscalateAfterHours { get; set; }
		public string MaxOffPerDay { get; set; }
		public string MaxOffPerShiftDay { get; set; }
		public string MaxAdvanceDays { get; set; }
		public string MaxRequestDays { get; set; }
		public string AutoApproveMaxHours { get; set; }
		public string MemberCancelUntilHours { get; set; }
	}

	public sealed class TimeOffBlackoutInput
	{
		public int TimeOffPolicyId { get; set; }

		/// <summary>yyyy-MM-dd.</summary>
		public string StartDate { get; set; }

		/// <summary>yyyy-MM-dd.</summary>
		public string EndDate { get; set; }

		public string Label { get; set; }
	}

	public sealed class TimeOffBlackoutRow
	{
		public int TimeOffBlackoutId { get; set; }
		public string Dates { get; set; }
		public string Label { get; set; }
	}

	public sealed class TimeOffPolicyRow
	{
		public TimeOffPolicy Policy { get; set; }
		public string Scope { get; set; }
		public string Mode { get; set; }
		public string Approvers { get; set; }
		public List<string> Limits { get; set; } = new List<string>();
		public int Blackouts { get; set; }
	}

	public sealed class TimeOffPoliciesView
	{
		public List<TimeOffPolicyRow> Policies { get; set; } = new List<TimeOffPolicyRow>();
		public bool HasDepartmentPolicy { get; set; }

		/// <summary>The form: a policy being edited or a new one; null shows none.</summary>
		public TimeOffPolicyInput Edit { get; set; }

		public string EditScope { get; set; }

		/// <summary>Groups that have no policy yet (plus the edited policy's own).</summary>
		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();

		public List<SelectListItem> Roles { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Modes { get; set; } = new List<SelectListItem>();
		public List<TimeOffBlackoutRow> Blackouts { get; set; } = new List<TimeOffBlackoutRow>();
		public TimeOffBlackoutInput NewBlackout { get; set; } = new TimeOffBlackoutInput();
		public string Error { get; set; }
	}
}
