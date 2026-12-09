using System;
using System.Collections.Generic;

namespace Resgrid.Model.LaborAnalytics
{
	// SM9 labor analytics (Workforce Pro, shifts plan §7.3, §11.3, §12.4-§12.5): the facts feed SM7 pay hands to labor analytics, what a reader
	// may do, the report shapes of every view, budgets, funding sources and tags, saved reports and the export file. Money (amounts, rates and
	// budget figures) is null unless the reader may see pay and it resolved under their grant; hours are operational.

	/// <summary>A member's leave bank balance in hours (operational) as of the feed's end date.</summary>
	public sealed class LaborBalanceFact
	{
		public string UserId { get; set; }
		public string BankId { get; set; }
		public string BankName { get; set; }
		/// <summary><see cref="Resgrid.Model.WorkforcePay.AccrualBankKinds"/>.</summary>
		public int BankKind { get; set; }
		public decimal BalanceHours { get; set; }
	}

	/// <summary>A member's hourly rate (money: only in a feed that includes money).</summary>
	public sealed class LaborRateFact
	{
		public string UserId { get; set; }
		public decimal? HourlyRate { get; set; }
		/// <summary><see cref="LeaveRateSources"/>.</summary>
		public string RateSource { get; set; }
		public string Currency { get; set; }
	}

	/// <summary>
	/// The SM7 pay facts of a range (IWorkforcePayService.GetLaborAnalyticsFactsAsync): one fact per pay line dated in the range of every
	/// timecard overlapping it and, when the caller asks for balances, the leave balances per member and bank and (money readers) the members'
	/// hourly rates.
	/// </summary>
	public sealed class LaborFactsResult
	{
		public DateTime From { get; set; }
		public DateTime To { get; set; }
		/// <summary>The reader sees every member; false: an approver locked to their group (<see cref="ScopeGroupId"/>).</summary>
		public bool DepartmentWide { get; set; }
		public int? ScopeGroupId { get; set; }
		/// <summary>Money was asked for and the reader may see pay.</summary>
		public bool MoneyRequested { get; set; }
		/// <summary>Amounts are in the facts (every card resolved under the reader's grant, one currency).</summary>
		public bool MoneyIncluded { get; set; }
		/// <summary>A card stayed sealed under the reader's grant: every amount is left out (a total missing some members would read as the whole).</summary>
		public bool MoneyWithheld { get; set; }
		/// <summary>Cards were priced in more than one currency: amounts are left out rather than added together.</summary>
		public bool MixedCurrencies { get; set; }
		public string Currency { get; set; }
		/// <summary>A member's rate stayed sealed (that member's rate is left out).</summary>
		public bool RatesWithheld { get; set; }
		public int TimecardCount { get; set; }
		/// <summary>The members with a timecard overlapping the range (in the reader's scope).</summary>
		public List<string> MemberUserIds { get; set; } = new List<string>();
		public List<LaborFact> Facts { get; set; } = new List<LaborFact>();
		public List<LaborBalanceFact> Balances { get; set; } = new List<LaborBalanceFact>();
		public List<LaborRateFact> Rates { get; set; } = new List<LaborRateFact>();
	}

	/// <summary>What the acting member may see and do in labor analytics (navigation and buttons; the service enforces every call itself).</summary>
	public sealed class LaborAnalyticsAccess
	{
		/// <summary>Workforce Pro offered and Workforce.Timecards and Workforce.LaborAnalytics on.</summary>
		public bool Offered { get; set; }
		public bool IsMember { get; set; }
		/// <summary>View labor analytics (155), or an SM7 labor cost reader (Manage pay setup, Export payroll, Approve timecards).</summary>
		public bool CanRead { get; set; }
		/// <summary>Amounts, rates and budget figures: View labor analytics or Manage pay setup.</summary>
		public bool CanSeeMoney { get; set; }
		/// <summary>Every member; false for an approver locked to their group.</summary>
		public bool DepartmentWide { get; set; }
		public int? ScopeGroupId { get; set; }
		/// <summary>Budgets, funding sources, tags and shared saved reports: licensed, the acting member's seat, and 155 or Manage pay setup.</summary>
		public bool CanManage { get; set; }
		/// <summary>The add-on lapsed: reads and exports stay, writes are refused.</summary>
		public bool ReadOnly { get; set; }
		public bool Licensed { get; set; }
		public bool HoldsSeat { get; set; }
		public bool IsDepartmentAdmin { get; set; }
		public bool HoldsViewLaborAnalytics { get; set; }
		public bool HoldsManagePay { get; set; }
		public bool HoldsExportPayroll { get; set; }
		public bool HoldsApproveTimecards { get; set; }
	}

