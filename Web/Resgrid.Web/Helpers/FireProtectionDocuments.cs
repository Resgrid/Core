using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Microsoft.Extensions.Localization;
using Resgrid.Model.FireProtection;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// Industrial ERT G3 FW4: the evidence documents for the AHJ or insurer (REQ-G3-09): a watch (type, source, watchers with acceptance and
	/// handover, every round with method, checkpoints and observation, missed rounds and each escalation step, sign-off) and an impairment
	/// (systems, tag, authorization, out-of-service periods and totals, precautions, measure, notifications at shut-off and restoration),
	/// plus CSV exports. HTML for the PDF provider; every value is encoded. Times are department-local.
	/// </summary>
	public static class FireProtectionDocuments
	{
		private static string E(string value) => WebUtility.HtmlEncode(value ?? string.Empty);

		private static string Shell(string title, string subtitle, string body, string generated) =>
			"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>" + E(title) + "</title><style>body{font-family:Arial,Helvetica,sans-serif;font-size:11px;color:#222}" +
			"h1{font-size:18px;margin:0 0 4px}h2{font-size:13px;margin:16px 0 6px;border-bottom:1px solid #999}table{width:100%;border-collapse:collapse}" +
			"th,td{border:1px solid #bbb;padding:3px 5px;text-align:left;vertical-align:top}th{background:#eee}.muted{color:#666}.bad{color:#a00;font-weight:bold}" +
			"dl{display:grid;grid-template-columns:180px auto;gap:2px 8px;margin:0}dt{font-weight:bold}dd{margin:0}</style></head><body>" +
			"<h1>" + E(title) + "</h1><div class=\"muted\">" + E(subtitle) + "</div>" + body + "<p class=\"muted\">" + E(generated) + "</p></body></html>";

		private static string Pairs(IEnumerable<(string Label, string Value)> rows) =>
			"<dl>" + string.Concat(rows.Select(r => "<dt>" + E(r.Label) + "</dt><dd>" + E(r.Value) + "</dd>")) + "</dl>";

		private static string Table(IEnumerable<string> headers, IEnumerable<IEnumerable<string>> rows, Func<int, string> rowClass = null)
		{
			var html = new StringBuilder("<table><thead><tr>");
			foreach (var header in headers) html.Append("<th>").Append(E(header)).Append("</th>");
			html.Append("</tr></thead><tbody>");
			var index = 0;
			foreach (var row in rows)
			{
				var css = rowClass?.Invoke(index++);
				html.Append(css == null ? "<tr>" : "<tr class=\"" + css + "\">");
				foreach (var cell in row) html.Append("<td>").Append(E(cell)).Append("</td>");
				html.Append("</tr>");
			}
			return html.Append("</tbody></table>").ToString();
		}

		public static string Watch(FireWatchView view, IStringLocalizer L, DepartmentTime time)
		{
			var w = view.Watch;
			string Name(string id) => string.IsNullOrEmpty(id) ? "" : view.Names.TryGetValue(id, out var n) && !string.IsNullOrEmpty(n) ? n : id;
			var body = new StringBuilder();
			body.Append(Pairs(new[]
			{
				(L["WatchType"].Value, view.Type?.Name), (L["Kind"].Value, L["WatchKind" + (FireWatchKind)w.Kind].Value), (L["Source"].Value, L["WatchSource" + (FireWatchSource)w.Source].Value),
				(L["Area"].Value, w.Area), (L["HotWorkOperator"].Value, Name(w.OperatorUserId)), (L["ClockStartsAt"].Value, time.Format(w.StartedOn)),
				(L["WatchEndsAt"].Value, w.MinimumEndOn.HasValue ? time.Format(w.MinimumEndOn) : L["OpenEnded"].Value), (L["MonitoringEndsAt"].Value, time.Format(w.MonitoringEndOn)),
				(L["RoundInterval"].Value, string.Format(L["MinutesValue"].Value, w.RoundIntervalMinutes)), (L["Rounds"].Value, w.Rounds + " · " + string.Format(L["MissedCount"].Value, w.MissedRounds)),
				(L["State"].Value, L["WatchState" + (FireWatchState)w.State].Value), (L["ClosedOn"].Value, w.ClosedOn.HasValue ? time.Format(w.ClosedOn) + " · " + Name(w.ClosedBy) : "")
			}));
			body.Append("<h2>").Append(E(L["Watchers"].Value)).Append("</h2>");
			body.Append(Table(new[] { L["Member"].Value, L["Accepted"].Value, L["ClosedOn"].Value, L["HandoverFrom"].Value.Replace("{0}", "").Trim() },
				view.Watchers.Select(x => new[] { Name(x.UserId), time.Format(x.AcceptedOn) ?? L["AwaitingAcceptance"].Value, time.Format(x.EndedOn), Name(x.HandoverFromUserId) })));
			if (view.Checkpoints.Count > 0)
			{
				body.Append("<h2>").Append(E(L["Checkpoints"].Value)).Append("</h2>");
				body.Append(Table(new[] { "#", L["Name"].Value, L["ScannedCodes"].Value }, view.Checkpoints.Select(c => new[] { c.Sequence.ToString(CultureInfo.InvariantCulture), c.Name, c.LabelId != null && view.LabelCodes.TryGetValue(c.LabelId, out var code) ? code : "" })));
			}
			body.Append("<h2>").Append(E(L["RoundLog"].Value)).Append("</h2>");
			var rounds = view.Rounds.OrderBy(r => r.Sequence).ToList();
			body.Append(Table(new[] { "#", L["DueOn"].Value, L["PerformedOn"].Value, L["PerformedBy"].Value, L["RoundMethod"].Value, L["Checkpoints"].Value, L["Observation"].Value },
				rounds.Select(r => new[]
				{
					r.Sequence.ToString(CultureInfo.InvariantCulture), time.Format(r.DueOn), time.Format(r.DeviceRecordedOn ?? r.PerformedOn) + (r.Late ? " · " + L["Late"].Value : "") + (r.RecordedOffline ? " · " + L["RecordedOffline"].Value : ""),
					Name(r.PerformedBy), L["RoundMethod" + (FireWatchRoundMethod)r.Method].Value, r.CheckpointsScanned + " / " + r.CheckpointsTotal, L["Observation" + (FireWatchObservation)r.Observation].Value
				}), i => rounds[i].Late || rounds[i].Observation == (int)FireWatchObservation.IssueFound ? "bad" : null));
			body.Append("<h2>").Append(E(L["WatchLog"].Value)).Append("</h2>");
			body.Append(Table(new[] { L["DueOn"].Value, L["Watch"].Value, L["Member"].Value },
				view.Events.OrderBy(e => e.CreatedOn).Select(e => new[]
				{
					time.Format(e.CreatedOn), L["Event" + (FireWatchEventKind)e.Kind].Value + (e.Step > 0 ? " · " + string.Format(L["StepValue"].Value, e.Step) : "") + (e.Recipients > 0 ? " · " + string.Format(L["RecipientsValue"].Value, e.Recipients) : "") + (e.DueOn.HasValue ? " · " + time.Format(e.DueOn) : ""),
					Name(e.SubjectUserId)
				})));
			return Shell(L["EvidenceReport"].Value + ": " + w.Title, L["FireWatch"].Value + " · " + w.Id, body.ToString(), string.Format(L["GeneratedAt"].Value, time.Format(DateTime.UtcNow)));
		}

		public static string Impairment(FireImpairmentView view, IStringLocalizer L, DepartmentTime time)
		{
			var i = view.Impairment;
			string Name(string id) => string.IsNullOrEmpty(id) ? "" : view.Names.TryGetValue(id, out var n) && !string.IsNullOrEmpty(n) ? n : id;
			var body = new StringBuilder();
			body.Append(Pairs(new[]
			{
				(L["Kind"].Value, L["ImpairmentKind" + (FireImpairmentKind)i.Kind].Value), (L["State"].Value, L["ImpairmentState" + (FireImpairmentState)i.State].Value), (L["Area"].Value, i.Area),
				(L["TagNumber"].Value, i.TagNumber), (L["Coordinator"].Value, Name(i.CoordinatorUserId)), (L["Authorized"].Value, i.AuthorizedOn.HasValue ? Name(i.AuthorizedBy) + " · " + time.Format(i.AuthorizedOn) : L["NotYet"].Value),
				(L["StartedOn"].Value, time.Format(i.StartedOn)), (L["RestoredOn"].Value, i.RestoredOn.HasValue ? time.Format(i.RestoredOn) + " · " + Name(i.RestoredBy) + (i.RestorationTested ? " · " + L["RestorationTested"].Value : "") : ""),
				(L["OutOfServiceTotal"].Value, string.Format(L["HoursValue"].Value, Math.Round(view.TotalMinutes / 60d, 1))), (L["ThresholdHours"].Value, string.Format(L["HoursValue"].Value, Math.Round(i.ThresholdMinutes / 60d, 1))),
				(L["Measure"].Value, L["Measure" + (FireImpairmentMeasure)i.Measure].Value),
				(L["Precautions"].Value, string.Join(", ", Enum.GetValues<FireImpairmentPrecautions>().Where(p => p != FireImpairmentPrecautions.None && (i.Precautions & (int)p) != 0).Select(p => L["Precaution" + p].Value)))
			}));
			body.Append("<h2>").Append(E(L["SystemsOutOfService"].Value)).Append("</h2>");
			body.Append(Table(new[] { L["SystemType"].Value, L["SystemLabel"].Value }, view.Systems.Select(s => new[] { L["System" + (FireProtectionSystemType)s.SystemType].Value, s.Label })));
			body.Append("<h2>").Append(E(L["OutOfServicePeriods"].Value)).Append("</h2>");
			body.Append(Table(new[] { L["StartedOn"].Value, L["RestoredOn"].Value, L["OutOfServiceTotal"].Value }, view.Intervals.Select(p => new[]
			{
				time.Format(p.StartedOn), p.EndedOn.HasValue ? time.Format(p.EndedOn) : L["Ongoing"].Value, string.Format(L["HoursValue"].Value, Math.Round(((p.EndedOn ?? DateTime.UtcNow) - p.StartedOn).TotalHours, 1))
			})));
			body.Append("<h2>").Append(E(L["Notifications"].Value)).Append("</h2>");
			body.Append(Table(new[] { L["Phase"].Value, L["Party"].Value, L["Method"].Value, L["NotifiedOn"].Value, L["ContactName"].Value, L["Reference"].Value, L["Member"].Value },
				view.Notifications.OrderBy(n => n.NotifiedOn).Select(n => new[]
				{
					L["Phase" + (FireNotificationPhase)n.Phase].Value, L["Party" + (FireNotificationParty)n.Party].Value, L["Method" + (FireNotificationMethod)n.Method].Value, time.Format(n.NotifiedOn), n.ContactName, n.Reference, Name(n.CreatedBy)
				})));
			if (view.Watch != null)
				body.Append("<h2>").Append(E(L["FireWatch"].Value)).Append("</h2>").Append(Pairs(new[] { (L["Watch"].Value, view.Watch.Title), (L["State"].Value, L["WatchState" + (FireWatchState)view.Watch.State].Value), (L["Rounds"].Value, view.Watch.Rounds + " · " + string.Format(L["MissedCount"].Value, view.Watch.MissedRounds)) }));
			return Shell(L["EvidenceReport"].Value + ": " + i.Title, L["Impairment"].Value + " · " + i.Id, body.ToString(), string.Format(L["GeneratedAt"].Value, time.Format(DateTime.UtcNow)));
		}

		/// <summary>A CSV cell; text that a spreadsheet would run as a formula is prefixed with an apostrophe.</summary>
		public static string Cell(string value)
		{
			var text = value ?? string.Empty;
			if (text.Length > 0 && "=+-@\t\r".IndexOf(text[0]) >= 0) text = "'" + text;
			return text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 || text.StartsWith("'") ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
		}

		public static string RoundsCsv(FireWatchView view, IStringLocalizer L, DepartmentTime time)
		{
			string Name(string id) => string.IsNullOrEmpty(id) ? "" : view.Names.TryGetValue(id, out var n) && !string.IsNullOrEmpty(n) ? n : id;
			var writer = new StringWriter(CultureInfo.InvariantCulture);
			writer.WriteLine(string.Join(",", new[] { "#", L["DueOn"].Value, L["PerformedOn"].Value, L["PerformedBy"].Value, L["RoundMethod"].Value, L["Checkpoints"].Value, L["Observation"].Value, L["Late"].Value, L["RecordedOffline"].Value }.Select(Cell)));
			foreach (var r in view.Rounds.OrderBy(r => r.Sequence))
				writer.WriteLine(string.Join(",", new[] { r.Sequence.ToString(CultureInfo.InvariantCulture), time.Format(r.DueOn), time.Format(r.DeviceRecordedOn ?? r.PerformedOn), Name(r.PerformedBy),
					L["RoundMethod" + (FireWatchRoundMethod)r.Method].Value, r.CheckpointsScanned + "/" + r.CheckpointsTotal, L["Observation" + (FireWatchObservation)r.Observation].Value, r.Late ? "1" : "0", r.RecordedOffline ? "1" : "0" }.Select(Cell)));
			return writer.ToString();
		}

		public static string ImpairmentsCsv(IEnumerable<FireImpairmentSummary> rows, IStringLocalizer L, DepartmentTime time)
		{
			var writer = new StringWriter(CultureInfo.InvariantCulture);
			writer.WriteLine(string.Join(",", new[] { L["Impairment"].Value, L["Kind"].Value, L["State"].Value, L["Area"].Value, L["TagNumber"].Value, L["Systems"].Value, L["StartedOn"].Value, L["RestoredOn"].Value, L["OutOfService24h"].Value, L["Measure"].Value }.Select(Cell)));
			foreach (var row in rows)
			{
				var i = row.Impairment;
				writer.WriteLine(string.Join(",", new[] { i.Title, L["ImpairmentKind" + (FireImpairmentKind)i.Kind].Value, L["ImpairmentState" + (FireImpairmentState)i.State].Value, i.Area, i.TagNumber,
					row.Systems.ToString(CultureInfo.InvariantCulture), time.Format(i.StartedOn), time.Format(i.RestoredOn), Math.Round(row.RollingMinutes / 60d, 1).ToString(CultureInfo.InvariantCulture),
					L["Measure" + (FireImpairmentMeasure)i.Measure].Value }.Select(Cell)));
			}
			return writer.ToString();
		}
	}
}
