using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Model.Hiring
{
	// Workforce Pro SM6 Hiring Assistant service models (shifts plan §4.11, SM6): access, outcomes, list views, the member picklist, forced
	// hire, ranked and posting campaigns, and the fill and equalization metrics SM9 reads.

	/// <summary>Why a Hiring Assistant action was refused.</summary>
	public enum HiringErrors
	{
		None = 0,
		/// <summary>Workforce Pro or the Workforce.HiringAssistant flag is off for the department (not offered).</summary>
		Unavailable = 1,
		/// <summary>Offered, but the add-on lapsed: lists are read-only (D34).</summary>
		WorkforceProRequired = 2,
		/// <summary>The acting member holds no Workforce Pro seat (D33).</summary>
		SeatRequired = 3,
		/// <summary>The member lacks Manage Callback Lists (or Manage Vacancies for campaigns).</summary>
		NotAllowed = 4,
		NotFound = 5,
		/// <summary>The policy failed validation; see <see cref="HiringOutcome{T}.PolicyErrors"/>.</summary>
		InvalidPolicy = 6,
		InvalidName = 7,
		/// <summary>The list changed since it was read (version mismatch).</summary>
		Conflict = 8,
		InvalidMember = 9,
		/// <summary>A reason code is needed and none or an unknown one was given.</summary>
		InvalidReason = 10,
		/// <summary>A member may not correct their own charge.</summary>
		OwnCharge = 11,
		InvalidPosition = 12,
		/// <summary>The SM5 vacancy action refused; see <see cref="HiringOutcome{T}.VacancyError"/>.</summary>
		Vacancy = 13,
		/// <summary>Nobody on the mandatory list (or chosen) can be forced to the seat.</summary>
		NoCandidates = 14,
		/// <summary>The list does not apply to this vacancy (fill kind, roles, groups).</summary>
		ListMismatch = 15,
		/// <summary>The list is archived.</summary>
		Inactive = 16
	}

	/// <summary>The result of a Hiring Assistant action.</summary>
	public sealed class HiringOutcome<T>
	{
		public HiringErrors Error { get; set; }

		public T Value { get; set; }

		public List<CallbackPolicyErrors> PolicyErrors { get; set; } = new List<CallbackPolicyErrors>();

		public VacancyErrors VacancyError { get; set; }

		/// <summary>A labor rule stopped the forced hire: the findings, and whether a reason lets the actor go ahead.</summary>
		public LaborRuleGate LaborGate { get; set; }

		public bool Succeeded => Error == HiringErrors.None;

		public static HiringOutcome<T> Ok(T value) => new HiringOutcome<T> { Value = value };

		public static HiringOutcome<T> Fail(HiringErrors error) => new HiringOutcome<T> { Error = error };

		public static HiringOutcome<T> Invalid(IEnumerable<CallbackPolicyErrors> errors) =>
			new HiringOutcome<T> { Error = HiringErrors.InvalidPolicy, PolicyErrors = (errors ?? Enumerable.Empty<CallbackPolicyErrors>()).ToList() };

		public static HiringOutcome<T> FromVacancy(VacancyErrors error, LaborRuleGate gate = null) =>
			new HiringOutcome<T> { Error = HiringErrors.Vacancy, VacancyError = error, LaborGate = gate };
	}

	/// <summary>What the member may do with ranking lists.</summary>
	public sealed class CallbackListAccess
	{
		/// <summary>Workforce.Pro and Workforce.HiringAssistant are on (lists can be read).</summary>
		public bool Offered { get; set; }

		/// <summary>The add-on is in force (lists can change, charges are written, ranked campaigns start).</summary>
		public bool Licensed { get; set; }

		public bool IsReadOnly => Offered && !Licensed;

		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>The member holds a Workforce Pro seat.</summary>
		public bool HoldsSeat { get; set; }

		/// <summary>Manage Callback Lists (department admins always).</summary>
		public bool HasPermission { get; set; }

		/// <summary>Lists can be managed now: licensed, seated, permitted.</summary>
		public bool CanManage => Licensed && HoldsSeat && HasPermission;

		/// <summary>Lists can be read by a manager (read-only after a lapse).</summary>
		public bool CanView => Offered && HasPermission;

		/// <summary>The code the refusal maps to, when <see cref="CanManage"/> is false.</summary>
		public HiringErrors ManageRefusal => !Offered ? HiringErrors.Unavailable : !Licensed ? HiringErrors.WorkforceProRequired : !HasPermission
			? HiringErrors.NotAllowed : !HoldsSeat ? HiringErrors.SeatRequired : HiringErrors.None;
	}

	/// <summary>A list as the managers' index shows it.</summary>
	public sealed class CallbackListSummary
	{
		public CallbackList List { get; set; }

		public CallbackListPolicy Policy { get; set; }

		public int Members { get; set; }

		public int Exempt { get; set; }

		public string ShiftName { get; set; }

		public DateTime? LastChargedOn { get; set; }
	}

	/// <summary>One member's line on a list.</summary>
	public sealed class CallbackListLine
	{
		/// <summary>1-based place among the members ranked now (0: exempt or not eligible).</summary>
		public int Position { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		public int Tier { get; set; } = 1;

		public decimal Hours { get; set; }

		public decimal ChargedHours { get; set; }

		public decimal WorkedHours { get; set; }

		public bool IsExempt { get; set; }

		public int ExemptReasonCode { get; set; }

		/// <summary>On the ledger but no longer eligible (left the roles or groups, deactivated).</summary>
		public bool IsIneligible { get; set; }

		public DateTime? LastChargedOn { get; set; }

		public DateTime? SeniorityDate { get; set; }

		/// <summary>The member's place in the seniority order (1: most senior); null when the seniority source left them out.</summary>
		public int? SeniorityPosition { get; set; }

		public string RankName { get; set; }
	}

	/// <summary>A list with its ranking now, members and recent ledger.</summary>
	public sealed class CallbackListDetail
	{
		public CallbackList List { get; set; }

		public CallbackListPolicy Policy { get; set; }

		/// <summary>Eligible, not exempt members in rank order.</summary>
		public List<CallbackListLine> Ranking { get; set; } = new List<CallbackListLine>();

		/// <summary>Exempt and ineligible members (not offered).</summary>
		public List<CallbackListLine> Others { get; set; } = new List<CallbackListLine>();

		/// <summary>The list's newest ledger rows first.</summary>
		public List<CallbackChargeView> Recent { get; set; } = new List<CallbackChargeView>();

		public CallbackChainStatus Chain { get; set; }

		public DateTime? PeriodStartedOn { get; set; }

		public CallbackListAccess Access { get; set; }
	}

	/// <summary>A ledger row with names, for pages and exports.</summary>
	public sealed class CallbackChargeView
	{
		public CallbackListCharge Charge { get; set; }

		public string MemberName { get; set; }

		public string ActorName { get; set; }

		/// <summary>A correction row points at this row.</summary>
		public bool IsCorrected { get; set; }

		public bool IsVoided { get; set; }
	}

	/// <summary>The department's charge ledger chain as last verified (or verified now).</summary>
	public sealed class CallbackChainStatus
	{
		public int DepartmentId { get; set; }

		public bool Verified { get; set; }

		public bool IsBroken { get; set; }

		public long? BrokenAtSequence { get; set; }

		public long Sequence { get; set; }

		public string Hash { get; set; }

		public DateTime? VerifiedOn { get; set; }

		public int RowsChecked { get; set; }
	}

	/// <summary>Saving a list: the name, the shift it binds (oncoming-shift fallback) and the whole policy.</summary>
	public sealed class CallbackListInput
	{
		/// <summary>0: a new list.</summary>
		public int CallbackListId { get; set; }

		/// <summary>The version read (an edit of a stale read is refused).</summary>
		public int Version { get; set; }

		public string Name { get; set; }

		public int Priority { get; set; }

		public int? ShiftId { get; set; }

		public CallbackListPolicy Policy { get; set; }

		/// <summary>A preset to start a new list from (<see cref="CallbackListPresets"/>); ignored when <see cref="Policy"/> is given.</summary>
		public string PresetKey { get; set; }
	}

	/// <summary>The member's own place on every list they are on (the picklist, D: members see their own position only).</summary>
	public sealed class MyCallbackPosition
	{
		public int CallbackListId { get; set; }

		public string ListName { get; set; }

		public int Style { get; set; }

		public int FillKinds { get; set; }

		/// <summary>1-based place now (0: exempt or not eligible).</summary>
		public int Position { get; set; }

		public int RankedMembers { get; set; }

		public int Tier { get; set; } = 1;

		public decimal Hours { get; set; }

		public bool IsExempt { get; set; }

		public DateTime? PeriodStartedOn { get; set; }

		/// <summary>The member's own ledger rows on this list (newest first).</summary>
		public List<CallbackListCharge> Charges { get; set; } = new List<CallbackListCharge>();
	}

	/// <summary>One of the member's past offers with the list place it was made at (Omni offer history).</summary>
	public sealed class MyOfferHistoryItem
	{
		public VacancyOffer Offer { get; set; }

		public StaffingVacancy Vacancy { get; set; }

		public string ListName { get; set; }

		public CallbackListCharge Charge { get; set; }
	}

	/// <summary>Starting a ranked or posting campaign (one vacancy, or several sharing a batch: the member hears once and picks a seat).</summary>
	public sealed class RankedCampaignRequest
	{
		public int DepartmentId { get; set; }

		/// <summary>The vacancies (more than one: a multi-vacancy batch).</summary>
		public List<int> StaffingVacancyIds { get; set; } = new List<int>();

		/// <summary>The list (null: the matching list of highest priority).</summary>
		public int? CallbackListId { get; set; }

		/// <summary><see cref="VacancyCampaignModes.Ranked"/> or <see cref="VacancyCampaignModes.Posting"/> (null: the list's policy).</summary>
		public int? Mode { get; set; }

		/// <summary><see cref="CallbackFillKinds.Voluntary"/> or Mandatory.</summary>
		public int FillKind { get; set; } = (int)CallbackFillKinds.Voluntary;

		/// <summary>Posting: minutes members can bid (null: the list's policy).</summary>
		public int? PostingMinutes { get; set; }

		public CampaignOptions Options { get; set; }
	}

	/// <summary>What a ranked campaign start would do (no writes).</summary>
	public sealed class RankedCampaignPreview
	{
		public CallbackList List { get; set; }

		public int Mode { get; set; }

		/// <summary>The lists in fallback order (the first is <see cref="List"/>).</summary>
		public List<CallbackList> Chain { get; set; } = new List<CallbackList>();

		/// <summary>Offered members in order with their list place and wave.</summary>
		public List<CampaignCandidate> Candidates { get; set; } = new List<CampaignCandidate>();

		/// <summary>List members left out with the reason.</summary>
		public List<CampaignCandidate> Skipped { get; set; } = new List<CampaignCandidate>();

		public DateTime? PostingClosesOnUtc { get; set; }

		public CampaignPreview Delivery { get; set; }

		/// <summary>
		/// Some seat has a member to offer, so the start would go ahead (a batch starts every seat that has one). <see cref="Candidates"/>,
		/// <see cref="Skipped"/> and <see cref="Delivery"/> describe the first seat with a member to offer (the first seat when none has).
		/// </summary>
		public bool CanStart { get; set; }

		/// <summary>Every seat of the start in request order, each with its own members (one entry for a single vacancy).</summary>
		public List<RankedSeatPreview> Seats { get; set; } = new List<RankedSeatPreview>();
	}

	/// <summary>One seat of a ranked or posting preview: who would be offered and who is left out.</summary>
	public sealed class RankedSeatPreview
	{
		public int StaffingVacancyId { get; set; }

		public List<CampaignCandidate> Candidates { get; set; } = new List<CampaignCandidate>();

		public List<CampaignCandidate> Skipped { get; set; } = new List<CampaignCandidate>();
	}

	/// <summary>A forced hire (mandatory overtime, holdover): the mandatory list's next member, or a chosen one with an override reason.</summary>
	public sealed class ForcedHireRequest
	{
		public int DepartmentId { get; set; }

		public int StaffingVacancyId { get; set; }

		/// <summary>The mandatory list (null: the vacancy's matching mandatory list).</summary>
		public int? CallbackListId { get; set; }

		/// <summary>A member other than the list's next (needs <see cref="OverrideReason"/>).</summary>
		public string ChosenUserId { get; set; }

		/// <summary><see cref="CallbackOverrideReasons"/>; required with <see cref="ChosenUserId"/> when it is not the next member.</summary>
		public int OverrideReason { get; set; }

		/// <summary>Goes ahead past a labor rule that needs a reason (recorded through the SM4 gate).</summary>
		public string LaborRuleReason { get; set; }

		/// <summary>
		/// Holdover: keep the member from the shift ending now (the list is a holdover order). A holdover may take a seat that has started and
		/// that the start-time sweep marked Expired, until the seat ends.
		/// </summary>
		public bool IsHoldover { get; set; }

		/// <summary>
		/// A precondition, not a choice: the member the confirmation showed. When the list's pick is now someone else nobody is assigned and the
		/// forced hire fails <see cref="HiringErrors.Conflict"/>, so the manager sees the new order first. Null: no check.
		/// </summary>
		public string ExpectedUserId { get; set; }
	}

	public sealed class ForcedHireResult
	{
		public StaffingVacancy Vacancy { get; set; }

		public string UserId { get; set; }

		public string Name { get; set; }

		public int ListPosition { get; set; }

		/// <summary>The mandatory list the member was taken from (preview included).</summary>
		public int CallbackListId { get; set; }

		public string ListName { get; set; }

		public CallbackListSnapshot Snapshot { get; set; }

		/// <summary>Members passed over (with the reason recorded on the ledger).</summary>
		public List<CampaignCandidate> PassedOver { get; set; } = new List<CampaignCandidate>();
	}

	/// <summary>Replay of one offer or forced hire: the snapshot it was made from, re-ranked, and the ledger's agreement.</summary>
	public sealed class CallbackOfferReplay
	{
		public CallbackListSnapshot Snapshot { get; set; }

		public CallbackReplayResult Result { get; set; }

		public List<CallbackListLine> Lines { get; set; } = new List<CallbackListLine>();

		/// <summary>The campaign's (or forced hire's) ledger rows.</summary>
		public List<CallbackChargeView> Charges { get; set; } = new List<CallbackChargeView>();

		/// <summary>Members above the winner with no recorded outcome (empty: fair).</summary>
		public List<CallbackFairnessGap> Gaps { get; set; } = new List<CallbackFairnessGap>();

		public string FilledByUserId { get; set; }
	}

	/// <summary>Fill metrics over a window (§4.11 "fill and equalization metrics"; SM9 reads these).</summary>
	public sealed class HiringFillMetrics
	{
		public DateTime FromUtc { get; set; }

		public DateTime ToUtc { get; set; }

		public int? CallbackListId { get; set; }

		/// <summary>Vacancies that started in the window and had a ranked, posting or forced-hire fill attempt.</summary>
		public int Vacancies { get; set; }

		public int Filled { get; set; }

		public int FilledVoluntary { get; set; }

		public int FilledByPosting { get; set; }

		public int ForcedHires { get; set; }

		public int Unfilled { get; set; }

		/// <summary>Filled ÷ (filled + unfilled); null when none closed.</summary>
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

		/// <summary>Median minutes from offer sent to answer.</summary>
		public double? MedianResponseMinutes { get; set; }

		/// <summary>Hours offered and worked by rank sort weight (larger weight: higher rank).</summary>
		public List<HiringRankHours> ByRank { get; set; } = new List<HiringRankHours>();
	}

	public sealed class HiringRankHours
	{
		public int? RankId { get; set; }

		public string RankName { get; set; }

		/// <summary>The rank order (lower first); 0 without a rank.</summary>
		public int SortWeight { get; set; }

		public int Members { get; set; }

		public decimal HoursOffered { get; set; }

		public decimal HoursCharged { get; set; }
	}

	/// <summary>Equalization of one list at a time: each member's hours this period, the spread and standard deviation.</summary>
	public sealed class CallbackEqualization
	{
		public int CallbackListId { get; set; }

		public string ListName { get; set; }

		public DateTime AsOfUtc { get; set; }

		public DateTime? PeriodStartedOn { get; set; }

		public List<CallbackListLine> Members { get; set; } = new List<CallbackListLine>();

		public decimal Spread { get; set; }

		public decimal StandardDeviation { get; set; }

		public decimal Average { get; set; }
	}

	/// <summary>A department's ranks with their sort weight (the seniority source's rank place and the metrics).</summary>
	public sealed class RankWeight
	{
		public int RankId { get; set; }

		public string Name { get; set; }

		/// <summary>The rank order (D11, SM8): lower first, 1 the highest rank.</summary>
		public int SortWeight { get; set; }
	}
}
