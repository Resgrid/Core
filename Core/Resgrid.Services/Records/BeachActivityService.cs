using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Reporting;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Records
{
	/// <summary>
	/// Lifeguard use case G2a: beach attendance and activity. Sums the finalized lifeguard daily logs of a period (attendance estimate,
	/// the USLA activity counts, flag flown, hazards noted, the hourly attendance counts) per beach, per day / week / month, per weekday
	/// and per hour, and breaks the finalized water rescue reports of the same period down by cause, activity, flag, attendance level,
	/// how the swimmer was recognized and the rescue method. G6 adds the time from call to water on the rescue reports linked to a call
	/// (the first On Scene / In Water status of a unit or person on the call) and the same dates a year earlier. Reads go through the visibility-filtered projection query like saved reports
	/// (RecordValueScanner), so a group-scoped runner sees only their stations and is told so. Counts and option keys only: no names,
	/// narratives or restricted values are read.
	/// </summary>
	public class BeachActivityService : IBeachActivityService
	{
		private static readonly string[] RescueFields = { "rescues_rip_current", "rescues_surf", "rescues_swiftwater", "rescues_scuba", "rescues_other" };
		/// <summary>
		/// Daily log fields the report reads (every count <see cref="LogTotals"/> sums, the conditions and the hourly counts); a definition
		/// version missing one is named in the warnings, since a missing count would otherwise read as zero.
		/// </summary>
		private static readonly string[] ReadFields = new[] { "beach_attendance" }.Concat(RescueFields)
			.Concat(new[] { "preventive_actions", "medical_aids_minor", "medical_aids_major", "drownings_unguarded", "drownings_guarded", "lost_found_persons", "enforcement_actions",
				"flag", "hazards", "counted_at", "on_beach", "in_water" }).ToArray();
		private const int MaxBeaches = BeachActivityReport.MaxBeaches;

		private readonly RecordValueScanner _scanner;
		private readonly IRecordsAuthorizationService _authorization;
		private readonly IRecordsCutoverService _cutover;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _departmentGroups;
		private readonly IDepartmentSettingsService _settings;
		private readonly ICallsService _calls;
		private readonly ICallStatusAttributionService _attribution;
		private readonly ICustomStateService _customStates;
		private readonly TimeProvider _clock;

		public BeachActivityService(IRecordDefinitionsService definitions, IRecordsService records, IRmsOperationalRecordsRepository recordRows, IRmsRecordValuesRepository values,
			IRmsRecordValueGroupsRepository groups, IRecordsAuthorizationService authorization, IRecordsCutoverService cutover, IDepartmentsService departments,
			IDepartmentGroupsService departmentGroups, IDepartmentSettingsService settings, ICallsService calls, ICallStatusAttributionService attribution,
			ICustomStateService customStates, TimeProvider clock)
		{
			_scanner = new RecordValueScanner(definitions, records, recordRows, values, groups);
			_authorization = authorization;
			_cutover = cutover;
			_departments = departments;
			_departmentGroups = departmentGroups;
			_settings = settings;
			_calls = calls;
			_attribution = attribution;
			_customStates = customStates;
			_clock = clock;
		}

		/// <summary>A Records string in <paramref name="culture"/>, or the English fallback.</summary>
		public static string Localized(string key, string fallback, CultureInfo culture) => UslaStatisticsService.Localized(key, fallback, culture);

		public async Task<bool> IsAvailableAsync(int departmentId)
		{
			if ((await _cutover.GetModuleStateAsync(departmentId))?.FlagEnabled != true)
				return false;
			return (await _scanner.DefinitionsAsync(departmentId, RecordTemplateCatalog.LifeguardDailyLogKey)).Count > 0;
		}

		private async Task<DateTime> TodayAsync(int departmentId, Department department = null)
		{
			department ??= await _departments.GetDepartmentByIdAsync(departmentId, false) ?? new Department { DepartmentId = departmentId };
			return _clock.GetUtcNow().UtcDateTime.TimeConverter(department).Date;
		}

		public async Task<(DateTime From, DateTime To)> DefaultPeriodAsync(int departmentId)
		{
			var today = await TodayAsync(departmentId);
			string seasonStart = null, seasonEnd = null;
			try
			{
				var profile = await _settings.GetOperatingProfileAsync(departmentId);
				seasonStart = profile?.SeasonStartMonthDay;
				seasonEnd = profile?.SeasonEndMonthDay;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Beach activity: the operating profile could not be read; using January 1 to today.");
			}
			return DefaultPeriod(today, seasonStart, seasonEnd);
		}

		/// <summary>
		/// The current season when <paramref name="today"/> is in it (start to today), else the last season that ended; a season that wraps
		/// the new year (November to March) is handled. Without a valid season: January 1 to today.
		/// </summary>
		public static (DateTime From, DateTime To) DefaultPeriod(DateTime today, string seasonStartMonthDay, string seasonEndMonthDay)
		{
			today = today.Date;
			if (!TryMonthDay(seasonStartMonthDay, out var startMonth, out var startDay) || !TryMonthDay(seasonEndMonthDay, out var endMonth, out var endDay))
				return (new DateTime(today.Year, 1, 1), today);

			// The latest season start on or before today, and the end that follows it.
			var start = On(today.Year, startMonth, startDay);
			if (start > today) start = On(today.Year - 1, startMonth, startDay);
			var end = On(start.Year, endMonth, endDay);
			if (end < start) end = On(start.Year + 1, endMonth, endDay);
			if (today <= end) return (start, today);
			return (start, end);
		}

		private static DateTime On(int year, int month, int day) => new DateTime(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));

		private static bool TryMonthDay(string value, out int month, out int day)
		{
			month = day = 0;
			if (string.IsNullOrWhiteSpace(value) || !DateTime.TryParseExact("2000-" + value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
				return false;
			month = parsed.Month;
			day = parsed.Day;
			return true;
		}

		public static BeachActivityGranularity GranularityFor(DateTime from, DateTime to)
		{
			var days = (to.Date - from.Date).Days + 1;
			return days <= 62 ? BeachActivityGranularity.Day : days <= 210 ? BeachActivityGranularity.Week : BeachActivityGranularity.Month;
		}

		/// <summary>The trend buckets covering the period: days, ISO weeks (Monday start) or calendar months, clipped to the period.</summary>
		public static List<BeachActivityBucket> Buckets(DateTime from, DateTime to, BeachActivityGranularity granularity)
		{
			var buckets = new List<BeachActivityBucket>();
			var cursor = from.Date;
			while (cursor <= to.Date)
			{
				DateTime end;
				switch (granularity)
				{
					case BeachActivityGranularity.Day: end = cursor; break;
					case BeachActivityGranularity.Week: end = cursor.AddDays(6 - ((int)cursor.DayOfWeek + 6) % 7); break;
					default: end = new DateTime(cursor.Year, cursor.Month, 1).AddMonths(1).AddDays(-1); break;
				}
				if (end > to.Date) end = to.Date;
				buckets.Add(new BeachActivityBucket { Start = cursor, End = end });
				cursor = end.AddDays(1);
			}
			return buckets;
		}

		/// <summary>Sums with the distinct days they cover.</summary>
		private sealed class Acc
		{
			public BeachActivityTotals Totals { get; } = new BeachActivityTotals();
			public HashSet<DateTime> Dates { get; } = new HashSet<DateTime>();

			public void Add(DateTime date, BeachActivityTotals log)
			{
				Totals.Add(log);
				Dates.Add(date);
				Totals.Days = Dates.Count;
			}
		}

		public async Task<BeachActivityReport> BuildAsync(int departmentId, string userId, DateTime from, DateTime to, int? stationGroupId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(userId) || !await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.CreateRecord)
				&& !await _authorization.HasPermissionAsync(userId, departmentId, PermissionTypes.ManageRecordReports))
				throw new UnauthorizedAccessException("Running Record reports is not authorized.");

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false) ?? new Department { DepartmentId = departmentId };
			var today = await TodayAsync(departmentId, department);
			from = from.Date;
			to = to.Date;
			if (from.Year < 2000 || to < from || to > today || (to - from).Days + 1 > BeachActivityReport.MaxPeriodDays)
				throw new ArgumentOutOfRangeException(nameof(to), "Choose a period of at most " + BeachActivityReport.MaxPeriodDays + " days that ends today or earlier.");

			var groupNames = ((await _departmentGroups.GetAllGroupsForDepartmentAsync(departmentId)) ?? new List<DepartmentGroup>())
				.Where(g => g != null && g.DepartmentId == departmentId)
				.GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key.ToString(CultureInfo.InvariantCulture), g => g.First().Name, StringComparer.Ordinal);

			var report = await BuildPeriodAsync(departmentId, userId, from, to, stationGroupId, department, groupNames, cancellationToken);

			// G6: the same dates a year earlier (February 29 becomes February 28), read the same way with its own scan budget.
			if (report.Available && (to - from).Days + 1 <= BeachActivityReport.MaxComparisonDays)
			{
				report.PreviousYear = await BuildPeriodAsync(departmentId, userId, from.AddYears(-1), to.AddYears(-1), stationGroupId, department, groupNames, cancellationToken);
				report.YearOverYear = YearOverYearRows(report, report.PreviousYear);
			}
			return report;
		}

		/// <summary>Each beach of either period with its totals and median time to water in both, ordered like the beaches.</summary>
		public static List<BeachActivityYearRow> YearOverYearRows(BeachActivityReport current, BeachActivityReport previous)
		{
			var rows = new Dictionary<string, BeachActivityYearRow>(StringComparer.Ordinal);
			BeachActivityYearRow Row(string key, string name)
			{
				if (!rows.TryGetValue(key ?? string.Empty, out var row))
					rows[key ?? string.Empty] = row = new BeachActivityYearRow { Key = key ?? string.Empty };
				row.Name ??= name;
				return row;
			}
			var listedNow = new HashSet<string>(StringComparer.Ordinal);
			var listedThen = new HashSet<string>(StringComparer.Ordinal);
			foreach (var beach in current?.Beaches ?? new List<BeachActivityBeach>()) { Row(beach.Key, beach.Name).Current = beach.Totals; listedNow.Add(beach.Key ?? string.Empty); }
			foreach (var beach in previous?.Beaches ?? new List<BeachActivityBeach>()) { Row(beach.Key, beach.Name).Previous = beach.Totals; listedThen.Add(beach.Key ?? string.Empty); }
			foreach (var time in current?.TimeToWater.ByBeach ?? new List<BeachActivityTimeGroup>()) Row(time.Key, time.Label).CurrentMedianSeconds = time.Stats.MedianSeconds;
			foreach (var time in previous?.TimeToWater.ByBeach ?? new List<BeachActivityTimeGroup>()) Row(time.Key, time.Label).PreviousMedianSeconds = time.Stats.MedianSeconds;
			// A beach missing from a period that read every log and listed every beach had no logs there (zero). One missing from a period
			// whose list stopped at MaxBeaches, or whose scan stopped at the record limit, may have had logs: its counts there are not known,
			// and the row shows no value or change for that period. A listed beach keeps its (possibly partial) counts.
			static bool Complete(BeachActivityReport period) => period == null || (period.BeachesOmitted == 0 && !period.Truncated);
			foreach (var row in rows.Values)
			{
				row.CurrentKnown = listedNow.Contains(row.Key) || Complete(current);
				row.PreviousKnown = listedThen.Contains(row.Key) || Complete(previous);
			}
			return rows.Values.OrderBy(r => r.Name == null ? 1 : 0).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.Key, StringComparer.Ordinal).ToList();
		}

		/// <summary>One period: the daily logs, the water rescue reports and the time to water. Validation and permission are checked by the caller.</summary>
		private async Task<BeachActivityReport> BuildPeriodAsync(int departmentId, string userId, DateTime from, DateTime to, int? stationGroupId, Department department,
			Dictionary<string, string> groupNames, CancellationToken cancellationToken)
		{
			var granularity = GranularityFor(from, to);
			var report = new BeachActivityReport
			{
				From = from, To = to, StationGroupId = stationGroupId, GeneratedOnUtc = _clock.GetUtcNow().UtcDateTime, Granularity = granularity, Trend = Buckets(from, to, granularity)
			};
			for (var hour = 0; hour < 24; hour++) report.ByHour.Add(new BeachActivityHour { Hour = hour });

			var filterKey = stationGroupId?.ToString(CultureInfo.InvariantCulture);
			if (filterKey != null) report.StationName = groupNames.TryGetValue(filterKey, out var stationName) ? stationName : null;

			if ((await _cutover.GetModuleStateAsync(departmentId))?.FlagEnabled != true)
				return report;
			var dailyDefinitions = await _scanner.DefinitionsAsync(departmentId, RecordTemplateCatalog.LifeguardDailyLogKey);
			if (dailyDefinitions.Count == 0)
				return report;
			report.Available = true;

			var visibleGroups = await _authorization.IsGroupScopedAsync(departmentId) ? await _authorization.GetVisibleGroupIdsAsync(userId, departmentId) : null;
			report.GroupScoped = visibleGroups != null;
			var scan = new RecordValueScanner.Budget();
			var windowFrom = DateTime.SpecifyKind(from, DateTimeKind.Utc).AddDays(-33);
			var windowBefore = DateTime.SpecifyKind(to, DateTimeKind.Utc).AddDays(1 + 368);

			var total = new Acc();
			var beaches = new Dictionary<string, Acc>(StringComparer.Ordinal);
			var beachNames = new Dictionary<string, string>(StringComparer.Ordinal);
			var buckets = report.Trend.Select(b => new Acc()).ToList();
			var weekdays = Enumerable.Range(0, 7).Select(_ => new Acc()).ToArray();
			var flags = new Dictionary<string, (Acc Acc, string Label)>(StringComparer.Ordinal);
			var hazards = new Dictionary<string, (Acc Acc, string Label)>(StringComparer.Ordinal);
			var attendanceByDate = new Dictionary<DateTime, decimal>();
			var attendanceByBeachDay = new Dictionary<(string Beach, DateTime Date), decimal>();
			var heat = new BeachActivityHeatCell[7, 24];

			var omittedBeaches = new HashSet<string>(StringComparer.Ordinal);
			foreach (var definition in dailyDefinitions)
			{
				report.DefinitionNames.Add(definition.Name);
				// Each pinned version is checked once: a later version can drop a field an earlier one had.
				var checkedVersions = new HashSet<int>();
				await _scanner.ScanAsync(departmentId, userId, definition.Key, RecordValueScanner.CountedStates.Concat(RecordValueScanner.DraftStates).ToArray(), visibleGroups,
					windowFrom, windowBefore, scan, (record, values, schema) =>
				{
					var date = RecordValueScanner.CalendarDate(values.Scalar("log_date"), record, department);
					if (date == null || date.Value < from || date.Value > to) return;
					var beachCell = values.Scalar("beach");
					var beachKey = !string.IsNullOrWhiteSpace(beachCell?.ReferenceId) && !beachCell.Withheld ? beachCell.ReferenceId : record.StationGroupId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
					if (filterKey != null && beachKey != filterKey) return;
					if (RecordValueScanner.DraftStates.Contains(record.State)) { report.DraftLogs++; return; }
					report.DailyLogs++;

					if (checkedVersions.Add(record.DefinitionVersion))
					{
						foreach (var key in ReadFields)
							if (schema.FindField(key) == null && !report.MissingFields.Any(m => m.Key == definition.Name && m.Value == key))
								report.MissingFields.Add(new KeyValuePair<string, string>(definition.Name, key));
					}

					var day = date.Value;
					var log = LogTotals(values);
					total.Add(day, log);

					if (!beaches.TryGetValue(beachKey, out var beach))
					{
						if (beaches.Count < MaxBeaches)
						{
							beaches[beachKey] = beach = new Acc();
							beachNames[beachKey] = groupNames.TryGetValue(beachKey, out var groupName) ? groupName
								: !string.IsNullOrWhiteSpace(beachCell?.Display) && !beachCell.Withheld ? beachCell.Display : null;
						}
						else
							omittedBeaches.Add(beachKey);
					}
					beach?.Add(day, log);

					var bucketIndex = report.Trend.FindIndex(b => b.Start <= day && day <= b.End);
					if (bucketIndex >= 0) buckets[bucketIndex].Add(day, log);
					weekdays[((int)day.DayOfWeek + 6) % 7].Add(day, log);

					var flag = values.Scalar("flag");
					var flagKey = flag == null || flag.Withheld ? string.Empty : flag.Value ?? string.Empty;
					if (!flags.TryGetValue(flagKey, out var flagAcc))
						flags[flagKey] = flagAcc = (new Acc(), flagKey.Length == 0 ? null : flag.Display ?? RecordValueScanner.OptionLabel(schema, "flag", flagKey));
					flagAcc.Acc.Add(day, log);

					var hazardCell = values.Scalar("hazards");
					if (hazardCell != null && !hazardCell.Withheld)
						foreach (var hazardKey in (hazardCell.Values ?? new List<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal))
						{
							if (!hazards.TryGetValue(hazardKey, out var hazardAcc))
								hazards[hazardKey] = hazardAcc = (new Acc(), RecordValueScanner.OptionLabel(schema, "hazards", hazardKey));
							hazardAcc.Acc.Add(day, log);
						}

					if (log.Attendance > 0)
					{
						attendanceByDate[day] = (attendanceByDate.TryGetValue(day, out var dayTotal) ? dayTotal : 0m) + log.Attendance;
						attendanceByBeachDay[(beachKey, day)] = (attendanceByBeachDay.TryGetValue((beachKey, day), out var beachDay) ? beachDay : 0m) + log.Attendance;
					}

					foreach (var row in values.Section("attendance")?.Rows ?? new List<RecordValueRow>())
					{
						var at = RecordValueScanner.LocalTime(row.Cell("counted_at"), department);
						var onBeach = RecordValueScanner.Number(row.Cell("on_beach"));
						var inWater = RecordValueScanner.Number(row.Cell("in_water"));
						if (at == null || (onBeach == null && inWater == null)) continue;
						// A count belongs to the day its log records: one taken on another date would put that date's hour and weekday
						// (possibly outside the period) into the hourly figures and the heat map.
						if (at.Value.Date != day) continue;
						var hour = report.ByHour[at.Value.Hour];
						hour.Counts++;
						hour.OnBeach += onBeach ?? 0m;
						hour.InWater += inWater ?? 0m;
						var weekday = ((int)at.Value.DayOfWeek + 6) % 7;
						var cell = heat[weekday, at.Value.Hour] ??= new BeachActivityHeatCell { Weekday = weekday, Hour = at.Value.Hour };
						cell.Counts++;
						cell.People += (onBeach ?? 0m) + (inWater ?? 0m);
					}
				}, cancellationToken);
			}

			var callLinks = await RescueReportsAsync(departmentId, userId, from, to, filterKey, visibleGroups, department, groupNames, report, windowFrom, windowBefore, scan, cancellationToken);
			await TimeToWaterAsync(departmentId, userId, callLinks, report.TimeToWater, cancellationToken);

			// A filter on a station that is not a group of the department (a removed one, say) keeps an explicit label: the name the
			// records carry, else its id. Only a report without a filter covers all beaches.
			if (filterKey != null && report.StationName == null)
				report.StationName = beachNames.TryGetValue(filterKey, out var seenName) && seenName != null ? seenName : "#" + filterKey;
			report.BeachesOmitted = omittedBeaches.Count;
			report.Totals = total.Totals;
			report.Beaches = beaches.Select(b => new BeachActivityBeach
			{
				Key = b.Key, Name = beachNames.TryGetValue(b.Key, out var name) ? name : null, Totals = b.Value.Totals,
				Peak = attendanceByBeachDay.Where(d => d.Key.Beach == b.Key).OrderByDescending(d => d.Value).ThenBy(d => d.Key.Date)
					.Select(d => new BeachActivityPeak { Date = d.Key.Date, Attendance = d.Value }).FirstOrDefault()
			}).OrderBy(b => b.Name == null ? 1 : 0).ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			for (var i = 0; i < report.Trend.Count; i++) report.Trend[i].Totals = buckets[i].Totals;
			report.ByWeekday = Enumerable.Range(0, 7).Select(i => new BeachActivityWeekday { Day = (DayOfWeek)((i + 1) % 7), Totals = weekdays[i].Totals }).ToList();
			report.ByFlag = flags.Select(f => new BeachActivityCondition { Key = f.Key, Label = f.Value.Label, Totals = f.Value.Acc.Totals })
				.OrderBy(c => c.Key.Length == 0 ? 1 : 0).ThenByDescending(c => c.Totals.Logs).ThenBy(c => c.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
			report.ByHazard = hazards.Select(h => new BeachActivityCondition { Key = h.Key, Label = h.Value.Label, Totals = h.Value.Acc.Totals })
				.OrderByDescending(c => c.Totals.Logs).ThenBy(c => c.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
			for (var weekday = 0; weekday < 7; weekday++)
				for (var hour = 0; hour < 24; hour++)
					if (heat[weekday, hour] != null) report.AttendanceHeat.Add(heat[weekday, hour]);

			if (attendanceByDate.Count > 0)
			{
				var peak = attendanceByDate.OrderByDescending(d => d.Value).ThenBy(d => d.Key).First();
				report.PeakDay = new BeachActivityPeak { Date = peak.Key, Attendance = peak.Value };
				var beachPeak = attendanceByBeachDay.OrderByDescending(d => d.Value).ThenBy(d => d.Key.Date).First();
				report.PeakBeachDay = new BeachActivityPeak
				{
					Date = beachPeak.Key.Date, Attendance = beachPeak.Value, BeachName = beachNames.TryGetValue(beachPeak.Key.Beach, out var peakName) ? peakName : null
				};
			}
			report.PeakHour = report.ByHour.Where(h => h.Counts > 0).OrderByDescending(h => h.AveragePeople).ThenBy(h => h.Hour).FirstOrDefault();
			report.Truncated = scan.Truncated;
			return report;
		}

		private static BeachActivityTotals LogTotals(RecordValueSet values)
		{
			decimal Count(string key) => RecordValueScanner.Number(values.Scalar(key)) ?? 0m;
			return new BeachActivityTotals
			{
				Logs = 1,
				Attendance = Count("beach_attendance"),
				Rescues = RescueFields.Sum(Count),
				PreventiveActions = Count("preventive_actions"),
				MedicalAids = Count("medical_aids_minor") + Count("medical_aids_major"),
				Drownings = Count("drownings_unguarded") + Count("drownings_guarded"),
				DrowningsGuarded = Count("drownings_guarded"),
				DrowningsUnguarded = Count("drownings_unguarded"),
				LostFoundPersons = Count("lost_found_persons"),
				EnforcementActions = Count("enforcement_actions")
			};
		}

		/// <summary>A finalized water rescue report linked to a call: what the time to water is credited to.</summary>
		private sealed class RescueCallLink
		{
			public int CallId { get; set; }
			public DateTime? OccurredAt { get; set; }
			public string BeachKey { get; set; }
			public string BeachName { get; set; }
			public string RecognizedKey { get; set; }
			public string RecognizedLabel { get; set; }
		}

		/// <returns>The counted reports that are linked to a call.</returns>
		private async Task<List<RescueCallLink>> RescueReportsAsync(int departmentId, string userId, DateTime from, DateTime to, string filterKey, IList<int> visibleGroups, Department department,
			Dictionary<string, string> groupNames, BeachActivityReport report, DateTime windowFrom, DateTime windowBefore, RecordValueScanner.Budget scan, CancellationToken cancellationToken)
		{
			var links = new List<RescueCallLink>();
			var definitions = await _scanner.DefinitionsAsync(departmentId, UslaStatisticsService.WaterRescueTemplateKey);
			if (definitions.Count == 0) return links;

			var breakdowns = new (string Field, List<BeachActivityCount> Target, Dictionary<string, BeachActivityCount> Rows)[]
			{
				("cause", report.RescueCauses, new Dictionary<string, BeachActivityCount>(StringComparer.Ordinal)),
				("victim_activity", report.RescueActivities, new Dictionary<string, BeachActivityCount>(StringComparer.Ordinal)),
				("flag", report.RescueFlags, new Dictionary<string, BeachActivityCount>(StringComparer.Ordinal)),
				("attendance_level", report.RescueAttendanceLevels, new Dictionary<string, BeachActivityCount>(StringComparer.Ordinal)),
				("recognized_by", report.RescueRecognizedBy, new Dictionary<string, BeachActivityCount>(StringComparer.Ordinal)),
				("rescue_method", report.RescueMethods, new Dictionary<string, BeachActivityCount>(StringComparer.Ordinal))
			};

			foreach (var definition in definitions)
				await _scanner.ScanAsync(departmentId, userId, definition.Key, RecordValueScanner.CountedStates, visibleGroups, windowFrom, windowBefore, scan, (record, values, schema) =>
				{
					var at = RecordValueScanner.LocalTime(values.Scalar("occurred_at"), department);
					var day = at?.Date ?? RecordValueScanner.CalendarDate(null, record, department);
					if (day == null || day.Value < from || day.Value > to) return;
					var beachCell = values.Scalar("beach");
					var beachKey = !string.IsNullOrWhiteSpace(beachCell?.ReferenceId) && !beachCell.Withheld ? beachCell.ReferenceId : record.StationGroupId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
					if (filterKey != null && beachKey != filterKey) return;

					// USLA counts persons rescued: the victims count, else the victim rows, else one.
					var persons = RecordValueScanner.Number(values.Scalar("victims"));
					if (!persons.HasValue || persons <= 0) persons = values.Section("victims_detail")?.Rows.Count ?? 0;
					if (persons <= 0) persons = 1m;
					report.RescueReports++;
					report.PersonsRescued += persons.Value;
					if (at.HasValue) report.ByHour[at.Value.Hour].Rescues++;

					foreach (var (field, _, rows) in breakdowns)
					{
						var cell = values.Scalar(field);
						var key = cell == null || cell.Withheld ? string.Empty : cell.Value ?? string.Empty;
						if (!rows.TryGetValue(key, out var row))
							rows[key] = row = new BeachActivityCount { Key = key, Label = key.Length == 0 ? null : cell.Display ?? RecordValueScanner.OptionLabel(schema, field, key) };
						row.Reports++;
						row.Persons += persons.Value;
					}

					if (record.CallId is int callId && callId > 0)
					{
						report.TimeToWater.ReportsWithCall++;
						var recognized = values.Scalar("recognized_by");
						var recognizedKey = recognized == null || recognized.Withheld ? string.Empty : recognized.Value ?? string.Empty;
						links.Add(new RescueCallLink
						{
							CallId = callId, OccurredAt = at, BeachKey = beachKey,
							BeachName = groupNames.TryGetValue(beachKey, out var groupName) ? groupName : !string.IsNullOrWhiteSpace(beachCell?.Display) && !beachCell.Withheld ? beachCell.Display : null,
							RecognizedKey = recognizedKey,
							RecognizedLabel = recognizedKey.Length == 0 ? null : recognized.Display ?? RecordValueScanner.OptionLabel(schema, "recognized_by", recognizedKey)
						});
					}
					else
						report.TimeToWater.ReportsWithoutCall++;
				}, cancellationToken);

			foreach (var (_, target, rows) in breakdowns)
			{
				foreach (var row in rows.Values)
					row.Percent = report.RescueReports > 0 ? Math.Round(row.Reports * 100m / report.RescueReports, 1) : 0m;
				target.AddRange(rows.Values.OrderBy(r => r.Key.Length == 0 ? 1 : 0).ThenByDescending(r => r.Reports).ThenBy(r => r.Label, StringComparer.CurrentCultureIgnoreCase));
			}
			return links;
		}

		/// <summary>
		/// G6: time from call to water, once per call (credited to its earliest report). The clock starts at the call's dispatch, or when it was
		/// logged if that is later (a scheduled call), as on the call maps; it stops at the first status on the call with the On Scene base type,
		/// from a dispatched unit (its first On Scene, as in the unit times report) or a person (their status, through the department's custom
		/// statuses). Statuses come from the call's record, linked and inferred, read in chunks for many calls at once. A call the runner
		/// cannot read (the check linking a call to evidence uses) is left out, so a report never shows the timing of a call outside their reach.
		/// </summary>
		private async Task TimeToWaterAsync(int departmentId, string userId, List<RescueCallLink> links, BeachActivityTimeToWater result, CancellationToken cancellationToken)
		{
			if (links.Count == 0) return;
			var firstByCall = links.GroupBy(l => l.CallId).Select(g => g.OrderBy(l => l.OccurredAt ?? DateTime.MaxValue).First())
				.OrderBy(l => l.OccurredAt ?? DateTime.MaxValue).ThenBy(l => l.CallId).ToList();
			result.Calls = firstByCall.Count;
			var toRead = firstByCall.Take(BeachActivityTimeToWater.MaxCalls).ToList();
			result.CallsNotRead = firstByCall.Count - toRead.Count;

			var calls = new List<Call>();
			foreach (var link in toRead)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var call = await _calls.GetCallByIdAsync(link.CallId);
				if (call == null || call.DepartmentId != departmentId || call.IsDeleted || !await _authorization.CanReadSourceCallAsync(userId, departmentId, call))
				{
					result.CallsNotRead++;
					continue;
				}
				calls.Add(call);
			}
			if (calls.Count == 0) return;

			var customStates = await _customStates.GetAllCustomStatesForDepartmentAsync(departmentId) ?? new List<CustomState>();
			var unitBaseTypes = CallStatusLinkage.BuildUnitBaseTypeMap(customStates);
			var personnelBaseTypes = CallStatusLinkage.BuildBaseTypeMap(customStates, CustomStateTypes.Personnel);

			var dispatchesByCall = new Dictionary<int, List<CallDispatchUnit>>();
			var statesByCall = new Dictionary<int, List<UnitState>>();
			var logsByCall = new Dictionary<int, List<ActionLog>>();
			static void Merge<T>(Dictionary<int, List<T>> target, Dictionary<int, List<T>> part)
			{
				foreach (var pair in part ?? new Dictionary<int, List<T>>()) target[pair.Key] = pair.Value ?? new List<T>();
			}
			foreach (var chunk in MapVisualizationService.Chunk(calls))
			{
				cancellationToken.ThrowIfCancellationRequested();
				Merge(dispatchesByCall, await _attribution.GetUnitDispatchesForCallsAsync(departmentId, chunk));
				Merge(statesByCall, await _attribution.GetUnitStatesForCallsAsync(departmentId, chunk));
				Merge(logsByCall, await _attribution.GetActionLogsForCallsAsync(departmentId, chunk));
			}

			var linkByCall = toRead.ToDictionary(l => l.CallId);
			var all = new List<int>();
			var byBeach = new Dictionary<string, (string Label, List<int> Seconds)>(StringComparer.Ordinal);
			var byRecognized = new Dictionary<string, (string Label, List<int> Seconds)>(StringComparer.Ordinal);
			foreach (var call in calls)
			{
				var clockStart = call.DispatchOn.HasValue && call.DispatchOn.Value > call.LoggedOn ? call.DispatchOn.Value : call.LoggedOn;
				var unitTimes = CallUnitTimesCalculator.Compute(dispatchesByCall.TryGetValue(call.CallId, out var dispatches) ? dispatches : new List<CallDispatchUnit>(),
					statesByCall.TryGetValue(call.CallId, out var states) ? states : new List<UnitState>(), unitBaseTypes);
				var people = (logsByCall.TryGetValue(call.CallId, out var logs) ? logs : new List<ActionLog>())
					.Where(l => l != null && PersonnelBaseType(l.ActionTypeId, personnelBaseTypes) == ActionBaseTypes.OnScene).Select(l => l.Timestamp);
				var inWater = unitTimes.Where(r => r.OnSceneOn.HasValue).Select(r => r.OnSceneOn.Value).Concat(people).ToList();
				if (inWater.Count == 0) { result.NoInWaterStatus++; continue; }

				var seconds = (inWater.Min() - clockStart).TotalSeconds;
				if (seconds < 0) { result.InWaterBeforeCall++; continue; }
				if (seconds > BeachActivityTimeToWater.MaxSeconds) { result.OverLimit++; continue; }

				var whole = (int)Math.Floor(seconds);
				var link = linkByCall[call.CallId];
				all.Add(whole);
				void Add(Dictionary<string, (string Label, List<int> Seconds)> groups, string key, string label)
				{
					if (!groups.TryGetValue(key ?? string.Empty, out var group))
						groups[key ?? string.Empty] = group = (label, new List<int>());
					group.Seconds.Add(whole);
				}
				Add(byBeach, link.BeachKey, link.BeachName);
				Add(byRecognized, link.RecognizedKey, link.RecognizedLabel);
			}

			result.Overall = BeachActivityTimeStats.Of(all);
			result.ByBeach = byBeach.Select(g => new BeachActivityTimeGroup { Key = g.Key, Label = g.Value.Label, Stats = BeachActivityTimeStats.Of(g.Value.Seconds) })
				.OrderBy(g => g.Label == null ? 1 : 0).ThenBy(g => g.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
			result.ByRecognized = byRecognized.Select(g => new BeachActivityTimeGroup { Key = g.Key, Label = g.Value.Label, Stats = BeachActivityTimeStats.Of(g.Value.Seconds) })
				.OrderBy(g => g.Key.Length == 0 ? 1 : 0).ThenByDescending(g => g.Stats.Count).ThenBy(g => g.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		private static ActionBaseTypes PersonnelBaseType(int actionTypeId, IReadOnlyDictionary<int, int> customBaseTypes) =>
			customBaseTypes != null && customBaseTypes.TryGetValue(actionTypeId, out var baseType) ? (ActionBaseTypes)baseType : BuiltInStatusBaseTypes.ForPersonnelStatus(actionTypeId);

		#region Text

		/// <summary>The notes shown above the report, localized.</summary>
		public static IEnumerable<string> Warnings(BeachActivityReport report, CultureInfo culture)
		{
			if (report.DraftLogs > 0)
				yield return string.Format(culture, Localized("UslaDraftsExcluded", "{0} daily logs dated in this period are not finalized and are not counted.", culture), report.DraftLogs.ToString("N0", culture));
			if (report.GroupScoped)
				yield return Localized("UslaGroupScoped", "You see only the stations your role covers, so these totals may be incomplete.", culture);
			if (report.Truncated)
				yield return string.Format(culture, Localized("UslaTruncated", "The report stopped after {0} records; some records are not counted.", culture), RecordValueScanner.MaxRecordsScanned.ToString("N0", culture));
			if (report.BeachesOmitted > 0)
				yield return string.Format(culture, Localized("BeachBeachesOmitted", "{0} more beaches are in the totals but not in the list by beach, which shows the first {1}.", culture),
					report.BeachesOmitted.ToString("N0", culture), BeachActivityReport.MaxBeaches.ToString("N0", culture));
			// The year-earlier figures are read the same way, with their own budget: their gaps are the comparison's gaps.
			if (report.PreviousYear?.Truncated == true)
				yield return string.Format(culture, Localized("BeachPreviousTruncated", "The same dates a year earlier stopped after {0} records, so the year-earlier figures are incomplete and no change is shown.", culture),
					RecordValueScanner.MaxRecordsScanned.ToString("N0", culture));
			var missingFields = report.MissingFields.Concat(report.PreviousYear?.MissingFields ?? new List<KeyValuePair<string, string>>()).Distinct().ToList();
			foreach (var missing in missingFields)
				yield return string.Format(culture, Localized("BeachMissingField", "The definition {0} has no field {1}, so this report reads nothing from it.", culture), missing.Key, missing.Value);
		}

		/// <summary>
		/// Whether the changes against a year earlier can be shown: there is a comparison and neither period stopped at the record limit
		/// (partial totals on either side would make a change look larger or smaller than it was). The values themselves are still shown.
		/// </summary>
		public static bool ChangesComparable(BeachActivityReport report) => report?.PreviousYear != null && !report.Truncated && !report.PreviousYear.Truncated;

		/// <summary>
		/// A beach's count in one period of the comparison (<paramref name="current"/>, else a year earlier), or null when the beach is not in
		/// that period's list and the list may be incomplete (it stopped at <see cref="BeachActivityReport.MaxBeaches"/>, or the period's scan
		/// stopped at the record limit): not known, never zero. A null side shows "—" and no change (<see cref="Change"/>).
		/// </summary>
		public static decimal? YearValue(BeachActivityYearRow row, bool current, Func<BeachActivityTotals, decimal?> value)
		{
			if (row == null || !(current ? row.CurrentKnown : row.PreviousKnown)) return null;
			var totals = current ? row.Current : row.Previous;
			return totals == null ? null : value(totals);
		}

		public static string Amount(decimal value, CultureInfo culture) => value.ToString(value == decimal.Truncate(value) ? "N0" : "N1", culture);

		public static string Rate(decimal? value, CultureInfo culture) => value.HasValue ? value.Value.ToString(value.Value >= 100m ? "N0" : "N1", culture) : "—";

		public static string BucketLabel(BeachActivityBucket bucket, BeachActivityGranularity granularity, CultureInfo culture) => granularity switch
		{
			BeachActivityGranularity.Day => bucket.Start.ToString("d", culture),
			BeachActivityGranularity.Month => bucket.Start.ToString("Y", culture),
			_ => bucket.Start.ToString("d", culture) + " – " + bucket.End.ToString("d", culture)
		};

		public static string HourLabel(int hour, CultureInfo culture) =>
			new DateTime(2000, 1, 1, hour, 0, 0).ToString(culture.DateTimeFormat.ShortTimePattern.Contains("H") ? "HH:mm" : "h tt", culture);

		public static string TrendTitle(BeachActivityGranularity granularity, CultureInfo culture) => granularity switch
		{
			BeachActivityGranularity.Day => Localized("BeachTrendDay", "By day", culture),
			BeachActivityGranularity.Week => Localized("BeachTrendWeek", "By week", culture),
			_ => Localized("BeachTrendMonth", "By month", culture)
		};

		/// <summary>The breakdowns of the water rescue reports with their localized titles, in page order.</summary>
		public static IEnumerable<(string Title, List<BeachActivityCount> Rows)> RescueBreakdowns(BeachActivityReport report, CultureInfo culture)
		{
			yield return (Localized("BeachRescueCause", "Cause", culture), report.RescueCauses);
			yield return (Localized("BeachRescueActivity", "Activity before rescue", culture), report.RescueActivities);
			yield return (Localized("BeachRescueFlag", "Flag flown", culture), report.RescueFlags);
			yield return (Localized("BeachRescueAttendance", "Attendance at the time", culture), report.RescueAttendanceLevels);
			yield return (Localized("BeachRescueRecognized", "How recognized", culture), report.RescueRecognizedBy);
			yield return (Localized("BeachRescueMethod", "Rescue method", culture), report.RescueMethods);
		}

		public string ToCsv(BeachActivityReport report, CultureInfo culture)
		{
			culture ??= CultureInfo.InvariantCulture;
			string L(string key, string fallback) => Localized(key, fallback, culture);
			string Cell(string value) => RecordsExportRenderer.Cell(value, ",");
			string Plain(decimal? value) => value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty;
			string Day(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
			var sb = new StringBuilder();
			sb.Append((char)0xFEFF);
			void Line(params string[] cells) => sb.AppendLine(string.Join(",", cells.Select(Cell)));
			void Section(string title) { sb.AppendLine(); Line(title); }
			string[] TotalsHeader() => new[] { L("BeachLogs", "Logs"), L("BeachDays", "Days"), L("BeachAttendance", "Attendance"), L("BeachRescues", "Rescues"),
				L("BeachPreventiveActions", "Preventive actions"), L("BeachMedicalAids", "Medical aids"), L("BeachDrownings", "Drownings"),
				L("BeachRescuesPer100k", "Rescues per 100,000"), L("BeachPreventivePer100k", "Preventive actions per 100,000") };
			string[] TotalsCells(BeachActivityTotals t) => new[] { t.Logs.ToString(CultureInfo.InvariantCulture), t.Days.ToString(CultureInfo.InvariantCulture), Plain(t.Attendance), Plain(t.Rescues),
				Plain(t.PreventiveActions), Plain(t.MedicalAids), Plain(t.Drownings), Plain(Round(t.RescuesPer100k)), Plain(Round(t.PreventiveActionsPer100k)) };

			Line(L("BeachTitle", "Beach attendance and activity"), Day(report.From), Day(report.To), report.StationName ?? L("BeachAllBeaches", "All beaches"));
			// The same notes the page and the PDF show above the figures (drafts left out, group scope, the record limit, missing fields),
			// so partial totals are never read as complete ones.
			var notes = Warnings(report, culture).ToList();
			if (notes.Count > 0)
			{
				Section(L("BeachCsvNotes", "Notes"));
				foreach (var note in notes) Line(note);
			}
			Section(L("BeachSummary", "Summary"));
			Line(L("BeachMeasure", "Measure"), L("BeachValue", "Value"));
			var t0 = report.Totals;
			Line(L("BeachLogs", "Logs"), t0.Logs.ToString(CultureInfo.InvariantCulture));
			Line(L("BeachDays", "Days"), t0.Days.ToString(CultureInfo.InvariantCulture));
			Line(L("BeachAttendance", "Attendance"), Plain(t0.Attendance));
			Line(L("BeachAveragePerDay", "Average attendance per day"), Plain(Round(t0.AveragePerDay)));
			Line(L("BeachPeakDay", "Busiest day"), report.PeakDay == null ? string.Empty : Day(report.PeakDay.Date) + " (" + Plain(report.PeakDay.Attendance) + ")");
			Line(L("BeachPeakHour", "Busiest hour"), report.PeakHour == null ? string.Empty : report.PeakHour.Hour.ToString("00", CultureInfo.InvariantCulture) + ":00 (" + Plain(Round(report.PeakHour.AveragePeople)) + ")");
			Line(L("BeachRescues", "Rescues"), Plain(t0.Rescues));
			Line(L("BeachPreventiveActions", "Preventive actions"), Plain(t0.PreventiveActions));
			Line(L("BeachMedicalAids", "Medical aids"), Plain(t0.MedicalAids));
			Line(L("BeachDrownings", "Drownings"), Plain(t0.Drownings));
			Line(L("BeachDrowningsGuarded", "Drownings, guarded"), Plain(t0.DrowningsGuarded));
			Line(L("BeachDrowningsUnguarded", "Drownings, unguarded"), Plain(t0.DrowningsUnguarded));
			Line(L("BeachLostFound", "Lost and found persons"), Plain(t0.LostFoundPersons));
			Line(L("BeachEnforcement", "Enforcement actions"), Plain(t0.EnforcementActions));
			Line(L("BeachRescuesPer100k", "Rescues per 100,000"), Plain(Round(t0.RescuesPer100k)));
			Line(L("BeachPreventivePer100k", "Preventive actions per 100,000"), Plain(Round(t0.PreventiveActionsPer100k)));
			Line(L("BeachMedicalPer100k", "Medical aids per 100,000"), Plain(Round(t0.MedicalAidsPer100k)));
			Line(L("BeachPreventivePerRescue", "Preventive actions per rescue"), Plain(Round(t0.PreventiveActionsPerRescue)));
			Line(L("BeachRescueReports", "Water rescue reports"), report.RescueReports.ToString(CultureInfo.InvariantCulture));
			Line(L("BeachPersonsRescued", "Persons rescued (reports)"), Plain(report.PersonsRescued));

			var times = report.TimeToWater ?? new BeachActivityTimeToWater();
			string Seconds(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
			Section(L("BeachTimeToWater", "Time from call to water"));
			Line(L("BeachMeasure", "Measure"), L("BeachValue", "Value"));
			Line(L("BeachTimeCalls", "Calls timed"), times.Overall.Count.ToString(CultureInfo.InvariantCulture));
			Line(L("BeachTimeMedianSeconds", "Median time to water (seconds)"), Seconds(times.Overall.MedianSeconds));
			Line(L("BeachTime90Seconds", "Time to water, 90th percentile (seconds)"), Seconds(times.Overall.Percentile90Seconds));
			foreach (var (label, count) in NotTimed(times, culture)) Line(label, count.ToString(CultureInfo.InvariantCulture));
			foreach (var (title, groups) in new[] { (L("BeachByBeach", "By beach"), times.ByBeach), (L("BeachRescueRecognized", "How recognized"), times.ByRecognized) })
			{
				if (groups.Count == 0) continue;
				Line(title, L("BeachTimeCalls", "Calls timed"), L("BeachTimeMedianSeconds", "Median time to water (seconds)"), L("BeachTime90Seconds", "Time to water, 90th percentile (seconds)"));
				foreach (var group in groups)
					Line(group.Label ?? (ReferenceEquals(groups, times.ByBeach) ? L("UslaNoBeach", "(no beach)") : L("BeachNotRecorded", "Not recorded")),
						group.Stats.Count.ToString(CultureInfo.InvariantCulture), Seconds(group.Stats.MedianSeconds), Seconds(group.Stats.Percentile90Seconds));
			}

			if (report.PreviousYear != null)
			{
				Section(L("BeachYearOverYear", "Compared with a year earlier"));
				// Values only: a signed change would be neutralized as text ("'-10"), and a spreadsheet computes it from the two columns.
				Line(L("BeachMeasure", "Measure"), Day(report.From) + " – " + Day(report.To), Day(report.PreviousYear.From) + " – " + Day(report.PreviousYear.To));
				foreach (var measure in YearSummary(report, culture))
					Line(measure.Kind == BeachActivityMeasureKind.Seconds ? measure.Label + " (" + L("BeachSeconds", "seconds") + ")" : measure.Label,
						measure.Kind == BeachActivityMeasureKind.Seconds ? Seconds((int?)measure.Current) : Plain(Round(measure.Current)),
						measure.Kind == BeachActivityMeasureKind.Seconds ? Seconds((int?)measure.Previous) : Plain(Round(measure.Previous)));
				if (report.YearOverYear.Count > 0)
				{
					Line(L("UslaBeach", "Beach / station"), L("BeachAttendance", "Attendance"), L("BeachYearEarlier", "A year earlier"), L("BeachRescues", "Rescues"), L("BeachYearEarlier", "A year earlier"),
						L("BeachPreventiveActions", "Preventive actions"), L("BeachYearEarlier", "A year earlier"), L("BeachRescuesPer100k", "Rescues per 100,000"), L("BeachYearEarlier", "A year earlier"),
						L("BeachTimeMedianSeconds", "Median time to water (seconds)"), L("BeachYearEarlier", "A year earlier"));
					// A count not known for a period (the beach past that period's list) is blank, not 0.
					foreach (var row in report.YearOverYear)
						Line(row.Name ?? L("UslaNoBeach", "(no beach)"), Plain(YearValue(row, true, b => b.Attendance)), Plain(YearValue(row, false, b => b.Attendance)),
							Plain(YearValue(row, true, b => b.Rescues)), Plain(YearValue(row, false, b => b.Rescues)),
							Plain(YearValue(row, true, b => b.PreventiveActions)), Plain(YearValue(row, false, b => b.PreventiveActions)),
							Plain(Round(YearValue(row, true, b => b.RescuesPer100k))), Plain(Round(YearValue(row, false, b => b.RescuesPer100k))),
							Seconds(row.CurrentMedianSeconds), Seconds(row.PreviousMedianSeconds));
				}
			}

			if (report.Beaches.Count > 0)
			{
				Section(L("BeachByBeach", "By beach"));
				Line(new[] { L("UslaBeach", "Beach / station") }.Concat(TotalsHeader()).Concat(new[] { L("BeachAveragePerDay", "Average attendance per day"), L("BeachPeakDay", "Busiest day"), L("BeachPeakAttendance", "Busiest day attendance") }).ToArray());
				foreach (var beach in report.Beaches)
					Line(new[] { beach.Name ?? L("UslaNoBeach", "(no beach)") }.Concat(TotalsCells(beach.Totals))
						.Concat(new[] { Plain(Round(beach.Totals.AveragePerDay)), Day(beach.Peak?.Date), Plain(beach.Peak?.Attendance) }).ToArray());
			}

			Section(TrendTitle(report.Granularity, culture));
			Line(new[] { L("BeachPeriodStart", "Period start"), L("BeachPeriodEnd", "Period end") }.Concat(TotalsHeader()).ToArray());
			foreach (var bucket in report.Trend)
				Line(new[] { Day(bucket.Start), Day(bucket.End) }.Concat(TotalsCells(bucket.Totals)).ToArray());

			Section(L("BeachByWeekday", "By day of the week"));
			Line(new[] { L("BeachWeekday", "Day of the week") }.Concat(TotalsHeader()).Concat(new[] { L("BeachAveragePerDay", "Average attendance per day") }).ToArray());
			foreach (var weekday in report.ByWeekday)
				Line(new[] { culture.DateTimeFormat.GetDayName(weekday.Day) }.Concat(TotalsCells(weekday.Totals)).Concat(new[] { Plain(Round(weekday.Totals.AveragePerDay)) }).ToArray());

			Section(L("BeachByHour", "By hour of day"));
			Line(L("BeachHour", "Hour"), L("BeachCounts", "Attendance counts"), L("BeachAvgOnBeach", "Average on the beach"), L("BeachAvgInWater", "Average in the water"), L("BeachRescueReports", "Water rescue reports"));
			foreach (var hour in report.ByHour)
				Line(hour.Hour.ToString("00", CultureInfo.InvariantCulture) + ":00", hour.Counts.ToString(CultureInfo.InvariantCulture), Plain(Round(hour.AverageOnBeach)), Plain(Round(hour.AverageInWater)),
					hour.Rescues.ToString(CultureInfo.InvariantCulture));

			if (report.ByFlag.Count > 0)
			{
				Section(L("BeachByFlag", "By flag flown"));
				Line(new[] { L("BeachFlag", "Flag") }.Concat(TotalsHeader()).ToArray());
				foreach (var flag in report.ByFlag)
					Line(new[] { flag.Label ?? L("BeachNotRecorded", "Not recorded") }.Concat(TotalsCells(flag.Totals)).ToArray());
			}
			if (report.ByHazard.Count > 0)
			{
				Section(L("BeachByHazard", "By hazard noted"));
				Line(new[] { L("BeachHazard", "Hazard") }.Concat(TotalsHeader()).ToArray());
				foreach (var hazard in report.ByHazard)
					Line(new[] { hazard.Label }.Concat(TotalsCells(hazard.Totals)).ToArray());
			}
			if (report.RescueReports > 0)
			{
				Section(L("BeachRescueBreakdown", "Water rescue reports"));
				Line(L("BeachBreakdown", "Breakdown"), L("BeachValue", "Value"), L("BeachReports", "Reports"), L("BeachPersons", "Persons"), L("BeachShare", "Share (%)"));
				foreach (var (title, rows) in RescueBreakdowns(report, culture))
					foreach (var row in rows)
						Line(title, row.Label ?? L("BeachNotRecorded", "Not recorded"), row.Reports.ToString(CultureInfo.InvariantCulture), Plain(row.Persons), Plain(row.Percent));
			}
			return sb.ToString();
		}

		private static decimal? Round(decimal? value) => value.HasValue ? Math.Round(value.Value, 2) : null;

		/// <summary>A time in seconds as m:ss, or h:mm:ss from an hour; "—" without one.</summary>
		public static string Duration(int? seconds, CultureInfo culture)
		{
			if (!seconds.HasValue) return "—";
			var time = TimeSpan.FromSeconds(Math.Abs(seconds.Value));
			var text = time.TotalHours >= 1
				? ((int)time.TotalHours).ToString(culture) + ":" + time.Minutes.ToString("00", CultureInfo.InvariantCulture) + ":" + time.Seconds.ToString("00", CultureInfo.InvariantCulture)
				: time.Minutes.ToString(culture) + ":" + time.Seconds.ToString("00", CultureInfo.InvariantCulture);
			return seconds.Value < 0 ? "-" + text : text;
		}

		/// <summary>
		/// The change from <paramref name="previous"/> to <paramref name="current"/>: in percent for counts and rates ("+12.5 %"), as a signed
		/// time for times ("-0:25", faster). "—" when there is nothing to compare, "new" when only the current period has a count.
		/// </summary>
		public static string Change(decimal? current, decimal? previous, BeachActivityMeasureKind kind, CultureInfo culture)
		{
			if (kind == BeachActivityMeasureKind.Seconds)
			{
				if (!current.HasValue || !previous.HasValue) return "—";
				var difference = (int)(current.Value - previous.Value);
				return difference > 0 ? "+" + Duration(difference, culture) : Duration(difference, culture);
			}
			if (!current.HasValue || !previous.HasValue) return "—";
			if (previous.Value == 0m) return current.Value == 0m ? "—" : Localized("BeachChangeNew", "new", culture);
			var percent = Math.Round((current.Value - previous.Value) * 100m / previous.Value, 1);
			return (percent > 0 ? "+" : string.Empty) + percent.ToString("N1", culture) + " %";
		}

		/// <summary>A measure's value as the page shows it.</summary>
		public static string Format(decimal? value, BeachActivityMeasureKind kind, CultureInfo culture) => kind switch
		{
			BeachActivityMeasureKind.Seconds => Duration(value.HasValue ? (int)value.Value : null, culture),
			BeachActivityMeasureKind.Rate => Rate(value, culture),
			_ => value.HasValue ? Amount(value.Value, culture) : "—"
		};

		/// <summary>The year-over-year summary rows, localized, in page order; empty without a comparison.</summary>
		public static IEnumerable<BeachActivityMeasure> YearSummary(BeachActivityReport report, CultureInfo culture)
		{
			var previous = report?.PreviousYear;
			if (previous == null) yield break;
			var now = report.Totals;
			var then = previous.Totals;
			BeachActivityMeasure M(string key, string fallback, decimal? current, decimal? earlier, BeachActivityMeasureKind kind = BeachActivityMeasureKind.Amount) =>
				new BeachActivityMeasure { Label = Localized(key, fallback, culture), Current = current, Previous = earlier, Kind = kind };
			yield return M("BeachDaysLogged", "Days logged", now.Days, then.Days);
			yield return M("BeachAttendance", "Attendance", now.Attendance, then.Attendance);
			yield return M("BeachAveragePerDay", "Average attendance per day", Round(now.AveragePerDay), Round(then.AveragePerDay));
			yield return M("BeachRescues", "Rescues", now.Rescues, then.Rescues);
			yield return M("BeachPreventiveActions", "Preventive actions", now.PreventiveActions, then.PreventiveActions);
			yield return M("BeachMedicalAids", "Medical aids", now.MedicalAids, then.MedicalAids);
			yield return M("BeachDrowningsGuarded", "Drownings, guarded", now.DrowningsGuarded, then.DrowningsGuarded);
			yield return M("BeachDrowningsUnguarded", "Drownings, unguarded", now.DrowningsUnguarded, then.DrowningsUnguarded);
			yield return M("BeachRescuesPer100k", "Rescues per 100,000", now.RescuesPer100k, then.RescuesPer100k, BeachActivityMeasureKind.Rate);
			yield return M("BeachPreventivePer100k", "Preventive actions per 100,000", now.PreventiveActionsPer100k, then.PreventiveActionsPer100k, BeachActivityMeasureKind.Rate);
			yield return M("BeachMedicalPer100k", "Medical aids per 100,000", now.MedicalAidsPer100k, then.MedicalAidsPer100k, BeachActivityMeasureKind.Rate);
			yield return M("BeachRescueReports", "Water rescue reports", report.RescueReports, previous.RescueReports);
			yield return M("BeachTimeMedian", "Median time to water", report.TimeToWater.Overall.MedianSeconds, previous.TimeToWater.Overall.MedianSeconds, BeachActivityMeasureKind.Seconds);
			yield return M("BeachTime90", "Time to water, 90th percentile", report.TimeToWater.Overall.Percentile90Seconds, previous.TimeToWater.Overall.Percentile90Seconds, BeachActivityMeasureKind.Seconds);
		}

		/// <summary>The calls and reports left out of the time to water, localized, with their counts; zero counts are left out.</summary>
		public static IEnumerable<(string Label, int Count)> NotTimed(BeachActivityTimeToWater times, CultureInfo culture)
		{
			if (times == null) yield break;
			if (times.ReportsWithoutCall > 0) yield return (Localized("BeachTimeNoCall", "Reports not linked to a call", culture), times.ReportsWithoutCall);
			if (times.NoInWaterStatus > 0) yield return (Localized("BeachTimeNoStatus", "Calls with no In Water or On Scene status", culture), times.NoInWaterStatus);
			if (times.InWaterBeforeCall > 0) yield return (Localized("BeachTimeBeforeCall", "Calls where a lifeguard was in the water before the call started", culture), times.InWaterBeforeCall);
			if (times.OverLimit > 0) yield return (Localized("BeachTimeOverLimit", "Calls over two hours to water", culture), times.OverLimit);
			if (times.CallsNotRead > 0) yield return (Localized("BeachTimeNotRead", "Calls not read (deleted, not visible to you, or past the limit of 2,000)", culture), times.CallsNotRead);
		}

		public string Html(BeachActivityReport report, Department department, CultureInfo culture)
		{
			culture ??= CultureInfo.GetCultureInfo("en");
			string E(string value) => WebUtility.HtmlEncode(value ?? string.Empty);
			string L(string key, string fallback) => Localized(key, fallback, culture);
			var html = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{font-family:Arial,Helvetica,sans-serif;font-size:11px;color:#222}h1{font-size:18px}" +
				"h2{font-size:14px;border-bottom:1px solid #999;margin-top:16px}table{border-collapse:collapse;width:100%;margin-bottom:6px}th,td{border:1px solid #ccc;padding:3px 5px;text-align:left}" +
				"td.n,th.n{text-align:right;white-space:nowrap}.muted{color:#666}.kpi td{width:25%}.kpi b{font-size:14px}.bar{background:#1ab394;height:8px}</style></head><body>");
			html.Append("<h1>").Append(E(L("BeachTitle", "Beach attendance and activity"))).Append("</h1>");
			html.Append("<p>").Append(E(department?.Name)).Append(" · ").Append(E(report.From.ToString("d", culture))).Append(" – ").Append(E(report.To.ToString("d", culture)))
				.Append(" · ").Append(E(report.StationName ?? L("BeachAllBeaches", "All beaches")))
				.Append(" · ").Append(E(string.Format(culture, L("UslaLogsCounted", "{0} daily logs counted"), report.DailyLogs.ToString("N0", culture)))).Append("</p>");
			if (!report.Available)
			{
				html.Append("<p>").Append(E(L("UslaNoDefinition", "No daily log definition from the Lifeguard and Aquatic Safety pack is set up."))).Append("</p></body></html>");
				return html.ToString();
			}
			foreach (var warning in Warnings(report, culture)) html.Append("<p class=\"muted\">").Append(E(warning)).Append("</p>");

			var t = report.Totals;
			void Kpi(string label, string value, string detail = null) =>
				html.Append("<td>").Append(E(label)).Append("<br><b>").Append(E(value)).Append("</b>").Append(detail == null ? string.Empty : "<br><span class=\"muted\">" + E(detail) + "</span>").Append("</td>");
			var per100k = L("BeachPer100k", "per 100,000 attendance");
			html.Append("<table class=\"kpi\"><tr>");
			Kpi(L("BeachAttendance", "Attendance"), Amount(t.Attendance, culture), string.Format(culture, L("BeachAverageDetail", "{0} a day on average"), t.AveragePerDay.HasValue ? Amount(Math.Round(t.AveragePerDay.Value), culture) : "—"));
			Kpi(L("BeachPeakDay", "Busiest day"), report.PeakDay == null ? "—" : report.PeakDay.Date.ToString("d", culture), report.PeakDay == null ? null : Amount(report.PeakDay.Attendance, culture));
			Kpi(L("BeachPeakHour", "Busiest hour"), report.PeakHour == null ? "—" : HourLabel(report.PeakHour.Hour, culture),
				report.PeakHour?.AveragePeople == null ? null : string.Format(culture, L("BeachPeopleDetail", "{0} people on average"), Amount(Math.Round(report.PeakHour.AveragePeople.Value), culture)));
			Kpi(L("BeachPreventivePerRescue", "Preventive actions per rescue"), Rate(t.PreventiveActionsPerRescue, culture));
			html.Append("</tr><tr>");
			Kpi(L("BeachRescues", "Rescues"), Amount(t.Rescues, culture), Rate(t.RescuesPer100k, culture) + " " + per100k);
			Kpi(L("BeachPreventiveActions", "Preventive actions"), Amount(t.PreventiveActions, culture), Rate(t.PreventiveActionsPer100k, culture) + " " + per100k);
			Kpi(L("BeachMedicalAids", "Medical aids"), Amount(t.MedicalAids, culture), Rate(t.MedicalAidsPer100k, culture) + " " + per100k);
			Kpi(L("BeachDrownings", "Drownings"), Amount(t.Drownings, culture), string.Format(culture, L("BeachDrowningsDetail", "{0} guarded · {1} unguarded"), Amount(t.DrowningsGuarded, culture), Amount(t.DrowningsUnguarded, culture))
				+ " · " + Rate(t.DrowningsPer100k, culture) + " " + per100k);
			html.Append("</tr></table>");

			void TotalsHead(string first)
			{
				html.Append("<tr><th>").Append(E(first)).Append("</th>");
				foreach (var head in new[] { L("BeachDays", "Days"), L("BeachAttendance", "Attendance"), L("BeachAveragePerDay", "Average attendance per day"), L("BeachRescues", "Rescues"),
					L("BeachPreventiveActions", "Preventive actions"), L("BeachMedicalAids", "Medical aids"), L("BeachRescuesPer100k", "Rescues per 100,000") })
					html.Append("<th class=\"n\">").Append(E(head)).Append("</th>");
				html.Append("</tr>");
			}
			void TotalsRow(string first, BeachActivityTotals totals)
			{
				html.Append("<tr><td>").Append(E(first)).Append("</td>");
				foreach (var value in new[] { totals.Days.ToString("N0", culture), Amount(totals.Attendance, culture), totals.AveragePerDay.HasValue ? Amount(Math.Round(totals.AveragePerDay.Value), culture) : "—",
					Amount(totals.Rescues, culture), Amount(totals.PreventiveActions, culture), Amount(totals.MedicalAids, culture), Rate(totals.RescuesPer100k, culture) })
					html.Append("<td class=\"n\">").Append(E(value)).Append("</td>");
				html.Append("</tr>");
			}

			if (report.Beaches.Count > 0)
			{
				html.Append("<h2>").Append(E(L("BeachByBeach", "By beach"))).Append("</h2><table>");
				TotalsHead(L("UslaBeach", "Beach / station"));
				foreach (var beach in report.Beaches) TotalsRow(beach.Name ?? L("UslaNoBeach", "(no beach)"), beach.Totals);
				html.Append("</table>");
			}

			var times = report.TimeToWater ?? new BeachActivityTimeToWater();
			html.Append("<h2>").Append(E(L("BeachTimeToWater", "Time from call to water"))).Append("</h2>");
			if (times.Overall.Count == 0)
				html.Append("<p class=\"muted\">").Append(E(L("BeachTimeNone", "No water rescue report in this period is linked to a call with an In Water or On Scene status, so there are no times."))).Append("</p>");
			else
			{
				html.Append("<table class=\"kpi\"><tr>");
				Kpi(L("BeachTimeMedian", "Median time to water"), Duration(times.Overall.MedianSeconds, culture));
				Kpi(L("BeachTime90", "Time to water, 90th percentile"), Duration(times.Overall.Percentile90Seconds, culture));
				Kpi(L("BeachTimeCalls", "Calls timed"), times.Overall.Count.ToString("N0", culture));
				html.Append("<td></td></tr></table>");
				foreach (var (title, groups, none) in new[] { (L("BeachByBeach", "By beach"), times.ByBeach, L("UslaNoBeach", "(no beach)")), (L("BeachRescueRecognized", "How recognized"), times.ByRecognized, L("BeachNotRecorded", "Not recorded")) })
				{
					if (groups.Count == 0) continue;
					html.Append("<table><tr><th>").Append(E(title)).Append("</th><th class=\"n\">").Append(E(L("BeachTimeCalls", "Calls timed"))).Append("</th><th class=\"n\">")
						.Append(E(L("BeachTimeMedianShort", "Median"))).Append("</th><th class=\"n\">").Append(E(L("BeachTime90Short", "90th percentile"))).Append("</th></tr>");
					foreach (var group in groups)
						html.Append("<tr><td>").Append(E(group.Label ?? none)).Append("</td><td class=\"n\">").Append(group.Stats.Count.ToString("N0", culture)).Append("</td><td class=\"n\">")
							.Append(E(Duration(group.Stats.MedianSeconds, culture))).Append("</td><td class=\"n\">").Append(E(Duration(group.Stats.Percentile90Seconds, culture))).Append("</td></tr>");
					html.Append("</table>");
				}
			}
			var notTimed = NotTimed(times, culture).ToList();
			if (notTimed.Count > 0)
				html.Append("<p class=\"muted\">").Append(E(L("BeachTimeLeftOut", "Not timed:"))).Append(' ').Append(E(string.Join(" · ", notTimed.Select(n => n.Label + " " + n.Count.ToString("N0", culture))))).Append("</p>");
			html.Append("<p class=\"muted\">").Append(E(L("BeachTimeHelp", "From the call's dispatch (or when it was logged, if later) to the first In Water or On Scene status of a unit or lifeguard on the call. Only water rescue reports linked to a call are timed; a call with several reports is timed once."))).Append("</p>");

			if (report.PreviousYear != null)
			{
				var comparable = ChangesComparable(report);
				string Changed(decimal? current, decimal? previous, BeachActivityMeasureKind kind) => comparable ? Change(current, previous, kind, culture) : "—";
				html.Append("<h2>").Append(E(L("BeachYearOverYear", "Compared with a year earlier"))).Append("</h2><table><tr><th></th><th class=\"n\">")
					.Append(E(report.From.ToString("d", culture) + " – " + report.To.ToString("d", culture))).Append("</th><th class=\"n\">")
					.Append(E(report.PreviousYear.From.ToString("d", culture) + " – " + report.PreviousYear.To.ToString("d", culture))).Append("</th><th class=\"n\">").Append(E(L("BeachChange", "Change"))).Append("</th></tr>");
				foreach (var measure in YearSummary(report, culture))
					html.Append("<tr><td>").Append(E(measure.Label)).Append("</td><td class=\"n\">").Append(E(Format(measure.Current, measure.Kind, culture))).Append("</td><td class=\"n\">")
						.Append(E(Format(measure.Previous, measure.Kind, culture))).Append("</td><td class=\"n\">").Append(E(Changed(measure.Current, measure.Previous, measure.Kind))).Append("</td></tr>");
				html.Append("</table>");
				if (report.YearOverYear.Count > 0)
				{
					html.Append("<table><tr><th>").Append(E(L("UslaBeach", "Beach / station"))).Append("</th>");
					foreach (var head in new[] { L("BeachAttendance", "Attendance"), L("BeachChange", "Change"), L("BeachRescues", "Rescues"), L("BeachChange", "Change"), L("BeachRescuesPer100k", "Rescues per 100,000"),
						L("BeachTimeMedian", "Median time to water"), L("BeachYearEarlier", "A year earlier") })
						html.Append("<th class=\"n\">").Append(E(head)).Append("</th>");
					html.Append("</tr>");
					foreach (var row in report.YearOverYear)
					{
						html.Append("<tr><td>").Append(E(row.Name ?? L("UslaNoBeach", "(no beach)"))).Append("</td>");
						var attendance = (Now: YearValue(row, true, b => b.Attendance), Then: YearValue(row, false, b => b.Attendance));
						var rescues = (Now: YearValue(row, true, b => b.Rescues), Then: YearValue(row, false, b => b.Rescues));
						foreach (var value in new[] { Format(attendance.Now, BeachActivityMeasureKind.Amount, culture), Changed(attendance.Now, attendance.Then, BeachActivityMeasureKind.Amount),
							Format(rescues.Now, BeachActivityMeasureKind.Amount, culture), Changed(rescues.Now, rescues.Then, BeachActivityMeasureKind.Amount),
							Rate(YearValue(row, true, b => b.RescuesPer100k), culture) + " (" + Rate(YearValue(row, false, b => b.RescuesPer100k), culture) + ")",
							Duration(row.CurrentMedianSeconds, culture), Duration(row.PreviousMedianSeconds, culture) })
							html.Append("<td class=\"n\">").Append(E(value)).Append("</td>");
						html.Append("</tr>");
					}
					html.Append("</table>");
				}
				html.Append("<p class=\"muted\">").Append(E(L("BeachYearHelp", "The same dates one year earlier, read the same way. Shown for periods of up to 366 days."))).Append("</p>");
			}

			var maxBucket = report.Trend.Count == 0 ? 0m : report.Trend.Max(b => b.Totals.Attendance);
			html.Append("<h2>").Append(E(TrendTitle(report.Granularity, culture))).Append("</h2><table><tr><th>").Append(E(L("BeachPeriod", "Period"))).Append("</th><th class=\"n\">")
				.Append(E(L("BeachAttendance", "Attendance"))).Append("</th><th style=\"width:30%\"></th><th class=\"n\">").Append(E(L("BeachRescues", "Rescues"))).Append("</th><th class=\"n\">")
				.Append(E(L("BeachPreventiveActions", "Preventive actions"))).Append("</th></tr>");
			foreach (var bucket in report.Trend)
			{
				var width = maxBucket > 0 ? (int)Math.Round(bucket.Totals.Attendance * 100m / maxBucket) : 0;
				html.Append("<tr><td>").Append(E(BucketLabel(bucket, report.Granularity, culture))).Append("</td><td class=\"n\">").Append(E(Amount(bucket.Totals.Attendance, culture)))
					.Append("</td><td><div class=\"bar\" style=\"width:").Append(width.ToString(CultureInfo.InvariantCulture)).Append("%\"></div></td><td class=\"n\">")
					.Append(E(Amount(bucket.Totals.Rescues, culture))).Append("</td><td class=\"n\">").Append(E(Amount(bucket.Totals.PreventiveActions, culture))).Append("</td></tr>");
			}
			html.Append("</table>");

			html.Append("<h2>").Append(E(L("BeachByWeekday", "By day of the week"))).Append("</h2><table>");
			TotalsHead(L("BeachWeekday", "Day of the week"));
			foreach (var weekday in report.ByWeekday) TotalsRow(culture.DateTimeFormat.GetDayName(weekday.Day), weekday.Totals);
			html.Append("</table>");

			if (report.ByHour.Any(h => h.Counts > 0 || h.Rescues > 0))
			{
				html.Append("<h2>").Append(E(L("BeachByHour", "By hour of day"))).Append("</h2><table><tr><th>").Append(E(L("BeachHour", "Hour"))).Append("</th><th class=\"n\">")
					.Append(E(L("BeachAvgOnBeach", "Average on the beach"))).Append("</th><th class=\"n\">").Append(E(L("BeachAvgInWater", "Average in the water"))).Append("</th><th class=\"n\">")
					.Append(E(L("BeachRescueReports", "Water rescue reports"))).Append("</th></tr>");
				foreach (var hour in report.ByHour.Where(h => h.Counts > 0 || h.Rescues > 0))
					html.Append("<tr><td>").Append(E(HourLabel(hour.Hour, culture))).Append("</td><td class=\"n\">").Append(E(hour.AverageOnBeach.HasValue ? Amount(Math.Round(hour.AverageOnBeach.Value), culture) : "—"))
						.Append("</td><td class=\"n\">").Append(E(hour.AverageInWater.HasValue ? Amount(Math.Round(hour.AverageInWater.Value), culture) : "—")).Append("</td><td class=\"n\">")
						.Append(hour.Rescues.ToString("N0", culture)).Append("</td></tr>");
				html.Append("</table>");
			}

			if (report.ByFlag.Count > 0)
			{
				html.Append("<h2>").Append(E(L("BeachByFlag", "By flag flown"))).Append("</h2><table>");
				TotalsHead(L("BeachFlag", "Flag"));
				foreach (var flag in report.ByFlag) TotalsRow(flag.Label ?? L("BeachNotRecorded", "Not recorded"), flag.Totals);
				html.Append("</table>");
			}
			if (report.ByHazard.Count > 0)
			{
				html.Append("<h2>").Append(E(L("BeachByHazard", "By hazard noted"))).Append("</h2><table>");
				TotalsHead(L("BeachHazard", "Hazard"));
				foreach (var hazard in report.ByHazard) TotalsRow(hazard.Label, hazard.Totals);
				html.Append("</table>");
			}

			html.Append("<h2>").Append(E(L("BeachRescueBreakdown", "Water rescue reports"))).Append("</h2>");
			if (report.RescueReports == 0)
				html.Append("<p class=\"muted\">").Append(E(L("BeachNoRescueReports", "No finalized water rescue reports in this period."))).Append("</p>");
			else
			{
				html.Append("<p>").Append(E(string.Format(culture, L("BeachRescueReportsSummary", "{0} reports, {1} persons rescued."), report.RescueReports.ToString("N0", culture), Amount(report.PersonsRescued, culture)))).Append("</p>");
				foreach (var (title, rows) in RescueBreakdowns(report, culture))
				{
					if (rows.Count == 0) continue;
					html.Append("<table><tr><th>").Append(E(title)).Append("</th><th class=\"n\">").Append(E(L("BeachReports", "Reports"))).Append("</th><th class=\"n\">").Append(E(L("BeachPersons", "Persons")))
						.Append("</th><th class=\"n\">").Append(E(L("BeachShare", "Share (%)"))).Append("</th></tr>");
					foreach (var row in rows)
						html.Append("<tr><td>").Append(E(row.Label ?? L("BeachNotRecorded", "Not recorded"))).Append("</td><td class=\"n\">").Append(row.Reports.ToString("N0", culture))
							.Append("</td><td class=\"n\">").Append(E(Amount(row.Persons, culture))).Append("</td><td class=\"n\">").Append(E(row.Percent.ToString("N1", culture))).Append("</td></tr>");
					html.Append("</table>");
				}
			}
			html.Append("<p class=\"muted\">").Append(E(L("BeachFooter", "Attendance and activity are the finalized daily tower / beach activity logs dated in the period; hourly figures are the attendance counts lifeguards took. The water rescue breakdowns come from the finalized water rescue reports. Counts only: no names or narratives.")))
				.Append("</p></body></html>");
			return html.ToString();
		}

		#endregion Text
	}
}
