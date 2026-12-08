using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.WorkforcePay
{
	// Workforce Pro SM7 time and pay rows (M0443; shifts plan §14). They ride the generic Workforce Pro store (IWorkforceRowRepository over
	// WorkforceTables): GUID text ids, operational data in columns (hours, dates, pay codes, states, findings), and a wholly private Content
	// JSON on the tables in WorkforcePayTables.ProtectedContent (money, notes, payroll ids; ADP catalog 42, Personnel family). Pay rates are
	// not here: they are the shared compensation profiles (EmployeeCompensationProfiles, Member scope), which Business Ops reads too.

	/// <summary>A department pay code: what an hour (or a unit) of a timecard line pays and how payroll knows it. Configuration, never protected.</summary>
	public sealed class WorkforcePayCode : WorkforceRow
	{
		/// <summary>Short code shown on timecards ("REG", "OT").</summary>
		public string Code { get; set; }
		public string Name { get; set; }
		/// <summary><see cref="PayCodeCategories"/>.</summary>
		public int Category { get; set; }
		/// <summary><see cref="PayCodeBases"/>.</summary>
		public int Basis { get; set; }
		/// <summary>Hourly codes: the multiple of the member's regular hourly rate (1.5 for time and a half). Department policy.</summary>
		public decimal Multiplier { get; set; } = 1m;
		/// <summary>FlatPerUnit codes: the amount per unit (a stipend, per-call pay). Department policy; the member's line amount is private.</summary>
		public decimal? FlatAmount { get; set; }
		/// <summary>The code the payroll system knows (the export writes it unless the profile maps it).</summary>
		public string ExternalCode { get; set; }
		/// <summary>Business Ops costing bucket (<see cref="Resgrid.Model.Workforce.PayCodes"/>) so field cost reports read the same hours.</summary>
		public int CostingPayCode { get; set; }
		/// <summary>Counts toward overtime thresholds and compliance hours (worked time).</summary>
		public bool CountsAsHoursWorked { get; set; } = true;
		public bool IsPaid { get; set; } = true;
		/// <summary>Leave codes: the bank a use draws on. CompEarned codes: the bank the comp hours go into.</summary>
		public string AccrualBankId { get; set; }
		public string Color { get; set; }
		public int SortOrder { get; set; }
		public bool IsArchived { get; set; }
		/// <summary>The starter code this row was seeded as ("regular", "overtime" …), null for department-made codes.</summary>
		public string SystemKey { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>When pay periods start and end. Pay periods and FLSA work periods are separate (29 CFR 553.224): the work period lives on the rule set.</summary>
	public sealed class WorkforcePayCalendar : WorkforceRow
	{
		public string Name { get; set; }
		/// <summary><see cref="PayFrequencies"/>.</summary>
		public int Frequency { get; set; }
		/// <summary>The first day of any one pay period (weekly and biweekly count from it; semi-monthly and monthly ignore it).</summary>
		public DateTime AnchorDate { get; set; }
		/// <summary>Semi-monthly: the day of the month the second period starts (default 16).</summary>
		public int SecondPeriodStartDay { get; set; } = 16;
		/// <summary>Days after the period end that payday falls (shown only).</summary>
		public int PayDateOffsetDays { get; set; }
		public bool IsDefault { get; set; }
		public bool IsArchived { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>
	/// A pay rule set: the labor law, contract or union agreement a group of members is paid under. The work period, the pay rules (overtime,
	/// callback minimum, rounding, sleep exclusion, comp time, holiday premium) and the compliance checks (rest, continuous hours, averages)
	/// are data in <see cref="RulesJson"/>, seeded from presets the department edits. Resgrid calculates; the department confirms the values.
	/// </summary>
	public sealed class WorkforcePayRuleSet : WorkforceRow
	{
		public string Name { get; set; }
		/// <summary>The preset it started from (<see cref="PayRulePresets"/>), kept for the edition note.</summary>
		public string PresetKey { get; set; }
		/// <summary>Raised on every save; each timecard records the version it was calculated with.</summary>
		public int Version { get; set; } = 1;
		public DateTime EffectiveFrom { get; set; }
		public string PayCalendarId { get; set; }
		/// <summary>FLSA work period length in days (7-28).</summary>
		public int WorkPeriodDays { get; set; } = 7;
		/// <summary>The first day of any one work period.</summary>
		public DateTime WorkPeriodAnchor { get; set; }
		/// <summary><see cref="TimeClockModes"/>.</summary>
		public int TimeClockMode { get; set; }
		/// <summary><see cref="TimeClockGeofenceModes"/> (M0458): whether a punch's location is checked against the member's station.</summary>
		public int GeofenceMode { get; set; }
		/// <summary>The radius around the station a punch counts as inside (null: <see cref="TimeClockGeofence.DefaultRadiusMeters"/>).</summary>
		public int? GeofenceRadiusMeters { get; set; }
		/// <summary>Comma-separated personnel role ids the set applies to (a member override wins; the default set covers everyone else).</summary>
		public string RoleIdsCsv { get; set; }
		public bool IsDefault { get; set; }
		/// <summary>Lower first when a member's roles match more than one set.</summary>
		public int Priority { get; set; }
		public bool IsArchived { get; set; }
		/// <summary>JSON array of <see cref="PayRuleDefinition"/>.</summary>
		public string RulesJson { get; set; }
		/// <summary>The codes worked time is split into: regular, overtime and double time.</summary>
		public string RegularPayCodeId { get; set; }
		public string OvertimePayCodeId { get; set; }
		public string DoubleTimePayCodeId { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>A member's pay settings: the rule set override, cost center, service start (accrual tiers) and, privately, the payroll employee id.</summary>
	public sealed class WorkforcePayMember : WorkforceRow
	{
		public string UserId { get; set; }
		public string RuleSetId { get; set; }
		public string CostCenter { get; set; }
		public DateTime? ServiceStartDate { get; set; }
		/// <summary>Private JSON (<see cref="WorkforcePayMemberContent"/>): the payroll employee id.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	public sealed class WorkforcePayMemberContent
	{
		public string ExternalEmployeeId { get; set; }
	}

	/// <summary>One member's timecard for one pay period. Hours, findings and states are operational; the money is in the private Content.</summary>
	public sealed class WorkforceTimecard : WorkforceRow
	{
		public string UserId { get; set; }
		public string PayCalendarId { get; set; }
		/// <summary>First day of the pay period (department local date).</summary>
		public DateTime PeriodStart { get; set; }
		/// <summary>Last day of the pay period, inclusive.</summary>
		public DateTime PeriodEnd { get; set; }
		public string RuleSetId { get; set; }
		public int RuleSetVersion { get; set; }
		/// <summary><see cref="TimecardStates"/>.</summary>
		public int State { get; set; }
		public decimal TotalHours { get; set; }
		public decimal RegularHours { get; set; }
		public decimal OvertimeHours { get; set; }
		public decimal DoubleTimeHours { get; set; }
		public decimal LeaveHours { get; set; }
		public decimal OtherHours { get; set; }
		public decimal CompEarnedHours { get; set; }
		public int FindingCount { get; set; }
		/// <summary>Findings that stop approval until overridden.</summary>
		public int BlockingCount { get; set; }
		/// <summary>JSON array of <see cref="PayLine"/> without amounts (hours by day and pay code): what payroll is told, minus money.</summary>
		public string PayLinesJson { get; set; }
		/// <summary>JSON array of <see cref="PayFinding"/> with their overrides.</summary>
		public string FindingsJson { get; set; }
		/// <summary>Overtime hours the member takes as comp time this period.</summary>
		public decimal CompElectionHours { get; set; }
		public DateTime? CalculatedOn { get; set; }
		public DateTime? SubmittedOn { get; set; }
		public string SubmittedByUserId { get; set; }
		public DateTime? ApprovedOn { get; set; }
		public string ApprovedByUserId { get; set; }
		public DateTime? LockedOn { get; set; }
		public string LockedByUserId { get; set; }
		public string ExportBatchId { get; set; }
		public DateTime? ExportedOn { get; set; }
		/// <summary>The approvals engine request of a submitted card when the department routes timecards through an approval chain (M0458).</summary>
		public int? ApprovalRequestId { get; set; }
		/// <summary>Private JSON (<see cref="TimecardMoney"/>): rates, line amounts and totals as calculated, frozen at lock.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>An input line of a timecard: rostered time, punched time, a callback, holdover, leave, stipend or an adjustment.</summary>
	public sealed class WorkforceTimeEntry : WorkforceRow
	{
		public string TimecardId { get; set; }
		public string UserId { get; set; }
		/// <summary>Department local date the time counts on (the start date for time crossing midnight).</summary>
		public DateTime WorkDate { get; set; }
		public DateTime? StartsOnUtc { get; set; }
		public DateTime? EndsOnUtc { get; set; }
		public decimal Hours { get; set; }
		/// <summary>FlatPerUnit codes: how many units (calls, stipends).</summary>
		public decimal? Units { get; set; }
		/// <summary>Null: worked time the rules split into regular, overtime and double time. Otherwise the code the line is paid as.</summary>
		public string PayCodeId { get; set; }
		/// <summary><see cref="TimeEntrySources"/>.</summary>
		public int Source { get; set; }
		/// <summary>Where a system line came from ("shiftday:12:3", "workshiftday:…", "punch:…", "timeoff:…").</summary>
		public string SourceRef { get; set; }
		/// <summary>Built from the roster, punches or time off and replaced on refresh; a manual line is never replaced.</summary>
		public bool IsSystem { get; set; }
		/// <summary>A supervisor or the member took the line off the card (kept for the record, not paid).</summary>
		public bool IsExcluded { get; set; }
		/// <summary>24-hour tours: sleep was interrupted, so the sleep exclusion does not apply (29 CFR 785.22).</summary>
		public bool SleepInterrupted { get; set; }
		/// <summary>Adjustment lines: the locked timecard they correct.</summary>
		public string AdjustsTimecardId { get; set; }
		public int? ShiftId { get; set; }
		/// <summary>The shift day a roster, holdover or callback line belongs to (M0458; null for other lines).</summary>
		public int? ShiftDayId { get; set; }
		public int? CallId { get; set; }
		/// <summary>Private JSON (<see cref="TimeEntryContent"/>): the note and an amount override.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	public sealed class TimeEntryContent
	{
		public string Note { get; set; }
		/// <summary>An amount that replaces the priced amount (a stipend of an unusual value, a correction).</summary>
		public decimal? Amount { get; set; }
	}

	/// <summary>The append-only timecard history: every edit with its reason, the member's signature, approval, return, lock, reopen and export.</summary>
	public sealed class WorkforceTimecardEvent : WorkforceRow
	{
		public string TimecardId { get; set; }
		public string UserId { get; set; }
		/// <summary><see cref="TimecardEventKinds"/>.</summary>
		public int Kind { get; set; }
		public int? FromState { get; set; }
		public int? ToState { get; set; }
		public string EntryId { get; set; }
		/// <summary>Private JSON {"Note": …}: the reason or comment.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
	}

	/// <summary>A time clock punch. Append-only: a correction is a new punch that replaces (or voids) the earlier one.</summary>
	public sealed class WorkforceTimePunch : WorkforceRow
	{
		public string UserId { get; set; }
		/// <summary><see cref="TimePunchKinds"/>.</summary>
		public int Kind { get; set; }
		public DateTime PunchedOn { get; set; }
		/// <summary><see cref="TimePunchSources"/>.</summary>
		public int Source { get; set; }
		public decimal? Latitude { get; set; }
		public decimal? Longitude { get; set; }
		public decimal? AccuracyMeters { get; set; }
		public string ReplacesPunchId { get; set; }
		public bool IsVoid { get; set; }
		/// <summary><see cref="PunchGeofenceResults"/> (M0458): the location check made when the punch was taken (null: no check).</summary>
		public int? GeofenceResult { get; set; }
		/// <summary>Metres from the station when the location was checked.</summary>
		public decimal? DistanceMeters { get; set; }
		/// <summary>The kiosk whose code the member scanned (kiosk punches only).</summary>
		public string KioskId { get; set; }
		/// <summary>Private JSON {"Note": …}: the correction reason.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
	}

	/// <summary>
	/// A time clock kiosk (shifts plan §7.3, M0458): a station screen, open under a supervisor's session, that shows a code changing every 30
	/// seconds. A member scans it and punches from their own signed-in phone with source Kiosk: the code proves they were at the screen, no
	/// shared PIN or device credential exists, and the punch is the member's own. <see cref="CodeSecret"/> keys the codes (never shown).
	/// </summary>
	public sealed class WorkforceTimeClockKiosk : WorkforceRow
	{
		public string Name { get; set; }
		/// <summary>The station the kiosk stands at (its punches count as inside that station's geofence).</summary>
		public int? DepartmentGroupId { get; set; }
		[Newtonsoft.Json.JsonIgnore] public string CodeSecret { get; set; }
		public bool IsArchived { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>A leave bank (vacation, sick, holiday, comp …). Configuration, never protected.</summary>
	public sealed class WorkforceAccrualBank : WorkforceRow
	{
		public string Name { get; set; }
		public string Code { get; set; }
		/// <summary><see cref="AccrualBankKinds"/>.</summary>
		public int Kind { get; set; }
		public bool AllowNegative { get; set; }
		/// <summary>Accrual stops at this balance (comp: 480 / 240 under FLSA 7(o)).</summary>
		public decimal? MaxBalanceHours { get; set; }
		/// <summary>At the fiscal year start, hours above this expire.</summary>
		public decimal? CarryoverMaxHours { get; set; }
		public int FiscalYearStartMonth { get; set; } = 1;
		/// <summary>The pay code a payout (buyback) is paid as.</summary>
		public string PayoutPayCodeId { get; set; }
		public int SortOrder { get; set; }
		public bool IsArchived { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>How a bank accrues, for which roles and seniority tier.</summary>
	public sealed class WorkforceAccrualRule : WorkforceRow
	{
		public string BankId { get; set; }
		public string Name { get; set; }
		/// <summary>Blank: every member with a seat.</summary>
		public string RoleIdsCsv { get; set; }
		public int? MinServiceMonths { get; set; }
		public int? MaxServiceMonths { get; set; }
		/// <summary><see cref="AccrualMethods"/>.</summary>
		public int Method { get; set; }
		/// <summary>PerHourWorked: hours earned per hour worked (0.0577 ≈ 120 h a year on 2,080). Otherwise hours per period, month or year.</summary>
		public decimal RateHours { get; set; }
		/// <summary>No accrual until the member has this many days of service.</summary>
		public int WaitingDays { get; set; }
		public bool IsArchived { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>The append-only leave ledger. A balance is the sum of a member's entries in a bank; a correction is a reversal entry.</summary>
	public sealed class WorkforceAccrualEntry : WorkforceRow
	{
		public string BankId { get; set; }
		public string UserId { get; set; }
		/// <summary><see cref="AccrualEntryKinds"/>.</summary>
		public int Kind { get; set; }
		/// <summary>Signed: earned is positive, used, paid out and expired are negative.</summary>
		public decimal Hours { get; set; }
		public DateTime EffectiveOn { get; set; }
		/// <summary><see cref="AccrualSourceKinds"/>.</summary>
		public int SourceKind { get; set; }
		/// <summary>Idempotency key with BankId, UserId, Kind and SourceKind ("timecard:{id}", "grant:2026-12", "yearend:2027").</summary>
		public string SourceRef { get; set; }
		public string ReversesEntryId { get; set; }
		/// <summary>Private JSON (<see cref="AccrualEntryContent"/>): reason and a payout's cash amount.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
	}

	public sealed class AccrualEntryContent
	{
		public string Reason { get; set; }
		public decimal? PayoutAmount { get; set; }
	}

	/// <summary>A payroll export layout: format, grouping and the column mapping. Configuration, never protected.</summary>
	public sealed class WorkforcePayrollExportProfile : WorkforceRow
	{
		public string Name { get; set; }
		/// <summary><see cref="PayrollExportFormats"/>.</summary>
		public int Format { get; set; }
		/// <summary><see cref="PayrollExportGroupings"/>.</summary>
		public int Grouping { get; set; }
		public bool IncludeHeader { get; set; } = true;
		public string DateFormat { get; set; } = "yyyy-MM-dd";
		public int DecimalPlaces { get; set; } = 2;
		/// <summary>JSON array of <see cref="PayrollExportColumn"/>.</summary>
		public string ColumnsJson { get; set; }
		/// <summary>JSON object pay code id → payroll code, overriding the pay code's own ExternalCode for this layout.</summary>
		public string PayCodeMapJson { get; set; }
		public string PresetKey { get; set; }
		/// <summary>Rates and amounts are written (needs the private timecard money).</summary>
		public bool IncludeAmounts { get; set; }
		public int Version { get; set; } = 1;
		public bool IsArchived { get; set; }
		/// <summary>Egress acknowledgement (shifts plan §12.5, M0458): when an Export payroll holder confirmed this profile's files may leave Resgrid
		/// by Workflow (SFTP, S3, HTTP). Cleared when the profile's columns, format or amounts change; download needs no acknowledgement.</summary>
		public DateTime? EgressAcknowledgedOn { get; set; }
		public string EgressAcknowledgedByUserId { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public int Revision { get; set; } = 1;
	}

	/// <summary>An immutable export: the file (private), its checksum and what it covered. Re-exporting writes a new batch.</summary>
	public sealed class WorkforcePayrollExportBatch : WorkforceRow
	{
		public string ProfileId { get; set; }
		public int ProfileVersion { get; set; }
		public string ProfileName { get; set; }
		public string PayCalendarId { get; set; }
		public DateTime PeriodStart { get; set; }
		public DateTime PeriodEnd { get; set; }
		public int TimecardCount { get; set; }
		public int MemberCount { get; set; }
		public int LineCount { get; set; }
		public decimal TotalHours { get; set; }
		/// <summary>SHA-256 of the file bytes, lowercase hex.</summary>
		public string Checksum { get; set; }
		public string FileName { get; set; }
		public string ContentType { get; set; }
		public string SupersedesBatchId { get; set; }
		/// <summary>Private: the file text.</summary>
		public string Content { get; set; }
		public bool IsProtected { get; set; }
	}

	/// <summary>
	/// The SM7 tables in the generic Workforce Pro store and their ADP slot. Content is wholly private JSON (catalog 42, Personnel family,
	/// ViewProtectedPersonnelData): money, notes, payroll ids and export files. Hours, dates, pay codes, states and findings are operational.
	/// </summary>
	public static class WorkforcePayTables
	{
		/// <summary>The catalog version the SM7 Content columns joined ADP in (41 is SM4 time off, 2026-12-06).</summary>
		public const int CatalogVersion = 42;

		/// <summary>The broker workload purpose the pay engine, reports and exports decrypt through (the Business Ops costing purpose, already
		/// allow-listed in DataProtectionConfig.BrokerWorkloadPurposes, so a protected department's pay is priced the same way its field costs are).</summary>
		public const string WorkloadPurpose = Resgrid.Model.Workforce.WorkforceProtectedFields.CostingWorkloadPurpose;

		/// <summary>The decrypt purpose of a payroll export (shifts plan §12.5): the preview, the batch, its download and its Workflow delivery read
		/// the payroll employee ids, amounts and the file through it, never through costing. On DataProtectionConfig.BrokerWorkloadPurposes; each
		/// host credential that exports (Web, Web.Services, Workers for Workflow delivery) must list it too.</summary>
		public const string ExportWorkloadPurpose = "payroll-export";

		public static readonly IReadOnlyDictionary<Type, string> All = new Dictionary<Type, string>
		{
			[typeof(WorkforcePayCode)] = "WorkforcePayCodes",
			[typeof(WorkforcePayCalendar)] = "WorkforcePayCalendars",
			[typeof(WorkforcePayRuleSet)] = "WorkforcePayRuleSets",
			[typeof(WorkforcePayMember)] = "WorkforcePayMembers",
			[typeof(WorkforceTimecard)] = "WorkforceTimecards",
			[typeof(WorkforceTimeEntry)] = "WorkforceTimeEntries",
			[typeof(WorkforceTimecardEvent)] = "WorkforceTimecardEvents",
			[typeof(WorkforceTimePunch)] = "WorkforceTimePunches",
			[typeof(WorkforceAccrualBank)] = "WorkforceAccrualBanks",
			[typeof(WorkforceAccrualRule)] = "WorkforceAccrualRules",
			[typeof(WorkforceAccrualEntry)] = "WorkforceAccrualEntries",
			[typeof(WorkforcePayrollExportProfile)] = "WorkforcePayrollExportProfiles",
			[typeof(WorkforcePayrollExportBatch)] = "WorkforcePayrollExportBatches",
			[typeof(WorkforceTimeClockKiosk)] = "WorkforceTimeClockKiosks"
		};

		/// <summary>Written once and never changed (the repository refuses an update or delete).</summary>
		public static readonly IReadOnlyCollection<Type> AppendOnly = new HashSet<Type>
		{
			typeof(WorkforceTimecardEvent), typeof(WorkforceTimePunch), typeof(WorkforceAccrualEntry), typeof(WorkforcePayrollExportBatch)
		};

		/// <summary>Tables whose Content is wholly private (sealed column "Content", marker "IsProtected").</summary>
		public static readonly ISet<string> ProtectedContent = new HashSet<string>(StringComparer.Ordinal)
		{
			"WorkforcePayMembers", "WorkforceTimecards", "WorkforceTimeEntries", "WorkforceTimecardEvents", "WorkforceTimePunches", "WorkforceAccrualEntries",
			"WorkforcePayrollExportBatches"
		};

		public static bool IsProtected(Type type) => All.TryGetValue(type, out var table) && ProtectedContent.Contains(table);

		/// <summary>The catalog field accessor of a protected row (FieldId "table.content") for the protected read and write services.</summary>
		public static IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)> Fields<T>() where T : WorkforceRow
		{
			var fields = new Dictionary<string, (Func<T, string>, Action<T, string>)>();
			if (!IsProtected(typeof(T)))
				return fields;
			fields[All[typeof(T)].ToLowerInvariant() + ".content"] = (row => ContentOf(row), (row, value) => SetContent(row, value));
			return fields;
		}

		public static string ContentOf(WorkforceRow row) => row switch
		{
			WorkforcePayMember r => r.Content,
			WorkforceTimecard r => r.Content,
			WorkforceTimeEntry r => r.Content,
			WorkforceTimecardEvent r => r.Content,
			WorkforceTimePunch r => r.Content,
			WorkforceAccrualEntry r => r.Content,
			WorkforcePayrollExportBatch r => r.Content,
			_ => null
		};

		public static void SetContent(WorkforceRow row, string value)
		{
			switch (row)
			{
				case WorkforcePayMember r: r.Content = value; break;
				case WorkforceTimecard r: r.Content = value; break;
				case WorkforceTimeEntry r: r.Content = value; break;
				case WorkforceTimecardEvent r: r.Content = value; break;
				case WorkforceTimePunch r: r.Content = value; break;
				case WorkforceAccrualEntry r: r.Content = value; break;
				case WorkforcePayrollExportBatch r: r.Content = value; break;
			}
		}

		public static void MarkProtected(WorkforceRow row)
		{
			switch (row)
			{
				case WorkforcePayMember r: r.IsProtected = true; break;
				case WorkforceTimecard r: r.IsProtected = true; break;
				case WorkforceTimeEntry r: r.IsProtected = true; break;
				case WorkforceTimecardEvent r: r.IsProtected = true; break;
				case WorkforceTimePunch r: r.IsProtected = true; break;
				case WorkforceAccrualEntry r: r.IsProtected = true; break;
				case WorkforcePayrollExportBatch r: r.IsProtected = true; break;
			}
		}
	}
}
