using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Services;
using Resgrid.Services.Records;
using static Resgrid.Tests.Rms.RmsDefinitionHarness;

namespace Resgrid.Tests.Rms
{
	/// <summary>
	/// Lifeguard use case G2a: beach attendance and activity over a period, from the finalized lifeguard daily logs (attendance, activity
	/// counts, flag, hazards, hourly attendance counts) and the finalized water rescue reports (cause, activity, conditions).
	/// </summary>
	[TestFixture]
	public class BeachActivityServiceTests
	{
		/// <summary>September 15, 2026, 11:00 in the department's Pacific time zone.</summary>
		private static readonly DateTime Now = new DateTime(2026, 9, 15, 18, 0, 0, DateTimeKind.Utc);
		private static readonly DateTime July1 = new DateTime(2026, 7, 1);
		private static readonly DateTime July31 = new DateTime(2026, 7, 31);

		private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new(Now); }

		private RmsDefinitionHarness _h;
		private Mock<IRecordsCutoverService> _cutover;
		private Mock<ICallStatusAttributionService> _attribution;
		private Mock<ICustomStateService> _customStates;
		private BeachActivityService _service;

		[SetUp]
		public void SetUp()
		{
			_h = new RmsDefinitionHarness();
			_cutover = new Mock<IRecordsCutoverService>();
			_cutover.Setup(c => c.GetModuleStateAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new RecordsModuleState { DepartmentId = Dept, FlagEnabled = true, Activated = true });
			_h.Departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(new Department { DepartmentId = Dept, Name = "Bay Lifeguards", TimeZone = "Pacific Standard Time" });
			_h.Groups.Setup(g => g.GetGroupByIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((int id, bool _) => new DepartmentGroup { DepartmentGroupId = id, DepartmentId = Dept, Name = id == 11 ? "North Beach" : "South Beach" });
			_h.Groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = 11, DepartmentId = Dept, Name = "North Beach" }, new DepartmentGroup { DepartmentGroupId = 12, DepartmentId = Dept, Name = "South Beach" }
			});
			_h.Settings.Setup(s => s.GetOperatingProfileAsync(Dept)).ReturnsAsync(new DepartmentOperatingProfile { SeasonStartMonthDay = "05-15", SeasonEndMonthDay = "09-30" });
			_attribution = new Mock<ICallStatusAttributionService>();
			_customStates = new Mock<ICustomStateService>();
			_service = new BeachActivityService(_h.Definitions, _h.Records, _h.Store.RecordsRepo.Object, _h.Defs.ValuesRepo.Object, _h.Defs.GroupsRepo.Object, _h.Authorization.Object, _cutover.Object,
				_h.Departments.Object, _h.Groups.Object, _h.Settings.Object, _h.Calls.Object, _attribution.Object, _customStates.Object, new Clock());
		}

		/// <summary>A definition cloned from a lifeguard pack template, made quick-entry with nothing required so the tests can finalize directly.</summary>
		private async Task DefineAsync(string key, string templateKey)
		{
			var created = await _h.Definitions.CreateAsync(Dept, Admin, new RecordDefinitionCreateInput { DefinitionKey = key, Name = key, TemplateKey = templateKey, JurisdictionProfileKey = "us" });
			var draft = created.Draft;
			var input = RecordDefinitionsService.ToDraftInput(draft);
			input.LifecyclePreset = RmsLifecyclePreset.QuickEntry;
			foreach (var field in input.Schema.AllFields()) { field.RequiredToFinalize = false; field.Rules?.RemoveAll(r => r.Effect == RmsRuleEffect.Require); }
			await _h.Definitions.SaveDraftAsync(Dept, Admin, key, draft.Version, draft.RowVersion, input);
			await _h.PublishAsync(key);
		}

		private async Task RecordAsync(string key, DateTime startedOn, bool finalize, params RecordValueInput[] values)
		{
			var draft = await _h.Records.CreateDraftAsync(Dept, Author, new RecordDraftInput { DefinitionKey = key, StartedOn = startedOn, Values = values.ToList() });
			draft.Record.Should().NotBeNull();
			if (finalize) await _h.Records.FinalizeAsync(Dept, Author, draft.Record.RmsOperationalRecordId, draft.Record.RowVersion, "1", null, null);
		}

		/// <summary>A water rescue report linked to <paramref name="callId"/> (or to no call), at a beach, with how the swimmer was recognized.</summary>
		private async Task RescueOnCallAsync(int? callId, DateTime occurredAt, int beach, string recognizedBy = null)
		{
			var values = new List<RecordValueInput> { Value("incident", "occurred_at", occurredAt.ToString("O", CultureInfo.InvariantCulture)), Reference("incident", "beach", beach.ToString(CultureInfo.InvariantCulture), "group") };
			if (recognizedBy != null) values.Add(Value("circumstances", "recognized_by", recognizedBy));
			var draft = await _h.Records.CreateDraftAsync(Dept, Author, new RecordDraftInput { DefinitionKey = "rescue", StartedOn = occurredAt, CallId = callId, Values = values });
			draft.Record.Should().NotBeNull();
			await _h.Records.FinalizeAsync(Dept, Author, draft.Record.RmsOperationalRecordId, draft.Record.RowVersion, "1", null, null);
		}

		private void CallOn(int callId, DateTime loggedOn, DateTime? dispatchOn = null) =>
			_h.Calls.Setup(c => c.GetCallByIdAsync(callId, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = callId, DepartmentId = Dept, Number = "C-" + callId, Name = "Swimmer in distress", LoggedOn = loggedOn, DispatchOn = dispatchOn });

		private static string Utc(int month, int day, int hour, int minute = 0) => new DateTime(2026, month, day, hour, minute, 0, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

		private static RecordValueInput Hazards(params string[] keys) => new RecordValueInput { SectionKey = "conditions", FieldKey = "hazards", Values = keys.ToList() };

		/// <summary>One hourly attendance count row on a daily log.</summary>
		private static IEnumerable<RecordValueInput> AttendanceRow(int ordinal, string countedAtUtc, string onBeach, string inWater)
		{
			var row = "r" + ordinal.ToString(CultureInfo.InvariantCulture);
			yield return Value("attendance", "counted_at", countedAtUtc, row, ordinal);
			if (onBeach != null) yield return Value("attendance", "on_beach", onBeach, row, ordinal);
			if (inWater != null) yield return Value("attendance", "in_water", inWater, row, ordinal);
		}

		private Task LogAsync(string date, int beach, string flag = null, bool finalize = true, IEnumerable<RecordValueInput> extra = null, params (string Field, string Value)[] counts) =>
			RecordAsync("tower-log", DateTime.Parse(date + "T18:00:00Z", CultureInfo.InvariantCulture).ToUniversalTime(), finalize,
				new[] { Value("log", "log_date", date), Reference("log", "beach", beach.ToString(CultureInfo.InvariantCulture), "group") }
					.Concat(flag == null ? Enumerable.Empty<RecordValueInput>() : new[] { Value("conditions", "flag", flag) })
					.Concat(extra ?? Enumerable.Empty<RecordValueInput>())
					.Concat(counts.Select(c => Value("usla", c.Field, c.Value))).ToArray());

		/// <summary>
		/// July 4 (Saturday): North, red flag, rip currents and high surf, counts at 11:00 and 14:00 local. July 5 (Sunday): South and North,
		/// green flag, one count at 14:00 at South. A draft on July 6 and a finalized log on August 1, outside the period.
		/// </summary>
		private async Task SeasonAsync()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			await LogAsync("2026-07-04", 11, "red", extra: new[] { Hazards("rip-currents", "high-surf") }.Concat(AttendanceRow(0, Utc(7, 4, 18), "800", "200")).Concat(AttendanceRow(1, Utc(7, 4, 21), "1500", "500")),
				counts: new[] { ("beach_attendance", "12000"), ("rescues_rip_current", "3"), ("preventive_actions", "40"), ("medical_aids_minor", "2") });
			await LogAsync("2026-07-05", 12, "green", extra: AttendanceRow(0, Utc(7, 5, 21), "1000", null),
				counts: new[] { ("beach_attendance", "8000"), ("rescues_surf", "2"), ("preventive_actions", "10") });
			await LogAsync("2026-07-05", 11, "green", counts: new[] { ("beach_attendance", "3000") });
			await LogAsync("2026-07-06", 12, finalize: false, counts: new[] { ("beach_attendance", "77777") });
			await LogAsync("2026-08-01", 11, counts: new[] { ("beach_attendance", "55555") });
		}

		private async Task RescuesAsync()
		{
			await DefineAsync("rescue", UslaStatisticsService.WaterRescueTemplateKey);
			var july4 = new DateTime(2026, 7, 4, 21, 30, 0, DateTimeKind.Utc);
			await RecordAsync("rescue", july4, true, Value("incident", "occurred_at", Utc(7, 4, 21, 30)), Reference("incident", "beach", "11", "group"),
				Value("circumstances", "cause", "rip-current"), Value("circumstances", "victim_activity", "swimming"), Value("circumstances", "flag", "red"),
				Value("circumstances", "recognized_by", "tower-scan"), Value("response", "rescue_method", "rescue-board"), Value("response", "victims", "2"));
			await RecordAsync("rescue", july4, true, Value("incident", "occurred_at", Utc(7, 5, 19)), Reference("incident", "beach", "12", "group"), Value("circumstances", "cause", "surf"));
			await RecordAsync("rescue", july4, false, Value("incident", "occurred_at", Utc(7, 5, 19)), Value("circumstances", "cause", "surf"));
			await RecordAsync("rescue", july4, true, Value("incident", "occurred_at", Utc(8, 10, 19)), Value("circumstances", "cause", "surf"));
		}

		[Test]
		public async Task Totals_rates_beaches_peaks_and_the_trend_come_from_the_finalized_logs_dated_in_the_period()
		{
			await SeasonAsync();

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.Available.Should().BeTrue();
			report.DailyLogs.Should().Be(3, "the draft and the August log are not counted");
			report.DraftLogs.Should().Be(1);
			report.Totals.Logs.Should().Be(3);
			report.Totals.Days.Should().Be(2);
			report.Totals.Attendance.Should().Be(23000m);
			report.Totals.Rescues.Should().Be(5m);
			report.Totals.PreventiveActions.Should().Be(50m);
			report.Totals.MedicalAids.Should().Be(2m);
			report.Totals.AveragePerDay.Should().Be(11500m);
			report.Totals.RescuesPer100k.Should().BeApproximately(21.74m, 0.01m);
			report.Totals.PreventiveActionsPerRescue.Should().Be(10m);

			report.Beaches.Select(b => b.Name).Should().Equal("North Beach", "South Beach");
			report.Beaches[0].Totals.Attendance.Should().Be(15000m);
			report.Beaches[0].Totals.Logs.Should().Be(2);
			report.Beaches[0].Peak.Date.Should().Be(new DateTime(2026, 7, 4));
			report.Beaches[1].Totals.Rescues.Should().Be(2m);

			report.PeakDay.Date.Should().Be(new DateTime(2026, 7, 4), "12,000 on July 4 beats 11,000 across both beaches on July 5");
			report.PeakDay.Attendance.Should().Be(12000m);
			report.PeakBeachDay.BeachName.Should().Be("North Beach");

			report.Granularity.Should().Be(BeachActivityGranularity.Day);
			report.Trend.Should().HaveCount(31);
			report.Trend[3].Totals.Attendance.Should().Be(12000m);
			report.Trend[4].Totals.Attendance.Should().Be(11000m);
			report.Trend[4].Totals.Logs.Should().Be(2);
			report.ByWeekday.Select(w => w.Day).Should().Equal(DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday);
			report.ByWeekday[5].Totals.Attendance.Should().Be(12000m);
			report.ByWeekday[6].Totals.Attendance.Should().Be(11000m);
			BeachActivityService.Warnings(report, CultureInfo.InvariantCulture).Should().ContainSingle(w => w.Contains("not finalized"));
		}

		[Test]
		public async Task Hourly_counts_feed_the_hours_and_the_heat_map_in_department_time()
		{
			await SeasonAsync();

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.ByHour.Should().HaveCount(24);
			report.ByHour[11].Counts.Should().Be(1, "18:00 UTC is 11:00 in Pacific daylight time");
			report.ByHour[11].OnBeach.Should().Be(800m);
			report.ByHour[11].InWater.Should().Be(200m);
			report.ByHour[14].Counts.Should().Be(2);
			report.ByHour[14].AveragePeople.Should().Be(1500m, "(1,500 + 500 + 1,000) / 2 counts; a blank in-water count adds nothing");
			report.PeakHour.Hour.Should().Be(14);
			report.AttendanceHeat.Select(c => (c.Weekday, c.Hour, c.People)).Should().BeEquivalentTo(new[] { (5, 11, 1000m), (5, 14, 2000m), (6, 14, 1000m) });
		}

		[Test]
		public async Task Flags_and_hazards_carry_the_totals_of_the_days_they_were_recorded()
		{
			await SeasonAsync();

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.ByFlag.Select(f => (f.Key, f.Label, f.Totals.Logs, f.Totals.Attendance)).Should().Equal(("green", "Green", 2, 11000m), ("red", "Red", 1, 12000m));
			report.ByFlag[1].Totals.Rescues.Should().Be(3m);
			report.ByHazard.Select(h => h.Label).Should().Equal("High surf", "Rip currents");
			report.ByHazard.Should().OnlyContain(h => h.Totals.Attendance == 12000m);
		}

		[Test]
		public async Task Water_rescue_reports_are_broken_down_by_cause_activity_and_conditions_and_counted_by_the_hour()
		{
			await SeasonAsync();
			await RescuesAsync();

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.RescueReports.Should().Be(2, "the draft and the August report are not counted");
			report.PersonsRescued.Should().Be(3m, "two victims on one report, one person on a report without a count");
			report.Totals.Rescues.Should().Be(5m, "the daily log totals never include the reports");
			report.ByHour[14].Rescues.Should().Be(1);
			report.ByHour[12].Rescues.Should().Be(1);
			report.RescueCauses.Select(c => (c.Label, c.Reports, c.Persons, c.Percent)).Should().Equal(("Rip current", 1, 2m, 50m), ("Surf", 1, 1m, 50m));
			report.RescueActivities.Select(c => c.Label).Should().Equal("Swimming", null);
			report.RescueFlags[0].Label.Should().Be("Red");
			report.RescueRecognizedBy[0].Label.Should().Be("Tower scan");
			report.RescueMethods[0].Label.Should().Be("Rescue board");
			BeachActivityService.RescueBreakdowns(report, CultureInfo.InvariantCulture).Should().HaveCount(6);
		}

		[Test]
		public async Task One_beach_shows_only_its_logs_and_rescues()
		{
			await SeasonAsync();
			await RescuesAsync();

			var report = await _service.BuildAsync(Dept, Author, July1, July31, 11);

			report.StationName.Should().Be("North Beach");
			report.DailyLogs.Should().Be(2);
			report.DraftLogs.Should().Be(0, "the draft is at South Beach");
			report.Totals.Attendance.Should().Be(15000m);
			report.Beaches.Should().ContainSingle();
			report.RescueReports.Should().Be(1);
			report.PersonsRescued.Should().Be(2m);
			report.ByHour[14].Counts.Should().Be(1);
			report.ByFlag.Select(f => f.Key).Should().Equal("green", "red");
		}

		[Test]
		public async Task Without_a_lifeguard_daily_log_or_with_Records_off_nothing_is_offered()
		{
			(await _service.IsAvailableAsync(Dept)).Should().BeFalse();
			var empty = await _service.BuildAsync(Dept, Author, July1, July31, null);
			empty.Available.Should().BeFalse();
			empty.ByHour.Should().HaveCount(24);

			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			(await _service.IsAvailableAsync(Dept)).Should().BeTrue();

			_cutover.Setup(c => c.GetModuleStateAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new RecordsModuleState { DepartmentId = Dept, FlagEnabled = false });
			(await _service.IsAvailableAsync(Dept)).Should().BeFalse();
			(await _service.BuildAsync(Dept, Author, July1, July31, null)).Available.Should().BeFalse();
		}

		[Test]
		public async Task Running_needs_the_Record_report_permission_and_a_period_that_ends_by_today_within_two_years()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			_h.Authorization.Setup(a => a.HasPermissionAsync("visitor", Dept, It.IsAny<PermissionTypes>())).ReturnsAsync(false);
			Func<Task> visitor = () => _service.BuildAsync(Dept, "visitor", July1, July31, null);
			await visitor.Should().ThrowAsync<UnauthorizedAccessException>();

			Func<Task> tomorrow = () => _service.BuildAsync(Dept, Author, new DateTime(2026, 9, 1), new DateTime(2026, 9, 16), null);
			await tomorrow.Should().ThrowAsync<ArgumentOutOfRangeException>("today in the department is September 15");
			Func<Task> backwards = () => _service.BuildAsync(Dept, Author, July31, July1, null);
			await backwards.Should().ThrowAsync<ArgumentOutOfRangeException>();
			Func<Task> tooLong = () => _service.BuildAsync(Dept, Author, new DateTime(2024, 9, 14), new DateTime(2026, 9, 15), null);
			await tooLong.Should().ThrowAsync<ArgumentOutOfRangeException>("732 days");
			Func<Task> ancient = () => _service.BuildAsync(Dept, Author, new DateTime(1999, 12, 1), new DateTime(2000, 1, 31), null);
			await ancient.Should().ThrowAsync<ArgumentOutOfRangeException>();

			var longest = await _service.BuildAsync(Dept, Author, new DateTime(2024, 9, 15), new DateTime(2026, 9, 15), null);
			longest.Granularity.Should().Be(BeachActivityGranularity.Month);
			longest.Trend.Should().HaveCount(25);
		}

		[Test]
		public async Task Group_scoped_runners_are_told_their_totals_may_be_incomplete()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			_h.Authorization.Setup(a => a.IsGroupScopedAsync(Dept)).ReturnsAsync(true);
			_h.Authorization.Setup(a => a.GetVisibleGroupIdsAsync(Author, Dept)).ReturnsAsync(new List<int> { 11 });

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.GroupScoped.Should().BeTrue();
			BeachActivityService.Warnings(report, CultureInfo.InvariantCulture).Should().Contain(w => w.Contains("stations your role covers"));
		}

		[Test]
		public void Warnings_name_a_definition_missing_a_field_the_report_reads()
		{
			var report = new BeachActivityReport { Truncated = true };
			report.MissingFields.Add(new KeyValuePair<string, string>("Old tower log", "hazards"));

			var warnings = BeachActivityService.Warnings(report, CultureInfo.InvariantCulture).ToList();

			warnings.Should().Contain(w => w.Contains("Old tower log") && w.Contains("hazards"));
			warnings.Should().Contain(w => w.Contains("50,000") || w.Contains("50000"));
		}

		[Test]
		public async Task The_default_period_is_the_season_from_the_operating_profile_else_the_year_to_date()
		{
			(await _service.DefaultPeriodAsync(Dept)).Should().Be((new DateTime(2026, 5, 15), new DateTime(2026, 9, 15)));

			_h.Settings.Setup(s => s.GetOperatingProfileAsync(Dept)).ThrowsAsync(new InvalidOperationException("profile store down"));
			(await _service.DefaultPeriodAsync(Dept)).Should().Be((new DateTime(2026, 1, 1), new DateTime(2026, 9, 15)));
		}

		[TestCase("2026-07-10", "05-15", "09-30", "2026-05-15", "2026-07-10")]
		[TestCase("2026-11-02", "05-15", "09-30", "2026-05-15", "2026-09-30")]
		[TestCase("2026-03-01", "05-15", "09-30", "2025-05-15", "2025-09-30")]
		[TestCase("2027-01-10", "11-01", "03-31", "2026-11-01", "2027-01-10")]
		[TestCase("2026-06-01", "11-01", "03-31", "2025-11-01", "2026-03-31")]
		[TestCase("2026-06-01", null, null, "2026-01-01", "2026-06-01")]
		[TestCase("2026-06-01", "13-40", "09-30", "2026-01-01", "2026-06-01")]
		[TestCase("2027-03-01", "02-29", "09-30", "2027-02-28", "2027-03-01")]
		public void Default_period_follows_the_season_and_handles_one_that_wraps_the_year(string today, string start, string end, string from, string to)
		{
			var period = BeachActivityService.DefaultPeriod(DateTime.Parse(today, CultureInfo.InvariantCulture), start, end);
			period.Should().Be((DateTime.Parse(from, CultureInfo.InvariantCulture), DateTime.Parse(to, CultureInfo.InvariantCulture)));
		}

		[TestCase(62, BeachActivityGranularity.Day)]
		[TestCase(63, BeachActivityGranularity.Week)]
		[TestCase(210, BeachActivityGranularity.Week)]
		[TestCase(211, BeachActivityGranularity.Month)]
		public void Granularity_follows_the_length_of_the_period(int days, BeachActivityGranularity expected)
		{
			BeachActivityService.GranularityFor(July1, July1.AddDays(days - 1)).Should().Be(expected);
		}

		[Test]
		public void Weeks_start_on_Monday_and_months_on_the_first_clipped_to_the_period()
		{
			BeachActivityService.Buckets(July1, new DateTime(2026, 7, 20), BeachActivityGranularity.Week).Select(b => (b.Start.Day, b.End.Day))
				.Should().Equal((1, 5), (6, 12), (13, 19), (20, 20));
			BeachActivityService.Buckets(new DateTime(2026, 1, 15), new DateTime(2026, 3, 10), BeachActivityGranularity.Month).Select(b => (b.Start, b.End))
				.Should().Equal((new DateTime(2026, 1, 15), new DateTime(2026, 1, 31)), (new DateTime(2026, 2, 1), new DateTime(2026, 2, 28)), (new DateTime(2026, 3, 1), new DateTime(2026, 3, 10)));
		}

		[Test]
		public async Task Csv_lists_the_summary_beaches_trend_and_breakdowns_and_guards_formulas()
		{
			_h.Groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = 11, DepartmentId = Dept, Name = "North Beach" }, new DepartmentGroup { DepartmentGroupId = 12, DepartmentId = Dept, Name = "=South" }
			});
			await SeasonAsync();
			await RescuesAsync();

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);
			var csv = _service.ToCsv(report, CultureInfo.InvariantCulture);
			var lines = csv.TrimStart('﻿').Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

			lines[0].Should().Be("Beach attendance and activity,2026-07-01,2026-07-31,All beaches");
			lines.Should().Contain("Attendance,23000").And.Contain("Busiest day,2026-07-04 (12000)").And.Contain("Busiest hour,14:00 (1500)").And.Contain("\"Rescues per 100,000\",21.74")
				.And.Contain("Persons rescued (reports),3");
			lines.Should().Contain(l => l.StartsWith("North Beach,2,2,15000,3,40,2,0,20,266.67,7500,2026-07-04,12000", StringComparison.Ordinal));
			lines.Should().Contain(l => l.StartsWith("'=South,1,", StringComparison.Ordinal), "a beach name that starts a formula is neutralized");
			lines.Should().Contain(l => l.StartsWith("2026-07-04,2026-07-04,1,1,12000,", StringComparison.Ordinal));
			lines.Should().Contain("14:00,2,1250,250,1");
			lines.Should().Contain(l => l.StartsWith("Green,2,1,11000,", StringComparison.Ordinal));
			lines.Should().Contain("Cause,Rip current,1,2,50").And.Contain("Activity before rescue,Not recorded,1,1,50");

			var html = _service.Html(report, new Department { Name = "Bay <Lifeguards>" }, CultureInfo.GetCultureInfo("en"));
			html.Should().Contain("Bay &lt;Lifeguards&gt;").And.Contain("Beach attendance and activity").And.Contain("=South").And.NotContain("Bay <Lifeguards>");
		}

		[Test]
		public async Task Time_to_water_runs_from_the_dispatch_to_the_first_in_water_status_once_per_call()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			await DefineAsync("rescue", UslaStatisticsService.WaterRescueTemplateKey);
			var logged = new DateTime(2026, 7, 4, 21, 20, 0, DateTimeKind.Utc);
			var dispatched = logged.AddMinutes(1);
			CallOn(501, logged, dispatched);
			CallOn(502, logged.AddDays(1));
			foreach (var callId in new[] { 503, 504, 505, 506 }) CallOn(callId, logged);
			await RescueOnCallAsync(501, logged.AddMinutes(5), 11, "tower-scan");
			await RescueOnCallAsync(501, logged.AddMinutes(6), 12, "other");
			await RescueOnCallAsync(502, logged.AddDays(1).AddMinutes(10), 12, "reported-by-public");
			await RescueOnCallAsync(503, logged.AddMinutes(7), 12);
			await RescueOnCallAsync(504, logged.AddMinutes(8), 11);
			await RescueOnCallAsync(505, logged.AddMinutes(9), 11);
			await RescueOnCallAsync(506, logged.AddMinutes(10), 11);
			await RescueOnCallAsync(null, logged.AddMinutes(11), 11);
			// Call 506 was deleted after its report was written.
			_h.Calls.Setup(c => c.GetCallByIdAsync(506, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 506, DepartmentId = Dept, IsDeleted = true, LoggedOn = logged });

			// The department's "In Water" personnel status has the On Scene base type, as in the lifeguard status template.
			const int inWater = 9001;
			_customStates.Setup(c => c.GetAllCustomStatesForDepartmentAsync(Dept)).ReturnsAsync(new List<CustomState>
			{
				new CustomState { DepartmentId = Dept, Type = (int)CustomStateTypes.Personnel, Details = new List<CustomStateDetail> { new CustomStateDetail { CustomStateDetailId = inWater, BaseType = (int)ActionBaseTypes.OnScene } } }
			});
			_attribution.Setup(a => a.GetUnitDispatchesForCallsAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>())).ReturnsAsync(new Dictionary<int, List<CallDispatchUnit>>
			{
				[501] = new List<CallDispatchUnit> { new CallDispatchUnit { CallId = 501, UnitId = 1, DispatchedOn = dispatched } }
			});
			_attribution.Setup(a => a.GetUnitStatesForCallsAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>())).ReturnsAsync(new Dictionary<int, List<UnitState>>
			{
				// The rescue craft reached the swimmer 2:30 after dispatch, after the tower lifeguard.
				[501] = new List<UnitState> { new UnitState { UnitStateId = 1, UnitId = 1, State = (int)UnitStateTypes.OnScene, Timestamp = dispatched.AddSeconds(150) } },
				// Never dispatched as such: the clock starts when the call was logged.
				[502] = new List<UnitState> { new UnitState { UnitStateId = 2, UnitId = 2, State = (int)UnitStateTypes.Responding, Timestamp = logged.AddDays(1).AddSeconds(30) },
					new UnitState { UnitStateId = 3, UnitId = 2, State = (int)UnitStateTypes.OnScene, Timestamp = logged.AddDays(1).AddSeconds(240) } },
				[505] = new List<UnitState> { new UnitState { UnitStateId = 4, UnitId = 3, State = (int)UnitStateTypes.OnScene, Timestamp = logged.AddHours(3) } }
			});
			_attribution.Setup(a => a.GetActionLogsForCallsAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>())).ReturnsAsync(new Dictionary<int, List<ActionLog>>
			{
				[501] = new List<ActionLog>
				{
					new ActionLog { UserId = "lg-2", ActionTypeId = (int)ActionTypes.Responding, Timestamp = dispatched.AddSeconds(20) },
					new ActionLog { UserId = "lg-1", ActionTypeId = inWater, Timestamp = dispatched.AddSeconds(100) }
				},
				// Already in the water two minutes before the call was entered.
				[504] = new List<ActionLog> { new ActionLog { UserId = "lg-3", ActionTypeId = (int)ActionTypes.OnScene, Timestamp = logged.AddMinutes(-2) } }
			});

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			var times = report.TimeToWater;
			report.RescueReports.Should().Be(8);
			times.ReportsWithCall.Should().Be(7);
			times.ReportsWithoutCall.Should().Be(1);
			times.Calls.Should().Be(6, "two reports on call 501 time it once");
			times.Overall.Count.Should().Be(2);
			times.Overall.MedianSeconds.Should().Be(170, "(100 + 240) / 2: call 501 from its dispatch to the lifeguard's In Water, call 502 from when it was logged");
			times.Overall.Percentile90Seconds.Should().Be(240);
			times.NoInWaterStatus.Should().Be(1, "call 503 has no status at all");
			times.InWaterBeforeCall.Should().Be(1, "call 504");
			times.OverLimit.Should().Be(1, "call 505 took three hours");
			times.CallsNotRead.Should().Be(1, "call 506 was deleted");
			times.ByBeach.Select(g => (g.Key, g.Label, g.Stats.Count, g.Stats.MedianSeconds)).Should().Equal(("11", "North Beach", 1, (int?)100), ("12", "South Beach", 1, (int?)240));
			times.ByRecognized.Select(g => (g.Key, g.Label, g.Stats.MedianSeconds)).Should().Equal(("reported-by-public", "Reported by public", (int?)240), ("tower-scan", "Tower scan", (int?)100));
			BeachActivityService.NotTimed(times, CultureInfo.InvariantCulture).Select(n => n.Count).Should().Equal(1, 1, 1, 1, 1);

			var csv = _service.ToCsv(report, CultureInfo.InvariantCulture).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
			csv.Should().Contain("Time from call to water").And.Contain("Calls timed,2").And.Contain("Median time to water (seconds),170").And.Contain("Reports not linked to a call,1")
				.And.Contain("North Beach,1,100,100").And.Contain("Tower scan,1,100,100");
			_service.Html(report, new Department { Name = "Bay Lifeguards" }, CultureInfo.GetCultureInfo("en")).Should().Contain("Time from call to water").And.Contain("2:50").And.Contain("4:00");
		}

		[Test]
		public async Task Without_linked_calls_nothing_is_read_for_the_time_to_water()
		{
			await SeasonAsync();
			await RescuesAsync();

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.TimeToWater.ReportsWithoutCall.Should().Be(2);
			report.TimeToWater.Calls.Should().Be(0);
			report.TimeToWater.Overall.MedianSeconds.Should().BeNull();
			_attribution.VerifyNoOtherCalls();
			_customStates.VerifyNoOtherCalls();
		}

		[Test]
		public async Task The_same_dates_a_year_earlier_are_compared_by_beach_for_periods_up_to_366_days()
		{
			await SeasonAsync();
			await LogAsync("2026-07-10", 11, counts: new[] { ("drownings_guarded", "2"), ("drownings_unguarded", "1") });
			await LogAsync("2025-07-04", 11, counts: new[] { ("beach_attendance", "10000"), ("rescues_rip_current", "1"), ("drownings_guarded", "1") });
			await LogAsync("2025-07-05", 12, counts: new[] { ("beach_attendance", "9000") });
			await LogAsync("2025-08-01", 12, counts: new[] { ("beach_attendance", "99999") });

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.Totals.Drownings.Should().Be(3m);
			report.Totals.DrowningsGuarded.Should().Be(2m);
			report.Totals.DrowningsUnguarded.Should().Be(1m);
			var previous = report.PreviousYear;
			previous.Should().NotBeNull();
			(previous.From, previous.To).Should().Be((new DateTime(2025, 7, 1), new DateTime(2025, 7, 31)));
			previous.PreviousYear.Should().BeNull();
			previous.DailyLogs.Should().Be(2, "the August 2025 log is outside the dates");
			previous.Totals.Attendance.Should().Be(19000m);

			var summary = BeachActivityService.YearSummary(report, CultureInfo.InvariantCulture).ToDictionary(m => m.Label);
			BeachActivityService.Change(summary["Attendance"].Current, summary["Attendance"].Previous, summary["Attendance"].Kind, CultureInfo.InvariantCulture).Should().Be("+21.1 %");
			BeachActivityService.Change(summary["Rescues"].Current, summary["Rescues"].Previous, summary["Rescues"].Kind, CultureInfo.InvariantCulture).Should().Be("+400.0 %");
			(summary["Drownings, guarded"].Current, summary["Drownings, guarded"].Previous).Should().Be((2m, 1m));
			BeachActivityService.Change(summary["Drownings, unguarded"].Current, summary["Drownings, unguarded"].Previous, BeachActivityMeasureKind.Amount, CultureInfo.InvariantCulture).Should().Be("new");

			report.YearOverYear.Select(r => (r.Name, r.Current.Attendance, r.Previous.Attendance)).Should().Equal(("North Beach", 15000m, 10000m), ("South Beach", 8000m, 9000m));
			BeachActivityService.Change(8000m, 9000m, BeachActivityMeasureKind.Amount, CultureInfo.InvariantCulture).Should().Be("-11.1 %");

			var csv = _service.ToCsv(report, CultureInfo.InvariantCulture).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
			csv.Should().Contain("\"Drownings, guarded\",2").And.Contain("Compared with a year earlier").And.Contain("Attendance,23000,19000").And.Contain("Median time to water (seconds),,")
				.And.Contain(l => l.StartsWith("North Beach,15000,10000,3,1,", StringComparison.Ordinal));
			_service.Html(report, new Department(), CultureInfo.GetCultureInfo("en")).Should().Contain("Compared with a year earlier").And.Contain("2 guarded").And.Contain("1 unguarded");

			var longer = await _service.BuildAsync(Dept, Author, new DateTime(2025, 7, 1), July31, null);
			longer.PreviousYear.Should().BeNull("a period over 366 days is not compared");
			longer.YearOverYear.Should().BeEmpty();
		}

		[Test]
		public void Time_statistics_use_the_middle_and_the_nearest_rank()
		{
			BeachActivityTimeStats.Of(new int[0]).Should().BeEquivalentTo(new BeachActivityTimeStats { Count = 0 });
			(BeachActivityTimeStats.Of(new[] { 42 }).MedianSeconds, BeachActivityTimeStats.Of(new[] { 42 }).Percentile90Seconds).Should().Be(((int?)42, (int?)42));
			var four = BeachActivityTimeStats.Of(new[] { 4, 1, 3, 2 });
			(four.MedianSeconds, four.Percentile90Seconds).Should().Be(((int?)2, (int?)4), "the mean of 2 and 3, rounded down; rank ceil(3.6) = 4");
			var ten = BeachActivityTimeStats.Of(Enumerable.Range(1, 10));
			(ten.MedianSeconds, ten.Percentile90Seconds).Should().Be(((int?)5, (int?)9));
		}

		[Test]
		public async Task A_call_the_runner_cannot_read_is_left_out_of_the_time_to_water()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			await DefineAsync("rescue", UslaStatisticsService.WaterRescueTemplateKey);
			var logged = new DateTime(2026, 7, 4, 21, 20, 0, DateTimeKind.Utc);
			CallOn(601, logged);
			CallOn(602, logged);
			await RescueOnCallAsync(601, logged.AddMinutes(5), 11);
			await RescueOnCallAsync(602, logged.AddMinutes(6), 12);
			// The rescue report is visible (its station), but its call is outside the runner's dispatch area.
			_h.Authorization.Setup(a => a.CanReadSourceCallAsync(Author, Dept, It.Is<Call>(c => c.CallId == 602))).ReturnsAsync(false);
			_attribution.Setup(a => a.GetUnitStatesForCallsAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>())).ReturnsAsync(new Dictionary<int, List<UnitState>>
			{
				[601] = new List<UnitState> { new UnitState { UnitStateId = 1, UnitId = 1, State = (int)UnitStateTypes.OnScene, Timestamp = logged.AddSeconds(90) } },
				[602] = new List<UnitState> { new UnitState { UnitStateId = 2, UnitId = 2, State = (int)UnitStateTypes.OnScene, Timestamp = logged.AddSeconds(30) } }
			});
			_attribution.Setup(a => a.GetUnitDispatchesForCallsAsync(Dept, It.IsAny<IReadOnlyCollection<Call>>())).ReturnsAsync(new Dictionary<int, List<CallDispatchUnit>>
			{
				[601] = new List<CallDispatchUnit> { new CallDispatchUnit { CallId = 601, UnitId = 1, DispatchedOn = logged } },
				[602] = new List<CallDispatchUnit> { new CallDispatchUnit { CallId = 602, UnitId = 2, DispatchedOn = logged } }
			});

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			var times = report.TimeToWater;
			times.Calls.Should().Be(2);
			times.CallsNotRead.Should().Be(1, "call 602 is not readable to the runner");
			times.Overall.Count.Should().Be(1);
			times.Overall.MedianSeconds.Should().Be(90);
			times.ByBeach.Select(g => g.Key).Should().Equal("11");
			_attribution.Verify(a => a.GetUnitStatesForCallsAsync(Dept, It.Is<IReadOnlyCollection<Call>>(calls => calls.Any(c => c.CallId == 602))), Times.Never);
			BeachActivityService.NotTimed(times, CultureInfo.InvariantCulture).Should().Contain(n => n.Label.Contains("not visible to you") && n.Count == 1);
		}

		[Test]
		public async Task Every_pinned_version_is_checked_for_each_count_the_report_reads()
		{
			// Version 1 has no major medical aids count; version 2 adds it back.
			var created = await _h.Definitions.CreateAsync(Dept, Admin, new RecordDefinitionCreateInput { DefinitionKey = "tower-log", Name = "Tower log", TemplateKey = RecordTemplateCatalog.LifeguardDailyLogKey, JurisdictionProfileKey = "us" });
			var input = RecordDefinitionsService.ToDraftInput(created.Draft);
			input.LifecyclePreset = RmsLifecyclePreset.QuickEntry;
			foreach (var field in input.Schema.AllFields()) { field.RequiredToFinalize = false; field.Rules?.RemoveAll(r => r.Effect == RmsRuleEffect.Require); }
			var section = input.Schema.Sections.First(s => s.Fields.Any(f => f.Key == "medical_aids_major"));
			var removed = section.Fields.First(f => f.Key == "medical_aids_major");
			section.Fields.Remove(removed);
			await _h.Definitions.SaveDraftAsync(Dept, Admin, "tower-log", created.Draft.Version, created.Draft.RowVersion, input);
			await _h.PublishAsync("tower-log");
			await LogAsync("2026-07-04", 11, counts: new[] { ("beach_attendance", "100") });

			var draft = await _h.Definitions.OpenDraftAsync(Dept, Admin, "tower-log");
			var next = RecordDefinitionsService.ToDraftInput(draft);
			next.Schema.Sections.First(s => s.Key == section.Key).Fields.Add(removed);
			await _h.Definitions.SaveDraftAsync(Dept, Admin, "tower-log", draft.Version, draft.RowVersion, next);
			await _h.PublishAsync("tower-log");
			await LogAsync("2026-07-05", 11, counts: new[] { ("beach_attendance", "200"), ("medical_aids_major", "1") });

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.DailyLogs.Should().Be(2);
			report.Totals.MedicalAids.Should().Be(1m);
			report.MissingFields.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("Tower log", "medical_aids_major"),
				"a count the report sums is checked on every version a counted log is pinned to");
		}

		[Test]
		public async Task An_attendance_count_dated_another_day_stays_out_of_the_hours_and_the_heat_map()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			// The July 4 log carries a count taken on July 3 (14:00 local), the day before the period's first counted log.
			await LogAsync("2026-07-04", 11, extra: AttendanceRow(0, Utc(7, 3, 21), "900", "100").Concat(AttendanceRow(1, Utc(7, 4, 18), "800", "200")),
				counts: new[] { ("beach_attendance", "5000") });

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.ByHour[14].Counts.Should().Be(0, "the July 3 count is not part of the July 4 log's day");
			report.ByHour[11].Counts.Should().Be(1);
			report.AttendanceHeat.Select(c => (c.Weekday, c.Hour)).Should().Equal((5, 11));
		}

		[Test]
		public async Task A_station_filter_that_is_not_a_department_group_keeps_an_explicit_label()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);

			var unknown = await _service.BuildAsync(Dept, Author, July1, July31, 99);
			unknown.StationName.Should().Be("#99", "only a report without a filter covers all beaches");
			_service.ToCsv(unknown, CultureInfo.InvariantCulture).Should().NotContain("All beaches");

			// A removed station still named on its logs keeps that name.
			await LogAsync("2026-07-04", 98, counts: new[] { ("beach_attendance", "10") });
			var removed = await _service.BuildAsync(Dept, Author, July1, July31, 98);
			removed.StationName.Should().Be("South Beach");
		}

		[Test]
		public async Task Beaches_past_the_list_limit_are_counted_and_disclosed()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			for (var beach = 0; beach < BeachActivityReport.MaxBeaches + 2; beach++)
				await LogAsync("2026-07-04", 1000 + beach, counts: new[] { ("beach_attendance", "1") });

			var report = await _service.BuildAsync(Dept, Author, July1, July31, null);

			report.Totals.Attendance.Should().Be(BeachActivityReport.MaxBeaches + 2);
			report.Beaches.Should().HaveCount(BeachActivityReport.MaxBeaches);
			report.BeachesOmitted.Should().Be(2);
			BeachActivityService.Warnings(report, CultureInfo.InvariantCulture).Should().Contain(w => w.StartsWith("2 more beaches", StringComparison.Ordinal) && w.Contains("200"));
		}

		[Test]
		public void An_incomplete_year_earlier_is_named_in_every_output_and_shows_no_change()
		{
			var report = new BeachActivityReport
			{
				From = July1, To = July31, Available = true, Totals = new BeachActivityTotals { Attendance = 1250m, Logs = 1, Days = 1 },
				PreviousYear = new BeachActivityReport { From = July1.AddYears(-1), To = July31.AddYears(-1), Available = true, Truncated = true, Totals = new BeachActivityTotals { Attendance = 1000m, Logs = 1, Days = 1 } }
			};
			report.YearOverYear = BeachActivityService.YearOverYearRows(report, report.PreviousYear);

			BeachActivityService.ChangesComparable(report).Should().BeFalse();
			var warnings = BeachActivityService.Warnings(report, CultureInfo.InvariantCulture).ToList();
			warnings.Should().ContainSingle(w => w.Contains("year earlier") && w.Contains("50,000"));

			var csv = _service.ToCsv(report, CultureInfo.InvariantCulture).TrimStart('﻿').Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
			var notes = csv.IndexOf("Notes");
			notes.Should().BeGreaterThan(0, "the CSV carries the report's notes in their own section");
			csv[notes + 1].Should().Contain("year earlier");
			csv.IndexOf("Summary").Should().BeGreaterThan(notes);

			var html = _service.Html(report, new Department(), CultureInfo.GetCultureInfo("en"));
			html.Should().Contain("year earlier stopped after").And.NotContain("+25.0 %");

			report.PreviousYear.Truncated = false;
			BeachActivityService.ChangesComparable(report).Should().BeTrue();
			_service.Html(report, new Department(), CultureInfo.GetCultureInfo("en")).Should().Contain("+25.0 %");
		}

		/// <summary>
		/// PR #597 review: a beach left out of one period's list by beach (past MaxBeaches) is not known in that period. Treated as zero it
		/// read "new" (or -100 %); its count and change are now unknown. A beach missing from a period that listed every beach did have none.
		/// </summary>
		[Test]
		public void A_beach_past_one_periods_list_by_beach_has_no_count_or_change_there()
		{
			BeachActivityBeach Beach(string key, string name, decimal attendance) =>
				new BeachActivityBeach { Key = key, Name = name, Totals = new BeachActivityTotals { Attendance = attendance, Rescues = 2m, Logs = 1, Days = 1 } };
			var previous = new BeachActivityReport
			{
				From = July1.AddYears(-1), To = July31.AddYears(-1), Available = true, BeachesOmitted = 3,
				Beaches = { Beach("1", "North", 400m), Beach("3", "East", 200m) }, Totals = new BeachActivityTotals { Attendance = 1500m, Logs = 5, Days = 5 }
			};
			var report = new BeachActivityReport
			{
				From = July1, To = July31, Available = true, PreviousYear = previous,
				Beaches = { Beach("1", "North", 500m), Beach("2", "South", 300m) }, Totals = new BeachActivityTotals { Attendance = 800m, Logs = 2, Days = 2 }
			};
			report.YearOverYear = BeachActivityService.YearOverYearRows(report, previous);
			var rows = report.YearOverYear.ToDictionary(r => r.Name);

			(rows["North"].CurrentKnown, rows["North"].PreviousKnown).Should().Be((true, true));
			BeachActivityService.YearValue(rows["North"], false, b => b.Attendance).Should().Be(400m);
			rows["South"].PreviousKnown.Should().BeFalse("the year earlier listed only some beaches, and not this one");
			BeachActivityService.YearValue(rows["South"], false, b => b.Attendance).Should().BeNull();
			BeachActivityService.Change(BeachActivityService.YearValue(rows["South"], true, b => b.Attendance), BeachActivityService.YearValue(rows["South"], false, b => b.Attendance),
				BeachActivityMeasureKind.Amount, CultureInfo.InvariantCulture).Should().Be("—");
			rows["East"].CurrentKnown.Should().BeTrue("this period listed every beach, so East had no logs in it");
			BeachActivityService.YearValue(rows["East"], true, b => b.Attendance).Should().Be(0m);

			BeachActivityService.ChangesComparable(report).Should().BeTrue("the period totals are complete either way");
			var csv = _service.ToCsv(report, CultureInfo.InvariantCulture).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
			csv.Should().Contain(l => l.StartsWith("South,300,,2,,", StringComparison.Ordinal)).And.Contain(l => l.StartsWith("East,0,200,", StringComparison.Ordinal));
			var html = _service.Html(report, new Department(), CultureInfo.GetCultureInfo("en"));
			html.Should().Contain("<td>South</td><td class=\"n\">300</td><td class=\"n\">—</td>").And.NotContain(">new<");
		}

		/// <summary>
		/// PR #597 review: a period whose scan stopped at the record limit may not list a beach whose logs were never read. Such a beach is
		/// unknown in that period, not zero; a beach the period did list keeps its counts.
		/// </summary>
		[Test]
		public void A_beach_missing_from_a_period_that_stopped_at_the_record_limit_is_unknown_there()
		{
			BeachActivityBeach Beach(string key, string name, decimal attendance) =>
				new BeachActivityBeach { Key = key, Name = name, Totals = new BeachActivityTotals { Attendance = attendance, Logs = 1, Days = 1 } };
			var previous = new BeachActivityReport { From = July1.AddYears(-1), To = July31.AddYears(-1), Available = true, Truncated = true, Beaches = { Beach("1", "North", 400m) } };
			var report = new BeachActivityReport { From = July1, To = July31, Available = true, PreviousYear = previous, Beaches = { Beach("1", "North", 500m), Beach("2", "South", 300m) } };

			var rows = BeachActivityService.YearOverYearRows(report, previous).ToDictionary(r => r.Name);

			rows["North"].PreviousKnown.Should().BeTrue("a listed beach keeps the counts that were read");
			rows["South"].PreviousKnown.Should().BeFalse("the year earlier stopped before reading every log, so South may have had some");
			BeachActivityService.YearValue(rows["South"], false, b => b.Attendance).Should().BeNull();
			rows["South"].CurrentKnown.Should().BeTrue();

			report.Truncated = true;
			previous.Truncated = false;
			var reversed = BeachActivityService.YearOverYearRows(report, previous).ToDictionary(r => r.Name);
			reversed["South"].PreviousKnown.Should().BeTrue("a complete year earlier without South had none there");
			BeachActivityService.YearValue(reversed["South"], false, b => b.Attendance).Should().Be(0m);
		}

		[Test]
		public void A_complete_report_has_no_notes_section_in_the_csv()
		{
			var report = new BeachActivityReport { From = July1, To = July31, Available = true };

			_service.ToCsv(report, CultureInfo.InvariantCulture).Should().NotContain("Notes");
		}

		[TestCase(null, "—")]
		[TestCase(0, "0:00")]
		[TestCase(65, "1:05")]
		[TestCase(3725, "1:02:05")]
		[TestCase(-25, "-0:25")]
		public void Durations_read_as_minutes_and_seconds(int? seconds, string expected) => BeachActivityService.Duration(seconds, CultureInfo.InvariantCulture).Should().Be(expected);

		[Test]
		public void Changes_are_percent_for_counts_and_signed_times_for_times()
		{
			var c = CultureInfo.InvariantCulture;
			BeachActivityService.Change(110m, 100m, BeachActivityMeasureKind.Amount, c).Should().Be("+10.0 %");
			BeachActivityService.Change(90m, 100m, BeachActivityMeasureKind.Rate, c).Should().Be("-10.0 %");
			BeachActivityService.Change(100m, 100m, BeachActivityMeasureKind.Amount, c).Should().Be("0.0 %");
			BeachActivityService.Change(5m, 0m, BeachActivityMeasureKind.Amount, c).Should().Be("new");
			BeachActivityService.Change(0m, 0m, BeachActivityMeasureKind.Amount, c).Should().Be("—");
			BeachActivityService.Change(null, 3m, BeachActivityMeasureKind.Rate, c).Should().Be("—");
			BeachActivityService.Change(95m, 120m, BeachActivityMeasureKind.Seconds, c).Should().Be("-0:25");
			BeachActivityService.Change(130m, 120m, BeachActivityMeasureKind.Seconds, c).Should().Be("+0:10");
			BeachActivityService.Change(130m, null, BeachActivityMeasureKind.Seconds, c).Should().Be("—");
		}
	}
}
