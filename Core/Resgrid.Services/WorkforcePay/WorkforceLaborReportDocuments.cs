using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Resources;
using System.Text;
using Resgrid.Framework;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// The Workforce Pro SM7 labor reports as files: RFC 4180 CSV (formula-guarded, invariant numbers and ISO dates) for the report pages, and
	/// a printable page for the scheduled PDF. Text comes from the TimePayReports resources in the reader's language. Hours only, never money;
	/// the working time page carries the method and the not-legal-advice notice. "Resgrid calculates; your department confirms."
	/// </summary>
	public static class WorkforceLaborReportDocuments
	{
		private static readonly ResourceManager Strings = new ResourceManager("Resgrid.Localization.Areas.User.TimePay.TimePayReports", typeof(SupportedLocales).Assembly);

		public static string Localized(string key, string fallback, CultureInfo culture)
		{
			try { return Strings.GetString(key, culture) ?? fallback; }
			catch (MissingManifestResourceException) { return fallback; }
			catch (MissingSatelliteAssemblyException) { return fallback; }
		}

		private static string T(string key, CultureInfo culture) => Localized(key, key, culture);

		public static string StateName(int state, CultureInfo culture) => (TimecardStates)state switch
		{
			TimecardStates.Submitted => T("StateSubmitted", culture),
			TimecardStates.Approved => T("StateApproved", culture),
			TimecardStates.Locked => T("StateLocked", culture),
			TimecardStates.Exported => T("StateExported", culture),
			_ => T("StateOpen", culture)
		};

		public static string OptOutName(WorkingTimeOptOutStates state, CultureInfo culture) => state switch
		{
			WorkingTimeOptOutStates.WholePeriod => T("OptOutWhole", culture),
			WorkingTimeOptOutStates.PartOfPeriod => T("OptOutPart", culture),
			_ => T("OptOutNone", culture)
		};

		private static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
		private static string Iso(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

		/// <summary>One row per member and pay period, then the total row.</summary>
		public static string LaborHoursCsv(WorkforceLaborHoursReport report, CultureInfo culture)
		{
			report ??= new WorkforceLaborHoursReport();
			var csv = new StringBuilder();
			csv.Append(CsvCell.Line(new[]
			{
				T("Member", culture), T("Group", culture), T("From", culture), T("To", culture), T("State", culture), T("TotalHours", culture), T("RegularHours", culture),
				T("OvertimeHours", culture), T("DoubleTimeHours", culture), T("LeaveHours", culture), T("OtherHours", culture), T("CompEarnedHours", culture)
			})).Append("\r\n");
			foreach (var row in report.Rows.Append(report.Totals))
			{
				var total = ReferenceEquals(row, report.Totals);
				csv.Append(CsvCell.Line(new[]
				{
					total ? T("Total", culture) : row.Name, total ? null : row.GroupName, Iso(total ? report.From : row.PeriodStart), Iso(total ? report.To : row.PeriodEnd),
					total ? null : StateName(row.State, culture), Number(row.TotalHours), Number(row.RegularHours), Number(row.OvertimeHours), Number(row.DoubleTimeHours),
					Number(row.LeaveHours), Number(row.OtherHours), Number(row.CompEarnedHours)
				})).Append("\r\n");
			}
			return csv.ToString();
		}

		/// <summary>One row per member: the period, hours worked, leave (not counted), the average, the limit, the highest week, the days with a
		/// timecard, the opt-out (when read) and over or within the limit.</summary>
		public static string WorkingTimeCsv(WorkforceWorkingTimeAverageReport report, CultureInfo culture)
		{
			report ??= new WorkforceWorkingTimeAverageReport();
			var headers = new[]
			{
				T("Member", culture), T("Group", culture), T("From", culture), T("To", culture), T("Weeks", culture), T("WorkedHours", culture), T("LeaveNotCounted", culture),
				T("AverageWeekly", culture), T("WeeklyLimit", culture), T("HighestWeek", culture), T("DaysCovered", culture)
			}.ToList();
			if (report.OptOutsChecked) headers.Add(T("OptedOut", culture));
			headers.Add(T("Status", culture));
			var csv = new StringBuilder();
			csv.Append(CsvCell.Line(headers)).Append("\r\n");
			foreach (var row in report.Rows)
			{
				var cells = new[]
				{
					row.Name, row.GroupName, Iso(report.StartDate), Iso(report.EndDate), report.Weeks.ToString(CultureInfo.InvariantCulture), Number(row.WorkedHours),
					Number(row.LeaveHours), Number(row.AverageWeeklyHours), Number(report.WeeklyLimit), Number(row.HighestWeekHours),
					row.DaysCovered.ToString(CultureInfo.InvariantCulture) + "/" + report.DaysInPeriod.ToString(CultureInfo.InvariantCulture)
				}.ToList();
				if (report.OptOutsChecked) cells.Add(OptOutName(row.OptOut, culture));
				cells.Add(T(row.OverLimit ? "OverLimit" : "WithinLimit", culture));
				csv.Append(CsvCell.Line(cells)).Append("\r\n");
			}
			return csv.ToString();
		}

		private const string Style = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{font-family:Arial,Helvetica,sans-serif;font-size:11px;color:#222}" +
			"h1{font-size:18px}table{border-collapse:collapse;width:100%}th,td{border:1px solid #ccc;padding:3px 5px}td.n{text-align:right}th{background:#f3f3f3;text-align:left}" +
			"tr.total td{font-weight:bold}tr.over td{background:#fdecea}p.notice{border:1px solid #e0b252;background:#fff8e5;padding:6px}</style></head><body>";

		private static string E(string value) => WebUtility.HtmlEncode(value ?? string.Empty);
		private static string Hours(decimal value, CultureInfo culture) => value.ToString("0.##", culture);
		private static string Day(DateTime value, CultureInfo culture) => value.ToString("d", culture);

		/// <summary>The labor hours report as a printable page (the scheduled PDF).</summary>
		public static string LaborHoursHtml(WorkforceLaborHoursReport report, Department department, CultureInfo culture)
		{
			report ??= new WorkforceLaborHoursReport();
			var html = new StringBuilder(Style);
			html.Append("<h1>").Append(E(T("LaborHours", culture))).Append("</h1><p>").Append(E(department?.Name)).Append(" · ")
				.Append(E(string.Format(culture, T("TimecardSummary", culture), report.TimecardCount, report.MemberCount, Day(report.From, culture), Day(report.To, culture))))
				.Append("</p><p>").Append(E(T("LaborHoursHelp", culture))).Append(' ').Append(E(T("HoursOnly", culture))).Append("</p>");
			if (report.Rows.Count == 0)
				html.Append("<p>").Append(E(T("NoTimecards", culture))).Append("</p>");
			else
			{
				html.Append("<table><tr>");
				foreach (var header in new[] { "Member", "Group", "Period", "State", "TotalHours", "RegularHours", "OvertimeHours", "DoubleTimeHours", "LeaveHours", "OtherHours", "CompEarnedHours" })
					html.Append("<th>").Append(E(T(header, culture))).Append("</th>");
				html.Append("</tr>");
				foreach (var row in report.Rows.Append(report.Totals))
				{
					var total = ReferenceEquals(row, report.Totals);
					html.Append(total ? "<tr class=\"total\">" : "<tr>")
						.Append("<td>").Append(E(total ? T("Total", culture) : row.Name)).Append("</td>")
						.Append("<td>").Append(E(total ? null : row.GroupName)).Append("</td>")
						.Append("<td>").Append(E(total ? null : string.Format(culture, T("RangeFormat", culture), Day(row.PeriodStart, culture), Day(row.PeriodEnd, culture)))).Append("</td>")
						.Append("<td>").Append(E(total ? null : StateName(row.State, culture))).Append("</td>");
					foreach (var value in new[] { row.TotalHours, row.RegularHours, row.OvertimeHours, row.DoubleTimeHours, row.LeaveHours, row.OtherHours, row.CompEarnedHours })
						html.Append("<td class=\"n\">").Append(E(Hours(value, culture))).Append("</td>");
					html.Append("</tr>");
				}
				html.Append("</table>");
			}
			html.Append("<p>").Append(E(T("CalculatesConfirms", culture))).Append("</p></body></html>");
			return html.ToString();
		}

		/// <summary>The working time average as a printable page (the scheduled PDF), with its method and the not-legal-advice notice.</summary>
		public static string WorkingTimeHtml(WorkforceWorkingTimeAverageReport report, Department department, CultureInfo culture)
		{
			report ??= new WorkforceWorkingTimeAverageReport();
			var html = new StringBuilder(Style);
			html.Append("<h1>").Append(E(T("WorkingTime", culture))).Append("</h1><p>").Append(E(department?.Name)).Append(" · ")
				.Append(E(string.Format(culture, T("PeriodSummary", culture), Day(report.StartDate, culture), Day(report.EndDate, culture), report.Weeks, Hours(report.WeeklyLimit, culture))))
				.Append("</p>");
			if (report.FromRuleSet && !string.IsNullOrWhiteSpace(report.RuleSetName))
				html.Append("<p>").Append(E(string.Format(culture, T("FromRuleSet", culture), report.RuleSetName))).Append("</p>");
			html.Append("<p class=\"notice\">").Append(E(T("LegalNotice", culture))).Append("</p>");
			if (report.Rows.Count == 0)
				html.Append("<p>").Append(E(T("NoMembers", culture))).Append("</p>");
			else
			{
				html.Append("<p>").Append(E(string.Format(culture, T("OverLimitSummary", culture), report.OverLimitCount, report.Rows.Count))).Append("</p><table><tr>");
				var headers = new[] { "Member", "Group", "WorkedHours", "LeaveNotCounted", "AverageWeekly", "HighestWeek", "DaysCovered" }.ToList();
				if (report.OptOutsChecked) headers.Add("OptedOut");
				headers.Add("Status");
				foreach (var header in headers) html.Append("<th>").Append(E(T(header, culture))).Append("</th>");
				html.Append("</tr>");
				foreach (var row in report.Rows)
				{
					html.Append(row.OverLimit ? "<tr class=\"over\">" : "<tr>")
						.Append("<td>").Append(E(row.Name)).Append("</td><td>").Append(E(row.GroupName)).Append("</td>");
					foreach (var value in new[] { row.WorkedHours, row.LeaveHours, row.AverageWeeklyHours, row.HighestWeekHours })
						html.Append("<td class=\"n\">").Append(E(Hours(value, culture))).Append("</td>");
					html.Append("<td class=\"n\">").Append(row.DaysCovered.ToString(culture)).Append(" / ").Append(report.DaysInPeriod.ToString(culture)).Append("</td>");
					if (report.OptOutsChecked) html.Append("<td>").Append(E(OptOutName(row.OptOut, culture))).Append("</td>");
					html.Append("<td>").Append(E(T(row.OverLimit ? "OverLimit" : "WithinLimit", culture))).Append("</td></tr>");
				}
				html.Append("</table>");
			}
			html.Append("<h2>").Append(E(T("Method", culture))).Append("</h2><p>").Append(E(T("MethodText", culture))).Append("</p><p>")
				.Append(E(T("MethodLeave", culture))).Append("</p><p>").Append(E(T("CalculatesConfirms", culture))).Append("</p></body></html>");
			return html.ToString();
		}
	}
}
