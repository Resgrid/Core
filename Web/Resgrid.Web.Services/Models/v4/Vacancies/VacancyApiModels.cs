using System;
using System.Collections.Generic;
using Resgrid.Web.Services.Models.v4.LaborRules;

namespace Resgrid.Web.Services.Models.v4.Vacancies
{
	// Shifts SM5 vacancies and first-come callbacks (v4). Moments are UTC. Every route is 404 while the department's Shifts.Vacancies flag or
	// the Shifts module is off. Offer tokens are secrets: a member sees only their own (My offers); managers never see them.

	public class GetVacanciesResult : StandardApiResponseV4Base
	{
		public List<VacancyData> Data { get; set; } = new List<VacancyData>();
	}

	public class VacancyData
	{
		public int StaffingVacancyId { get; set; }

		public int? ShiftId { get; set; }

		public string ShiftName { get; set; }

		public int? ShiftDayId { get; set; }

		public int? ShiftPositionId { get; set; }

		public int? RoleId { get; set; }

		public string RoleName { get; set; }

		public int? DepartmentGroupId { get; set; }

		public string GroupName { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary>VacancyCauses: 0 Absence, 1 Understaffed, 2 Deployment, 3 Upstaff, 4 Event.</summary>
		public int Cause { get; set; }

		public string CauseName { get; set; }

		/// <summary>VacancySources: 0 Manual, 1 Analyzer, 2 TimeOff, 3 Deployment.</summary>
		public int Source { get; set; }

		public string SourceName { get; set; }

		/// <summary>VacancyStatuses: 0 Open, 1 Offering, 2 Filled, 3 Cancelled, 4 Expired.</summary>
		public int Status { get; set; }

		public string StatusName { get; set; }

		public int? VacancyCampaignId { get; set; }

		public string ReplacesUserId { get; set; }

		public string ReplacesName { get; set; }

		public string FilledByUserId { get; set; }

		public string FilledByName { get; set; }

		/// <summary>VacancyFillMethods: 0 Offer, 1 Manual, 2 ForcedHire.</summary>
		public int? FilledVia { get; set; }

		public DateTime? FilledOn { get; set; }

		/// <summary>VacancyReasonCodes (cancel reason).</summary>
		public int? ReasonCode { get; set; }

		public DateTime CreatedOn { get; set; }
	}

	public class GetVacancyResult : StandardApiResponseV4Base
	{
		public VacancyDetailData Data { get; set; }
	}

	public class VacancyDetailData
	{
		public VacancyData Vacancy { get; set; }

		public List<VacancyCampaignData> Campaigns { get; set; } = new List<VacancyCampaignData>();

		public List<VacancyOfferData> Offers { get; set; } = new List<VacancyOfferData>();

		/// <summary>The vacancy's offer log rows in sequence order (read-only evidence).</summary>
		public List<VacancyOfferEventData> Log { get; set; } = new List<VacancyOfferEventData>();

		public VacancyChainData Chain { get; set; }

		public bool CanManage { get; set; }
	}

	public class VacancyCampaignData
	{
		public int VacancyCampaignId { get; set; }

		/// <summary>VacancyCampaignModes: 0 FirstValidAccept.</summary>
		public int Mode { get; set; }

		/// <summary>VacancyCampaignStatuses: 0 Running, 1 Filled, 2 Stopped, 3 Exhausted, 4 CapReached, 5 Expired.</summary>
		public int Status { get; set; }

		public string StatusName { get; set; }

		/// <summary>OutreachChannels flags: 1 Push, 2 Sms, 4 Voice, 8 Email.</summary>
		public int Channels { get; set; }

		public int WaveSize { get; set; }

		public int WaveMinutes { get; set; }

		public int OfferMinutes { get; set; }

		public int CurrentWave { get; set; }

		public DateTime? NextWaveOnUtc { get; set; }

		public bool RespectQuietHours { get; set; }

		public int? SmsCap { get; set; }

		public int? VoiceCap { get; set; }

		public int EstimatedSms { get; set; }

		public int EstimatedVoice { get; set; }

		public int SmsSent { get; set; }

		public int VoiceCalls { get; set; }

		public int EmailsSent { get; set; }

		public int PushesSent { get; set; }

		public DateTime StartedOn { get; set; }

		public string StartedByUserId { get; set; }

		public DateTime? EndedOn { get; set; }

		public int? ReasonCode { get; set; }
	}

