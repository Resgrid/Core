using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.LaborAnalytics
{
	/// <summary>
	/// A labor budget the department enters for a period (SM9 labor analytics, shifts plan §7.3). The amounts are money: they live in the wholly
	/// private <see cref="Content"/> (<see cref="LaborBudgetContent"/> JSON, ADP catalog <see cref="LaborAnalyticsTables.CatalogVersion"/>). The
	/// period, name and group scope are operational.
	/// </summary>
	public sealed class WorkforceLaborBudget : WorkforceRow
	{
		public const int MaxNameLength = 100;

		public string Name { get; set; }
		/// <summary>First day of the budget period (department-local date).</summary>
		public DateTime StartDate { get; set; }
		/// <summary>Last day of the budget period, inclusive (department-local date).</summary>
		public DateTime EndDate { get; set; }
		/// <summary>Null: the whole department; else the station or group it covers.</summary>
		public int? GroupId { get; set; }
		public string Content { get; set; }
		public bool IsProtected { get; set; }
		public bool IsArchived { get; set; }
		public int Revision { get; set; } = 1;
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
	}

	/// <summary>The private part of a budget.</summary>
	public sealed class LaborBudgetContent
	{
		/// <summary>Overtime money budgeted for the period (the department's currency).</summary>
		public decimal OvertimeAmount { get; set; }
		/// <summary>Overtime hours budgeted for the period, when the department plans in hours too.</summary>
		public decimal? OvertimeHours { get; set; }
		public string Note { get; set; }
	}

	public enum FundingSourceKinds
	{
		Grant = 1,
		Deployment = 2,
		/// <summary>A mutual-aid or assistance-by-hire reimbursement claim (for example a state fire assistance agreement claim).</summary>
		MutualAidClaim = 3,
		Other = 4
	}

	/// <summary>Who pays for tagged hours: a grant, a deployment or a reimbursement claim (operational: names and references, no money).</summary>
	public sealed class WorkforceFundingSource : WorkforceRow
	{
		public const int MaxNameLength = 100;
		public const int MaxReferenceLength = 100;

		public string Name { get; set; }
		/// <summary><see cref="FundingSourceKinds"/>.</summary>
		public int Kind { get; set; }
		/// <summary>Grant number, claim number or incident order number.</summary>
		public string Reference { get; set; }
		/// <summary>The SM5 deployment the hours belong to, when the source is a deployment.</summary>
		public string DeploymentId { get; set; }
		public DateTime? StartDate { get; set; }
		public DateTime? EndDate { get; set; }
		public bool IsArchived { get; set; }
		public int Revision { get; set; } = 1;
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
	}

	/// <summary>Tags a time entry's hours to a funding source (one source per entry; operational: ids and hours).</summary>
	public sealed class WorkforceFundingTag : WorkforceRow
	{
		public string FundingSourceId { get; set; }
		public string TimeEntryId { get; set; }
		public string TimecardId { get; set; }
		public string UserId { get; set; }
		/// <summary>The entry's work date (department-local).</summary>
		public DateTime WorkDate { get; set; }
	}

	/// <summary>The labor analytics views. Every view has a saved-report form and an export.</summary>
	public static class LaborAnalyticsViews
	{
		public const string OvertimeSpend = "overtime-spend";
		public const string OvertimeForecast = "overtime-forecast";
		public const string LeaveLiability = "leave-liability";
		public const string LeaveForecast = "leave-forecast";
		public const string VacancyForecast = "vacancy-forecast";
		public const string Equalization = "equalization";
		public const string Funding = "funding";

		public static readonly IReadOnlyList<string> All = new[] { OvertimeSpend, OvertimeForecast, LeaveLiability, LeaveForecast, VacancyForecast, Equalization, Funding };

		public static bool IsKnown(string view) => view != null && All.Contains(view);

		/// <summary>Views whose figures are money (shown only to members who may see pay).</summary>
		public static bool CarriesMoney(string view) => view == OvertimeSpend || view == OvertimeForecast || view == LeaveLiability || view == Funding;
	}

	/// <summary>How overtime spend is grouped.</summary>
	public static class LaborDimensions
	{
		public const string Member = "member";
		public const string Rank = "rank";
		public const string Position = "position";
		public const string Cause = "cause";
		public const string Station = "station";
		public const string PayCode = "pay-code";
		public const string Month = "month";
		public const string FundingSource = "funding-source";

		public static readonly IReadOnlyList<string> All = new[] { Member, Rank, Position, Cause, Station, PayCode, Month, FundingSource };

		public static bool IsKnown(string dimension) => dimension != null && All.Contains(dimension);
	}

	/// <summary>A saved labor report: a view and its filters (no figures are stored; every run computes them, so no money sits in this row).</summary>
	public sealed class WorkforceLaborSavedReport : WorkforceRow
	{
		public const int MaxNameLength = 100;

		public string Name { get; set; }
		/// <summary><see cref="LaborAnalyticsViews"/>.</summary>
		public string ViewKey { get; set; }
		/// <summary><see cref="LaborReportFilter"/> JSON.</summary>
		public string Filter { get; set; }
		/// <summary>Visible to every View Labor Analytics holder, not just its creator.</summary>
		public bool IsShared { get; set; }
		public int Revision { get; set; } = 1;
		public DateTime UpdatedOn { get; set; }
		public string UpdatedBy { get; set; }
	}

	/// <summary>A view's filters. Relative ranges ("last 90 days", "this fiscal year") keep a saved report current.</summary>
	public sealed class LaborReportFilter
	{
		/// <summary><see cref="LaborDimensions"/> for overtime spend.</summary>
		public string GroupBy { get; set; } = LaborDimensions.Member;
		/// <summary>Absolute range (department-local dates); used when <see cref="RelativeDays"/> is null.</summary>
		public DateTime? From { get; set; }
		public DateTime? To { get; set; }
		/// <summary>The last N days ending today (forecasts: the next N days).</summary>
		public int? RelativeDays { get; set; }
		public int? GroupId { get; set; }
		public int? RankId { get; set; }
		public string BudgetId { get; set; }
		public string FundingSourceId { get; set; }
		/// <summary>Equalization: flag members this many percent above their rank's mean.</summary>
		public decimal? ThresholdPercent { get; set; }

		public (DateTime From, DateTime To) Resolve(DateTime todayLocal, bool forward = false)
		{
			if (RelativeDays.HasValue && RelativeDays.Value > 0)
			{
				var days = Math.Min(RelativeDays.Value, 3660);
				return forward ? (todayLocal.Date, todayLocal.Date.AddDays(days - 1)) : (todayLocal.Date.AddDays(1 - days), todayLocal.Date);
			}
			var from = (From ?? todayLocal.Date.AddDays(forward ? 0 : -89)).Date;
			var to = (To ?? (forward ? todayLocal.Date.AddDays(89) : todayLocal.Date)).Date;
			return to < from ? (to, from) : (from, to);
		}

		public List<string> Validate()
		{
			var errors = new List<string>();
			if (!string.IsNullOrEmpty(GroupBy) && !LaborDimensions.IsKnown(GroupBy)) errors.Add("GroupBy");
			if (RelativeDays.HasValue && (RelativeDays < 1 || RelativeDays > 3660)) errors.Add("RelativeDays");
			// Resolve reads a reversed range the other way round, so its length is checked either way round.
			if (From.HasValue && To.HasValue && Math.Abs((To.Value - From.Value).TotalDays) > 3660) errors.Add("Range");
			if (ThresholdPercent.HasValue && (ThresholdPercent < 0 || ThresholdPercent > 1000)) errors.Add("ThresholdPercent");
			return errors;
		}
	}

	/// <summary>
	/// The SM9 tables in the generic Workforce Pro store. A budget's Content is wholly private (ADP catalog <see cref="CatalogVersion"/>,
	/// Personnel family as SM7's pay, shifts plan §12.5); funding sources, tags and saved report definitions are operational.
	/// </summary>
	public static class LaborAnalyticsTables
	{
		/// <summary>The catalog version budget amounts joined ADP in (43 is SM4 labor rule override reasons).</summary>
		public const int CatalogVersion = 44;

		public static readonly IReadOnlyDictionary<Type, string> All = new Dictionary<Type, string>
		{
			[typeof(WorkforceLaborBudget)] = "WorkforceLaborBudgets",
			[typeof(WorkforceFundingSource)] = "WorkforceFundingSources",
			[typeof(WorkforceFundingTag)] = "WorkforceFundingTags",
			[typeof(WorkforceLaborSavedReport)] = "WorkforceLaborSavedReports"
		};

		public static readonly ISet<string> ProtectedContent = new HashSet<string>(StringComparer.Ordinal) { "WorkforceLaborBudgets" };

		public static bool IsProtected(Type type) => All.TryGetValue(type, out var table) && ProtectedContent.Contains(table);

		/// <summary>The catalog field accessor of a protected row (FieldId "table.content") for the protected read and write services.</summary>
		public static IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)> Fields<T>() where T : WorkforceRow
		{
			var fields = new Dictionary<string, (Func<T, string>, Action<T, string>)>();
			if (typeof(T) == typeof(WorkforceLaborBudget))
				fields["workforcelaborbudgets.content"] = (row => (row as WorkforceLaborBudget)?.Content, (row, value) => { if (row is WorkforceLaborBudget b) b.Content = value; });
			return fields;
		}
	}

	public sealed class LaborAnalyticsException : Exception
	{
		public int StatusCode { get; }
		public string Code { get; }
		public IReadOnlyList<string> Errors { get; }

		public LaborAnalyticsException(int statusCode, string code, IReadOnlyList<string> errors = null) : base(code)
		{
			StatusCode = statusCode;
			Code = code;
			Errors = errors ?? Array.Empty<string>();
		}
	}
}
