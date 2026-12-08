using System;
using System.Collections.Generic;
using System.Globalization;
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
			GroupBy = LaborDimensions.IsKnown(GroupBy) ? GroupBy : LaborDimensions.Member, ThresholdPercent = TimePayForm.Decimal(Threshold)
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
