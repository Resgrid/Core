using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Models.Records
{
	/// <summary>Display helpers for the RMS-6 analytics pages: seconds as m:ss, percentages, deltas.</summary>
	public static class RmsAnalyticsDisplay
	{
		public static string Seconds(double? value)
		{
			if (!value.HasValue) return "-";
			var total = (int)Math.Round(value.Value);
			var hours = total / 3600; var minutes = (total % 3600) / 60; var seconds = total % 60;
			return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes}:{seconds:00}";
		}

		public static string Percent(double? value) => value.HasValue ? value.Value.ToString("0.0") + "%" : "-";
		public static string Number(double? value) => value.HasValue ? value.Value.ToString("0.#") : "-";
		public static string Hours(double value) => value.ToString("0.#");

		public static string DeltaClass(double? change) => !change.HasValue ? "text-muted" : change.Value > 0 ? "text-navy" : change.Value < 0 ? "text-danger" : "text-muted";
		public static string Delta(double? change) => !change.HasValue ? "-" : (change.Value > 0 ? "+" : "") + change.Value.ToString("0.#") + "%";

		// The service labels its rows in English and keeps the stored value in Key, so these name the rows again in the viewer's language.

		/// <summary>Rows counted by an enum value.</summary>
		public static List<RecordsAnalyticsCount> Named<TEnum>(IEnumerable<RecordsAnalyticsCount> rows) where TEnum : struct, Enum =>
			Relabel(rows, row => int.TryParse(row.Key, out var value) ? RmsEnumDisplay.Label<TEnum>(value) : row.Label);

		/// <summary>Hydrants counted by flow class.</summary>
		public static List<RecordsAnalyticsCount> FlowClasses(IEnumerable<RecordsAnalyticsCount> rows) =>
			Relabel(rows, row => int.TryParse(row.Key, out var value) ? ScreenTexts.Get("Analytics.FlowClass", RmsEnumDisplay.Label<RmsHydrantFlowClass>(value)) : row.Label);

		/// <summary>Rows whose labels mix department names with the service's own words ("Unknown", "No program", "0-6 days").</summary>
		public static List<RecordsAnalyticsCount> Words(IEnumerable<RecordsAnalyticsCount> rows) => Relabel(rows, row => Word(row.Label));

		/// <summary>One of the service's own words in the viewer's language; anything else is returned unchanged.</summary>
		public static string Word(string label) =>
			string.IsNullOrWhiteSpace(label) ? label : ScreenTexts.Find("Analytics." + string.Concat(label.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w.Substring(1)))) ?? label;

		/// <summary>Rows counted by record definition, in the department's own terms.</summary>
		public static async Task<List<RecordsAnalyticsCount>> DefinitionsAsync(IEnumerable<RecordsAnalyticsCount> rows, IDepartmentTerminology terms)
		{
			var names = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var row in rows ?? Enumerable.Empty<RecordsAnalyticsCount>())
				if (!string.IsNullOrWhiteSpace(row.Key))
					names[row.Key] = await terms.DefinitionAsync(row.Key, row.Label);

			return Relabel(rows, row => row.Key != null && names.TryGetValue(row.Key, out var name) ? name : row.Label);
		}

		private static List<RecordsAnalyticsCount> Relabel(IEnumerable<RecordsAnalyticsCount> rows, Func<RecordsAnalyticsCount, string> label) =>
			(rows ?? Enumerable.Empty<RecordsAnalyticsCount>()).Select(row => new RecordsAnalyticsCount { Key = row.Key, Label = label(row), Count = row.Count, Hours = row.Hours, Percent = row.Percent }).ToList();

		/// <summary>Per-cell heat-map class from 0 (empty) to 4 (busiest) relative to the page's maximum.</summary>
		public static string Heat(int count, int max) => count == 0 || max == 0 ? "heat-0" : "heat-" + Math.Clamp((int)Math.Ceiling(4.0 * count / max), 1, 4);
	}

	/// <summary>Filter state shared by every analytics page; the controller resolves it from the query string.</summary>
	public abstract class RecordsAnalyticsBaseView : RecordsPreventionBaseView
	{
		public DateTime Start { get; set; }
		public DateTime End { get; set; }
		public int? StationGroupId { get; set; }
		public string DefinitionKey { get; set; }
		public int TurnoutTargetSeconds { get; set; } = 80;
		public int TravelTargetSeconds { get; set; } = 240;
		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();
		public List<SelectListItem> Definitions { get; set; } = new List<SelectListItem>();

		/// <summary>The controller action this page posts its filter back to.</summary>
		public string Action { get; set; }
		public bool ShowDefinitionFilter { get; set; }
		public bool ShowTargets { get; set; }
		public abstract RecordsAnalyticsBase Result { get; }
	}

	public class RecordsExecutiveView : RecordsAnalyticsBaseView
	{
		public RecordsExecutiveSummary Summary { get; set; }
		/// <summary>Setting 111. Off hides the NERIS acceptance figures; the record KPIs stay.</summary>
		public bool NerisWorkflowsEnabled { get; set; } = true;
		public override RecordsAnalyticsBase Result => Summary;
	}

	public class RecordsResponsePerformanceView : RecordsAnalyticsBaseView
	{
		public RecordsResponsePerformance Performance { get; set; }
		public override RecordsAnalyticsBase Result => Performance;
	}

	public class RecordsWorkloadView : RecordsAnalyticsBaseView
	{
		public RecordsWorkload Workload { get; set; }
		public override RecordsAnalyticsBase Result => Workload;
	}

	public class RecordsAccreditationView : RecordsAnalyticsBaseView
	{
		public RecordsAccreditation Accreditation { get; set; }
		public override RecordsAnalyticsBase Result => Accreditation;
	}

	public class RecordsCommunityRiskView : RecordsAnalyticsBaseView
	{
		public RecordsCommunityRisk Risk { get; set; }
		public override RecordsAnalyticsBase Result => Risk;
	}

	public class RecordsReadinessView : RecordsAnalyticsBaseView
	{
		public RecordsReadiness Readiness { get; set; }
		public override RecordsAnalyticsBase Result => Readiness;
	}
}
