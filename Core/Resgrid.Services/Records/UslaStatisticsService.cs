using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Resources;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Records
{
	/// <summary>
	/// Lifeguard use case G4: the annual statistics return in the USLA categories. The totals are the daily logs' count fields summed
	/// (the logs are the tally, RecordTemplateCatalog.Lifeguard.cs); the individual incident reports of the same year are counted
	/// alongside as a cross-check, never added to the totals. Reads go through the visibility-filtered projection query like saved
	/// reports, so a group-scoped runner sees only their stations (and is told so). Restricted values are never read.
	/// </summary>
	public class UslaStatisticsService : IUslaStatisticsService
	{
		private static readonly ResourceManager Strings = new ResourceManager("Resgrid.Localization.Areas.User.Records.Records", typeof(SupportedLocales).Assembly);

		private static readonly int[] CountedStates = RecordValueScanner.CountedStates;
		private static readonly int[] DraftStates = RecordValueScanner.DraftStates;

		public const string WaterRescueTemplateKey = RecordTemplateCatalog.LifeguardPackKey + ".water-rescue";
		public const string MedicalAidTemplateKey = RecordTemplateCatalog.LifeguardPackKey + ".medical-aid";
		public const string LostFoundTemplateKey = RecordTemplateCatalog.LifeguardPackKey + ".lost-found-person";
		public const string BoatRescueTemplateKey = RecordTemplateCatalog.LifeguardPackKey + ".boat-rescue";
		public const string DrowningTemplateKey = RecordTemplateCatalog.LifeguardPackKey + ".drowning";

		private readonly RecordValueScanner _scanner;
		private readonly IRecordsAuthorizationService _authorization;
		private readonly IRecordsCutoverService _cutover;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _departmentGroups;
		private readonly IScheduledTasksService _tasks;
		private readonly IUsersService _users;
		private readonly IUserProfileService _profiles;
		private readonly IPdfProvider _pdf;

		public UslaStatisticsService(IRecordDefinitionsService definitions, IRecordsService records, IRmsOperationalRecordsRepository recordRows, IRmsRecordValuesRepository values,
			IRmsRecordValueGroupsRepository groups, IRecordsAuthorizationService authorization, IRecordsCutoverService cutover, IDepartmentsService departments,
			IDepartmentGroupsService departmentGroups, IScheduledTasksService tasks, IUsersService users, IUserProfileService profiles, IPdfProvider pdf)
		{
			_scanner = new RecordValueScanner(definitions, records, recordRows, values, groups);
			_authorization = authorization;
			_cutover = cutover;
			_departments = departments;
			_departmentGroups = departmentGroups;
			_tasks = tasks;
			_users = users;
			_profiles = profiles;
			_pdf = pdf;
		}

		/// <summary>A Records string in <paramref name="culture"/>, or the English fallback when the resource cannot be read.</summary>
		public static string Localized(string key, string fallback, CultureInfo culture)
		{
			try { return Strings.GetString(key, culture) ?? fallback; }
			catch (MissingManifestResourceException) { return fallback; }
		}

		public async Task<bool> IsAvailableAsync(int departmentId)
		{
			if (!await RecordsOnAsync(departmentId))
				return false;
			return (await DefinitionsAsync(departmentId, RecordTemplateCatalog.LifeguardDailyLogKey)).Count > 0;
		}

		private async Task<bool> RecordsOnAsync(int departmentId) => (await _cutover.GetModuleStateAsync(departmentId))?.FlagEnabled == true;

		/// <summary>Running the report: the permission saved reports need (create Records or manage Record reports).</summary>
		private async Task<bool> CanRunAsync(string userId, int departmentId) =>
			!string.IsNullOrWhiteSpace(userId) && (await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.CreateRecord)
				|| await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.ManageRecordReports));

		/// <summary>The scheduled delivery mails a PDF, a file that leaves Resgrid, so it needs ExportRecords on top of running the report.</summary>
		private Task<bool> CanExportAsync(string userId, int departmentId) => _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.ExportRecords);

		public async Task<bool> CanReceiveScheduledAsync(int departmentId, string userId) =>
			await CanRunAsync(userId, departmentId) && await CanExportAsync(userId, departmentId) && await IsAvailableAsync(departmentId);

		public int ScheduledYear(DateTime localToday) => localToday.Month == 1 ? localToday.Year - 1 : localToday.Year;

		public async Task<UslaAnnualStatistics> BuildAsync(int departmentId, string userId, int year, CancellationToken cancellationToken = default)
		{
			if (!await CanRunAsync(userId, departmentId))
				throw new UnauthorizedAccessException("Running Record reports is not authorized.");

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false) ?? new Department { DepartmentId = departmentId };
			var today = DateTime.UtcNow.TimeConverter(department).Date;
			if (year < 2000 || year > today.Year) throw new ArgumentOutOfRangeException(nameof(year), "Choose a year from 2000 to the current year.");

			var statistics = new UslaAnnualStatistics
			{
				Year = year, YearToDate = year == today.Year, ThroughDate = year == today.Year ? today : new DateTime(year, 12, 31), GeneratedOnUtc = DateTime.UtcNow
			};
			foreach (var field in RecordTemplateCatalog.LifeguardUslaCountFields)
				statistics.Categories.Add(new UslaStatisticsCategory { Key = field.Key, UslaLabel = field.Value, FieldLabel = field.Value });

			if (!await RecordsOnAsync(departmentId))
				return statistics;
			var dailyDefinitions = await DefinitionsAsync(departmentId, RecordTemplateCatalog.LifeguardDailyLogKey);
			if (dailyDefinitions.Count == 0)
				return statistics;
			statistics.Available = true;

			var visibleGroups = await _authorization.IsGroupScopedAsync(departmentId) ? await _authorization.GetVisibleGroupIdsAsync(userId, departmentId) : null;
			statistics.GroupScoped = visibleGroups != null;
			var groupNames = ((await _departmentGroups.GetAllGroupsForDepartmentAsync(departmentId)) ?? new List<DepartmentGroup>())
				.GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key.ToString(CultureInfo.InvariantCulture), g => g.First().Name, StringComparer.Ordinal);
			var totals = statistics.Categories.ToDictionary(c => c.Key, StringComparer.Ordinal);
			var beaches = new Dictionary<string, UslaStatisticsBeach>(StringComparer.Ordinal);
			var scan = new RecordValueScanner.Budget();
			var labeled = new HashSet<string>(StringComparer.Ordinal);

			foreach (var definition in dailyDefinitions)
			{
				statistics.DefinitionNames.Add(definition.Name);
				// Each pinned version a counted log uses is checked once: a later version can drop (or add back) a count field, so the first
				// log's version does not speak for the others. Version -> the category keys it lacks.
				var missingByVersion = new Dictionary<int, List<string>>();
				await ScanAsync(departmentId, userId, definition.Key, CountedStates.Concat(DraftStates).ToArray(), visibleGroups, year, department, scan, (record, values, schema) =>
				{
					var date = CalendarDate(values.Scalar("log_date"), record, department);
					if (date == null || date.Value.Year != year || date.Value > statistics.ThroughDate) return;
					if (DraftStates.Contains(record.State)) { statistics.DraftLogs++; return; }
					statistics.DailyLogs++;

					if (!missingByVersion.ContainsKey(record.DefinitionVersion))
					{
						var missing = new List<string>();
						foreach (var category in statistics.Categories)
						{
							var field = schema.FindField(category.Key);
							if (field == null) missing.Add(category.Key);
							else if (!string.IsNullOrWhiteSpace(field.Label) && labeled.Add(category.Key)) category.FieldLabel = field.Label;
						}
						missingByVersion[record.DefinitionVersion] = missing;
					}

					var beachCell = values.Scalar("beach");
					var beachKey = !string.IsNullOrWhiteSpace(beachCell?.ReferenceId) ? beachCell.ReferenceId : record.StationGroupId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
					if (!beaches.TryGetValue(beachKey, out var beach))
					{
						var name = groupNames.TryGetValue(beachKey, out var groupName) ? groupName : !string.IsNullOrWhiteSpace(beachCell?.Display) && !beachCell.Withheld ? beachCell.Display : null;
						beaches[beachKey] = beach = new UslaStatisticsBeach { Key = beachKey, Name = name };
					}
					beach.DailyLogs++;

					foreach (var category in statistics.Categories)
					{
						var cell = values.Scalar(category.Key);
						var number = Number(cell);
						if (!number.HasValue) continue;
						category.Total += number.Value;
						if (cell.Type == RmsFieldType.Currency) AddAmount(category.TotalsByCurrency, cell, number.Value);
						beach.Totals[category.Key] = (beach.Totals.TryGetValue(category.Key, out var sum) ? sum : 0m) + number.Value;
					}
				}, cancellationToken);

				foreach (var category in statistics.Categories)
				{
					var versions = missingByVersion.Where(v => v.Value.Contains(category.Key)).Select(v => v.Key).OrderBy(v => v).ToList();
					if (versions.Count == 0) continue;
					// Missing from every counted version: the definition as a whole counts nothing for the category.
					statistics.MissingFields.Add(new UslaMissingField { DefinitionName = definition.Name, FieldKey = category.Key, Versions = versions.Count == missingByVersion.Count ? new List<int>() : versions });
				}
			}

			statistics.Beaches = beaches.Values.OrderBy(b => b.Name == null ? 1 : 0).ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			await CrossCheckAsync(departmentId, userId, year, statistics, totals, visibleGroups, department, scan, cancellationToken);
			statistics.Truncated = scan.Truncated;
			return statistics;
		}

		private async Task CrossCheckAsync(int departmentId, string userId, int year, UslaAnnualStatistics statistics, Dictionary<string, UslaStatisticsCategory> categories,
			IList<int> visibleGroups, Department department, RecordValueScanner.Budget scan, CancellationToken cancellationToken)
		{
			void Add(string key, decimal amount)
			{
				if (categories.TryGetValue(key, out var category)) category.FromReports = (category.FromReports ?? 0m) + amount;
			}
			void AddMoney(string key, RecordValueCell cell)
			{
				var amount = Number(cell);
				Add(key, amount ?? 0m);
				if (amount.HasValue && cell.Type == RmsFieldType.Currency && categories.TryGetValue(key, out var category)) AddAmount(category.FromReportsByCurrency, cell, amount.Value);
			}
			void Present(params string[] keys)
			{
				foreach (var key in keys) if (categories.TryGetValue(key, out var category) && !category.FromReports.HasValue) category.FromReports = 0m;
			}
			bool InYear(RecordValueSet values, RmsOperationalRecord record, string dateField)
			{
				var date = CalendarDate(values.Scalar(dateField), record, department);
				return date.HasValue && date.Value.Year == year && date.Value <= statistics.ThroughDate;
			}

			async Task Each(string templateKey, string dateField, string[] categoriesCounted, Action<RecordValueSet> count)
			{
				var definitions = await DefinitionsAsync(departmentId, templateKey);
				if (definitions.Count == 0) return;
				Present(categoriesCounted);
				foreach (var definition in definitions)
					await ScanAsync(departmentId, userId, definition.Key, CountedStates, visibleGroups, year, department, scan, (record, values, schema) =>
					{
						if (InYear(values, record, dateField)) count(values);
					}, cancellationToken);
			}

			await Each(WaterRescueTemplateKey, "occurred_at", new[] { "rescues_rip_current", "rescues_surf", "rescues_swiftwater", "rescues_scuba", "rescues_other" }, values =>
			{
				var cause = values.Scalar("cause")?.Value;
				if (string.IsNullOrWhiteSpace(cause)) return;
				// USLA counts persons rescued: the victims count, else the victim rows, else one.
				var persons = Number(values.Scalar("victims"));
				if (!persons.HasValue || persons <= 0) persons = values.Section("victims_detail")?.Rows.Count ?? 0;
				Add("rescues_" + cause.Replace('-', '_'), persons > 0 ? persons.Value : 1m);
			});
			await Each(MedicalAidTemplateKey, "occurred_at", new[] { "medical_aids_minor", "medical_aids_major" }, values =>
			{
				var severity = values.Scalar("severity")?.Value;
				if (severity == "minor") Add("medical_aids_minor", 1m);
				else if (severity == "major") Add("medical_aids_major", 1m);
			});
			await Each(LostFoundTemplateKey, "reported_at", new[] { "lost_found_persons" }, values => Add("lost_found_persons", 1m));
			await Each(BoatRescueTemplateKey, "occurred_at", new[] { "boat_rescues", "boat_passengers", "boat_vessel_value" }, values =>
			{
				if (values.Scalar("assist_type")?.Value != "rescue") return;
				Add("boat_rescues", 1m);
				Add("boat_passengers", Number(values.Scalar("passengers")) ?? 0m);
				AddMoney("boat_vessel_value", values.Scalar("vessel_value"));
			});
			await Each(DrowningTemplateKey, "occurred_at", new[] { "drownings_guarded", "drownings_unguarded" }, values =>
			{
				if (values.Scalar("outcome")?.Value != "fatal") return;
				// USLA "guarded" is a guarded area during guarded hours; anything else is unguarded.
				Add(values.Scalar("guarded")?.Value == "guarded-area-in-guarded-hours" ? "drownings_guarded" : "drownings_unguarded", 1m);
			});
		}

		/// <summary>
		/// Every record of one definition the runner can see. The window is wide on purpose: the year is decided by the record's own date
		/// field, and a log entered up to a year late still counts.
		/// </summary>
		private Task ScanAsync(int departmentId, string userId, string definitionKey, int[] states, IList<int> visibleGroups, int year, Department department, RecordValueScanner.Budget scan,
			Action<RmsOperationalRecord, RecordValueSet, RecordDefinitionSchema> visit, CancellationToken cancellationToken) =>
			_scanner.ScanAsync(departmentId, userId, definitionKey, states, visibleGroups, new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(-33),
				new DateTime(year + 1, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(368), scan, visit, cancellationToken);

		private Task<List<RecordDefinitionSummary>> DefinitionsAsync(int departmentId, string templateKey) => _scanner.DefinitionsAsync(departmentId, templateKey);

		private static decimal? Number(RecordValueCell cell) => RecordValueScanner.Number(cell);

		private static DateTime? CalendarDate(RecordValueCell cell, RmsOperationalRecord record, Department department) => RecordValueScanner.CalendarDate(cell, record, department);

		private static string Format(decimal value, string key, CultureInfo culture) =>
			key == "boat_vessel_value" ? value.ToString("N0", culture) : value.ToString(value == decimal.Truncate(value) ? "N0" : "N2", culture);

		/// <summary>A currency amount added under its own code: every stored amount keeps the code it was entered in.</summary>
		private static void AddAmount(Dictionary<string, decimal> byCurrency, RecordValueCell cell, decimal amount)
		{
			var code = string.IsNullOrWhiteSpace(cell?.CurrencyCode) ? "USD" : cell.CurrencyCode.ToUpperInvariant();
			byCurrency[code] = (byCurrency.TryGetValue(code, out var sum) ? sum : 0m) + amount;
		}

		private static IEnumerable<KeyValuePair<string, decimal>> ByCode(Dictionary<string, decimal> byCurrency) => byCurrency.OrderBy(c => c.Key, StringComparer.Ordinal);

		private static List<string> CurrencyCodes(UslaStatisticsCategory category) =>
			category.TotalsByCurrency.Keys.Union(category.FromReportsByCurrency.Keys).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToList();

		/// <summary>
		/// The part of a currency category's total (or individual-report count) stored with no currency: a definition version that had the
		/// field as a plain number. It is stated on its own beside the per-currency amounts, never dropped and never added to one of them.
		/// Zero for a category with no currency amounts at all (that category is a plain number).
		/// </summary>
		public static decimal Uncoded(UslaStatisticsCategory category, bool fromReports)
		{
			if (CurrencyCodes(category).Count == 0) return 0m;
			var byCurrency = fromReports ? category.FromReportsByCurrency : category.TotalsByCurrency;
			return (fromReports ? category.FromReports ?? 0m : category.Total) - byCurrency.Values.Sum();
		}

		private static string NoCurrency(CultureInfo culture) => Localized("UslaNoCurrency", "no currency", culture);

		/// <summary>
		/// A category's total (or its individual-report count) as shown: a currency category is stated per currency ("25,000 USD; 9,000 CAD"),
		/// with any amount stored without a currency on its own ("100 (no currency)"), never as one figure that adds different currencies;
		/// any other category is a number.
		/// </summary>
		public static string Amount(UslaStatisticsCategory category, bool fromReports, CultureInfo culture)
		{
			if (CurrencyCodes(category).Count == 0)
				return Format(fromReports ? category.FromReports ?? 0m : category.Total, category.Key, culture);
			var byCurrency = fromReports ? category.FromReportsByCurrency : category.TotalsByCurrency;
			var parts = ByCode(byCurrency).Select(c => c.Value.ToString("N0", culture) + " " + c.Key).ToList();
			var uncoded = Uncoded(category, fromReports);
			if (uncoded != 0m) parts.Add(uncoded.ToString("N0", culture) + " (" + NoCurrency(culture) + ")");
			return parts.Count == 0 ? 0m.ToString("N0", culture) : string.Join("; ", parts);
		}

		/// <summary>Whether the individual reports count something other than the logs (per currency, and without one, for a currency category).</summary>
		public static bool ReportsDiffer(UslaStatisticsCategory category)
		{
			if (!category.FromReports.HasValue) return false;
			if (CurrencyCodes(category).Count == 0) return category.FromReports.Value != category.Total;
			return Uncoded(category, false) != Uncoded(category, true)
				|| CurrencyCodes(category).Any(code => (category.TotalsByCurrency.TryGetValue(code, out var t) ? t : 0m) != (category.FromReportsByCurrency.TryGetValue(code, out var r) ? r : 0m));
		}

		/// <summary>The currency codes a category's amounts are in, with "no currency" last when some were stored without one.</summary>
		private static List<string> AmountLabels(UslaStatisticsCategory category, CultureInfo culture)
		{
			var labels = CurrencyCodes(category);
			if (Uncoded(category, false) != 0m || Uncoded(category, true) != 0m) labels.Add(NoCurrency(culture));
			return labels;
		}

		/// <summary>The period the statistics cover, as the page and the PDF state it.</summary>
		public static string Period(UslaAnnualStatistics statistics, CultureInfo culture) => statistics.YearToDate
			? string.Format(culture, Localized("UslaYearToDate", "Year to date, through {0}", culture), statistics.ThroughDate.ToString("d", culture))
			: string.Format(culture, Localized("UslaFullYear", "January 1 to December 31, {0}", culture), statistics.Year.ToString(CultureInfo.InvariantCulture));

		public string ToCsv(UslaAnnualStatistics statistics, CultureInfo culture)
		{
			culture ??= CultureInfo.InvariantCulture;
			string Cell(string value) => RecordsExportRenderer.Cell(value, ",");
			string Plain(decimal? value) => value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty;
			var sb = new StringBuilder();
			sb.Append((char)0xFEFF);
			sb.AppendLine(string.Join(",", new[] { Localized("UslaCategory", "USLA category", culture), Localized("UslaFieldLabel", "Field", culture), Localized("UslaTotal", "Total", culture),
				Localized("UslaFromReports", "Individual reports", culture) }.Select(Cell)));
			foreach (var category in statistics.Categories)
			{
				var codes = CurrencyCodes(category);
				if (codes.Count == 0)
				{
					sb.AppendLine(string.Join(",", new[] { category.UslaLabel, category.FieldLabel, Plain(category.Total), Plain(category.FromReports) }.Select(Cell)));
					continue;
				}
				// A currency category: one row per currency, the code in the label, so no figure adds different currencies; amounts stored
				// without a currency get a row of their own.
				foreach (var code in codes)
					sb.AppendLine(string.Join(",", new[] { category.UslaLabel + " (" + code + ")", category.FieldLabel,
						Plain(category.TotalsByCurrency.TryGetValue(code, out var total) ? total : 0m),
						category.FromReports.HasValue ? Plain(category.FromReportsByCurrency.TryGetValue(code, out var reported) ? reported : 0m) : string.Empty }.Select(Cell)));
				var uncodedTotal = Uncoded(category, false);
				var uncodedReported = Uncoded(category, true);
				if (uncodedTotal != 0m || uncodedReported != 0m)
					sb.AppendLine(string.Join(",", new[] { category.UslaLabel + " (" + NoCurrency(culture) + ")", category.FieldLabel, Plain(uncodedTotal),
						category.FromReports.HasValue ? Plain(uncodedReported) : string.Empty }.Select(Cell)));
			}
			if (statistics.Beaches.Count > 0)
			{
				// Beach totals are single figures: a currency category is labelled with its one currency, and left blank when the logs mix
				// several (an amount stored without a currency counts as one more).
				bool Mixed(UslaStatisticsCategory c) => c.TotalsByCurrency.Count + (Uncoded(c, false) != 0m ? 1 : 0) > 1;
				string BeachLabel(UslaStatisticsCategory c) => c.TotalsByCurrency.Count == 1 && !Mixed(c) ? c.UslaLabel + " (" + c.TotalsByCurrency.Keys.First() + ")" : c.UslaLabel;
				string BeachValue(UslaStatisticsBeach beach, UslaStatisticsCategory c) => Mixed(c) ? string.Empty : beach.Totals.TryGetValue(c.Key, out var v) ? Plain(v) : "0";
				sb.AppendLine();
				sb.AppendLine(string.Join(",", new[] { Localized("UslaBeach", "Beach / station", culture), Localized("UslaDailyLogs", "Daily logs counted", culture) }
					.Concat(statistics.Categories.Select(BeachLabel)).Select(Cell)));
				foreach (var beach in statistics.Beaches)
					sb.AppendLine(string.Join(",", new[] { beach.Name ?? Localized("UslaNoBeach", "(no beach)", culture), beach.DailyLogs.ToString(CultureInfo.InvariantCulture) }
						.Concat(statistics.Categories.Select(c => BeachValue(beach, c))).Select(Cell)));
			}
			// The page's notes travel with the file: the period, and anything that makes the totals partial (drafts, station scope, the scan
			// limit, missing fields, mixed currencies), so a recipient cannot take a partial file for the complete annual return.
			sb.AppendLine();
			sb.AppendLine(Cell(Localized("UslaNotes", "Notes", culture)));
			sb.AppendLine(Cell(Period(statistics, culture)));
			foreach (var warning in Warnings(statistics, culture))
				sb.AppendLine(Cell(warning));
			return sb.ToString();
		}

		public string Html(UslaAnnualStatistics statistics, Department department, CultureInfo culture)
		{
			culture ??= CultureInfo.GetCultureInfo("en");
			string E(string value) => WebUtility.HtmlEncode(value ?? string.Empty);
			string L(string key, string fallback) => Localized(key, fallback, culture);
			var html = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{font-family:Arial,Helvetica,sans-serif;font-size:12px;color:#222}h1{font-size:18px}" +
				"h2{font-size:14px;border-bottom:1px solid #999;margin-top:18px}table{border-collapse:collapse;width:100%}th,td{border:1px solid #ccc;padding:4px 6px;text-align:left}" +
				"td.n,th.n{text-align:right;white-space:nowrap}.muted{color:#666}</style></head><body>");
			html.Append("<h1>").Append(E(L("UslaTitle", "USLA annual statistics"))).Append(" ").Append(statistics.Year.ToString(CultureInfo.InvariantCulture)).Append("</h1>");
			html.Append("<p>").Append(E(department?.Name)).Append(" · ");
			html.Append(E(Period(statistics, culture)));
			html.Append(" · ").Append(E(string.Format(culture, L("UslaLogsCounted", "{0} daily logs counted"), statistics.DailyLogs.ToString("N0", culture)))).Append("</p>");
			if (!statistics.Available)
			{
				html.Append("<p>").Append(E(L("UslaNoDefinition", "No daily log definition from the Lifeguard and Aquatic Safety pack is set up."))).Append("</p></body></html>");
				return html.ToString();
			}
			foreach (var warning in Warnings(statistics, culture)) html.Append("<p class=\"muted\">").Append(E(warning)).Append("</p>");

			html.Append("<table><tr><th>").Append(E(L("UslaCategory", "USLA category"))).Append("</th><th class=\"n\">").Append(E(L("UslaTotal", "Total")))
				.Append("</th><th class=\"n\">").Append(E(L("UslaFromReports", "Individual reports"))).Append("</th></tr>");
			foreach (var category in statistics.Categories)
				html.Append("<tr><td>").Append(E(category.UslaLabel)).Append("</td><td class=\"n\"><b>").Append(E(Amount(category, false, culture)))
					.Append("</b></td><td class=\"n\">").Append(category.FromReports.HasValue ? E(Amount(category, true, culture)) : "—").Append("</td></tr>");
			html.Append("</table>");

			if (statistics.Beaches.Count > 0)
			{
				string[] keys = { "beach_attendance", "rescues_rip_current", "rescues_surf", "rescues_other", "preventive_actions", "medical_aids_minor", "medical_aids_major" };
				html.Append("<h2>").Append(E(L("UslaByBeach", "By beach / station"))).Append("</h2><table><tr><th>").Append(E(L("UslaBeach", "Beach / station"))).Append("</th><th class=\"n\">")
					.Append(E(L("UslaDailyLogs", "Daily logs counted"))).Append("</th>");
				foreach (var key in keys) html.Append("<th class=\"n\">").Append(E(statistics.Categories.First(c => c.Key == key).UslaLabel)).Append("</th>");
				html.Append("</tr>");
				foreach (var beach in statistics.Beaches)
				{
					html.Append("<tr><td>").Append(E(beach.Name ?? L("UslaNoBeach", "(no beach)"))).Append("</td><td class=\"n\">").Append(beach.DailyLogs.ToString("N0", culture)).Append("</td>");
					foreach (var key in keys) html.Append("<td class=\"n\">").Append(E(Format(beach.Totals.TryGetValue(key, out var v) ? v : 0m, key, culture))).Append("</td>");
					html.Append("</tr>");
				}
				html.Append("</table>");
			}
			html.Append("<p class=\"muted\">").Append(E(L("UslaFooter", "Totals are the finalized daily tower / beach activity logs dated in the period. Individual reports are counted separately as a check and are not added to the totals. Resgrid does not submit these figures to USLA: enter them in the USLA reporting system or send them to your chapter.")))
				.Append("</p></body></html>");
			return html.ToString();
		}

		/// <summary>The notes shown above the totals, localized.</summary>
		public static IEnumerable<string> Warnings(UslaAnnualStatistics statistics, CultureInfo culture)
		{
			if (statistics.DraftLogs > 0) yield return string.Format(culture, Localized("UslaDraftsExcluded", "{0} daily logs dated in this period are not finalized and are not counted.", culture), statistics.DraftLogs.ToString("N0", culture));
			if (statistics.GroupScoped) yield return Localized("UslaGroupScoped", "You see only the stations your role covers, so these totals may be incomplete.", culture);
			if (statistics.Truncated) yield return string.Format(culture, Localized("UslaTruncated", "The report stopped after {0} records; some records are not counted.", culture), RecordValueScanner.MaxRecordsScanned.ToString("N0", culture));
			foreach (var missing in statistics.MissingFields)
				yield return missing.Versions == null || missing.Versions.Count == 0
					? string.Format(culture, Localized("UslaMissingField", "The definition {0} has no field {1}, so that category counts nothing from it.", culture), missing.DefinitionName, missing.FieldKey)
					: string.Format(culture, Localized("UslaMissingFieldVersions", "The definition {0} has no field {1} in these versions: {2}. Logs on them count nothing for that category.", culture),
						missing.DefinitionName, missing.FieldKey, string.Join(", ", missing.Versions.Select(v => v.ToString(CultureInfo.InvariantCulture))));
			// An amount stored without a currency (a version that had the field as a plain number) counts as one more currency here.
			foreach (var category in statistics.Categories)
			{
				var labels = AmountLabels(category, culture);
				if (labels.Count > 1)
					yield return string.Format(culture, Localized("UslaMixedCurrencies", "{0} has amounts in more than one currency ({1}). Each currency is totalled separately; amounts in different currencies are never added together.", culture),
						category.UslaLabel, string.Join(", ", labels));
			}
		}

		public async Task<EmailNotification> BuildScheduledAsync(ScheduledTask queuedTask)
		{
			var task = await _tasks.GetScheduledTaskByIdAsync(queuedTask.ScheduledTaskId);
			if (task == null || !task.Active || task.DepartmentId != queuedTask.DepartmentId || task.UserId != queuedTask.UserId || task.TaskType != (int)TaskTypes.ReportDelivery
				|| task.Data != ((int)ReportTypes.UslaAnnualStatistics).ToString(CultureInfo.InvariantCulture))
				throw new UnauthorizedAccessException("The scheduled report is not a USLA statistics delivery for this subscriber.");
			var member = await _departments.GetDepartmentMemberAsync(task.UserId, task.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, task.DepartmentId)) throw new UnauthorizedAccessException("The subscriber is not an active department member.");
			var user = _users.GetUserById(task.UserId, true);
			if (string.IsNullOrWhiteSpace(user?.Email)) throw new UnauthorizedAccessException("The subscriber has no e-mail address.");
			if (!await IsAvailableAsync(task.DepartmentId)) throw new UslaStatisticsUnavailableException("Records is off or the department has no lifeguard daily log definition.");
			// The on-demand PDF needs ExportRecords; the mailed PDF is the same file leaving Resgrid. The worker logs a refusal as a skip.
			if (!await CanExportAsync(task.UserId, task.DepartmentId)) throw new UnauthorizedAccessException("The subscriber may not export Records.");

			var language = (await _profiles.GetProfileByUserIdAsync(task.UserId))?.Language;
			var culture = CultureInfo.GetCultureInfo(!string.IsNullOrWhiteSpace(language) && SupportedLocales.GetSupportedCultures().Contains(language) ? language : "en");
			var department = await _departments.GetDepartmentByIdAsync(task.DepartmentId, false);
			var year = ScheduledYear(DateTime.UtcNow.TimeConverter(department ?? new Department()).Date);
			var statistics = await BuildAsync(task.DepartmentId, task.UserId, year);
			// Records can be turned off (or the definition locked) between the check above and the build: never mail an empty report.
			if (!statistics.Available) throw new UslaStatisticsUnavailableException("Records is off or the department has no lifeguard daily log definition.");
			var bytes = _pdf.ConvertHtmlToPdf(Html(statistics, department, culture));
			if (bytes == null || bytes.Length < 5 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-") throw new InvalidOperationException("USLA statistics PDF generation failed.");
			return new EmailNotification
			{
				To = user.Email, Subject = Localized("UslaTitle", "USLA annual statistics", culture) + " " + year.ToString(CultureInfo.InvariantCulture),
				AttachmentName = "usla-statistics-" + year.ToString(CultureInfo.InvariantCulture) + ".pdf", AttachmentData = bytes
			};
		}
	}
}