	public class VacancyOfferData
	{
		public int VacancyOfferId { get; set; }

		public int VacancyCampaignId { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		public int Wave { get; set; }

		public int ListPosition { get; set; }

		/// <summary>VacancyOfferStatuses: 0 Queued, 1 Sent, 2 Accepted, 3 Declined, 4 NoAnswer, 5 Bounced, 6 Skipped, 7 Withdrawn, 8 TooLate.</summary>
		public int Status { get; set; }

		public string StatusName { get; set; }

		/// <summary>VacancySkipReasons: 0 None, 1 NotQualified, 2 NotRested, 3 OnLeave, 4 Conflict, 5 Excluded, 6 Unavailable, 7 NoChannel.</summary>
		public int SkipReason { get; set; }

		public string SkipReasonName { get; set; }

		public int ChannelsSent { get; set; }

		public DateTime? SentOn { get; set; }

		public DateTime? ExpiresOn { get; set; }

		public DateTime? RespondedOn { get; set; }

		/// <summary>OutreachResponseChannels: 0 Push, 1 Sms, 2 Voice, 3 Web, 4 Omni, 5 Api.</summary>
		public int? ResponseChannel { get; set; }
	}

	public class VacancyOfferEventData
	{
		public long Sequence { get; set; }

		public int? VacancyCampaignId { get; set; }

		public int? VacancyOfferId { get; set; }

		/// <summary>VacancyOfferActions (VacancyOpened 0 … Correction 16).</summary>
		public int Action { get; set; }

		public string ActionName { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		public int? Channel { get; set; }

		public int? Wave { get; set; }

		public int? ListPosition { get; set; }

		public int? ReasonCode { get; set; }

		public string ActorUserId { get; set; }

		public DateTime OccurredUtc { get; set; }

		public string Hash { get; set; }

		/// <summary>The row's own hash no longer matches its content.</summary>
		public bool Tampered { get; set; }
	}

	public class VacancyChainData
	{
		/// <summary>The department's offer log has been verified at least once.</summary>
		public bool Verified { get; set; }

		public bool IsBroken { get; set; }

		public long? BrokenAtSequence { get; set; }

		public long Sequence { get; set; }

		public DateTime? VerifiedOn { get; set; }
	}

	public class OpenVacancyInput
	{
		/// <summary>A shift day sets the window, the shift and (with a position) the role and group; else StartsOnUtc and EndsOnUtc.</summary>
		public int? ShiftDayId { get; set; }

		public int? ShiftPositionId { get; set; }

		public int? RoleId { get; set; }

		public int? DepartmentGroupId { get; set; }

		public DateTime? StartsOnUtc { get; set; }

		public DateTime? EndsOnUtc { get; set; }

		/// <summary>VacancyCauses (default Understaffed).</summary>
		public int? Cause { get; set; }

		public string ReplacesUserId { get; set; }
	}

	public class CampaignOptionsInput
	{
		public int StaffingVacancyId { get; set; }

		/// <summary>OutreachChannels flags; the delivery policy's defaults when null (push is always kept).</summary>
		public int? Channels { get; set; }

		public int? WaveSize { get; set; }

		public int? WaveMinutes { get; set; }

		public int? OfferMinutes { get; set; }

		public bool? RespectQuietHours { get; set; }

		public int? SmsCap { get; set; }

		public int? VoiceCap { get; set; }
	}

	public class VacancyReasonInput
	{
		public int StaffingVacancyId { get; set; }

		/// <summary>VacancyReasonCodes: 1 NoLongerNeeded, 2 CoveredAnotherWay, 3 CreatedInError, 4 MemberReturned, 5 ShiftChanged, 6 SupervisorAssigned, 99 Other.</summary>
		public int ReasonCode { get; set; }
	}

	public class FillVacancyInput
	{
		public int StaffingVacancyId { get; set; }

		public string UserId { get; set; }

		/// <summary>VacancyReasonCodes (why it was filled by hand).</summary>
		public int ReasonCode { get; set; }

		/// <summary>A labor rule override reason, when a rule needs one (labor_rule_reason_required).</summary>
		public string LaborRuleReason { get; set; }
	}

	public class PreviewCampaignResult : StandardApiResponseV4Base
	{
		public PreviewCampaignResultData Data { get; set; }
	}

	public class PreviewCampaignResultData
	{
		public bool Success { get; set; }

		/// <summary>snake_case VacancyErrors when refused (not_open, campaign_running, already_started, roster_unavailable…).</summary>
		public string Error { get; set; }

