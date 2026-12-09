using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ActivityPoints;
using Resgrid.Localization.Areas.User.ResponseObjectives;
using Resgrid.Model;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// The free SM9 pack reports as files: RFC 4180 CSV (formula-guarded, invariant numbers and ISO dates) for the report pages and the v4 API,
	/// and a printable page for the scheduled PDF (ReportTypes 22 and 23), with the not-legal-advice notice and the preset's source. Text comes
	/// from the ActivityPoints and ResponseObjectives resources in the reader's language. The response objectives report says how often an
	/// objective was met, never that the department complies.
	/// </summary>
	public static class ShiftPackReportDocuments
	{
		private static string A(string key, CultureInfo culture, string fallback = null) => ActivityPointsText.Get(key, culture, fallback);
		private static string R(string key, CultureInfo culture, string fallback = null) => ResponseObjectivesText.Get(key, culture, fallback);

		private static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
		private static string Iso(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		private static string E(string value) => WebUtility.HtmlEncode(value ?? string.Empty);
		private static string Day(DateTime value, CultureInfo culture) => value.ToString("d", culture);
		private static string Points(decimal value, CultureInfo culture) => value.ToString("0.##", culture);

		private const string Style = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{font-family:Arial,Helvetica,sans-serif;font-size:11px;color:#222}" +
			"h1{font-size:18px}table{border-collapse:collapse;width:100%}th,td{border:1px solid #ccc;padding:3px 5px}td.n{text-align:right}th{background:#f3f3f3;text-align:left}" +
			"tr.short td{background:#fdecea}p.notice{border:1px solid #e0b252;background:#fff8e5;padding:6px}</style></head><body>";

		// ---------------------------------------------------------------- notices

		/// <summary>The activity points not-legal-advice notice, with the preset's source when the program came from one.</summary>
		public static string ActivityPointsLegalNotice(string presetKey, CultureInfo culture)
		{
			var notice = A("LegalNotice", culture,
				"These points, caps and thresholds are your department's own settings. They are not legal advice and not a statement of what any law, plan or sponsor requires. Confirm every value against the current law and your plan document.");
			var source = ActivityPointsPresetSource(presetKey, culture);
			return string.IsNullOrWhiteSpace(source) ? notice : notice + " " + string.Format(culture, A("PresetSourceFormat", culture, "Preset source: {0}."), source);
		}

		public static string ActivityPointsPresetSource(string presetKey, CultureInfo culture)
		{
			var source = ActivityPointsPresets.SourceOf(presetKey);
			return string.IsNullOrWhiteSpace(source) ? string.Empty : A("Preset." + presetKey + ".Source", culture, source);
		}

		/// <summary>The response objectives not-legal-advice notice, with the preset's source when the set came from one.</summary>
		public static string ResponseObjectivesLegalNotice(string presetKey, CultureInfo culture)
		{
			var notice = R("LegalNotice", culture,
				"These objectives are your department's own settings. They are not legal advice. The report shows how often each objective was met; it does not state compliance with any standard. Confirm values against the edition your authority having jurisdiction adopted.");
			var source = ResponseObjectivesPresetSource(presetKey, culture);
			return string.IsNullOrWhiteSpace(source) ? notice : notice + " " + string.Format(culture, R("PresetSourceFormat", culture, "Preset source: {0}."), source);
		}

		public static string ResponseObjectivesPresetSource(string presetKey, CultureInfo culture)
		{
			var source = ResponseObjectivePresets.SourceOf(presetKey);
			return string.IsNullOrWhiteSpace(source) ? string.Empty : R("Preset." + presetKey + ".Source", culture, source);
		}

		// ---------------------------------------------------------------- names

		public static string KindName(int kind, CultureInfo culture) =>
			Enum.IsDefined(typeof(ActivityKinds), kind) ? A("Kind." + ((ActivityKinds)kind), culture, ((ActivityKinds)kind).ToString()) : kind.ToString(CultureInfo.InvariantCulture);

		public static string UnitName(int unit, CultureInfo culture) =>
			Enum.IsDefined(typeof(ActivityCreditUnits), unit) ? A("Unit." + ((ActivityCreditUnits)unit), culture, ((ActivityCreditUnits)unit).ToString()) : unit.ToString(CultureInfo.InvariantCulture);

		public static string SourceName(int sourceKind, CultureInfo culture) =>
			Enum.IsDefined(typeof(ActivityCreditSourceKinds), sourceKind)
				? A("Source." + ((ActivityCreditSourceKinds)sourceKind), culture, ((ActivityCreditSourceKinds)sourceKind).ToString())
				: sourceKind.ToString(CultureInfo.InvariantCulture);

		public static string CorrectionStateName(int state, CultureInfo culture) =>
			Enum.IsDefined(typeof(ActivityCorrectionStates), state)
				? A("State." + ((ActivityCorrectionStates)state), culture, ((ActivityCorrectionStates)state).ToString())
				: state.ToString(CultureInfo.InvariantCulture);

		public static string MetricName(int metric, CultureInfo culture) =>
			Enum.IsDefined(typeof(ResponseObjectiveMetrics), metric)
				? R("Metric." + ((ResponseObjectiveMetrics)metric), culture, ((ResponseObjectiveMetrics)metric).ToString())
				: metric.ToString(CultureInfo.InvariantCulture);

		/// <summary>Seconds as m:ss (h:mm:ss from an hour).</summary>
		public static string Duration(double? seconds)
		{
			if (!seconds.HasValue || double.IsInfinity(seconds.Value) || double.IsNaN(seconds.Value)) return string.Empty;
			var span = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds.Value)));
			return span.TotalHours >= 1
				? ((int)span.TotalHours).ToString(CultureInfo.InvariantCulture) + ":" + span.Minutes.ToString("00", CultureInfo.InvariantCulture) + ":" + span.Seconds.ToString("00", CultureInfo.InvariantCulture)
				: span.Minutes.ToString(CultureInfo.InvariantCulture) + ":" + span.Seconds.ToString("00", CultureInfo.InvariantCulture);
		}

		/// <summary>"Met the objective X% of the time" (never "compliant").</summary>
		public static string MetSentence(ResponseObjectiveResult result, CultureInfo culture) =>
			result == null || result.Samples == 0
				? R("NoSamples", culture, "No calls could be measured for this objective.")
				: string.Format(culture, R("MetSentenceFormat", culture, "Met the objective {0}% of the time (target {1}%)."),
					result.MetPercent.ToString("0.#", culture), result.TargetPercent.ToString("0.#", culture));

		// ---------------------------------------------------------------- activity points

		/// <summary>
		/// Why the service-credit totals may be incomplete, in the reader's language (empty when they are not): the department lock kept the sync
		/// from running, the sync could not bring every credit up to date, or the ledger read stopped at its cap. The page and the CSV say the same.
		/// </summary>
		public static List<string> ActivityPointsIncompleteNotes(ActivityPointsReport report, CultureInfo culture)
		{
			var notes = new List<string>();
			if (report?.Sync != null && report.Sync.Locked)
				notes.Add(A("SyncLocked", culture, "The department is locked for maintenance, so credits were not brought up to date."));
			else if (report?.Sync != null && !report.Sync.Complete && !report.Sync.Skipped)
				notes.Add(A("SyncIncomplete", culture, "Not every credit could be brought up to date: some sources could not be read or the run's limit was reached."));
			if (report?.Truncated == true)
				notes.Add(A("LedgerTruncated", culture, "The ledger is larger than one report reads; totals may be incomplete."));
			return notes;
		}

		/// <summary>One row per member and category (the member's total, threshold and outcome repeated on each row). The last two columns say
		/// whether the totals are complete and, when not, why (the numeric columns keep their meaning).</summary>
		public static string ActivityPointsCsv(ActivityPointsReport report, CultureInfo culture)
		{
			report ??= new ActivityPointsReport();
			var csv = new StringBuilder();
			csv.Append(CsvCell.Line(new[]
			{
				A("Member", culture, "Member"), A("Category", culture, "Category"), A("Quantity", culture, "Quantity"), A("PercentOfCalls", culture, "Percent of calls"),
				A("RawPoints", culture, "Points before cap"), A("Points", culture, "Points"), A("Capped", culture, "Capped"), A("TotalPoints", culture, "Total points"),
				A("Threshold", culture, "Threshold"), A("Met", culture, "Met"), A("PointsShort", culture, "Points short"), A("ProgramYear", culture, "Program year"),
				A("Complete", culture, "Complete"), A("CompletenessNote", culture, "Completeness note")
			})).Append("\r\n");
			var notes = ActivityPointsIncompleteNotes(report, culture);
			var complete = notes.Count == 0 ? A("Yes", culture, "Yes") : A("No", culture, "No");
			var note = string.Join(" ", notes);
			var year = Iso(report.Start) + "/" + Iso(report.End.AddDays(-1));
			foreach (var member in report.Members ?? new List<ActivityPointsMemberResult>())
			{
				var rows = member.Categories.Count > 0 ? member.Categories : new List<ActivityPointsCategoryResult> { null };
				foreach (var category in rows)
				{
					csv.Append(CsvCell.Line(new[]
					{
						member.Name, category?.Name, category == null ? null : Number(category.Quantity), category?.Percent is decimal p ? Number(p) : null,
						category == null ? null : Number(category.RawPoints), category == null ? null : Number(category.Points),
						category == null ? null : category.Capped ? A("Yes", culture, "Yes") : A("No", culture, "No"), Number(member.TotalPoints), Number(member.Threshold),
						member.MeetsThreshold ? A("Yes", culture, "Yes") : A("No", culture, "No"), Number(member.PointsShort), year, complete, note
					})).Append("\r\n");
				}
			}
			return csv.ToString();
		}

		/// <summary>The annual service-credit report as a printable page (the scheduled PDF): one row per member with each category's points.</summary>
		public static string ActivityPointsHtml(ActivityPointsReport report, Department department, CultureInfo culture)
		{
			report ??= new ActivityPointsReport();
			var html = new StringBuilder(Style);
			html.Append("<h1>").Append(E(A("ReportTitle", culture, "Annual service credit report"))).Append("</h1><p>").Append(E(department?.Name)).Append(" · ")
				.Append(E(report.ProgramName)).Append(" · ")
				.Append(E(string.Format(culture, A("ReportSummaryFormat", culture, "Program year {0} to {1}: {2} of {3} members reached {4} points."),
					Day(report.Start, culture), Day(report.End.AddDays(-1), culture), report.MetCount, report.Members.Count, Points(report.Threshold, culture))))
				.Append("</p>");
			if (report.Categories.Any(c => c.Mode == (int)ActivityPointsModes.PercentOfCalls))
				html.Append("<p>").Append(E(string.Format(culture, A("DepartmentCallsFormat", culture, "The department had {0} calls in the program year so far."), report.DepartmentCalls))).Append("</p>");
			if (report.YearInProgress)
				html.Append("<p>").Append(E(A("YearInProgress", culture, "The program year is still in progress: points will change."))).Append("</p>");
			foreach (var note in ActivityPointsIncompleteNotes(report, culture))
				html.Append("<p>").Append(E(note)).Append("</p>");

			if (report.Members.Count == 0)
				html.Append("<p>").Append(E(A("NoMembers", culture, "No members to report."))).Append("</p>");
			else
			{
				html.Append("<table><tr><th>").Append(E(A("Member", culture, "Member"))).Append("</th>");
				foreach (var category in report.Categories)
					html.Append("<th>").Append(E(category.Name)).Append("</th>");
				html.Append("<th>").Append(E(A("TotalPoints", culture, "Total points"))).Append("</th><th>").Append(E(A("Met", culture, "Met"))).Append("</th><th>")
					.Append(E(A("PointsShort", culture, "Points short"))).Append("</th></tr>");
				foreach (var member in report.Members)
				{
					html.Append(member.MeetsThreshold ? "<tr>" : "<tr class=\"short\">").Append("<td>").Append(E(member.Name)).Append("</td>");
					foreach (var category in report.Categories)
					{
						var row = member.Categories.FirstOrDefault(c => string.Equals(c.Key, category.Key, StringComparison.OrdinalIgnoreCase));
						html.Append("<td class=\"n\">").Append(E(row == null ? null : Points(row.Points, culture) + (row.Capped ? " *" : string.Empty))).Append("</td>");
					}
					html.Append("<td class=\"n\">").Append(E(Points(member.TotalPoints, culture))).Append("</td><td>")
						.Append(E(member.MeetsThreshold ? A("Yes", culture, "Yes") : A("No", culture, "No"))).Append("</td><td class=\"n\">")
						.Append(E(Points(member.PointsShort, culture))).Append("</td></tr>");
				}
				html.Append("</table><p>").Append(E(A("CappedNote", culture, "* The category's annual cap was reached."))).Append("</p>");
			}
			html.Append("<p class=\"notice\">").Append(E(ActivityPointsLegalNotice(report.PresetKey, culture))).Append("</p>");
			html.Append("<p>").Append(E(A("CalculatesConfirms", culture, "Resgrid calculates; your department confirms."))).Append("</p></body></html>");
			return html.ToString();
		}

		// ---------------------------------------------------------------- response objectives

		/// <summary>Why the response-objective results may be partial, in the reader's language (empty when they are not): only the first calls of
		/// the range were measured, or a dispatch, unit or status source could not be read. The page and the CSV say the same.</summary>
		public static List<string> ResponseObjectivesIncompleteNotes(ResponseObjectivesReport report, CultureInfo culture)
		{
			var notes = new List<string>();
			if (report?.Truncated == true)
				notes.Add(string.Format(culture, R("TruncatedFormat", culture, "Only the first {0} calls of the range were read."), ResponseObjectivesLimits.MaxCalls));
			if (report?.NotRead != null && report.NotRead.Count > 0)
				notes.Add(R("NotReadNotice", culture, "Some dispatch records could not be read; affected times show as no data."));
			return notes;
		}

		/// <summary>One row per objective. The last two columns say whether every call in the range was measured from every source and, when not,
		/// why (the numeric columns keep their meaning).</summary>
		public static string ResponseObjectivesCsv(ResponseObjectivesReport report, CultureInfo culture)
		{
			report ??= new ResponseObjectivesReport();
			var csv = new StringBuilder();
			csv.Append(CsvCell.Line(new[]
			{
				R("Objective", culture, "Objective"), R("Metric", culture, "Measured"), R("TargetTime", culture, "Target time (seconds)"),
				R("TargetPercent", culture, "Target percent"), R("MinimumStaff", culture, "Minimum staff"), R("CallsInScope", culture, "Calls in scope"),
				R("Samples", culture, "Calls measured"), R("NoData", culture, "No data"), R("NeverAssembled", culture, "Staff never assembled"),
				R("MetCount", culture, "Calls within target"), R("MetPercent", culture, "Percent within target"),
				R("TimeAtTarget", culture, "Time at target percentile (seconds)"), R("From", culture, "From"), R("To", culture, "To"),
				R("Complete", culture, "Complete"), R("CompletenessNote", culture, "Completeness note")
			})).Append("\r\n");
			var notes = ResponseObjectivesIncompleteNotes(report, culture);
			// Yes/No as the service-credit CSV writes them (one translation of the two words for both packs' files).
			var complete = notes.Count == 0 ? A("Yes", culture, "Yes") : A("No", culture, "No");
			var note = string.Join(" ", notes);
			foreach (var result in report.Results ?? new List<ResponseObjectiveResult>())
			{
				csv.Append(CsvCell.Line(new[]
				{
					result.Name, MetricName(result.Metric, culture), result.Seconds.ToString(CultureInfo.InvariantCulture), Number(result.TargetPercent),
					result.MinimumStaff > 0 ? result.MinimumStaff.ToString(CultureInfo.InvariantCulture) : null, result.CallsInScope.ToString(CultureInfo.InvariantCulture),
					result.Samples.ToString(CultureInfo.InvariantCulture), result.NoData.ToString(CultureInfo.InvariantCulture),
					result.NeverAssembled.ToString(CultureInfo.InvariantCulture), result.MetCount.ToString(CultureInfo.InvariantCulture), Number(result.MetPercent),
					result.TimeAtTargetSeconds.HasValue ? result.TimeAtTargetSeconds.Value.ToString("0", CultureInfo.InvariantCulture) : null, Iso(report.From), Iso(report.To),
					complete, note
				})).Append("\r\n");
			}
			return csv.ToString();
		}

		/// <summary>The response objectives report as a printable page (the scheduled PDF).</summary>
		public static string ResponseObjectivesHtml(ResponseObjectivesReport report, Department department, CultureInfo culture)
		{
			report ??= new ResponseObjectivesReport();
			var html = new StringBuilder(Style);
			html.Append("<h1>").Append(E(R("ReportTitle", culture, "Response objectives"))).Append("</h1><p>").Append(E(department?.Name)).Append(" · ").Append(E(report.SetName))
				.Append(" · ").Append(E(string.Format(culture, R("ReportSummaryFormat", culture, "{0} to {1}: {2} calls."), Day(report.From, culture), Day(report.To, culture), report.Calls)))
				.Append("</p>");
			foreach (var note in ResponseObjectivesIncompleteNotes(report, culture))
				html.Append("<p>").Append(E(note)).Append("</p>");
			if (report.Results.Count == 0)
				html.Append("<p>").Append(E(R("NoObjectives", culture, "No objectives are enabled."))).Append("</p>");
			else
			{
				html.Append("<table><tr>");
				foreach (var header in new[]
				         {
					         R("Objective", culture, "Objective"), R("Metric", culture, "Measured"), R("Target", culture, "Target"), R("CallsInScope", culture, "Calls in scope"),
					         R("Samples", culture, "Calls measured"), R("NoData", culture, "No data"), R("Result", culture, "Result"),
					         R("TimeAtTargetShort", culture, "Time at target percentile")
				         })
					html.Append("<th>").Append(E(header)).Append("</th>");
				html.Append("</tr>");
				foreach (var result in report.Results)
				{
					var target = string.Format(culture, R("TargetFormat", culture, "{0} for {1}% of calls"), Duration(result.Seconds), result.TargetPercent.ToString("0.#", culture));
					if (result.MinimumStaff > 0) target += " · " + string.Format(culture, R("MinimumStaffFormat", culture, "{0} staff"), result.MinimumStaff);
					html.Append(result.ObjectiveMet || result.Samples == 0 ? "<tr>" : "<tr class=\"short\">")
						.Append("<td>").Append(E(result.Name)).Append("</td><td>").Append(E(MetricName(result.Metric, culture))).Append("</td><td>").Append(E(target)).Append("</td>")
						.Append("<td class=\"n\">").Append(result.CallsInScope).Append("</td><td class=\"n\">").Append(result.Samples).Append("</td><td class=\"n\">")
						.Append(result.NoData).Append("</td><td>").Append(E(MetSentence(result, culture)));
					if (result.NeverAssembled > 0)
						html.Append(' ').Append(E(string.Format(culture, R("NeverAssembledFormat", culture, "{0} calls never reached the staff minimum (counted as not met)."), result.NeverAssembled)));
					html.Append("</td><td class=\"n\">").Append(E(Duration(result.TimeAtTargetSeconds))).Append("</td></tr>");
				}
				html.Append("</table>");
			}
			html.Append("<p class=\"notice\">").Append(E(ResponseObjectivesLegalNotice(report.PresetKey, culture))).Append("</p>");
			html.Append("<p>").Append(E(R("MeasuredFrom", culture,
				"Times come from the call's logged time, its dispatches, its units' en route and on scene statuses and its members' on scene statuses."))).Append("</p></body></html>");
			return html.ToString();
		}
	}
}
