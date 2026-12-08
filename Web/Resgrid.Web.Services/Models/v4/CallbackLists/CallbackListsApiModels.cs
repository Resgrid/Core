using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.CallbackLists
{
	// Workforce Pro SM6 Hiring Assistant ranking lists (v4, shifts plan §4.11). Moments are UTC; values stored as ints carry a Name beside
	// them. Every route is 404 while Workforce.Pro or Workforce.HiringAssistant is off. Manager reads need Manage Callback Lists (156;
	// department admins always) and stay readable after a lapse; writes also need the add-on in force (402) and the caller's Workforce Pro
	// seat (403). The member routes (GetMyLists, GetMyOfferHistory) answer any current member with their own rows only: never another
	// member's place, hours or charges. Refusals are ProblemDetails with the snake_case HiringErrors in `code`.

	/// <summary>The envelope of every Callback Lists answer.</summary>
	public sealed class CallbackListsApiResult<T> : StandardApiResponseV4Base
	{
		public T Data { get; set; }
	}

	/// <summary>The preset list answer: the presets and the notice every preset shows.</summary>
	public sealed class CallbackListPresetsResult : StandardApiResponseV4Base
	{
		public List<CallbackListPresetData> Data { get; set; } = new List<CallbackListPresetData>();

		/// <summary>Shown wherever a preset or a number from one is offered: the presets are examples, not legal or contract advice.</summary>
		public string LegalNotice { get; set; }
	}

	/// <summary>What the caller may do with ranking lists.</summary>
	public sealed class CallbackListAccessData
	{
		/// <summary>Workforce.Pro and Workforce.HiringAssistant are on (lists can be read).</summary>
		public bool Offered { get; set; }

		/// <summary>The add-on is in force (lists can change, charges are written, ranked campaigns start).</summary>
		public bool Licensed { get; set; }

		/// <summary>Offered but lapsed: lists are read-only.</summary>
		public bool IsReadOnly { get; set; }

		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		public bool HoldsSeat { get; set; }

		/// <summary>Manage Callback Lists (department admins always).</summary>
		public bool HasPermission { get; set; }

		/// <summary>Lists can be managed now: licensed, seated, permitted.</summary>
		public bool CanManage { get; set; }

		/// <summary>Lists can be read by a manager (read-only after a lapse).</summary>
		public bool CanView { get; set; }
	}

	/// <summary>One step of a list's fallback chain.</summary>
	public sealed class CallbackFallbackStepData
	{
		/// <summary>CallbackFallbackKinds: 0 NextList, 1 OncomingShiftList, 2 ForcedHire.</summary>
		public int Kind { get; set; }

		/// <summary>NextList: the list to continue with.</summary>
		public int? CallbackListId { get; set; }
	}

	/// <summary>The whole rule model of a list (CallbackListPolicy). Values are the model's enum ints.</summary>
	public sealed class CallbackListPolicyData
	{
		/// <summary>CallbackListStyles: 0 Rotating, 1 HoursBased, 2 Seniority, 3 Static.</summary>
		public int Style { get; set; }

		/// <summary>CallbackSeedSources: 0 MostSeniorFirst, 1 LeastSeniorFirst.</summary>
		public int SeedSource { get; set; }

		/// <summary>Seniority order by rank first (highest first), then the seniority date (seed order and Seniority-style lists).</summary>
		public bool RankFirst { get; set; }

		/// <summary>CallbackFillKinds flags: 1 Voluntary, 2 Mandatory.</summary>
		public int FillKinds { get; set; } = 1;

		public List<int> RoleIds { get; set; } = new List<int>();

		public List<int> GroupIds { get; set; } = new List<int>();

		/// <summary>SM4 labor class kinds the list applies to (empty: every class).</summary>
		public List<int> LaborClassKinds { get; set; } = new List<int>();

		public int ProbationDays { get; set; }

		public bool UseTiers { get; set; }

		/// <summary>CallbackHoursBases: 0 Charged, 1 ChargedPlusWorked.</summary>
		public int HoursBasis { get; set; }

		/// <summary>CallbackMoveOutcomes flags: 1 Offered, 2 Accepted, 4 Declined, 8 NoAnswer, 16 ContactError, 32 ForcedHire.</summary>
		public int MoveIf { get; set; } = 6;

		/// <summary>CallbackHoursCharges: 0 None, 1 Actual, 2 HighestOffered (each outcome below).</summary>
		public int AcceptedHours { get; set; } = 1;

		public int DeclinedHours { get; set; }

		public int NoAnswerHours { get; set; }

		public int ContactErrorHours { get; set; }

		public int ForcedHireHours { get; set; }

		/// <summary>CallbackResetSchedules: 0 Never, 1 Monthly, 2 Yearly.</summary>
		public int ResetSchedule { get; set; }

		public int ResetMonth { get; set; } = 1;

		public bool ResetKeepsOrder { get; set; }

		/// <summary>CallbackNewMemberPlacements: 0 Bottom, 1 Top, 2 BySeniority, 3 AverageHours.</summary>
		public int NewMemberPlacement { get; set; }

		public List<CallbackFallbackStepData> Fallback { get; set; } = new List<CallbackFallbackStepData>();

		public int? MandatoryListId { get; set; }

		/// <summary>CallbackEscalationModes: 0 None, 1 Notify, 2 Automatic.</summary>
		public int EscalationMode { get; set; }

		public int EscalationLeadHours { get; set; } = 4;

		/// <summary>CallbackAutoStartSources flags: 1 Analyzer, 2 TimeOff.</summary>
		public int AutoStart { get; set; }

		/// <summary>VacancyCampaignModes: 1 Ranked, 2 Posting.</summary>
		public int CampaignMode { get; set; } = 1;

		public int PostingMinutes { get; set; } = 240;
	}

	/// <summary>A list as the managers' index shows it.</summary>
	public sealed class CallbackListData
	{
		public int CallbackListId { get; set; }

		public string Name { get; set; }

		public int Style { get; set; }

		public string StyleName { get; set; }

		public int SeedSource { get; set; }

		public int FillKinds { get; set; }

		public int Priority { get; set; }

		public int? ShiftId { get; set; }

		public string ShiftName { get; set; }

		public bool IsActive { get; set; }

		/// <summary>Send it back with an edit (a stale edit is refused with conflict).</summary>
		public int Version { get; set; }

		public DateTime? LastResetOn { get; set; }

		public DateTime? NextResetOnUtc { get; set; }

		/// <summary>Members placed on the list (index only).</summary>
		public int Members { get; set; }

		/// <summary>Placed members exempt now (index only).</summary>
		public int Exempt { get; set; }

		public DateTime? LastChargedOn { get; set; }

		public CallbackListPolicyData Policy { get; set; }

		public DateTime CreatedOn { get; set; }

		public DateTime? UpdatedOn { get; set; }
	}

	/// <summary>One member's line on a list (managers).</summary>
	public sealed class CallbackListLineData
	{
		/// <summary>1-based place among the members ranked now (0: exempt or not eligible).</summary>
		public int Position { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		public int Tier { get; set; }

		/// <summary>The hours the ordering compares (hours lists).</summary>
		public decimal Hours { get; set; }

		public decimal ChargedHours { get; set; }

		public decimal WorkedHours { get; set; }

		public bool IsExempt { get; set; }

		/// <summary>CallbackExemptReasons: 1 Leave, 2 LightDuty, 3 Training, 4 MemberRequest, 99 Other.</summary>
		public int ExemptReasonCode { get; set; }

		public bool IsIneligible { get; set; }

		public DateTime? LastChargedOn { get; set; }

		public DateTime? SeniorityDate { get; set; }

		/// <summary>The member's place in the seniority order (1: most senior); null when the seniority source left them out.</summary>
		public int? SeniorityPosition { get; set; }

		public string RankName { get; set; }
	}

	/// <summary>A ledger row (managers).</summary>
	public sealed class CallbackChargeData
	{
		public int CallbackListChargeId { get; set; }

		public long Sequence { get; set; }

		public int CallbackListId { get; set; }

		public int ListVersion { get; set; }

		public string UserId { get; set; }

		public string MemberName { get; set; }

		/// <summary>
		/// CallbackChargeKinds: 0 Placed, 1 Offered, 2 Accepted, 3 Declined, 4 NoAnswer, 5 ContactError, 6 ForcedHire, 7 Skipped, 8 Bypassed,
		/// 9 Reset, 10 ManualMove, 11 Removed, 12 Correction.
		/// </summary>
		public int Kind { get; set; }

		public string KindName { get; set; }

		public bool Moves { get; set; }

		public decimal Hours { get; set; }

		/// <summary>Placed: the seed key; ManualMove: the 1-based target place.</summary>
		public long? SortValue { get; set; }

		/// <summary>CallbackChargeFlags: 1 KeepOrder, 2 Void, 4 Reseed, 8 Mandatory, 16 Posting.</summary>
		public int Flags { get; set; }

		public int? StaffingVacancyId { get; set; }

		public int? VacancyCampaignId { get; set; }

		public int? VacancyOfferId { get; set; }

		public int? CallbackListSnapshotId { get; set; }

		public int? CorrectsChargeId { get; set; }

		/// <summary>By kind: VacancySkipReasons, CallbackOverrideReasons, CallbackResetReasons, CallbackCorrectionReasons, CallbackNewMemberPlacements.</summary>
		public int? ReasonCode { get; set; }

		public string ActorUserId { get; set; }

		public string ActorName { get; set; }

		public DateTime OccurredUtc { get; set; }

		public string Hash { get; set; }

		/// <summary>A correction row points at this row.</summary>
		public bool IsCorrected { get; set; }

		public bool IsVoided { get; set; }
	}

	/// <summary>The department's charge ledger chain as last verified (or verified now).</summary>
	public sealed class CallbackChainData
	{
		public bool Verified { get; set; }

		public bool IsBroken { get; set; }

		public long? BrokenAtSequence { get; set; }

		public long Sequence { get; set; }

		public DateTime? VerifiedOn { get; set; }

		public int RowsChecked { get; set; }
	}

	/// <summary>One list with its ranking now, exempt and ineligible members, the newest ledger rows and the caller's access.</summary>
	public sealed class CallbackListDetailData
	{
		public CallbackListData List { get; set; }

		/// <summary>Eligible, not exempt members in rank order.</summary>
		public List<CallbackListLineData> Ranking { get; set; } = new List<CallbackListLineData>();

		/// <summary>Exempt and ineligible members (not offered).</summary>
		public List<CallbackListLineData> Others { get; set; } = new List<CallbackListLineData>();

		public List<CallbackChargeData> Recent { get; set; } = new List<CallbackChargeData>();

		public CallbackChainData Chain { get; set; }

		public DateTime? PeriodStartedOn { get; set; }

		public CallbackListAccessData Access { get; set; }
	}

	public sealed class CallbackListPresetData
	{
		/// <summary>lowest-hours, seniority-rotation, holdover-order, inverse-seniority-forced-hire, overtime-posting (names localized as Preset.{Key}).</summary>
		public string Key { get; set; }

		public CallbackListPolicyData Policy { get; set; }
	}

	public sealed class CallbackPolicyErrorData
	{
		/// <summary>CallbackPolicyErrors value (1..22).</summary>
		public int Code { get; set; }

		/// <summary>The enum name (localized as PolicyError.{Name}).</summary>
		public string Name { get; set; }
	}

	public sealed class CallbackPolicyValidationData
	{
		public bool Valid { get; set; }

		public List<CallbackPolicyErrorData> Errors { get; set; } = new List<CallbackPolicyErrorData>();
	}

	public sealed class CallbackListMemberData
	{
		public int CallbackListMemberId { get; set; }

		public int CallbackListId { get; set; }

		public string UserId { get; set; }

		public int Tier { get; set; }

		public bool IsExempt { get; set; }

		public int ExemptReasonCode { get; set; }
	}

	public sealed class CallbackListSnapshotData
	{
		public int CallbackListSnapshotId { get; set; }

		public int CallbackListId { get; set; }

		public int ListVersion { get; set; }

		/// <summary>CallbackSnapshotPurposes: 0 CampaignStart, 1 ForcedHire, 2 Reset.</summary>
		public int Purpose { get; set; }

		public string PurposeName { get; set; }

		public int? StaffingVacancyId { get; set; }

		public int? VacancyCampaignId { get; set; }

		public long ChargeSequence { get; set; }

		public DateTime TakenOn { get; set; }

		public string TakenByUserId { get; set; }

		public string Hash { get; set; }
	}

	public sealed class CallbackFairnessGapData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public int Position { get; set; }
	}

	/// <summary>A snapshot replayed: the stored order re-ranked, the ledger's agreement and the fairness check against who took the seat.</summary>
	public sealed class CallbackReplayData
	{
		public CallbackListSnapshotData Snapshot { get; set; }

		public bool HashMatches { get; set; }

		public bool OrderMatches { get; set; }

		/// <summary>Null: the ledger was not read.</summary>
		public bool? LedgerMatches { get; set; }

		public bool IsIntact { get; set; }

		/// <summary>Members whose place differs on replay.</summary>
		public List<string> Mismatched { get; set; } = new List<string>();

		public CallbackListPolicyData Policy { get; set; }

		public List<CallbackListLineData> Lines { get; set; } = new List<CallbackListLineData>();

		public List<CallbackChargeData> Charges { get; set; } = new List<CallbackChargeData>();

		/// <summary>Members above the winner with no recorded outcome (empty: fair).</summary>
		public List<CallbackFairnessGapData> Gaps { get; set; } = new List<CallbackFairnessGapData>();

		public string FilledByUserId { get; set; }
	}

	public sealed class HiringRankHoursData
	{
		public int? RankId { get; set; }

		public string RankName { get; set; }

		public int SortWeight { get; set; }

		public int Members { get; set; }

		public decimal HoursOffered { get; set; }

		public decimal HoursCharged { get; set; }
	}

	/// <summary>Fill metrics over a window (vacancies with a ranked, posting or forced-hire fill attempt).</summary>
	public sealed class HiringFillMetricsData
	{
		public DateTime FromUtc { get; set; }

		public DateTime ToUtc { get; set; }

		public int? CallbackListId { get; set; }

		public int Vacancies { get; set; }

		public int Filled { get; set; }

		public int FilledVoluntary { get; set; }

		public int FilledByPosting { get; set; }

		public int ForcedHires { get; set; }

		public int Unfilled { get; set; }

		public decimal? FillRate { get; set; }

		public double? MedianHoursToFill { get; set; }

		public decimal? OffersPerFill { get; set; }

		public int Offers { get; set; }

		public int Accepted { get; set; }

		public int Declined { get; set; }

		public int NoAnswer { get; set; }

		public int ContactErrors { get; set; }

		public int Skipped { get; set; }

		public int Bypassed { get; set; }

		public double? MedianResponseMinutes { get; set; }

		public List<HiringRankHoursData> ByRank { get; set; } = new List<HiringRankHoursData>();
	}

	/// <summary>Equalization of one list: each member's hours this period, the spread and standard deviation.</summary>
	public sealed class CallbackEqualizationData
	{
		public int CallbackListId { get; set; }

		public string ListName { get; set; }

		public DateTime AsOfUtc { get; set; }

		public DateTime? PeriodStartedOn { get; set; }

		public List<CallbackListLineData> Members { get; set; } = new List<CallbackListLineData>();

		public decimal Spread { get; set; }

		public decimal StandardDeviation { get; set; }

		public decimal Average { get; set; }
	}

	// ---- The member's own rows (Omni picklist and offer history) ----

	/// <summary>One of the member's own ledger rows (no actor, hash or seed key).</summary>
	public sealed class MyCallbackChargeData
	{
		public int CallbackListChargeId { get; set; }

		/// <summary>CallbackChargeKinds (see CallbackChargeData.Kind).</summary>
		public int Kind { get; set; }

		public string KindName { get; set; }

		/// <summary>The row sent the member to the bottom of a rotation.</summary>
		public bool Moves { get; set; }

		/// <summary>Hours charged (an adjustment on a correction; may be negative there).</summary>
		public decimal Hours { get; set; }

		/// <summary>CallbackChargeFlags: 1 KeepOrder, 2 Void, 4 Reseed, 8 Mandatory, 16 Posting.</summary>
		public int Flags { get; set; }

		public int? StaffingVacancyId { get; set; }

		public int? VacancyOfferId { get; set; }

		public int? CorrectsChargeId { get; set; }

		public int? ReasonCode { get; set; }

		public DateTime OccurredUtc { get; set; }

		/// <summary>A correction row points at this row.</summary>
		public bool IsCorrected { get; set; }

		/// <summary>A correction voided this row (it counts for nothing).</summary>
		public bool IsVoided { get; set; }
	}

	/// <summary>The member's own place, hours and ledger rows on one list (the picklist): never anyone else's.</summary>
	public sealed class MyCallbackPositionData
	{
		public int CallbackListId { get; set; }

		public string ListName { get; set; }

		/// <summary>CallbackListStyles: 0 Rotating, 1 HoursBased, 2 Seniority, 3 Static.</summary>
		public int Style { get; set; }

		public string StyleName { get; set; }

		/// <summary>CallbackFillKinds flags: 1 Voluntary, 2 Mandatory.</summary>
		public int FillKinds { get; set; }

		/// <summary>1-based place now (0: exempt or not eligible).</summary>
		public int Position { get; set; }

		/// <summary>How many members are ranked now (a count only).</summary>
		public int RankedMembers { get; set; }

		public int Tier { get; set; }

		/// <summary>The member's hours this period (what an hours list compares).</summary>
		public decimal Hours { get; set; }

		public bool IsExempt { get; set; }

		public DateTime? PeriodStartedOn { get; set; }

		/// <summary>The member's own ledger rows on this list, newest first.</summary>
		public List<MyCallbackChargeData> Charges { get; set; } = new List<MyCallbackChargeData>();
	}

	/// <summary>One of the member's past offers (or forced hires) with the list and charge it was made at.</summary>
	public sealed class MyOfferHistoryData
	{
		/// <summary>Null for a forced hire (no offer was made).</summary>
		public int? VacancyOfferId { get; set; }

		/// <summary>VacancyOfferStatuses: 0 Queued, 1 Sent, 2 Accepted, 3 Declined, 4 NoAnswer, 5 Bounced, 6 Skipped, 7 Withdrawn, 8 TooLate, 9 Bid, 10 NotAwarded.</summary>
		public int? OfferStatus { get; set; }

		public string OfferStatusName { get; set; }

		public DateTime? SentOn { get; set; }

		public DateTime? RespondedOn { get; set; }

		/// <summary>The member's own 1-based place on the list in the snapshot the offer was made from.</summary>
		public int? ListRank { get; set; }

		public int CallbackListId { get; set; }

		public string ListName { get; set; }

		public int? StaffingVacancyId { get; set; }

		public int? ShiftId { get; set; }

		public string ShiftName { get; set; }

		public int? RoleId { get; set; }

		public string RoleName { get; set; }

		public int? DepartmentGroupId { get; set; }

		public string GroupName { get; set; }

		public DateTime? StartsOnUtc { get; set; }

		public DateTime? EndsOnUtc { get; set; }

		/// <summary>The ledger row (see MyCallbackChargeData.Kind).</summary>
		public int CallbackListChargeId { get; set; }

		public int ChargeKind { get; set; }

		public string ChargeKindName { get; set; }

		public decimal ChargeHours { get; set; }

		public bool ChargeMoves { get; set; }

		public int? ChargeReasonCode { get; set; }

		public DateTime ChargedOnUtc { get; set; }
	}

	// ---- Inputs ----

	public sealed class SaveCallbackListInput
	{
		/// <summary>0: a new list.</summary>
		public int CallbackListId { get; set; }

		/// <summary>The version read (an edit of a stale read is refused with conflict).</summary>
		public int Version { get; set; }

		public string Name { get; set; }

		public int Priority { get; set; }

		public int? ShiftId { get; set; }

		/// <summary>The whole policy; null with a PresetKey starts a new list from the preset.</summary>
		public CallbackListPolicyData Policy { get; set; }

		public string PresetKey { get; set; }
	}

	public sealed class ValidateCallbackPolicyInput
	{
		/// <summary>The list's own id (0 when new): a fallback step naming it is refused.</summary>
		public int CallbackListId { get; set; }

		public CallbackListPolicyData Policy { get; set; }
	}

	public sealed class SetCallbackListActiveInput
	{
		public int CallbackListId { get; set; }

		public bool Active { get; set; }
	}

	public sealed class SetCallbackListMemberInput
	{
		public int CallbackListId { get; set; }

		public string UserId { get; set; }

		/// <summary>1-based tier (tiered call lists).</summary>
		public int Tier { get; set; } = 1;

		public bool Exempt { get; set; }

		/// <summary>CallbackExemptReasons (required when Exempt).</summary>
		public int ExemptReasonCode { get; set; }
	}

	public sealed class MoveCallbackListMemberInput
	{
		public int CallbackListId { get; set; }

		public string UserId { get; set; }

		/// <summary>The 1-based target place (rotating and static lists).</summary>
		public int Position { get; set; }

		/// <summary>CallbackOverrideReasons: 1 SupervisorChoice, 2 QualificationNeed, 3 ContinuityOfAssignment, 4 MemberRequest, 5 ContractRequirement, 99 Other.</summary>
		public int ReasonCode { get; set; }
	}

	public sealed class ResetCallbackListInput
	{
		public int CallbackListId { get; set; }
	}

	public sealed class CorrectCallbackChargeInput
	{
		public int CallbackListChargeId { get; set; }

		/// <summary>The corrected row counts for nothing.</summary>
		public bool Void { get; set; }

		/// <summary>Not void: the hours adjustment (non-zero; the row's hours never go below zero).</summary>
		public decimal HoursDelta { get; set; }

		/// <summary>CallbackCorrectionReasons: 1 RecordedInError, 2 WrongHours, 3 GrievanceSettlement, 99 Other.</summary>
		public int ReasonCode { get; set; }
	}
}
