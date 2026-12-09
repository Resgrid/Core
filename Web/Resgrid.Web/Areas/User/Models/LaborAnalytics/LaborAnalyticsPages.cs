using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Web.Areas.User.Models.TimePay;

namespace Resgrid.Web.Areas.User.Models.LaborAnalytics
{
	/// <summary>The labor analytics shell: the reader's access and the flashed message or refusal.</summary>
	public sealed class LaborShellView
	{
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		public string Message { get; set; }
		public string Error { get; set; }
	}

	/// <summary>A view's filters as the page's GET form posts them (text, so a culture's decimal comma never breaks binding).</summary>
	public sealed class LaborFilterForm
	{
		public string From { get; set; }
		public string To { get; set; }
		public int? Days { get; set; }
		public int? GroupId { get; set; }
		public int? RankId { get; set; }
		public string BudgetId { get; set; }
		public string FundingSourceId { get; set; }
		public string GroupBy { get; set; }
		public string Threshold { get; set; }

		private static DateTime? Day(string value) => TimePayForm.Date(value)?.Date is { Year: >= 1900 and <= 2200 } date ? date : null;

		public LaborReportFilter ToFilter() => new LaborReportFilter
		{
			From = Day(From), To = Day(To), RelativeDays = Days is > 0 ? Days : null, GroupId = GroupId is > 0 ? GroupId : null, RankId = RankId,
			BudgetId = string.IsNullOrWhiteSpace(BudgetId) ? null : BudgetId.Trim(), FundingSourceId = string.IsNullOrWhiteSpace(FundingSourceId) ? null : FundingSourceId.Trim(),
			GroupBy = LaborDimensions.IsKnown(GroupBy) ? GroupBy : LaborDimensions.Member, ThresholdPercent = LaborForm.Decimal(Threshold)
		};

		public static LaborFilterForm Of(LaborReportFilter filter) => filter == null ? new LaborFilterForm() : new LaborFilterForm
		{
			From = TimePayForm.DateInput(filter.From), To = TimePayForm.DateInput(filter.To), Days = filter.RelativeDays, GroupId = filter.GroupId, RankId = filter.RankId,
			BudgetId = filter.BudgetId, FundingSourceId = filter.FundingSourceId, GroupBy = filter.GroupBy, Threshold = TimePayForm.Number(filter.ThresholdPercent)
		};

		/// <summary>The non-empty filter values, for links and hidden fields.</summary>
		public Dictionary<string, string> Values()
		{
			var values = new Dictionary<string, string>();
			void Put(string key, string value) { if (!string.IsNullOrWhiteSpace(value)) values[key] = value; }
			Put(nameof(From), From);
			Put(nameof(To), To);
			Put(nameof(Days), Days?.ToString(CultureInfo.InvariantCulture));
			Put(nameof(GroupId), GroupId?.ToString(CultureInfo.InvariantCulture));
			Put(nameof(RankId), RankId?.ToString(CultureInfo.InvariantCulture));
			Put(nameof(BudgetId), BudgetId);
			Put(nameof(FundingSourceId), FundingSourceId);
			Put(nameof(GroupBy), GroupBy);
			Put(nameof(Threshold), Threshold);
			return values;
		}
	}

	/// <summary>One labor analytics view page.</summary>
	public sealed class LaborReportPage
	{
		/// <summary><see cref="LaborAnalyticsViews"/>.</summary>
		public string View { get; set; }
		/// <summary>The controller action that shows the view.</summary>
		public string Action { get; set; }
		public LaborReportBase Report { get; set; }
		public LaborFilterForm Form { get; set; } = new LaborFilterForm();
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		/// <summary>The grant the page was revealed under (its figures are in plain text); null on a withheld GET.</summary>
		public string ProtectedGrant { get; set; }
		public DateTime? ProtectedGrantExpiresOnUtc { get; set; }
		public bool Revealed => ProtectedGrant != null;

		/// <summary>A money view whose sealed figures a pay reader can reveal: the timecard amounts, or the overtime forecast's budget (a future
		/// budget reads no timecards, so only its figures are withheld). Never for an hours-only reader.</summary>
		public bool Withheld => !Revealed && Report != null && LaborAnalyticsViews.CarriesMoney(View)
			&& (Report.MoneyWithheld || Access?.CanSeeMoney == true && Report is LaborOvertimeForecastReport forecast && forecast.Budget != null && forecast.BudgetWithheld);

		/// <summary>The report shows protected figures in plain text: pay amounts, or the overtime forecast's revealed budget (its hours as well as its
		/// amount). A page rendered with a grant keeps the grant's expiry and conceal hook whenever this holds.</summary>
		public static bool ShowsProtectedFigures(LaborReportBase report, LaborAnalyticsAccess access) =>
			report != null && (report.MoneyIncluded
				|| access?.CanSeeMoney == true && report is LaborOvertimeForecastReport forecast && forecast.Budget != null && !forecast.BudgetWithheld);
	}

	/// <summary>
	/// Numbers typed into the labor analytics forms. First strictly in the given culture (the request culture by default: its decimal
	/// separator, and its group separator only between groups of three digits), then as a plain number with a "." point (the invariant values the
	/// pages generate, such as "12.5"), then with a lone decimal comma ("12,5", what a phone's decimal keypad types in many locales). Anything else
	/// is refused (null), never guessed: under en "12,5" is 12.5 rather than 125, "1,500" is 1500 and "1.234,5" is refused.
	/// </summary>
	public static class LaborForm
	{
		public static decimal? Decimal(string value, CultureInfo culture = null) => TryDecimal(value, culture, out var number) ? number : null;