	/// <summary>A pick-list entry (groups, budgets, funding sources, saved reports).</summary>
	public sealed class LaborOption
	{
		public string Key { get; set; }
		public string Label { get; set; }

		public LaborOption() { }

		public LaborOption(string key, string label)
		{
			Key = key;
			Label = label;
		}
	}

	/// <summary>What every view returns besides its figures: the range read, the filter as applied and whether money is in it.</summary>
	public abstract class LaborReportBase
	{
		public string View { get; set; }
		public DateTime From { get; set; }
		public DateTime To { get; set; }
		public LaborReportFilter Filter { get; set; }
		public bool MoneyIncluded { get; set; }
		/// <summary>The reader may see money but some stayed sealed under their grant (reveal to see it).</summary>
		public bool MoneyWithheld { get; set; }
		public bool MixedCurrencies { get; set; }
		public string Currency { get; set; }
		public bool DepartmentWide { get; set; }
		public int? ScopeGroupId { get; set; }
		public int TimecardCount { get; set; }
		/// <summary>The groups the reader may filter by.</summary>
		public List<LaborOption> Groups { get; set; } = new List<LaborOption>();
		/// <summary>Department-local today when the report was made.</summary>
		public DateTime Today { get; set; }
	}

	public sealed class LaborOvertimeSpendReport : LaborReportBase
	{
		public string GroupBy { get; set; }
		public List<LaborSpendRow> Rows { get; set; } = new List<LaborSpendRow>();
		public LaborSpendRow Totals { get; set; } = new LaborSpendRow();
		/// <summary>Position or station could not be worked out for every shift day (too many days in the range, or a roster read failed).</summary>
		public bool DimensionPartial { get; set; }
	}

