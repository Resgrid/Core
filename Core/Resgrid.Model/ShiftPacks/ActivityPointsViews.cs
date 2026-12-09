using System;
using System.Collections.Generic;

namespace Resgrid.Model.ShiftPacks
{
	/// <summary>What the activity points pages and the v4 API need first: the caller's rights, the program and its revision, the program year.</summary>
	public sealed class ActivityPointsContext
	{
		/// <summary>The pack is on (Shifts.ActivityPoints and the Shifts module) and the caller is a current member.</summary>
		public bool Enabled { get; set; }

		/// <summary>Manage Activity Points (154) or a department admin: program, manual credits, sync, corrections queue, every member's points.</summary>
		public bool CanManage { get; set; }

		/// <summary>The member may see their own points and ask for corrections (the program allows it, or they manage the program).</summary>
		public bool CanSeeOwn { get; set; }

		public bool HasProgram => Program != null;

		/// <summary>The department's program; null until one is saved.</summary>
		public ActivityPointsProgram Program { get; set; }

		public int Revision { get; set; }

		/// <summary>Today in the department's zone.</summary>
		public DateTime TodayLocal { get; set; }

		/// <summary>The program year today falls in (January when no program is saved).</summary>
		public int CurrentYear { get; set; }
	}

	/// <summary>The outcome of one credit sync (bounded per run).</summary>
	public sealed class ActivityPointsSyncResult
	{
		public int Year { get; set; }

		/// <summary>Credits written by this run.</summary>
		public int Added { get; set; }

		/// <summary>Credits written per category key.</summary>
		public Dictionary<string, int> AddedByCategory { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

		/// <summary>Every source was read and every credit written; false when the run stopped at its limit or a source could not be read.</summary>
		public bool Complete { get; set; } = true;

		/// <summary>The run stopped at <see cref="ActivityPointsLimits.MaxSyncInsertsPerRun"/> credits: run it again for the rest.</summary>
		public bool LimitReached { get; set; }

		/// <summary>The automatic sync before a report was skipped because one ran for the year moments ago.</summary>
		public bool Skipped { get; set; }

		/// <summary>The department is locked for a maintenance operation (data entry paused): nothing was written and the run is not complete.</summary>
		public bool Locked { get; set; }

		/// <summary>Sources that could not be read this run ("calls", "onscene", "training", "calendar", "roster").</summary>
		public List<string> NotRead { get; set; } = new List<string>();
	}

	/// <summary>One ledger row as the pages show it.</summary>
	public sealed class ActivityCreditView
	{
		public ActivityCreditEntry Entry { get; set; }
		public string MemberName { get; set; }
		public string CategoryName { get; set; }

		/// <summary>The entry reverses another (a negative quantity).</summary>
		public bool IsReversal => !string.IsNullOrWhiteSpace(Entry?.ReversesEntryId);

		/// <summary>Another entry reverses this one.</summary>
		public bool IsReversed { get; set; }

		/// <summary>A pending correction request names this entry.</summary>
		public bool HasPendingCorrection { get; set; }
	}

	/// <summary>A page of the ledger for one program year.</summary>
	public sealed class ActivityCreditPage
	{
		public int Year { get; set; }
		public DateTime Start { get; set; }
		public DateTime End { get; set; }
		public int Total { get; set; }
		public int Skip { get; set; }
		public int Take { get; set; }
		public List<ActivityCreditView> Items { get; set; } = new List<ActivityCreditView>();
	}

	/// <summary>A manager's credit typed in by hand (an office held, a miscellaneous activity, a missing drill).</summary>
	public sealed class ActivityManualCreditInput
	{
		public string UserId { get; set; }
		public string CategoryKey { get; set; }
		/// <summary>Department-local date of the activity.</summary>
		public DateTime OccurredOn { get; set; }
		/// <summary>Occurrences or hours (Flat categories: any positive quantity counts once).</summary>
		public decimal Quantity { get; set; }
		/// <summary>A short operational label ("Secretary", "Pancake breakfast"). Never a note about the person.</summary>
		public string Label { get; set; }
	}

	/// <summary>A member's correction request: a disputed entry (<see cref="EntryId"/>, quantity 0 removes it) or a missing credit.</summary>
	public sealed class ActivityCorrectionInput
	{
		public string EntryId { get; set; }
		public string CategoryKey { get; set; }
		public DateTime OccurredOn { get; set; }
		public decimal Quantity { get; set; }
		public string Reason { get; set; }
	}

	/// <summary>A correction request as the queue and the member's page show it.</summary>
	public sealed class ActivityCorrectionView
	{
		public ActivityCreditCorrection Correction { get; set; }
		public string MemberName { get; set; }
		public string CategoryName { get; set; }
		public string DecidedByName { get; set; }
		/// <summary>The disputed entry, when the request names one.</summary>
		public ActivityCreditEntry Entry { get; set; }
	}

	/// <summary>The annual service-credit report (R15): every member's points per category for one program year.</summary>
	public sealed class ActivityPointsReport
	{
		public int Year { get; set; }
		/// <summary>Department-local [Start, End) of the program year.</summary>
		public DateTime Start { get; set; }
		public DateTime End { get; set; }
		/// <summary>Calls the department had in the year (to date for the running year): the percent-of-calls denominator.</summary>
		public int DepartmentCalls { get; set; }
		public string ProgramName { get; set; }
		public string PresetKey { get; set; }
		public decimal Threshold { get; set; }
		/// <summary>The program's enabled categories, in program order (the report's columns).</summary>
		public List<ActivityPointsCategory> Categories { get; set; } = new List<ActivityPointsCategory>();
		public List<ActivityPointsMemberResult> Members { get; set; } = new List<ActivityPointsMemberResult>();
		/// <summary>Members who reached the threshold.</summary>
		public int MetCount { get; set; }
		/// <summary>The report holds only the caller's own row (a member without Manage Activity Points).</summary>
		public bool OwnOnly { get; set; }
		/// <summary>The sync that ran before the report (null when none ran).</summary>
		public ActivityPointsSyncResult Sync { get; set; }
		/// <summary>The year's ledger has more than <see cref="ActivityPointsLimits.MaxLedgerRows"/> rows and the read stopped there: totals may be low.</summary>
		public bool Truncated { get; set; }
		/// <summary>The report covers a year that has not ended.</summary>
		public bool YearInProgress { get; set; }
	}

	public static class ActivityPointsLimits
	{
		/// <summary>The most credits one sync run writes (a department's first sync of a busy year may take several runs).</summary>
		public const int MaxSyncInsertsPerRun = 2000;

		/// <summary>The most ledger rows one report reads.</summary>
		public const int MaxLedgerRows = 200_000;

		public const decimal MaxQuantity = 10000m;

		public const int MaxLabelLength = 200;

		/// <summary>Pending correction requests one member may have open at once.</summary>
		public const int MaxPendingCorrectionsPerMember = 20;

		/// <summary>The earliest and latest program years the pages accept.</summary>
		public const int MinYear = 2000;
		public const int MaxYear = 2200;
	}
}