		public static bool TryDecimal(string value, CultureInfo culture, out decimal number)
		{
			number = 0m;
			var text = value?.Trim();
			if (string.IsNullOrEmpty(text)) return false;
			var format = (culture ?? CultureInfo.CurrentCulture).NumberFormat;
			return Strict(text, format.NumberDecimalSeparator, format.NumberGroupSeparator, out number)
				|| Strict(text, ".", null, out number)
				|| Strict(text, ",", null, out number);
		}

		private static bool Strict(string text, string point, string group, out decimal number)
		{
			number = 0m;
			var negative = text.StartsWith("-", StringComparison.Ordinal);
			if (negative) text = text.Substring(1);
			// A culture that groups with a (no-break) space also takes a plain one.
			if (!string.IsNullOrEmpty(group) && group.Trim().Length == 0)
			{
				text = text.Replace(' ', ' ').Replace(' ', ' ');
				group = " ";
			}
			var at = string.IsNullOrEmpty(point) ? -1 : text.IndexOf(point, StringComparison.Ordinal);
			var whole = at < 0 ? text : text.Substring(0, at);
			var fraction = at < 0 ? string.Empty : text.Substring(at + point.Length);
			if (!string.IsNullOrEmpty(group) && whole.Contains(group, StringComparison.Ordinal))
			{
				var groups = whole.Split(group);
				if (groups[0].Length < 1 || groups[0].Length > 3 || groups.Skip(1).Any(g => g.Length != 3)) return false;
				whole = string.Concat(groups);
			}
			if (whole.Length + fraction.Length == 0 || at >= 0 && fraction.Length == 0 || !whole.All(IsDigit) || !fraction.All(IsDigit)) return false;
			if (!decimal.TryParse((whole.Length == 0 ? "0" : whole) + (fraction.Length == 0 ? string.Empty : "." + fraction), NumberStyles.AllowDecimalPoint,
				CultureInfo.InvariantCulture, out number)) return false;
			if (negative) number = -number;
			return true;
		}

		private static bool IsDigit(char c) => c >= '0' && c <= '9';
	}

	public sealed class LaborDashboardView
	{
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		/// <summary>The last 30 days of overtime (null when it could not be read).</summary>
		public LaborOvertimeSpendReport Recent { get; set; }
		public List<LaborSavedReportView> SavedReports { get; set; } = new List<LaborSavedReportView>();
	}

	public sealed class LaborBudgetsView
	{
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		public List<LaborBudgetView> Budgets { get; set; } = new List<LaborBudgetView>();
		public bool IncludeArchived { get; set; }
		public string ProtectedGrant { get; set; }
		public DateTime? ProtectedGrantExpiresOnUtc { get; set; }

		/// <summary>The budget's sealed figures are on the page in plain text (revealed, and not left out for an hours-only reader).</summary>
		public static bool ShowsFigures(LaborBudgetView budget) =>
			budget != null && !budget.Withheld && !budget.FiguresHidden && (budget.OvertimeAmount.HasValue || budget.OvertimeHours.HasValue || !string.IsNullOrEmpty(budget.Note));
	}

	/// <summary>The budget form (text figures, read with the culture's decimal separator).</summary>
	public sealed class LaborBudgetForm
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public string StartDate { get; set; }
		public string EndDate { get; set; }
		public int? GroupId { get; set; }
		public string OvertimeAmount { get; set; }
		public string OvertimeHours { get; set; }
		public string Note { get; set; }
		public bool IsArchived { get; set; }
		public int Revision { get; set; }
	}

	public sealed class LaborBudgetEditView
	{
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		public LaborBudgetView Budget { get; set; }
		public List<LaborOption> Groups { get; set; } = new List<LaborOption>();
		public string ProtectedGrant { get; set; }
		public DateTime? ProtectedGrantExpiresOnUtc { get; set; }
		public bool IsNew => Budget == null || string.IsNullOrEmpty(Budget.Id);
		/// <summary>The department seals new writes and this reader may enter figures: the save needs a write grant, which the form acquires in place.</summary>
		public bool FiguresNeedGrant { get; set; }
	}

	public sealed class LaborFundingSourcesView
	{
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		public List<WorkforceFundingSource> Sources { get; set; } = new List<WorkforceFundingSource>();
		public bool IncludeArchived { get; set; }
	}

	public sealed class LaborFundingSourceForm
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public int Kind { get; set; } = (int)FundingSourceKinds.Grant;
		public string Reference { get; set; }
		public string DeploymentId { get; set; }
		public string StartDate { get; set; }
		public string EndDate { get; set; }
		public bool IsArchived { get; set; }
		public int Revision { get; set; }
	}

	public sealed class LaborFundingSourceEditView
	{
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		public WorkforceFundingSource Source { get; set; }
		public bool IsNew => Source == null || string.IsNullOrEmpty(Source.Id);
	}

	public sealed class LaborTaggingView
	{
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		public LaborTaggingPage Page { get; set; } = new LaborTaggingPage();
	}

	public sealed class LaborSavedReportsView
	{
		public LaborAnalyticsAccess Access { get; set; } = new LaborAnalyticsAccess();
		public List<LaborSavedReportView> Reports { get; set; } = new List<LaborSavedReportView>();
	}
}