		public CampaignPreviewData Preview { get; set; }
	}

	public class CampaignPreviewData
	{
		public int StaffingVacancyId { get; set; }

		public int Channels { get; set; }

		public int WaveSize { get; set; }

		public int WaveMinutes { get; set; }

		public int OfferMinutes { get; set; }

		public bool RespectQuietHours { get; set; }

		public int Waves { get; set; }

		public DateTime FirstWaveOnUtc { get; set; }

		public DateTime? LastWaveOnUtc { get; set; }

		/// <summary>The members who would be offered the seat, in campaign order.</summary>
		public List<CampaignCandidateData> Candidates { get; set; } = new List<CampaignCandidateData>();

		/// <summary>The members left out, each with the reason.</summary>
		public List<CampaignCandidateData> Skipped { get; set; } = new List<CampaignCandidateData>();

		public int EstimatedPushes { get; set; }

		public int EstimatedSms { get; set; }

		public int EstimatedVoice { get; set; }

		public int EstimatedEmails { get; set; }

		public int SmsCap { get; set; }

		public int VoiceCap { get; set; }

		public int? MonthlySmsRemaining { get; set; }

		public int? MonthlyVoiceRemaining { get; set; }

		public bool QuietNow { get; set; }

		public bool SmsCapped { get; set; }

		public bool VoiceCapped { get; set; }
	}

	public class CampaignCandidateData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public int ListPosition { get; set; }

		public int Wave { get; set; }

		public int SkipReason { get; set; }

		public string SkipReasonName { get; set; }

		public int ReachableChannels { get; set; }

		public int Channels { get; set; }

		public bool AvailableWholeWindow { get; set; }

		public bool InVacancyGroup { get; set; }

		public bool LaborWarning { get; set; }
	}

	public class VacancyActionResult : StandardApiResponseV4Base
	{
		public VacancyActionResultData Data { get; set; }
	}

	public class VacancyActionResultData
	{
		public bool Success { get; set; }

		/// <summary>snake_case VacancyErrors when refused.</summary>
		public string Error { get; set; }

		public int? StaffingVacancyId { get; set; }

		public int? VacancyCampaignId { get; set; }

		/// <summary>The vacancy's (or campaign's) status after the action.</summary>
		public int? Status { get; set; }

		/// <summary>Fill by hand stopped by a labor rule: a reason lets the caller go ahead (send LaborRuleReason).</summary>
		public bool NeedsReason { get; set; }

		/// <summary>The labor rule findings that stopped a fill by hand (or warned on one that went ahead).</summary>
		public List<LaborRuleFindingData> Findings { get; set; } = new List<LaborRuleFindingData>();
	}

	public class GetMyOffersResult : StandardApiResponseV4Base
	{
		public List<MyOfferData> Data { get; set; } = new List<MyOfferData>();
	}

	public class MyOfferData
	{
		public int VacancyOfferId { get; set; }

		public int StaffingVacancyId { get; set; }

		/// <summary>The member's own offer token (the push code is "VO:" + token).</summary>
		public string Token { get; set; }

		public string PushCode { get; set; }

		public DateTime? SentOn { get; set; }

		public DateTime? ExpiresOn { get; set; }

		public int? ShiftId { get; set; }

		public string ShiftName { get; set; }

		public int? ShiftDayId { get; set; }

		public int? ShiftPositionId { get; set; }

		public int? RoleId { get; set; }

		public string RoleName { get; set; }

		public int? DepartmentGroupId { get; set; }

		public string GroupName { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public int Cause { get; set; }
	}

	public class RespondToOfferInput
	{
		/// <summary>The offer id (web, Omni); or the token the push carried ("VO:{token}" or the bare token).</summary>
		public int? VacancyOfferId { get; set; }

		public string Token { get; set; }

		public bool Accept { get; set; }
	}

	public class RespondToOfferResult : StandardApiResponseV4Base
	{
		public OfferResponseData Data { get; set; }
	}

	public class OfferResponseData
	{
		/// <summary>snake_case OfferResponseOutcomes: filled, declined, too_late, expired, already_answered, not_found, blocked, conflict.</summary>
		public string Outcome { get; set; }

		public int? StaffingVacancyId { get; set; }

		public DateTime? StartsOnUtc { get; set; }

		public DateTime? EndsOnUtc { get; set; }

		public string Label { get; set; }
	}
}
