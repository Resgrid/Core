using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Workforce Pro SM6 Hiring Assistant (shifts plan §4.11, SM6): ranking lists for callbacks, forced hire and overtime posting. Values stored
	// as ints are append only. No free text is stored: reasons are codes (as SM5), so nothing here is under Advanced Data Protection (§12.5 SM6
	// row: lists, charges and positions are operational; positions and charges are shown to the member and list managers only, by
	// authorization).

	/// <summary>How a list orders its members (§4.11 Ordering; SM6 list styles).</summary>
	public enum CallbackListStyles
	{
		/// <summary>A rotation: a charge that moves a member sends them to the bottom (last offered / rotating callback).</summary>
		Rotating = 0,

		/// <summary>Hours equalization: fewest charged hours since the last reset first; ties by the seed (seniority).</summary>
		HoursBased = 1,

		/// <summary>Seniority order, read live from the seniority source; charges are recorded but never move anyone.</summary>
		Seniority = 2,

		/// <summary>A fixed order set by managers (manual moves); charges are recorded but never move anyone.</summary>
		Static = 3
	}

	/// <summary>The seed: initial placement, re-seeding on a reset that does not keep order, and tie-breaks.</summary>
	public enum CallbackSeedSources
	{
		MostSeniorFirst = 0,
		/// <summary>Inverse seniority (forced hire "by inverse seniority").</summary>
		LeastSeniorFirst = 1
	}

	/// <summary>Which fills a list ranks for (flags): voluntary and mandatory fills share a list when both are set.</summary>
	[Flags]
	public enum CallbackFillKinds
	{
		None = 0,
		Voluntary = 1,
		/// <summary>Mandatory overtime, holdover order and forced hire (R08).</summary>
		Mandatory = 2
	}

	/// <summary>The outcomes that move (charge) a member ("move if", flags).</summary>
	[Flags]
	public enum CallbackMoveOutcomes
	{
		None = 0,
		Offered = 1,
		Accepted = 2,
		Declined = 4,
		NoAnswer = 8,
		/// <summary>The member could not be reached on any channel (the offer bounced).</summary>
		ContactError = 16,
		ForcedHire = 32
	}

	/// <summary>Hours charged for an outcome.</summary>
	public enum CallbackHoursCharges
	{
		None = 0,
		/// <summary>The hours of the seat the member was offered (or worked).</summary>
		Actual = 1,
		/// <summary>The most hours offered to the member on the callback (several vacancies: the longest).</summary>
		HighestOffered = 2
	}

	/// <summary>What hours an hours-based list compares.</summary>
	public enum CallbackHoursBases
	{
		/// <summary>The ledger only: accepted hours plus charged refusals and corrections.</summary>
		Charged = 0,
		/// <summary>Charged refusals plus callback and holdover hours worked on Workforce Pro timecards (accepted hours are not counted twice).</summary>
		ChargedPlusWorked = 1
	}

	public enum CallbackResetSchedules
	{
		Never = 0,
		/// <summary>On the first day of every month (department-local).</summary>
		Monthly = 1,
		/// <summary>On the first day of the policy's reset month each year (department-local).</summary>
		Yearly = 2
	}

	/// <summary>Where a member who becomes eligible is placed.</summary>
	public enum CallbackNewMemberPlacements
	{
		Bottom = 0,
		Top = 1,
		/// <summary>Inserted at their seed (seniority) place.</summary>
		BySeniority = 2,
		/// <summary>Hours lists: credited the average charged hours of the list (placed at the bottom of rotations).</summary>
		AverageHours = 3
	}

	/// <summary>One step of a list's fallback chain, taken when the list runs out of candidates.</summary>
	public enum CallbackFallbackKinds
	{
		/// <summary>Another list (<see cref="Hiring.CallbackFallbackStep.CallbackListId"/>).</summary>
		NextList = 0,
		/// <summary>The list bound to the shift whose day starts next after the vacancy ends (the oncoming crew).</summary>
		OncomingShiftList = 1,
		/// <summary>Forced hire from the policy's mandatory list (by its order; no hours charged by default).</summary>
		ForcedHire = 2
	}

	/// <summary>What happens when a voluntary callback leaves the seat unfilled near its start.</summary>
	public enum CallbackEscalationModes
	{
		None = 0,
		/// <summary>Managers are told the seat needs a forced hire.</summary>
		Notify = 1,
		/// <summary>The worker force-hires from the mandatory list at the lead.</summary>
		Automatic = 2
	}

	/// <summary>Which automatic vacancies start a ranked campaign by themselves (flags).</summary>
	[Flags]
	public enum CallbackAutoStartSources
	{
		None = 0,
		/// <summary>Vacancies the SM4 coverage look-ahead opened.</summary>
		Analyzer = 1,
		/// <summary>Vacancies opened from approved time off.</summary>
		TimeOff = 2
	}

	/// <summary>What one ledger row records.</summary>
	public enum CallbackChargeKinds
	{
		/// <summary>A member joined the list (ReasonCode: <see cref="CallbackNewMemberPlacements"/>; SortValue: their seed key; Flags may carry Reseed).</summary>
		Placed = 0,
		Offered = 1,
		Accepted = 2,
		Declined = 3,
		NoAnswer = 4,
		ContactError = 5,
		ForcedHire = 6,
		/// <summary>Passed over with a recorded reason (ReasonCode: <see cref="VacancySkipReasons"/>); never moves.</summary>
		Skipped = 7,
		/// <summary>Passed over by a manager's choice (ReasonCode: <see cref="CallbackOverrideReasons"/>); never moves.</summary>
		Bypassed = 8,
		/// <summary>
		/// The period ended (ReasonCode: <see cref="CallbackResetReasons"/>; Flags KeepOrder; CallbackListSnapshotId: the order just before it;
		/// SortValue on a scheduled reset: the next reset's ticks, so a retried scheduled reset finds the row it already wrote).
		/// </summary>
		Reset = 9,
		/// <summary>
		/// A manager moved a member (SortValue: the 1-based target place in the ledger fold, the place that puts them where the list page was
		/// asked to; ReasonCode: <see cref="CallbackOverrideReasons"/>).
		/// </summary>
		ManualMove = 10,
		/// <summary>A manager took the member off the list.</summary>
		Removed = 11,
		/// <summary>A compensating row (CorrectsChargeId; Flags Void, or Hours as the adjustment; ReasonCode: <see cref="CallbackCorrectionReasons"/>).</summary>
		Correction = 12
	}

	/// <summary>Row flags on <see cref="CallbackListCharge.Flags"/>.</summary>
	[Flags]
	public enum CallbackChargeFlags
	{
		None = 0,
		/// <summary>Reset: the order is kept (hours still go to zero).</summary>
		KeepOrder = 1,
		/// <summary>Correction: the corrected row counts for nothing (no move, no hours).</summary>
		Void = 2,
		/// <summary>Placed: only the member's seed key changes (a seed change re-seeds before a reset).</summary>
		Reseed = 4,
		/// <summary>The outcome came from a mandatory (forced) fill.</summary>
		Mandatory = 8,
		/// <summary>The outcome came from an overtime posting (a bid).</summary>
		Posting = 16
	}

	public enum CallbackOverrideReasons
	{
		None = 0,
		SupervisorChoice = 1,
		QualificationNeed = 2,
		ContinuityOfAssignment = 3,
		MemberRequest = 4,
		ContractRequirement = 5,
		Other = 99
	}

	public enum CallbackCorrectionReasons
	{
		None = 0,
		RecordedInError = 1,
		WrongHours = 2,
		GrievanceSettlement = 3,
		Other = 99
	}

	public enum CallbackResetReasons
	{
		None = 0,
		Scheduled = 1,
		Manual = 2,
		/// <summary>The list's style or seed changed (a new version starts a new period).</summary>
		RulesChanged = 3
	}

	/// <summary>Why a member is exempt from a list for now (they keep their place).</summary>
	public enum CallbackExemptReasons
	{
		None = 0,
		Leave = 1,
		LightDuty = 2,
		Training = 3,
		MemberRequest = 4,
		Other = 99
	}

	/// <summary>Why a snapshot was taken.</summary>
	public enum CallbackSnapshotPurposes
	{
		CampaignStart = 0,
		ForcedHire = 1,
		Reset = 2
	}

	/// <summary>
	/// One ranking list (shifts plan §4.11 <c>CallbackList</c>). The queryable parts are columns; the whole rule model is <see cref="Policy"/>
	/// (JSON of <see cref="Hiring.CallbackListPolicy"/>). <see cref="Version"/> goes up on every saved change; snapshots and ledger rows carry it.
	/// </summary>
	[Table("CallbackLists")]
	public class CallbackList : IEntity
	{
		public const int MaxNameLength = 100;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int CallbackListId { get; set; }

		public int DepartmentId { get; set; }

		public string Name { get; set; }

		/// <summary><see cref="CallbackListStyles"/>.</summary>
		public int Style { get; set; }

		/// <summary><see cref="CallbackSeedSources"/>.</summary>
		public int SeedSource { get; set; }

		/// <summary><see cref="CallbackFillKinds"/> flags.</summary>
		public int FillKinds { get; set; }

		/// <summary>Lower first when several lists match a vacancy.</summary>
		public int Priority { get; set; }

		/// <summary>The shift (platoon) the list belongs to, for the oncoming-shift fallback; null: any shift.</summary>
		public int? ShiftId { get; set; }

		public bool IsActive { get; set; }

		public int Version { get; set; }

		/// <summary>JSON of <see cref="Hiring.CallbackListPolicy"/>.</summary>
		public string Policy { get; set; }

		public DateTime? LastResetOn { get; set; }

		/// <summary>When the next scheduled reset is due (UTC; null: never).</summary>
		public DateTime? NextResetOnUtc { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return CallbackListId; }
			set { CallbackListId = (int)value; }
		}

		[NotMapped]
		public string TableName => "CallbackLists";

		[NotMapped]
		public string IdName => "CallbackListId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>A member's settings on one list (tier, exemption). Their place is never stored here: it is derived from the ledger.</summary>
	[Table("CallbackListMembers")]
	public class CallbackListMember : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int CallbackListMemberId { get; set; }

		public int DepartmentId { get; set; }

		public int CallbackListId { get; set; }

		public string UserId { get; set; }

		/// <summary>1-based tier (tiered call shifts): tier 1 is offered before tier 2.</summary>
		public int Tier { get; set; } = 1;

		public bool IsExempt { get; set; }

		/// <summary><see cref="CallbackExemptReasons"/>.</summary>
		public int ExemptReasonCode { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return CallbackListMemberId; }
			set { CallbackListMemberId = (int)value; }
		}

		[NotMapped]
		public string TableName => "CallbackListMembers";

		[NotMapped]
		public string IdName => "CallbackListMemberId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// The charge ledger (shifts plan §4.11 <c>CallbackListCharge</c>, §12.3 SM6 row): append only, hash-chained per department like
	/// <see cref="VacancyOfferEvent"/>. Every offer outcome, skip, bypass, placement, reset, manual move and correction of every list is one row;
	/// positions are a fold of these rows. No update or delete path; a correction is a compensating row.
	/// </summary>
	[Table("CallbackListCharges")]
	public class CallbackListCharge : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int CallbackListChargeId { get; set; }

		public string EventId { get; set; } = Guid.NewGuid().ToString("N");

		public int DepartmentId { get; set; }

		/// <summary>1-based, gap-free per department (unique).</summary>
		public long Sequence { get; set; }

		public int CallbackListId { get; set; }

		public int ListVersion { get; set; }

		/// <summary>The member (null for a reset).</summary>
		public string UserId { get; set; }

		/// <summary><see cref="CallbackChargeKinds"/>.</summary>
		public int Kind { get; set; }

		/// <summary>The row sends the member to the bottom of a rotation.</summary>
		public bool Moves { get; set; }

		/// <summary>Hours charged (an adjustment on a correction; may be negative there).</summary>
		public decimal Hours { get; set; }

		/// <summary>Placed: the member's seed key; ManualMove: the 1-based target place.</summary>
		public long? SortValue { get; set; }

		/// <summary><see cref="CallbackChargeFlags"/>.</summary>
		public int Flags { get; set; }

		public int? StaffingVacancyId { get; set; }

		public int? VacancyCampaignId { get; set; }

		public int? VacancyOfferId { get; set; }

		public int? CallbackListSnapshotId { get; set; }

		public int? CorrectsChargeId { get; set; }

		/// <summary>By kind: <see cref="VacancySkipReasons"/>, <see cref="CallbackOverrideReasons"/>, <see cref="CallbackResetReasons"/>, ...</summary>
		public int? ReasonCode { get; set; }

		public string ActorUserId { get; set; }

		public DateTime OccurredUtc { get; set; }

		public string PreviousHash { get; set; }

		public string Hash { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return CallbackListChargeId; }
			set { CallbackListChargeId = Convert.ToInt32(value); }
		}

		[NotMapped]
		public string TableName => "CallbackListCharges";

		[NotMapped]
		public string IdName => "CallbackListChargeId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>The last verified point of a department's charge ledger (the offer log checkpoint pattern).</summary>
	[Table("CallbackChargeChainCheckpoints")]
	public class CallbackChargeChainCheckpoint : IEntity
	{
		[Key]
		[Required]
		public int DepartmentId { get; set; }

		public long Sequence { get; set; }

		public string Hash { get; set; }

		public DateTime VerifiedOn { get; set; }

		public bool IsBroken { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return DepartmentId; }
			set { DepartmentId = (int)value; }
		}

		[NotMapped]
		public string TableName => "CallbackChargeChainCheckpoints";

		[NotMapped]
		public string IdName => "DepartmentId";

		[NotMapped]
		public int IdType => 1;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// The ranked order of a list at one moment (campaign start, forced hire, reset), with every input the ordering used, so an offer can be
	/// replayed for a grievance (§4.11 "each offer stores a snapshot"). Write once; <see cref="Hash"/> covers the entries and the policy.
	/// </summary>
	[Table("CallbackListSnapshots")]
	public class CallbackListSnapshot : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int CallbackListSnapshotId { get; set; }

		public int DepartmentId { get; set; }

		public int CallbackListId { get; set; }

		public int ListVersion { get; set; }

		/// <summary><see cref="CallbackSnapshotPurposes"/>.</summary>
		public int Purpose { get; set; }

		public int? StaffingVacancyId { get; set; }

		public int? VacancyCampaignId { get; set; }

		/// <summary>The department's charge ledger tail the fold read (the replay reads up to it).</summary>
		public long ChargeSequence { get; set; }

		/// <summary>JSON of the ranked entries (<see cref="Hiring.CallbackRankedEntry"/>).</summary>
		public string Entries { get; set; }

		/// <summary>JSON of the <see cref="Hiring.CallbackListPolicy"/> the ranking used.</summary>
		public string Policy { get; set; }

		public DateTime TakenOn { get; set; }

		public string TakenByUserId { get; set; }

		public string Hash { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return CallbackListSnapshotId; }
			set { CallbackListSnapshotId = (int)value; }
		}

		[NotMapped]
		public string TableName => "CallbackListSnapshots";

		[NotMapped]
		public string IdName => "CallbackListSnapshotId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}
}
