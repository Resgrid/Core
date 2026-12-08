namespace Resgrid.Model.WorkforcePay
{
	// Workforce Pro SM7 time and pay (shifts-scheduling-modernization-plan.md §4.8, §4.12-§4.14, §14). Every enum is stored as an int:
	// append only, never renumber.

	/// <summary>What a department pay code pays for. Drives the pay engine (worked time, overtime, leave, flat lines) and the Business Ops
	/// costing map; the department's own code, name, multiplier and payroll code sit on the row.</summary>
	public enum PayCodeCategories
	{
		Regular = 0,
		Overtime = 1,
		DoubleTime = 2,
		/// <summary>Paid holiday not worked (hours, not hours worked).</summary>
		Holiday = 3,
		/// <summary>An extra premium on hours worked on a holiday (additive, e.g. 0.5).</summary>
		HolidayPremium = 4,
		Leave = 5,
		Callback = 6,
		Holdover = 7,
		Standby = 8,
		Training = 9,
		Travel = 10,
		Acting = 11,
		Premium = 12,
		Stipend = 13,
		PerCall = 14,
		/// <summary>Overtime taken as comp time: hours credited to a leave bank instead of paid.</summary>
		CompEarned = 15,
		Court = 16,
		Adjustment = 17,
		Other = 18
	}

	/// <summary>How a pay code is priced: hours × the member's hourly rate × the multiplier, or units × a flat amount.</summary>
	public enum PayCodeBases { Hourly = 0, FlatPerUnit = 1 }

	public enum PayFrequencies { Weekly = 0, Biweekly = 1, SemiMonthly = 2, Monthly = 3 }

	/// <summary>A rule in a pay rule set. 1-99 are pay rules (they change pay lines); 101+ are compliance checks (they raise findings on the
	/// timecard). Parameters live in the rule's JSON.</summary>
	public enum PayRuleKinds
	{
		WorkPeriodOvertime = 1,
		DailyOvertime = 2,
		DailyDoubleTime = 3,
		CallbackMinimum = 4,
		Rounding = 5,
		SleepExclusion = 6,
		HolidayPremium = 7,
		CompTime = 8,
		/// <summary>How shift-trade time is paid (SM4 trade ledger): Mode "scheduled" (the default, also with no rule) pays the scheduled member as
		/// if they worked and leaves the substitute's hours out of hours worked and overtime (29 CFR 553.31, FLSA 7(p)(3)); Mode "worker" pays
		/// the member who worked. Compliance checks always use the time each member was actually on duty.</summary>
		TradedTime = 9,
		/// <summary>Per-call pay (shifts plan §4.15, R15 paid part): one line of the rule's flat-per-unit pay code (category PerCall) per call the
		/// member responded to in the period, from the call data Resgrid already has. Mode "responded" (default: a status set toward the call or
		/// a check-in on it) or "checked_in" (a check-in on the call only).</summary>
		PerCallPay = 10,
		MaxContinuousHours = 101,
		MinRestBetweenShifts = 102,
		MaxHoursInWorkPeriod = 103,
		MaxHoursInRollingDays = 104,
		MaxConsecutiveDays = 105,
		RollingAverageWeeklyHours = 106,
		MaxShiftLength = 107,
		/// <summary>R16 nominal fee: per-call and stipend pay in the period above the rule's share (Multiplier, default 0.20) of the reference pay the
		/// department enters for the same services in the period (ReferenceAmount). Resgrid calculates; the department confirms with its adviser.</summary>
		NominalFeeCeiling = 108,
		/// <summary>R16 status guard: per-call or stipend (volunteer) pay on the same card as hourly paid work for the department. A public agency's
		/// employee may not volunteer for it in the same kind of work (29 CFR 553.102); the department confirms which work is the same.</summary>
		StatusGuard = 109
	}

	/// <summary>How a compliance finding treats approval: Info and Warn show; RequireReason and Block need a supervisor override with a reason
	/// before the timecard can be approved.</summary>
	public enum PayRuleSeverities { Info = 0, Warn = 1, RequireReason = 2, Block = 3 }

	/// <summary>Open → Submitted (member signs, L1) → Approved (supervisor, L2) → Locked (payroll lock) → Exported. Returned and reopened cards go
	/// back to Open. Locked and Exported cards never change: corrections are adjustment lines on a later card.</summary>
	public enum TimecardStates { Open = 0, Submitted = 1, Approved = 2, Locked = 3, Exported = 4 }

	public enum TimeEntrySources
	{
		Roster = 0,
		TimeClock = 1,
		Manual = 2,
		Callback = 3,
		Holdover = 4,
		TimeOff = 5,
		Training = 6,
		CallResponse = 7,
		Stipend = 8,
		Adjustment = 9,
		Payout = 10,
		/// <summary>A shift the member was scheduled for and traded away: paid as if worked under the "scheduled" traded-time mode.</summary>
		TradeCredit = 11,
		/// <summary>A shift the member worked for someone else in a trade: left out of hours worked and overtime under the "scheduled" mode.</summary>
		TradeWorked = 12
	}

	/// <summary>The append-only timecard history (WorkforceTimecardEvents).</summary>
	public enum TimecardEventKinds
	{
		Generated = 1,
		Refreshed = 2,
		EntryAdded = 3,
		EntryChanged = 4,
		EntryRemoved = 5,
		Submitted = 6,
		Approved = 7,
		Returned = 8,
		Locked = 9,
		Reopened = 10,
		Exported = 11,
		FindingOverridden = 12,
		CompElected = 13
	}

	public enum TimePunchKinds { In = 0, Out = 1 }

	public enum TimePunchSources { Web = 0, Mobile = 1, Kiosk = 2, Supervisor = 3, Api = 4 }

	/// <summary>The time clock's location check (rule set, M0458). Off: no check. Record: the result is kept on the punch and a punch outside the
	/// station raises a Warn finding on the card. Require: a punch outside the station (or without a location) is refused; kiosk punches always
	/// pass (the kiosk's code proves presence).</summary>
	public enum TimeClockGeofenceModes { Off = 0, Record = 1, Require = 2 }

	/// <summary>What a punch's location check found.</summary>
	public enum PunchGeofenceResults { NoLocation = 0, Inside = 1, Outside = 2, NoStation = 3, Kiosk = 4 }

	/// <summary>How punches meet the schedule. RosterOnly: the roster is paid, punches are only checked against it. RosterWithPunchExtensions:
	/// the roster is paid and a punch out after the rostered end (or in before the start) adds holdover / early-relief time. PunchesOnly: the
	/// punched time is paid (hourly staff).</summary>
	public enum TimeClockModes { RosterOnly = 0, RosterWithPunchExtensions = 1, PunchesOnly = 2 }

	public enum AccrualBankKinds { Vacation = 0, Sick = 1, Holiday = 2, Comp = 3, Personal = 4, Custom = 5 }

	public enum AccrualMethods { PerHourWorked = 0, PerPayPeriod = 1, Monthly = 2, Annual = 3 }

	public enum AccrualEntryKinds
	{
		Opening = 0,
		Accrual = 1,
		Usage = 2,
		Adjustment = 3,
		Payout = 4,
		Carryover = 5,
		Expiry = 6,
		Reversal = 7,
		CompEarned = 8
	}

	public enum AccrualSourceKinds { Manual = 0, Timecard = 1, Grant = 2, YearEnd = 3, Import = 4 }

	/// <summary>Semicolon: the delimited text most continental European payroll packages import. Pipe: "|" delimited text.</summary>
	/// <summary>Xlsx: one worksheet (header, then one row per record); numbers as numbers, text as literal text (no formulas). Stored base64 on the batch.</summary>
	public enum PayrollExportFormats { Csv = 0, Tsv = 1, FixedWidth = 2, Json = 3, Semicolon = 4, Pipe = 5, Xlsx = 6 }

	/// <summary>PerMember: one row per member and period, each pay code's hours in the columns that pick it (<see cref="PayrollExportColumn.PayCodes"/>).</summary>
	public enum PayrollExportGroupings { PerLine = 0, PerDay = 1, PerPeriod = 2, PerMember = 3 }
}
