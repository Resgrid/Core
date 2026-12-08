using System;
using System.Collections.Generic;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>A refusal with the HTTP status the web and API layers map it to and a stable code (and, for validation, the error codes).</summary>
	public sealed class WorkforcePayException : Exception
	{
		public int StatusCode { get; }
		public string Code { get; }
		public IReadOnlyList<string> Errors { get; }

		public WorkforcePayException(int statusCode, string code, IReadOnlyList<string> errors = null) : base(code)
		{
			StatusCode = statusCode;
			Code = code;
			Errors = errors ?? Array.Empty<string>();
		}
	}

	/// <summary>The member acting on pay: department, user, the ADP grant token from the request (null without one) and audit metadata.</summary>
	public sealed class WorkforcePayActor
	{
		public int DepartmentId { get; set; }
		public string UserId { get; set; }
		public string GrantToken { get; set; }
		public string IpAddress { get; set; }
		public string UserAgent { get; set; }
	}

	/// <summary>What the acting member may see and do in time and pay (navigation and buttons; the service enforces every write itself).</summary>
	public sealed class WorkforcePayModuleAccess
	{
		public bool Offered { get; set; }
		public bool Writable { get; set; }
		public bool ReadOnly { get; set; }
		public bool InDunningGrace { get; set; }
		public bool HoldsSeat { get; set; }
		public bool IsDepartmentAdmin { get; set; }
		/// <summary>Manage pay setup (pay codes, calendars, rules, banks, rates, export profiles).</summary>
		public bool CanManagePay { get; set; }
		/// <summary>Approve timecards (supervisor sign-off, overrides, corrections).</summary>
		public bool CanApproveTimecards { get; set; }
		/// <summary>Lock periods and export payroll.</summary>
		public bool CanExportPayroll { get; set; }
		public bool TimecardsEnabled { get; set; }
		public bool TimeClockEnabled { get; set; }
		public bool AccrualsEnabled { get; set; }
		public bool PayrollExportEnabled { get; set; }
		/// <summary>The member holds a seat, so they have a timecard (seated members only).</summary>
		public bool HasTimecard => Offered && TimecardsEnabled && HoldsSeat;
	}

	public sealed class WorkforcePayPresetOption
	{
		public string Key { get; set; }
		public int WorkPeriodDays { get; set; }
		public List<PayRuleDefinition> Rules { get; set; } = new List<PayRuleDefinition>();
	}

	public sealed class WorkforcePaySetupView
	{
		public WorkforcePayModuleAccess Access { get; set; }
		public List<WorkforcePayCode> PayCodes { get; set; } = new List<WorkforcePayCode>();
		public List<WorkforcePayCalendar> Calendars { get; set; } = new List<WorkforcePayCalendar>();
		public List<WorkforcePayRuleSet> RuleSets { get; set; } = new List<WorkforcePayRuleSet>();
		public List<WorkforceAccrualBank> Banks { get; set; } = new List<WorkforceAccrualBank>();
		public List<WorkforceAccrualRule> AccrualRules { get; set; } = new List<WorkforceAccrualRule>();
		public List<WorkforcePayrollExportProfile> ExportProfiles { get; set; } = new List<WorkforcePayrollExportProfile>();
		public List<WorkforcePayPresetOption> RulePresets { get; set; } = new List<WorkforcePayPresetOption>();
		public IReadOnlyList<string> ExportPresets { get; set; } = PayrollExportPresets.All;
		/// <summary>True once a calendar, a rule set and the regular / overtime pay codes exist (the timecards can be built).</summary>
		public bool IsConfigured { get; set; }
	}

	/// <summary>The department's starting setup in one step: standard pay codes, a calendar, a rule set from a preset, a comp bank when the
	/// preset uses one, and a generic export profile. Never overwrites rows that already exist.</summary>
	public sealed class WorkforcePayQuickStartInput
	{
		public string PresetKey { get; set; }
		/// <summary>The new rule set's name (the preset's name in the administrator's language); null = <see cref="PayRulePresets.DisplayName"/>.</summary>
		public string RuleSetName { get; set; }
		public int Frequency { get; set; } = (int)PayFrequencies.Biweekly;
		public DateTime AnchorDate { get; set; }
		public DateTime? WorkPeriodAnchor { get; set; }
		public int? WorkPeriodDays { get; set; }
		public bool CreateCompBank { get; set; }
		public string ExportPresetKey { get; set; } = PayrollExportPresets.CsvPerDay;
	}

	public sealed class WorkforcePayMemberView
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public string GroupName { get; set; }
		public bool HoldsSeat { get; set; }
		public string RuleSetId { get; set; }
		public string RuleSetName { get; set; }
		public string CostCenter { get; set; }
		public DateTime? ServiceStartDate { get; set; }
		/// <summary>The payroll provider's employee id (protected; null when withheld).</summary>
		public string ExternalEmployeeId { get; set; }
		/// <summary>The member's own pay rate row (the shared compensation store, member scope); null when none or withheld.</summary>
		public decimal? HourlyRate { get; set; }
		public int? PayBasis { get; set; }
		public decimal? BaseAmount { get; set; }
		public string Currency { get; set; }
		public DateTime? RateEffectiveOn { get; set; }
		/// <summary>Where the effective rate comes from: "member", "role", "department" or null.</summary>
		public string RateSource { get; set; }
		public bool Withheld { get; set; }
		public int Revision { get; set; }
	}

	public sealed class WorkforcePayMemberInput
	{
		public string UserId { get; set; }
		public string RuleSetId { get; set; }
		public string CostCenter { get; set; }
		public DateTime? ServiceStartDate { get; set; }
		/// <summary>The payroll provider's employee id: null leaves it unchanged, an empty value clears it.</summary>
		public string ExternalEmployeeId { get; set; }
		/// <summary>Set the member's pay rate (null leaves the rate row unchanged).</summary>
		public int? PayBasis { get; set; }
		public decimal? BaseAmount { get; set; }
		public string Currency { get; set; }
		public DateTime? RateEffectiveOn { get; set; }
		public int Revision { get; set; }
	}

	/// <summary>A seated member in the acting supervisor's approve / manage / export scope, for pickers: names only, no cards or pay.</summary>
	public sealed class WorkforcePayScopedMember
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public string GroupName { get; set; }
	}

	public sealed class WorkforceTimecardBoardRow
	{
		public string UserId { get; set; }
		public string Name { get; set; }
		public string GroupName { get; set; }
		public string TimecardId { get; set; }
		public int? State { get; set; }
		public decimal TotalHours { get; set; }
		public decimal RegularHours { get; set; }
		public decimal OvertimeHours { get; set; }
		public decimal DoubleTimeHours { get; set; }
		public decimal LeaveHours { get; set; }
		public decimal OtherHours { get; set; }
		public int FindingCount { get; set; }
		public int BlockingCount { get; set; }
		/// <summary>Hours × rate over the card's lines: an estimate for planning, never pay (the payroll system calculates pay). Pay setup managers only.</summary>
		public decimal? EstimatedLaborCost { get; set; }
		public int Revision { get; set; }
	}

	public sealed class WorkforceTimecardBoardView
	{
		public WorkforcePayModuleAccess Access { get; set; }
		public WorkforcePayCalendar Calendar { get; set; }
		public List<WorkforcePayCalendar> Calendars { get; set; } = new List<WorkforcePayCalendar>();
		public DateTime PeriodStart { get; set; }
		public DateTime PeriodEnd { get; set; }
		public DateTime PreviousPeriodStart { get; set; }
		public DateTime NextPeriodStart { get; set; }
		public List<WorkforceTimecardBoardRow> Rows { get; set; } = new List<WorkforceTimecardBoardRow>();
		public bool MoneyVisible { get; set; }
		public bool IsConfigured { get; set; }
	}

	public sealed class WorkforceTimeEntryView
	{
		public WorkforceTimeEntry Entry { get; set; }
		public string PayCodeName { get; set; }
		public string PayCodeCode { get; set; }
		public string Note { get; set; }
		public decimal? Amount { get; set; }
		/// <summary>Start and end in department local time (the stored instants are UTC).</summary>
		public DateTime? StartsOnLocal { get; set; }
		public DateTime? EndsOnLocal { get; set; }
	}

	public sealed class WorkforcePayLineView
	{
		public DateTime Date { get; set; }
		public string PayCodeId { get; set; }
		public string PayCodeCode { get; set; }
		public string PayCodeName { get; set; }
		public int Category { get; set; }
		public int Kind { get; set; }
		public decimal Hours { get; set; }
		public decimal? Units { get; set; }
		public string EntryId { get; set; }
		/// <summary>The rate of the line's hours (base rate × the pay code's multiplier) or units (the unit rate); pay setup managers and the
		/// member themself only.</summary>
		public decimal? Rate { get; set; }
		/// <summary>Hours (or units) × <see cref="Rate"/>, or the line's amount override: an estimate for planning, never pay.</summary>
		public decimal? EstimatedCost { get; set; }
	}

	public sealed class WorkforceTimecardEventView
	{
		public WorkforceTimecardEvent Event { get; set; }
		public string ActorName { get; set; }
		public string Reason { get; set; }
	}

	/// <summary>
	/// The estimated labor cost of a timecard: hours × rate (base rate × the pay code's multiplier) and units × unit rate over its lines, for
	/// planning. Workforce Pro never calculates pay: the payroll system takes the hours, units and rates and calculates pay, taxes and deductions.
	/// <para>
	/// Stored inside the card's protected Content. Content written before 2026-12-08 named the estimate "GrossPay" and also carried pay
	/// component, employer cost and loaded cost totals: the old name still reads into <see cref="EstimatedLaborCost"/> and the other old keys are
	/// ignored (never read, never shown).
	/// </para>
	/// </summary>
	public sealed class WorkforceTimecardMoney
	{
		public string Currency { get; set; } = "USD";
		/// <summary>The member's base hourly rate (member, role or department rate, or the compensation profile's base rate).</summary>
		public decimal? BaseRate { get; set; }
		public string RateSource { get; set; }
		/// <summary>Hours × rate and units × unit rate over the card's lines: an estimate, never pay.</summary>
		public decimal EstimatedLaborCost { get; set; }
		/// <summary>Content stored before 2026-12-08 named the estimate "GrossPay": read it into <see cref="EstimatedLaborCost"/> (set only, so it
		/// is never written back or sent to a client).</summary>
		[Newtonsoft.Json.JsonProperty("GrossPay")]
		private decimal LegacyEstimatedLaborCost { set => EstimatedLaborCost = value; }
		public bool NeedsReview { get; set; }
		public List<string> ReviewReasons { get; set; } = new List<string>();
	}

	public sealed class WorkforceTimecardDetailView
	{
		public WorkforcePayModuleAccess Access { get; set; }
		public WorkforceTimecard Timecard { get; set; }
		public string MemberName { get; set; }
		public string RuleSetName { get; set; }
		public List<WorkforceTimeEntryView> Entries { get; set; } = new List<WorkforceTimeEntryView>();
		public List<WorkforcePayLineView> Lines { get; set; } = new List<WorkforcePayLineView>();
		public List<PayFinding> Findings { get; set; } = new List<PayFinding>();
		public List<WorkforceTimecardEventView> Events { get; set; } = new List<WorkforceTimecardEventView>();
		public List<WorkforcePayCode> PayCodes { get; set; } = new List<WorkforcePayCode>();
		public List<AccrualBalance> Balances { get; set; } = new List<AccrualBalance>();
		public WorkforceTimecardMoney Money { get; set; }
		public bool IsOwn { get; set; }
		public bool CanEdit { get; set; }
		public bool CanSubmit { get; set; }
		public bool CanApprove { get; set; }
		/// <summary>Why an approver of this member may not approve this card, or null: <see cref="ApproverHasLinesReason"/> when the caller added,
		/// changed or removed lines on it (shifts plan §12.4: another approver approves it).</summary>
		public string ApproveBlockedReason { get; set; }
		public const string ApproverHasLinesReason = "approver_has_lines";
		/// <summary>The department routes timecards through its approval chain (§12.4 rule 5): the chain's approvers decide the card on the
		/// Approvals page; approvers here may still return it.</summary>
		public const string ApprovalChainReason = "approval_chain";
		public bool CanReturn { get; set; }
		public bool CanLock { get; set; }
		public bool CanReopen { get; set; }
		/// <summary>The caller may override this card's findings (a licensed, seated approver of the member while the card is Open or Submitted).</summary>
		public bool CanOverride { get; set; }
		/// <summary>Protected notes and amounts were withheld (no ADP grant).</summary>
		public bool Withheld { get; set; }
	}

	public sealed class WorkforceTimeEntryInput
	{
		/// <summary>Null to add a line; an id to change a manual line.</summary>
		public string Id { get; set; }
		public DateTime WorkDate { get; set; }
		/// <summary>Department local start and end (optional; hours win when no times are given).</summary>
		public DateTime? StartsOnLocal { get; set; }
		public DateTime? EndsOnLocal { get; set; }
		public decimal Hours { get; set; }
		public decimal? Units { get; set; }
		public string PayCodeId { get; set; }
		/// <summary><see cref="TimeEntrySources"/>: Manual, Callback, Holdover, Stipend, Training, CallResponse or Adjustment.</summary>
		public int Source { get; set; } = (int)TimeEntrySources.Manual;
		public bool SleepInterrupted { get; set; }
		public int? CallId { get; set; }
		public string Note { get; set; }
		public decimal? Amount { get; set; }
		public int Revision { get; set; }
	}

	public sealed class WorkforcePunchStatus
	{
		public bool Enabled { get; set; }
		public bool ClockedIn { get; set; }
		public WorkforceTimePunch LastPunch { get; set; }
		public DateTime? LastPunchLocal { get; set; }
		public List<WorkforceTimePunch> Today { get; set; } = new List<WorkforceTimePunch>();
		/// <summary>The member's rule set's punch location check (<see cref="TimeClockGeofenceModes"/>): with Record or Require each punch sends a fresh position.</summary>
		public int GeofenceMode { get; set; }
		/// <summary>The last punch was recorded outside every station (Record mode): the card shows a finding the approver confirms.</summary>
		public bool LastPunchOutsideGeofence { get; set; }
	}

	/// <summary>What a station kiosk screen shows: the rotating code members enter (or scan) on their own signed-in device to punch.</summary>
	public sealed class WorkforceKioskScreen
	{
		public string KioskId { get; set; }
		public string Name { get; set; }
		public string StationName { get; set; }
		public string Code { get; set; }
		public int SecondsLeft { get; set; }
		public int SliceSeconds { get; set; } = TimeClockKioskCodes.SliceSeconds;
	}

	public sealed class WorkforcePunchInput
	{
		/// <summary>Null for the member's own punch; a user id for a supervisor's correction.</summary>
		public string UserId { get; set; }
		public int Kind { get; set; }
		/// <summary>A correction's time (department local); null is now.</summary>
		public DateTime? PunchedOnLocal { get; set; }
		public int Source { get; set; } = (int)TimePunchSources.Web;
		public decimal? Latitude { get; set; }
		public decimal? Longitude { get; set; }
		public decimal? AccuracyMeters { get; set; }
		/// <summary>The punch a correction replaces (voided, never deleted).</summary>
		public string ReplacesPunchId { get; set; }
		/// <summary>With <see cref="ReplacesPunchId"/>: void that punch without a replacement (a punch made by mistake).</summary>
		public bool Void { get; set; }
		public string Reason { get; set; }
		/// <summary>The code a station kiosk shows (rotates every 30 s): the punch is a kiosk punch at that station and needs no position.</summary>
		public string KioskCode { get; set; }
		/// <summary>Optional with <see cref="KioskCode"/>: the kiosk the code came from (a scanned link carries it).</summary>
		public string KioskId { get; set; }
	}

	public sealed class WorkforceAccrualEntryView
	{
		public WorkforceAccrualEntry Entry { get; set; }
		public string Reason { get; set; }
		public decimal? PayoutAmount { get; set; }
		public decimal RunningBalance { get; set; }
	}

	public sealed class WorkforceAccrualLedgerView
	{
		public string UserId { get; set; }
		public string MemberName { get; set; }
		public List<AccrualBalance> Balances { get; set; } = new List<AccrualBalance>();
		public WorkforceAccrualBank Bank { get; set; }
		public List<WorkforceAccrualEntryView> Entries { get; set; } = new List<WorkforceAccrualEntryView>();
		public bool Withheld { get; set; }
	}

	public sealed class WorkforceAccrualAdjustInput
	{
		public string UserId { get; set; }
		public string BankId { get; set; }
		/// <summary>Signed hours.</summary>
		public decimal Hours { get; set; }
		/// <summary><see cref="AccrualEntryKinds"/>: Opening, Adjustment or Payout.</summary>
		public int Kind { get; set; } = (int)AccrualEntryKinds.Adjustment;
		public DateTime? EffectiveOn { get; set; }
		public string Reason { get; set; }
		/// <summary>A payout's timecard line uses the bank's payout pay code.</summary>
		public decimal? PayoutAmount { get; set; }
	}

	public sealed class WorkforceImportResult
	{
		public int Imported { get; set; }
		public int Skipped { get; set; }
		public List<string> Errors { get; set; } = new List<string>();
		public bool DryRun { get; set; }
	}

	public sealed class WorkforcePayrollExportPreview
	{
		public WorkforcePayrollExportProfile Profile { get; set; }
		public DateTime PeriodStart { get; set; }
		public DateTime PeriodEnd { get; set; }
		public int TimecardCount { get; set; }
		public int MemberCount { get; set; }
		public int LineCount { get; set; }
		public decimal TotalHours { get; set; }
		/// <summary>Cards in the period that are not locked (they are left out of a batch).</summary>
		public int NotLockedCount { get; set; }
		/// <summary>Cards already exported (a new batch supersedes the last one).</summary>
		public int AlreadyExportedCount { get; set; }
		public List<string> Warnings { get; set; } = new List<string>();
		public string FileName { get; set; }
		public string SampleText { get; set; }
	}

	public sealed class WorkforcePayrollExportFile
	{
		public string BatchId { get; set; }
		public string FileName { get; set; }
		public string ContentType { get; set; }
		public byte[] Content { get; set; }
		public string Checksum { get; set; }
	}

	public sealed class WorkforceLaborCostRow
	{
		public string Key { get; set; }
		public string Label { get; set; }
		public int Members { get; set; }
		public decimal RegularHours { get; set; }
		public decimal OvertimeHours { get; set; }
		public decimal DoubleTimeHours { get; set; }
		public decimal LeaveHours { get; set; }
		public decimal OtherHours { get; set; }
		public decimal CompEarnedHours { get; set; }
		public decimal TotalHours { get; set; }
		public decimal OvertimePercent => TotalHours > 0 ? Math.Round((OvertimeHours + DoubleTimeHours) * 100m / TotalHours, 1, MidpointRounding.AwayFromZero) : 0m;
		/// <summary>Hours × rate (and units × unit rate) of the lines: an estimate for planning, never pay. Null when costs are not included.</summary>
		public decimal? EstimatedLaborCost { get; set; }
		/// <summary>The part of <see cref="EstimatedLaborCost"/> on overtime, double time and premium lines.</summary>
		public decimal? EstimatedPremiumCost { get; set; }
	}

	/// <summary>Labor cost and overtime: hours by kind and the overtime share and, for pay setup managers, the estimated labor cost (hours × rate,
	/// never pay, never loaded with pay components or employer costs: the payroll system calculates pay).</summary>
	public sealed class WorkforceLaborCostReport
	{
		public DateTime From { get; set; }
		public DateTime To { get; set; }
		/// <summary>"member", "group", "paycode" or "costcenter".</summary>
		public string GroupBy { get; set; }
		public List<WorkforceLaborCostRow> Rows { get; set; } = new List<WorkforceLaborCostRow>();
		public WorkforceLaborCostRow Totals { get; set; } = new WorkforceLaborCostRow { Key = "total" };
		public bool CostsIncluded { get; set; }
		/// <summary>The selected cards were priced in more than one currency: amounts are left out (<see cref="CostsIncluded"/> false) rather
		/// than added across currencies.</summary>
		public bool MixedCurrencies { get; set; }
		/// <summary>The reader manages pay but some card's amounts stayed sealed under their grant (none presented, or not enough): amounts are
		/// left out (<see cref="CostsIncluded"/> false) until the report is read again with a protected data grant.</summary>
		public bool CostsWithheld { get; set; }
		public int TimecardCount { get; set; }
		public string Currency { get; set; } = "USD";
	}

	/// <summary>A sweep pass's counts (worker 103 phase).</summary>
	public sealed class WorkforcePaySweepResult
	{
		public int TimecardsRefreshed { get; set; }
		public int AccrualGrants { get; set; }
		public int YearEndEntries { get; set; }
		public int OpenPunchFindings { get; set; }
		/// <summary>Submitted cards that took an approval chain decision late, were unlinked from a closed request, or were sent to the chain.</summary>
		public int ChainDecisionsApplied { get; set; }
	}
}