	public sealed class LaborBudgetSummary
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public DateTime StartDate { get; set; }
		public DateTime EndDate { get; set; }
		public int? GroupId { get; set; }
		public string GroupName { get; set; }
	}

	public sealed class LaborOvertimeForecastReport : LaborReportBase
	{
		/// <summary>The budget forecast against; null when none was picked or none exists.</summary>
		public LaborBudgetSummary Budget { get; set; }
		/// <summary>The budget's figures stayed sealed (or the reader may not see them): the forecast runs without them.</summary>
		public bool BudgetWithheld { get; set; }
		public List<LaborOption> Budgets { get; set; } = new List<LaborOption>();
		public OvertimeForecastResult Forecast { get; set; } = new OvertimeForecastResult();
	}

	public sealed class LaborLeaveLiabilityReport : LaborReportBase
	{
		public DateTime AsOf { get; set; }
		public bool RatesWithheld { get; set; }
		public LeaveLiabilityResult Result { get; set; } = new LeaveLiabilityResult();
	}

	public static class LaborForecastUnits
	{
		public const string Hours = "hours";
		public const string Vacancies = "vacancies";
	}

	public sealed class LaborWeeklyForecastReport : LaborReportBase
	{
		/// <summary><see cref="LaborForecastUnits"/>.</summary>
		public string Unit { get; set; }
		public int HistoryYears { get; set; }
		public List<WeeklyForecastRow> Rows { get; set; } = new List<WeeklyForecastRow>();
		public decimal TotalKnown { get; set; }
		public decimal TotalPattern { get; set; }
		public decimal TotalForecast { get; set; }
		/// <summary>The roster or time-off read failed, or the roster could not read leave: the known figures are missing, not zero.</summary>
		public bool KnownUnavailable { get; set; }
		/// <summary>The history read (past approved time off, past vacancies) failed: the pattern figures are missing, not zero.</summary>
		public bool HistoryUnavailable { get; set; }
	}

	public sealed class LaborEqualizationReport : LaborReportBase
	{
		public decimal ThresholdPercent { get; set; }
		public List<EqualizationRank> Ranks { get; set; } = new List<EqualizationRank>();
	}

	public sealed class LaborFundingRow
	{
		/// <summary>The funding source id; empty for overtime that is not tagged.</summary>
		public string Key { get; set; }
		public string Label { get; set; }
		/// <summary><see cref="FundingSourceKinds"/>; null for the untagged row.</summary>
		public int? Kind { get; set; }
		public string Reference { get; set; }
		public bool IsArchived { get; set; }
		public int TaggedEntries { get; set; }
		public int Members { get; set; }
		public decimal OvertimeHours { get; set; }
		public decimal TotalHours { get; set; }
		/// <summary>Null when the reader may not see pay.</summary>
		public decimal? Amount { get; set; }
	}

	public sealed class LaborFundingReport : LaborReportBase
	{
		public List<LaborFundingRow> Rows { get; set; } = new List<LaborFundingRow>();
		public LaborFundingRow Totals { get; set; } = new LaborFundingRow();
	}

	/// <summary>A budget as a reader sees it: the period and scope always, the figures only for money readers under their grant.</summary>
	public sealed class LaborBudgetView
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public DateTime StartDate { get; set; }
		public DateTime EndDate { get; set; }
		public int? GroupId { get; set; }
		public string GroupName { get; set; }
		public bool IsArchived { get; set; }
		public int Revision { get; set; }
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
		public decimal? OvertimeAmount { get; set; }
		public decimal? OvertimeHours { get; set; }
		public string Note { get; set; }
		/// <summary>The figures stayed sealed under the reader's grant (reveal to see them).</summary>
		public bool Withheld { get; set; }
		/// <summary>The reader may not see budget figures at all.</summary>
		public bool FiguresHidden { get; set; }
	}

	/// <summary>A budget to save. On an update a null <see cref="OvertimeAmount"/> keeps the sealed figures as they are (a page that showed them
	/// withheld posts none); a value replaces the amount, hours and note together.</summary>
	public sealed class LaborBudgetInput
	{
		public const int MaxNoteLength = 1000;

		public string Id { get; set; }
		public string Name { get; set; }
		public DateTime StartDate { get; set; }
		public DateTime EndDate { get; set; }
		public int? GroupId { get; set; }
		public decimal? OvertimeAmount { get; set; }
		public decimal? OvertimeHours { get; set; }
		public string Note { get; set; }
		public bool IsArchived { get; set; }
		/// <summary>The Revision the caller read: 0 for a new budget; required on a change (400 InvalidInput without it, 409 Conflict when stale).</summary>
		public int Revision { get; set; }
	}

	/// <summary>An overtime time entry the tagging page lists (hours only).</summary>
	public sealed class LaborTaggableEntry
	{
		public string EntryId { get; set; }
		public string TimecardId { get; set; }
		public string UserId { get; set; }
		public string Name { get; set; }
		public DateTime WorkDate { get; set; }
		public decimal OvertimeHours { get; set; }
		public decimal TotalHours { get; set; }
		public string FundingSourceId { get; set; }
		public string FundingSourceName { get; set; }
	}

	public sealed class LaborTaggingPage
	{
		public const int MaxEntries = 1000;

		public DateTime From { get; set; }
		public DateTime To { get; set; }
		public string FundingSourceId { get; set; }
		public bool UntaggedOnly { get; set; }
		public List<LaborTaggableEntry> Entries { get; set; } = new List<LaborTaggableEntry>();
		/// <summary>More overtime entries matched than <see cref="MaxEntries"/> (narrow the range).</summary>
		public bool Truncated { get; set; }
		public List<WorkforceFundingSource> Sources { get; set; } = new List<WorkforceFundingSource>();
	}

	public sealed class LaborTagInput
	{
		public const int MaxEntries = 500;

		/// <summary>The source to tag the entries to; null or empty removes their tags.</summary>
		public string FundingSourceId { get; set; }
		public List<string> EntryIds { get; set; } = new List<string>();
	}

	public sealed class LaborTagResult
	{
		public int Tagged { get; set; }
		/// <summary>Entries that were tagged to another source and now are tagged to this one.</summary>
		public int Moved { get; set; }
		public int Untagged { get; set; }
		public int Unchanged { get; set; }
	}

	public sealed class LaborSavedReportInput
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public string ViewKey { get; set; }
		public LaborReportFilter Filter { get; set; }
		public bool IsShared { get; set; }
		/// <summary>The Revision the caller read: 0 for a new report; required on a change (400 InvalidInput without it, 409 Conflict when stale).</summary>
		public int Revision { get; set; }
	}

	public sealed class LaborSavedReportView
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public string ViewKey { get; set; }
		public LaborReportFilter Filter { get; set; }
		public bool IsShared { get; set; }
		public bool IsMine { get; set; }
		/// <summary>The reader may change or delete it (their own private report, or a shared one with manage rights).</summary>
		public bool CanEdit { get; set; }
		public string CreatedBy { get; set; }
		public DateTime UpdatedOn { get; set; }
		public int Revision { get; set; }
	}

	public sealed class LaborExportFile
	{
		public string View { get; set; }
		public string FileName { get; set; }
		public string ContentType { get; set; } = "text/csv";
		public byte[] Content { get; set; }
		public int RowCount { get; set; }
	}
}
