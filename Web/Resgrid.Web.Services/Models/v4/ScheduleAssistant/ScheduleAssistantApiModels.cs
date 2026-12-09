using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.ScheduleAssistant
{
	// Shifts SM9 AI (Enhanced AI, VS29) for the apps: the callback and schedule assistant. Advisory only, never commits: every draft is
	// applied by the person through the existing routes (Vacancies/FillVacancy, Vacancies/StartCampaign, the shift day). Every route is 404
	// unless the Ai.ScheduleAssistant flag, Ai.Enhanced and the Enhanced AI add-on are on for the department. Moments are UTC.

	public class GetScheduleAssistantAccessResult : StandardApiResponseV4Base
	{
		public ScheduleAssistantAccessResultData Data { get; set; }
	}

	public class ScheduleAssistantAccessResultData
	{
		/// <summary>The department may use the assistant (always true in a 200; the route is 404 otherwise).</summary>
		public bool Enabled { get; set; }

		/// <summary>The caller may draft callback shortlists (Manage Vacancies, 150, or department admin, with Shifts.Vacancies on).</summary>
		public bool CanDraftCallbacks { get; set; }

		/// <summary>The caller may draft schedule proposals (the coverage look-ahead's scope, with Shifts.Coverage on).</summary>
		public bool CanDraftSchedule { get; set; }
	}

	public class DraftCallbackInput
	{
		public int StaffingVacancyId { get; set; }
	}

	public class DraftScheduleInput
	{
		/// <summary>Days ahead, 1–28 (default 14).</summary>
		public int? Days { get; set; }

		public int? GroupId { get; set; }
	}

	public class DraftCallbackResult : StandardApiResponseV4Base
	{
		public DraftCallbackResultData Data { get; set; }
	}

	public class DraftCallbackResultData
	{
		public int StaffingVacancyId { get; set; }

		/// <summary>The model's order and reasons were used (an AI draft); false means the standard campaign order is shown.</summary>
		public bool AiUsed { get; set; }

		/// <summary>Drafted, Unconfigured, BudgetExhausted, Busy, Unavailable, InvalidOutput or NothingToRank.</summary>
		public string AiState { get; set; }

		/// <summary>The AI draft notice (advisory only, nothing changed) or why the standard order is shown; null when there was nothing to order.</summary>
		public string Notice { get; set; }

		public int EligibleCount { get; set; }

		public int SkippedCount { get; set; }

		/// <summary>Keys the model named that it was never shown (left out).</summary>
		public int DroppedKeys { get; set; }

		/// <summary>
		/// A draft offer message for the seat: the localized template with the seat's window (department-local time). Never written by the model
		/// and never a name; null when there is no one to offer the seat to.
		/// </summary>
		public string DraftMessage { get; set; }

		public DateTime GeneratedOn { get; set; }

		public List<CallbackAssistantCandidateResultData> Shortlist { get; set; } = new List<CallbackAssistantCandidateResultData>();
	}

	public class CallbackAssistantCandidateResultData
	{
		public int Rank { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>1-based place in the campaign's own order.</summary>
		public int CampaignPosition { get; set; }

		public bool AvailableWholeWindow { get; set; }

		public bool InVacancyGroup { get; set; }

		public bool LaborWarning { get; set; }

		/// <summary>Hours on duty in the last 14 days; null when the roster could not be read.</summary>
		public double? RecentHours { get; set; }

		/// <summary>The model's one-line reason; null when not drafted or rejected by validation.</summary>
		public string AiReason { get; set; }
	}

	public class DraftScheduleResult : StandardApiResponseV4Base
	{
		public DraftScheduleResultData Data { get; set; }
	}

	public class DraftScheduleResultData
	{
		public bool AiUsed { get; set; }

		public string AiState { get; set; }

		public string Notice { get; set; }

		/// <summary>Every short need of the look-ahead; <see cref="Gaps"/> holds the first ones.</summary>
		public int GapsFound { get; set; }

		public int DroppedKeys { get; set; }

		public DateTime GeneratedOn { get; set; }

		public List<ScheduleGapResultData> Gaps { get; set; } = new List<ScheduleGapResultData>();
	}

	public class ScheduleGapResultData
	{
		public int ShiftDayId { get; set; }

		public int ShiftId { get; set; }

		public string ShiftName { get; set; }

		/// <summary>0 group role, 1 position, 2 minimum complement (ShiftCoverageAlertKinds).</summary>
		public int Kind { get; set; }

		public int? GroupId { get; set; }

		public string GroupName { get; set; }

		public int? RoleId { get; set; }

		public string RoleName { get; set; }

		public int? ShiftPositionId { get; set; }

		public string PositionName { get; set; }

		public int Required { get; set; }

		public int Filled { get; set; }

		public int Shortfall { get; set; }

		public DateTime StartsOn { get; set; }

		public DateTime EndsOn { get; set; }

		/// <summary>An open vacancy already covering the seat (for callers who manage vacancies): fill it or start its callback.</summary>
		public int? StaffingVacancyId { get; set; }

		public List<ScheduleProposalResultData> Proposals { get; set; } = new List<ScheduleProposalResultData>();
	}

	public class ScheduleProposalResultData
	{
		public int Rank { get; set; }

		/// <summary>MoveUp, Swap or Fill.</summary>
		public string Kind { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>Move-up and swap: the shift day the member would leave.</summary>
		public int? SourceShiftDayId { get; set; }

		public int? SourceShiftId { get; set; }

		public string SourceShiftName { get; set; }

		public int? SourceGroupId { get; set; }

		public string SourceGroupName { get; set; }

		public DateTime? SourceStartsOn { get; set; }

		public DateTime? SourceEndsOn { get; set; }

		/// <summary>
		/// Hours the member would work beyond their roster: 0 for a move-up (on duty for the whole gap), the gap's length less the source
		/// tour's for a swap (never below 0), the gap's length for a fill.
		/// </summary>
		public double ExtraHours { get; set; }

		public bool AvailableWholeWindow { get; set; }

		public bool LaborWarning { get; set; }

		public bool CertificationWarning { get; set; }

		public double? RecentHours { get; set; }

		public string AiReason { get; set; }
	}
}
