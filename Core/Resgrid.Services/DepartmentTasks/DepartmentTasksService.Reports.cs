using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Services
{
	/// <summary>
	/// SM10b "Task completion and overdue" (ReportTypes.DepartmentTaskCompletion): per owner or category for a date range, from operational
	/// columns only (the report query never selects Content, so no description, note or comment can reach the page, the CSV or the workbook).
	/// Managers (Manage tasks; the seat while licensed), within a locked manager's group. Also the Admin Assist evidence counts.
	/// </summary>
	public sealed partial class DepartmentTasksService
	{
		/// <summary>The most tasks one report reads (the page says when the range held more).</summary>
		public const int ReportCap = 20000;
		public const int ReportMaxDays = 366;

		public async Task<DepartmentTaskReport> GetReportAsync(DepartmentTaskActor actor, DepartmentTaskReportQuery query)
		{
			var ctx = await ReadGateAsync(actor);
			RequireManagerRead(ctx);
			if (query == null || !Enum.IsDefined(typeof(DepartmentTaskReportGroupings), query.GroupBy)) throw Fail(400, "InvalidInput");
			var from = DateTime.SpecifyKind(query.FromUtc, DateTimeKind.Utc);
			var until = DateTime.SpecifyKind(query.UntilUtc, DateTimeKind.Utc);
			if (from.Year < 2000 || until <= from || (until - from).TotalDays > ReportMaxDays) throw Fail(400, "InvalidRange");

			var rows = (await _rows.TasksForReportAsync(ctx.DepartmentId, from, until, ReportCap + 1)) ?? new List<DepartmentTask>();
			var report = new DepartmentTaskReport { FromUtc = from, UntilUtc = until, GroupBy = query.GroupBy, Truncated = rows.Count > ReportCap };
			var scope = await BoardScopeAsync(ctx);
			var scoped = new HashSet<(int, string)>(scope ?? new List<(int Kind, string Id)>());
			var tasks = rows.Take(ReportCap).Where(t => t != null && t.DepartmentId == ctx.DepartmentId && (scope == null || scoped.Contains((t.AudienceKind, t.AudienceId)))).ToList();
			foreach (var task in tasks) task.Content = null; // never selected; belt and braces for any store that returns it

			var labels = await LabelsAsync(ctx.DepartmentId, tasks.Concat(tasks.Where(t => !string.IsNullOrWhiteSpace(t.CompletedByUserId))
				.Select(t => new DepartmentTask { DepartmentId = t.DepartmentId, AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = t.CompletedByUserId })).ToList());
			var culture = CultureInfo.CurrentUICulture;
			var now = Now;
			var groups = new Dictionary<string, (DepartmentTaskReportRow Row, List<double> Hours)>(StringComparer.OrdinalIgnoreCase);
			var totalHours = new List<double>();
			bool Within(DateTime? value) => value.HasValue && value.Value >= from && value.Value < until;

			foreach (var task in tasks)
			{
				var (key, label) = ReportKey(task, query.GroupBy, labels, culture);
				if (!groups.TryGetValue(key, out var group)) groups[key] = group = (new DepartmentTaskReportRow { Key = key, Label = label }, new List<double>());
				foreach (var row in new[] { group.Row, report.Total })
				{
					if (Within(task.CreatedOn)) row.Created++;
					if (Within(task.DueOn)) row.Due++;
					var completed = task.State is (int)DepartmentTaskStates.Done or (int)DepartmentTaskStates.Verified && Within(task.CompletedOn);
					if (completed)
					{
						row.Completed++;
						if (!task.DueOn.HasValue || task.CompletedOn.Value <= task.DueOn.Value) row.CompletedOnTime++; else row.CompletedLate++;
					}
					if (Within(task.DueOn) && task.DueOn.Value < now && DepartmentTaskRules.IsOpenWork((DepartmentTaskStates)task.State)) row.Overdue++;
					if (task.State == (int)DepartmentTaskStates.Cancelled && Within(task.CancelledOn)) row.Cancelled++;
				}
				if (task.State is (int)DepartmentTaskStates.Done or (int)DepartmentTaskStates.Verified && Within(task.CompletedOn) && task.CompletedOn.Value >= task.CreatedOn)
				{
					var hours = (task.CompletedOn.Value - task.CreatedOn).TotalHours;
					group.Hours.Add(hours); totalHours.Add(hours);
				}
			}
			foreach (var (row, hours) in groups.Values)
			{
				row.AverageHoursToComplete = hours.Count == 0 ? null : Math.Round(hours.Average(), 1);
				report.Rows.Add(row);
			}
			report.Total.Key = "total";
			report.Total.Label = Localized("ReportTotal", "Total", culture);
			report.Total.AverageHoursToComplete = totalHours.Count == 0 ? null : Math.Round(totalHours.Average(), 1);
			report.Rows = report.Rows.OrderByDescending(r => r.Overdue).ThenByDescending(r => r.Due).ThenBy(r => r.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
			return report;
		}

		/// <summary>The owner (the completer, else the claimer or Person audience, else the shared audience) or the category of a task.</summary>
		private static (string Key, string Label) ReportKey(DepartmentTask task, int groupBy, Labels labels, CultureInfo culture)
		{
			if (groupBy == (int)DepartmentTaskReportGroupings.Category)
			{
				if (!string.IsNullOrWhiteSpace(task.CategoryId) && labels.Categories.TryGetValue(task.CategoryId, out var category))
					return ("c:" + category.Id, category.Name);
				return ("c:", Localized("NoCategory", "No category", culture));
			}
			var owner = !string.IsNullOrWhiteSpace(task.CompletedByUserId) ? task.CompletedByUserId : OwnerOf(task);
			if (!string.IsNullOrWhiteSpace(owner))
				return ("p:" + owner.ToLowerInvariant(), labels.Names.TryGetValue(owner, out var name) && !string.IsNullOrWhiteSpace(name) ? name : owner);
			labels.Audiences.TryGetValue(AudienceKey(task.AudienceKind, task.AudienceId), out var audience);
			var kind = Localized("Audience" + task.AudienceKind.ToString(CultureInfo.InvariantCulture), ((DepartmentTaskAudienceKinds)task.AudienceKind).ToString(), culture);
			return ("a:" + AudienceKey(task.AudienceKind, task.AudienceId), kind + ": " + (string.IsNullOrWhiteSpace(audience) ? task.AudienceId : audience));
		}

		// ---------------------------------------------------------------- Admin Assist evidence

		public async Task<DepartmentTaskAssistEvidence> GetAssistEvidenceAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.IsAdmin && !ctx.HasPermission) throw Fail(403, "PermissionRequired");
			var evidence = new DepartmentTaskAssistEvidence();
			var (overdue, _) = await _rows.QueryTasksAsync(ctx.DepartmentId, OpenWork, null, null, null, false, null, Now, 0, MemoryCap);
			var active = await ActiveMembersAsync(ctx.DepartmentId);
			evidence.OverdueWithoutOwner = (overdue ?? new List<DepartmentTask>()).Count(t => OwnerOf(t) is { } owner ? !active.Contains(owner) : IsShared(t));
			var corrective = (await _rows.ListAsync<DepartmentTask>(ctx.DepartmentId,
				new { SourceKind = new[] { (int)DepartmentTaskSourceKinds.ChecklistItem, (int)DepartmentTaskSourceKinds.InspectionViolation } }, 0, MemoryCap, newestFirst: true))
				?? new List<DepartmentTask>();
			var used = new HashSet<string>(corrective.Select(t => t.CategoryId).Where(c => !string.IsNullOrWhiteSpace(c)), StringComparer.OrdinalIgnoreCase);
			evidence.CorrectiveCategoriesWithoutVerification = ((await _rows.ListAsync<DepartmentTaskCategory>(ctx.DepartmentId, null, 0, 500)) ?? new List<DepartmentTaskCategory>())
				.Count(c => used.Contains(c.Id) && !c.IsArchived && !c.RequiresVerification);
			return evidence;
		}
	}

	/// <summary>The task report as CSV and as a one-sheet workbook (inline strings, numeric cells for the counts; no third-party dependency).</summary>
	public static class DepartmentTaskReportDocuments
	{
		public const string CsvContentType = "text/csv";
		public const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

		/// <summary>The data rows (the groups then the total): label, created, due, completed, on time, late, overdue, cancelled, average hours.</summary>
		public static IEnumerable<string[]> Rows(DepartmentTaskReport report) =>
			(report?.Rows ?? new List<DepartmentTaskReportRow>()).Concat(report?.Total == null ? Enumerable.Empty<DepartmentTaskReportRow>() : new[] { report.Total }).Select(r => new[]
			{
				r.Label ?? string.Empty, Number(r.Created), Number(r.Due), Number(r.Completed), Number(r.CompletedOnTime), Number(r.CompletedLate), Number(r.Overdue), Number(r.Cancelled),
				r.AverageHoursToComplete?.ToString("0.0", CultureInfo.InvariantCulture) ?? string.Empty
			});

		private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

		public static byte[] Csv(IReadOnlyList<string> headers, IEnumerable<string[]> rows)
		{
			var sb = new StringBuilder();
			sb.Append(string.Join(",", headers.Select(Cell))).Append("\r\n");
			foreach (var row in rows) sb.Append(string.Join(",", row.Select(Cell))).Append("\r\n");
			return new UTF8Encoding(true).GetPreamble().Concat(new UTF8Encoding(false).GetBytes(sb.ToString())).ToArray();
		}

		/// <summary>Quotes a CSV cell and defuses spreadsheet formulas (a leading =, +, - or @ is prefixed with an apostrophe).</summary>
		public static string Cell(string value)
		{
			if (string.IsNullOrEmpty(value)) return string.Empty;
			if (value[0] is '=' or '+' or '-' or '@' && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) value = "'" + value;
			return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
		}

		public static byte[] Xlsx(IReadOnlyList<string> headers, IEnumerable<string[]> rows, string sheetName)
		{
			var sheet = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
			var index = 1;
			sheet.Append(Row(index++, headers.ToArray(), false));
			foreach (var row in rows) sheet.Append(Row(index++, row, true));
			sheet.Append("</sheetData></worksheet>");
			var name = string.IsNullOrWhiteSpace(sheetName) ? "Tasks" : new string(sheetName.Where(c => !"[]:*?/\\".Contains(c)).Take(31).ToArray());
			using var stream = new MemoryStream();
			using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
			{
				Add(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
				Add(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
				Add(zip, "xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"" + Xml(name) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
				Add(zip, "xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
				Add(zip, "xl/worksheets/sheet1.xml", sheet.ToString());
			}
			return stream.ToArray();
		}

		private static string Row(int index, IReadOnlyList<string> cells, bool numbers)
		{
			var sb = new StringBuilder("<row r=\"" + index.ToString(CultureInfo.InvariantCulture) + "\">");
			for (var c = 0; c < cells.Count; c++)
			{
				var value = cells[c] ?? string.Empty;
				var reference = Column(c) + index.ToString(CultureInfo.InvariantCulture);
				// The first column is a name; the rest are counts and hours.
				if (numbers && c > 0 && value.Length > 0 && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
					sb.Append("<c r=\"").Append(reference).Append("\"><v>").Append(value).Append("</v></c>");
				else
					sb.Append("<c r=\"").Append(reference).Append("\" t=\"inlineStr\"><is><t>").Append(Xml(value)).Append("</t></is></c>");
			}
			return sb.Append("</row>").ToString();
		}

		private static string Column(int index)
		{
			var name = string.Empty;
			for (index++; index > 0; index = (index - 1) / 26) name = (char)('A' + (index - 1) % 26) + name;
			return name;
		}

		private static string Xml(string value) => System.Security.SecurityElement.Escape(new string((value ?? string.Empty).Where(c => c == '\t' || c == '\n' || c == '\r' || c >= ' ').ToArray()));

		private static void Add(ZipArchive zip, string path, string content)
		{
			using var writer = new StreamWriter(zip.CreateEntry(path, CompressionLevel.Fastest).Open(), new UTF8Encoding(false));
			writer.Write(content);
		}
	}
}
