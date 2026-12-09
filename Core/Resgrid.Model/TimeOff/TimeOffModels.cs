using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	// Shifts time off (shifts plan §4.7, SM4; free tier D3). Values are stored as ints; append only, never renumber.

	/// <summary>What kind of absence a time-off type records. Drives defaults (training pause, limits) and reports; never shown to
	/// members other than the requester and their approvers (D14).</summary>
	public enum TimeOffCategories
	{
		Other = 0,
		Vacation = 1,
		Sick = 2,
		Holiday = 3,
		Comp = 4,
		FamilyMedical = 5,
		InjuryOnDuty = 6,
		Bereavement = 7,
		Military = 8,
		Union = 9,
		Training = 10,
		ReliefKelly = 11,
		Personal = 12
	}

	/// <summary>A request's life: Pending → Approved | Denied; Pending → Withdrawn (the member); Approved → Cancelled (the member within the
	/// policy's window, or an approver). Draft is reserved.</summary>
	public enum TimeOffRequestStates
	{
		Draft = 0,
		Pending = 1,
		Approved = 2,
		Denied = 3,
		Cancelled = 4,
		Withdrawn = 5
	}

	/// <summary>What one <see cref="TimeOffDecision"/> row records. Append only.</summary>
	public enum TimeOffDecisionOutcomes
	{
		Submitted = 0,
		Approved = 1,
		Denied = 2,
		Withdrawn = 3,
		Cancelled = 4,
		/// <summary>Approved on submission: no approval needed for the type, or under the policy's auto-approve threshold.</summary>
		AutoApproved = 5,
		/// <summary>The approver did not decide in time; the backup approvers were told.</summary>
		Escalated = 6,
		/// <summary>Sent to the department's approval chain (generic approvals engine).</summary>
		SentToChain = 7,
		/// <summary>Recorded by a supervisor for the member (a sick call) and approved at once.</summary>
		RecordedBySupervisor = 8,
		/// <summary>
		/// Approved time off ended early (the member came back): the end moved to now. Shown as "Ended early"; the name stays Edited
		/// because the API reports it.
		/// </summary>
		Edited = 9,

		/// <summary>Granted by a rotation's relief (Kelly) rule (SM3): approved on creation, no approval, notice, blackout or slot limits.</summary>
		GrantedByRelief = 10,

		/// <summary>Granted by a vacation pick in a bid round (Workforce Pro SM8): the round's order and caps were the approval.</summary>
		GrantedByBid = 11
	}

	/// <summary>
	/// Where a request came from. A relief request is owned by its relief day: it changes only through Shifts → Rotations. A bid request is
	/// owned by its pick: it changes only through the bid round (a voided pick cancels it).
	/// </summary>
	public enum TimeOffRequestSources
	{
		Member = 0,

		/// <summary>A relief (Kelly) day a rotation's relief rule granted (SM3, <c>ShiftReliefDays.TimeOffRequestId</c>).</summary>
		Relief = 1,

		/// <summary>A vacation pick in a bid round (Workforce Pro SM8); <see cref="TimeOffRequest.SourceKey"/> names the pick.</summary>
		Bid = 2
	}

	/// <summary>How a policy routes approval.</summary>
	public enum TimeOffApprovalModes
	{
		/// <summary>One approval by any approver: department admins, the member's group admins (when the policy allows) and the policy's
		/// approver roles. Department-wide shift managers (Create Shift) are deliberately not approvers: Create Shift is often Everyone,
		/// and approvers see the type and reason (D14); grant Approve Time Off (142) instead. Escalates to the backup approvers after the
		/// policy's hours.</summary>
		Supervisors = 0,

		/// <summary>The department's approval chain for time off (approvals engine, subject kind TimeOffApproval). Falls back to
		/// Supervisors when the department has no active chain for the kind.</summary>
		ApprovalChain = 1
	}

	/// <summary>Why a request could not be submitted or approved as asked. Append only.</summary>
	public enum TimeOffRefusals
	{
		None = 0,
		InvalidRequest = 1,
		TypeNotFound = 2,
		NotAMember = 3,
		NotEnoughNotice = 4,
		Blackout = 5,
		TooFarAhead = 6,
		SlotsFull = 7,
		Overlaps = 8,
		ReasonRequired = 9,
		NotAllowed = 10,
		NotPending = 11,
		SelfApproval = 12,
		TooLate = 13,
		TooLong = 14,
		PartialNotAllowed = 15,
		DocumentRequired = 16,
		/// <summary>The department uses Advanced Data Protection and the private reason, note or document could not be sealed now.</summary>
		ProtectedDataUnavailable = 17,
		/// <summary>Workforce Pro leave banks: the type's bank does not allow a negative balance and the request is more than what is left.</summary>
		InsufficientBalance = 18
	}

	/// <summary>A department-defined kind of time off (Vacation, Sick, Kelly day…).</summary>
	[Table("TimeOffTypes")]
	public class TimeOffType : IEntity
	{
		public const int MaxNameLength = 100;
		public const int MaxCodeLength = 16;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int TimeOffTypeId { get; set; }

		public int DepartmentId { get; set; }

		public string Code { get; set; }

		public string Name { get; set; }

		/// <summary>#rrggbb for calendars; null for the default.</summary>
		public string Color { get; set; }

		/// <summary><see cref="TimeOffCategories"/>.</summary>
		public int Category { get; set; }

		public bool IsPaid { get; set; }

		/// <summary>Counts toward hours worked under the department's rule pack (read by SM7 timecards).</summary>
		public bool CountsAsHoursWorked { get; set; }

		/// <summary>False: approved on submission (a Kelly day the rotation grants).</summary>
		public bool RequiresApproval { get; set; } = true;

		/// <summary>Hours between submission and the start; 0 for none (sick).</summary>
		public int MinNoticeHours { get; set; }

		/// <summary>A document (doctor's note, orders) must be attached before approval.</summary>
		public bool RequiresDocumentation { get; set; }

		public bool RequiresReason { get; set; }

		/// <summary>Approved time off of this type pauses training due dates (shared leave record, D45).</summary>
		public bool PausesTraining { get; set; }

		/// <summary>Neither limited nor counted by slot limits and blackouts (sick, injury on duty, bereavement).</summary>
		public bool ExemptFromLimits { get; set; }

		public bool AllowPartialDay { get; set; } = true;

		/// <summary>Staffing to set when the leave starts (a built-in level or custom option id); null: staffing is left alone.</summary>
		public int? StaffingLevel { get; set; }

		/// <summary>Staffing to set when the leave ends, if the member still has the staffing the leave set; null: left alone.</summary>
		public int? ReturnStaffingLevel { get; set; }

		/// <summary>Workforce Pro SM7: the pay code approved time off of this type posts to timecards; null outside Workforce Pro. Owned by SM7.</summary>
		public string PayCodeId { get; set; }

		/// <summary>Workforce Pro SM7: the accrual bank approved time off of this type draws on; null outside Workforce Pro. Owned by SM7.</summary>
		public string AccrualBankTypeId { get; set; }

		public bool IsArchived { get; set; }

		public int SortOrder { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return TimeOffTypeId; }
			set { TimeOffTypeId = (int)value; }
		}

		[NotMapped]
		public string TableName => "TimeOffTypes";

		[NotMapped]
		public string IdName => "TimeOffTypeId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };

		/// <summary>The defaults a new type of <paramref name="category"/> gets (the form can change them).</summary>
		public static TimeOffType Defaults(TimeOffCategories category)
		{
			var type = new TimeOffType { Category = (int)category, RequiresApproval = true, AllowPartialDay = true };
			switch (category)
			{
				case TimeOffCategories.Vacation:
				case TimeOffCategories.Personal:
				case TimeOffCategories.Holiday:
				case TimeOffCategories.Comp:
					type.IsPaid = true;
					type.MinNoticeHours = 72;
					break;
				case TimeOffCategories.Sick:
					type.IsPaid = true;
					type.ExemptFromLimits = true;
					break;
				case TimeOffCategories.FamilyMedical:
				case TimeOffCategories.Military:
					type.PausesTraining = true;
					type.ExemptFromLimits = true;
					type.RequiresDocumentation = true;
					type.AllowPartialDay = false;
					break;
				case TimeOffCategories.InjuryOnDuty:
					type.IsPaid = true;
					type.PausesTraining = true;
					type.ExemptFromLimits = true;
					type.AllowPartialDay = false;
					break;
				case TimeOffCategories.Bereavement:
					type.IsPaid = true;
					type.ExemptFromLimits = true;
					break;
				case TimeOffCategories.ReliefKelly:
					type.IsPaid = true;
					type.RequiresApproval = false;
					type.ExemptFromLimits = true;
					break;
			}
			return type;
		}
	}

	/// <summary>
	/// How time off is decided and limited for the department (GroupId null) or for the members of one group. A member's policy is
	/// the first of their groups' policies, else the department's, else <see cref="TimeOffPolicy.BuiltIn"/>.
	/// </summary>
	[Table("TimeOffPolicies")]
	public class TimeOffPolicy : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int TimeOffPolicyId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>The department group the policy covers; null for the department default.</summary>
		public int? DepartmentGroupId { get; set; }

		/// <summary><see cref="TimeOffApprovalModes"/>.</summary>
		public int ApprovalMode { get; set; }

		/// <summary>Admins of the member's group approve (Supervisors mode).</summary>
		public bool GroupAdminsApprove { get; set; } = true;

		/// <summary>Personnel roles whose members approve (Supervisors mode), comma-separated ids.</summary>
		public string ApproverRoleIds { get; set; }

		/// <summary>Hours a request may wait before the backup approvers (department admins and Approve Time Off holders) are told; null: never.</summary>
		public int? EscalateAfterHours { get; set; }

		/// <summary>The most members of the policy's scope off on one day (limited types only); null: no limit.</summary>
		public int? MaxOffPerDay { get; set; }

		/// <summary>The most members rostered on one shift day who may be off (limited types only); null: no limit.</summary>
		public int? MaxOffPerShiftDay { get; set; }

		/// <summary>How many days ahead a request may start; null: no limit.</summary>
		public int? MaxAdvanceDays { get; set; }

		/// <summary>The longest single request, in days; null: no limit.</summary>
		public int? MaxRequestDays { get; set; }

		/// <summary>Requests of at most this many hours whose limits are clear are approved on submission; null: never.</summary>
		public decimal? AutoApproveMaxHours { get; set; }

		/// <summary>Members may cancel their own approved time off until this many hours before it starts; null: only an approver may.</summary>
		public int? MemberCancelUntilHours { get; set; } = 24;

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime? UpdatedOn { get; set; }

		public string UpdatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return TimeOffPolicyId; }
			set { TimeOffPolicyId = (int)value; }
		}

		[NotMapped]
		public string TableName => "TimeOffPolicies";

		[NotMapped]
		public string IdName => "TimeOffPolicyId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };

		/// <summary>The approver role ids, parsed.</summary>
		public List<int> GetApproverRoleIds() =>
			(ApproverRoleIds ?? String.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
				.Select(x => Int32.TryParse(x, out var id) ? id : 0).Where(x => x > 0).Distinct().ToList();

		public void SetApproverRoleIds(IEnumerable<int> roleIds) =>
			ApproverRoleIds = String.Join(",", (roleIds ?? Enumerable.Empty<int>()).Where(x => x > 0).Distinct().OrderBy(x => x));

		/// <summary>What applies when the department has saved no policy: department admins and the member's group admins approve, no limits.</summary>
		public static TimeOffPolicy BuiltIn(int departmentId) => new TimeOffPolicy
		{
			DepartmentId = departmentId, ApprovalMode = (int)TimeOffApprovalModes.Supervisors, GroupAdminsApprove = true, EscalateAfterHours = 48,
			MemberCancelUntilHours = 24
		};
	}

	/// <summary>Dates on which limited time off cannot be requested (a holiday, a big event), for one policy.</summary>
	[Table("TimeOffBlackouts")]
	public class TimeOffBlackout : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int TimeOffBlackoutId { get; set; }

		public int DepartmentId { get; set; }

		public int TimeOffPolicyId { get; set; }

		/// <summary>First department-local date (time of day ignored).</summary>
		public DateTime StartDate { get; set; }

		/// <summary>Last department-local date, inclusive.</summary>
		public DateTime EndDate { get; set; }

		public string Label { get; set; }

		public DateTime CreatedOn { get; set; }

		public string CreatedByUserId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return TimeOffBlackoutId; }
			set { TimeOffBlackoutId = (int)value; }
		}

		[NotMapped]
		public string TableName => "TimeOffBlackouts";

		[NotMapped]
		public string IdName => "TimeOffBlackoutId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };

		public bool Covers(DateTime localDate) => localDate.Date >= StartDate.Date && localDate.Date <= EndDate.Date;
	}

	/// <summary>
	/// A member's request for time off. Dates, hours, state and type are operational (they cut the roster and feed payroll); the
	/// reason is private (ADP) and is never copied anywhere else, and the type is shown only to the member and their approvers (D14).
	/// </summary>
	[Table("TimeOffRequests")]
	public class TimeOffRequest : IEntity
	{
		public const int MaxReasonLength = 1000;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int TimeOffRequestId { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		public int TimeOffTypeId { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		/// <summary>Hours within one day rather than whole days.</summary>
		public bool IsPartial { get; set; }

		/// <summary>Hours the leave takes out of the member's rostered shifts (0 when they are rostered on none).</summary>
		public decimal Hours { get; set; }

		/// <summary>Rostered shift days the leave covers.</summary>
		public int ShiftDays { get; set; }

		/// <summary><see cref="TimeOffRequestStates"/>.</summary>
		public int State { get; set; } = (int)TimeOffRequestStates.Pending;

		/// <summary><see cref="TimeOffRequestSources"/>: a member's request (or one a supervisor recorded), a relief day the rotation granted, or a bid pick.</summary>
		public int Source { get; set; }

		/// <summary>The owning record's key when one wrote it ("bid:{pickId}" for a bid pick); unique per department, so a retried grant writes once.</summary>
		public string SourceKey { get; set; }

		/// <summary>Private (ADP catalog <c>TimeOffRequests.Reason</c>): plaintext, or an envelope in a protected department.</summary>
		public string Reason { get; set; }

		public bool IsProtected { get; set; }

		public int ProtectedCatalogVersion { get; set; }

		/// <summary>A document was attached (the file itself is a private <see cref="TimeOffRequestFile"/>).</summary>
		public bool HasDocument { get; set; }

		public int? TimeOffPolicyId { get; set; }

		/// <summary><see cref="TimeOffApprovalModes"/> the request was routed by.</summary>
		public int ApprovalMode { get; set; }

		/// <summary>The approvals engine request (ApprovalChain mode).</summary>
		public int? ApprovalRequestId { get; set; }

		/// <summary>The chain step the request is waiting on (ApprovalChain mode), or 1 (Supervisors mode); null once decided.</summary>
		public int? AwaitingStep { get; set; }

		public DateTime SubmittedOn { get; set; }

		/// <summary>Who submitted: the member, or the supervisor who recorded it for them.</summary>
		public string SubmittedByUserId { get; set; }

		public DateTime? DecidedOn { get; set; }

		public string DecidedByUserId { get; set; }

		public DateTime? EscalatedOn { get; set; }

		public DateTime? CancelledOn { get; set; }

		public string CancelledByUserId { get; set; }

		/// <summary>When the type's leave staffing was written (once).</summary>
		public DateTime? LeaveStaffingAppliedOn { get; set; }

		public int? LeaveStaffingUserStateId { get; set; }

		/// <summary>When the return staffing was decided (written or skipped), once.</summary>
		public DateTime? ReturnStaffingAppliedOn { get; set; }

		public DateTime UpdatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return TimeOffRequestId; }
			set { TimeOffRequestId = (int)value; }
		}

		[NotMapped]
		public string TableName => "TimeOffRequests";

		[NotMapped]
		public string IdName => "TimeOffRequestId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		[JsonIgnore]
		public bool IsPending => State == (int)TimeOffRequestStates.Pending;

		[NotMapped]
		[JsonIgnore]
		public bool IsApproved => State == (int)TimeOffRequestStates.Approved;

		/// <summary>Pending or approved: holds the member's dates.</summary>
		[NotMapped]
		[JsonIgnore]
		public bool IsLive => IsPending || IsApproved;

		/// <summary>Granted by a rotation's relief rule: owned by its relief day, so the time-off actions (cancel, end early, decide, attach) refuse it.</summary>
		[NotMapped]
		[JsonIgnore]
		public bool IsRelief => Source == (int)TimeOffRequestSources.Relief;

		/// <summary>Granted by a bid round's vacation pick (SM8): owned by the pick, so the time-off actions refuse it too.</summary>
		[NotMapped]
		[JsonIgnore]
		public bool IsBid => Source == (int)TimeOffRequestSources.Bid;

		/// <summary>Owned by another record (a relief day or a bid pick): cancel, end early, decide and attach are refused here.</summary>
		[NotMapped]
		[JsonIgnore]
		public bool IsOwned => IsRelief || IsBid;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "IsPending", "IsApproved", "IsLive", "IsRelief", "IsBid", "IsOwned" };
	}

	/// <summary>One step in a request's history. Append only: rows are never edited or deleted (except with the department).</summary>
	[Table("TimeOffDecisions")]
	public class TimeOffDecision : IEntity
	{
		public const int MaxNoteLength = 1000;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int TimeOffDecisionId { get; set; }

		public int DepartmentId { get; set; }

		public int TimeOffRequestId { get; set; }

		public int Step { get; set; }

		public string ActorUserId { get; set; }

		/// <summary><see cref="TimeOffDecisionOutcomes"/>.</summary>
		public int Outcome { get; set; }

		/// <summary>Decided by an Approve Time Off holder outside the approver chain (audited).</summary>
		public bool OutsideChain { get; set; }

		/// <summary>Private (ADP catalog <c>TimeOffDecisions.Note</c>).</summary>
		public string Note { get; set; }

		public bool IsProtected { get; set; }

		public int ProtectedCatalogVersion { get; set; }

		public DateTime OccurredOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return TimeOffDecisionId; }
			set { TimeOffDecisionId = (int)value; }
		}

		[NotMapped]
		public string TableName => "TimeOffDecisions";

		[NotMapped]
		public string IdName => "TimeOffDecisionId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>A document attached to a request (doctor's note, orders). Wholly private: the file name and the base64 content are ADP
	/// text envelopes in a protected department, and only the member and their approvers can download it.</summary>
	[Table("TimeOffRequestFiles")]
	public class TimeOffRequestFile : IEntity
	{
		public const int MaxBytes = 5 * 1024 * 1024;

		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int TimeOffRequestFileId { get; set; }

		public int DepartmentId { get; set; }

		public int TimeOffRequestId { get; set; }

		public string FileName { get; set; }

		public string ContentType { get; set; }

		public int Size { get; set; }

		/// <summary>The file as base64 (private, ADP catalog <c>TimeOffRequestFiles.Content</c>).</summary>
		public string Content { get; set; }

		public bool IsProtected { get; set; }

		public int ProtectedCatalogVersion { get; set; }

		public string UploadedByUserId { get; set; }

		public DateTime UploadedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return TimeOffRequestFileId; }
			set { TimeOffRequestFileId = (int)value; }
		}

		[NotMapped]
		public string TableName => "TimeOffRequestFiles";

		[NotMapped]
		public string IdName => "TimeOffRequestFileId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// ADP catalog 41 (shifts plan §12.5, SM4): the time-off reason, the decision notes and the attached documents, Personnel family
	/// (a reason or note can describe health: Phi-capable). Member, type, dates, hours, state and approvers are operational: they cut the
	/// roster, check slots and feed payroll, and are never catalogued.
	/// </summary>
	public static class TimeOffProtectedFields
	{
		public const int CatalogVersion = 41;
		public const string Family = "Personnel";

		public static readonly IReadOnlyDictionary<string, (Func<TimeOffRequest, string> Get, Action<TimeOffRequest, string> Set)> Requests =
			new Dictionary<string, (Func<TimeOffRequest, string>, Action<TimeOffRequest, string>)>(StringComparer.OrdinalIgnoreCase)
			{
				["timeoffrequests.reason"] = (r => r.Reason, (r, v) => r.Reason = v)
			};

		public static readonly IReadOnlyDictionary<string, (Func<TimeOffDecision, string> Get, Action<TimeOffDecision, string> Set)> Decisions =
			new Dictionary<string, (Func<TimeOffDecision, string>, Action<TimeOffDecision, string>)>(StringComparer.OrdinalIgnoreCase)
			{
				["timeoffdecisions.note"] = (d => d.Note, (d, v) => d.Note = v)
			};

		public static readonly IReadOnlyDictionary<string, (Func<TimeOffRequestFile, string> Get, Action<TimeOffRequestFile, string> Set)> Files =
			new Dictionary<string, (Func<TimeOffRequestFile, string>, Action<TimeOffRequestFile, string>)>(StringComparer.OrdinalIgnoreCase)
			{
				["timeoffrequestfiles.filename"] = (f => f.FileName, (f, v) => f.FileName = v),
				["timeoffrequestfiles.content"] = (f => f.Content, (f, v) => f.Content = v)
			};

		/// <summary>(table, column, classification) for the catalog registration and the table bindings.</summary>
		public static IEnumerable<(string Table, string Column, string Classification)> All()
		{
			yield return ("TimeOffRequests", "Reason", "Phi");
			yield return ("TimeOffDecisions", "Note", "Phi");
			yield return ("TimeOffRequestFiles", "FileName", "Phi");
			yield return ("TimeOffRequestFiles", "Content", "Phi");
		}

		/// <summary>The primary key column of each protected table.</summary>
		public static string KeyColumn(string table) => table switch
		{
			"TimeOffRequests" => "TimeOffRequestId",
			"TimeOffDecisions" => "TimeOffDecisionId",
			"TimeOffRequestFiles" => "TimeOffRequestFileId",
			_ => throw new ArgumentOutOfRangeException(nameof(table), table, "Not a time-off table.")
		};
	}

	/// <summary>
	/// One counted place under a slot limit: the unique (department, scope, date, slot) key is what stops two approvals taking the last
	/// place. Scope is "day:{groupId|0}" (MaxOffPerDay) or "shiftday:{shiftDayId}" (MaxOffPerShiftDay).
	/// </summary>
	[Table("TimeOffSlotClaims")]
	public class TimeOffSlotClaim : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int TimeOffSlotClaimId { get; set; }

		public int DepartmentId { get; set; }

		public int TimeOffRequestId { get; set; }

		public string ScopeKey { get; set; }

		/// <summary>Department-local date.</summary>
		public DateTime SlotDate { get; set; }

		public int SlotNumber { get; set; }

		public DateTime CreatedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return TimeOffSlotClaimId; }
			set { TimeOffSlotClaimId = (int)value; }
		}

		[NotMapped]
		public string TableName => "TimeOffSlotClaims";

		[NotMapped]
		public string IdName => "TimeOffSlotClaimId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName" };
	}
}
