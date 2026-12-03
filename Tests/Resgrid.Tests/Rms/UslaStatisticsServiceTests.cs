using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services.Records;
using static Resgrid.Tests.Rms.RmsDefinitionHarness;

namespace Resgrid.Tests.Rms
{
	/// <summary>
	/// Lifeguard use case G4: the USLA annual statistics sum the finalized lifeguard daily logs of a calendar year (the log's own date
	/// decides the year), break them down by beach, and count the individual incident reports alongside as a check, never into the totals.
	/// </summary>
	[TestFixture]
	public class UslaStatisticsServiceTests
	{
		private RmsDefinitionHarness _h;
		private Mock<IRecordsCutoverService> _cutover;
		private UslaStatisticsService _service;
		private Mock<IScheduledTasksService> _tasks;
		private Mock<IUsersService> _users;
		private Mock<IPdfProvider> _pdf;
		private int _year;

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
			_tasks = new Mock<IScheduledTasksService>();
			_users = new Mock<IUsersService>();
			_pdf = new Mock<IPdfProvider>();
			_service = new UslaStatisticsService(_h.Definitions, _h.Records, _h.Store.RecordsRepo.Object, _h.Defs.ValuesRepo.Object, _h.Defs.GroupsRepo.Object, _h.Authorization.Object, _cutover.Object,
				_h.Departments.Object, _h.Groups.Object, _tasks.Object, _users.Object, Mock.Of<IUserProfileService>(), _pdf.Object);
			_year = DateTime.UtcNow.Year - 1;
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

		private Task LogAsync(string date, int beach, bool finalize = true, DateTime? startedOn = null, params (string Field, string Value)[] counts) =>
			RecordAsync("tower-log", startedOn ?? DateTime.Parse(date + "T18:00:00Z", CultureInfo.InvariantCulture).ToUniversalTime(), finalize,
				new[] { Value("log", "log_date", date), Reference("log", "beach", beach.ToString(CultureInfo.InvariantCulture), "group") }
					.Concat(counts.Select(c => Value("usla", c.Field, c.Value))).ToArray());

		private static UslaStatisticsCategory Category(UslaAnnualStatistics s, string key) => s.Categories.Single(c => c.Key == key);

		[Test]
		public async Task Totals_sum_the_finalized_daily_logs_dated_in_the_year_and_break_them_down_by_beach()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			await LogAsync($"{_year}-07-04", 11, counts: new[] { ("beach_attendance", "12000"), ("rescues_rip_current", "3"), ("preventive_actions", "40") });
			await LogAsync($"{_year}-07-05", 12, counts: new[] { ("beach_attendance", "8000"), ("rescues_rip_current", "1"), ("rescues_surf", "2") });
			// Dated December 31 but started (entered) in January: the log's own date decides the year.
			await LogAsync($"{_year}-12-31", 11, startedOn: new DateTime(_year + 1, 1, 3, 17, 0, 0, DateTimeKind.Utc), counts: new[] { ("beach_attendance", "500") });
			await LogAsync($"{_year + 1}-01-02", 11, counts: new[] { ("beach_attendance", "99999") });
			await LogAsync($"{_year}-08-01", 12, finalize: false, counts: new[] { ("beach_attendance", "77777") });

			var stats = await _service.BuildAsync(Dept, Author, _year);

			stats.Available.Should().BeTrue();
			stats.YearToDate.Should().BeFalse();
			stats.ThroughDate.Should().Be(new DateTime(_year, 12, 31));
			stats.DailyLogs.Should().Be(3, "the next year's log is outside the period and the draft is not finalized");
			stats.DraftLogs.Should().Be(1);
			stats.Categories.Select(c => c.Key).Should().Equal(RecordTemplateCatalog.LifeguardUslaCountFields.Select(f => f.Key));
			Category(stats, "beach_attendance").Total.Should().Be(20500m);
			Category(stats, "rescues_rip_current").Total.Should().Be(4m);
			Category(stats, "rescues_surf").Total.Should().Be(2m);
			Category(stats, "preventive_actions").Total.Should().Be(40m);
			Category(stats, "beach_attendance").UslaLabel.Should().Be("Beach Attendance");
			Category(stats, "beach_attendance").FromReports.Should().BeNull("no report kind counts attendance");

			stats.Beaches.Select(b => b.Name).Should().Equal("North Beach", "South Beach");
			stats.Beaches[0].DailyLogs.Should().Be(2);
			stats.Beaches[0].Totals["beach_attendance"].Should().Be(12500m);
			stats.Beaches[1].Totals["rescues_surf"].Should().Be(2m);
			UslaStatisticsService.Warnings(stats, CultureInfo.InvariantCulture).Should().ContainSingle(w => w.Contains("not finalized"));
		}

		[Test]
		public async Task Individual_reports_are_counted_as_a_check_and_never_added_to_the_totals()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			await DefineAsync("rescue", UslaStatisticsService.WaterRescueTemplateKey);
			await DefineAsync("medical", UslaStatisticsService.MedicalAidTemplateKey);
			await DefineAsync("drowning", UslaStatisticsService.DrowningTemplateKey);
			var when = new DateTime(_year, 7, 4, 20, 0, 0, DateTimeKind.Utc);
			await LogAsync($"{_year}-07-04", 11, counts: new[] { ("rescues_rip_current", "3"), ("medical_aids_major", "1") });

			await RecordAsync("rescue", when, true, Value("incident", "occurred_at", when.ToString("O")), Value("circumstances", "cause", "rip-current"), Value("response", "victims", "2"));
			await RecordAsync("rescue", when, true, Value("incident", "occurred_at", when.ToString("O")), Value("circumstances", "cause", "surf"));
			await RecordAsync("rescue", when, false, Value("incident", "occurred_at", when.ToString("O")), Value("circumstances", "cause", "surf"));
			await RecordAsync("rescue", when, true, Value("incident", "occurred_at", new DateTime(_year + 1, 2, 1, 0, 0, 0, DateTimeKind.Utc).ToString("O")), Value("circumstances", "cause", "surf"));
			await RecordAsync("medical", when, true, Value("incident", "occurred_at", when.ToString("O")), Value("aid", "severity", "major"));
			await RecordAsync("medical", when, true, Value("incident", "occurred_at", when.ToString("O")), Value("aid", "severity", "minor"));
			await RecordAsync("drowning", when, true, Value("incident", "occurred_at", when.ToString("O")), Value("incident", "guarded", "unguarded-area"), Value("incident", "outcome", "fatal"));
			await RecordAsync("drowning", when, true, Value("incident", "occurred_at", when.ToString("O")), Value("incident", "guarded", "guarded-area-in-guarded-hours"), Value("incident", "outcome", "survived"));

			var stats = await _service.BuildAsync(Dept, Author, _year);

			Category(stats, "rescues_rip_current").Total.Should().Be(3m, "totals come from the logs only");
			Category(stats, "rescues_rip_current").FromReports.Should().Be(2m, "two victims in one rescue report");
			Category(stats, "rescues_surf").FromReports.Should().Be(1m, "the draft and the next year's report are not counted");
			Category(stats, "rescues_scuba").FromReports.Should().Be(0m, "the department has water rescue reports, none for scuba");
			Category(stats, "medical_aids_major").FromReports.Should().Be(1m);
			Category(stats, "medical_aids_minor").FromReports.Should().Be(1m);
			Category(stats, "drownings_unguarded").FromReports.Should().Be(1m);
			Category(stats, "drownings_guarded").FromReports.Should().Be(0m, "a survivor is not a drowning");
			Category(stats, "lost_found_persons").FromReports.Should().BeNull("the department has no lost and found definition");
			Category(stats, "boat_rescues").FromReports.Should().BeNull();
		}

		[Test]
		public async Task Without_a_lifeguard_daily_log_or_with_Records_off_nothing_is_offered()
		{
			(await _service.IsAvailableAsync(Dept)).Should().BeFalse();
			var empty = await _service.BuildAsync(Dept, Author, _year);
			empty.Available.Should().BeFalse();
			empty.Categories.Should().HaveCount(RecordTemplateCatalog.LifeguardUslaCountFields.Count);

			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			(await _service.IsAvailableAsync(Dept)).Should().BeTrue();

			_cutover.Setup(c => c.GetModuleStateAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new RecordsModuleState { DepartmentId = Dept, FlagEnabled = false });
			(await _service.IsAvailableAsync(Dept)).Should().BeFalse();
		}

		[Test]
		public async Task Running_needs_the_Record_report_permission_and_a_past_or_current_year()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			_h.Authorization.Setup(a => a.HasPermissionAsync("visitor", Dept, It.IsAny<PermissionTypes>())).ReturnsAsync(false);
			Func<Task> visitor = () => _service.BuildAsync(Dept, "visitor", _year);
			await visitor.Should().ThrowAsync<UnauthorizedAccessException>();

			Func<Task> future = () => _service.BuildAsync(Dept, Author, DateTime.UtcNow.Year + 2);
			await future.Should().ThrowAsync<ArgumentOutOfRangeException>();
			Func<Task> ancient = () => _service.BuildAsync(Dept, Author, 1999);
			await ancient.Should().ThrowAsync<ArgumentOutOfRangeException>();
		}

		[Test]
		public async Task Group_scoped_runners_are_told_their_totals_may_be_incomplete()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			_h.Authorization.Setup(a => a.IsGroupScopedAsync(Dept)).ReturnsAsync(true);
			_h.Authorization.Setup(a => a.GetVisibleGroupIdsAsync(Author, Dept)).ReturnsAsync(new List<int> { 11 });

			var stats = await _service.BuildAsync(Dept, Author, _year);

			stats.GroupScoped.Should().BeTrue();
			UslaStatisticsService.Warnings(stats, CultureInfo.InvariantCulture).Should().Contain(w => w.Contains("stations your role covers"));
		}

		[Test]
		public async Task Csv_lists_every_category_then_each_beach_and_guards_formulas()
		{
			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			await LogAsync($"{_year}-07-04", 11, counts: new[] { ("beach_attendance", "12000"), ("boat_vessel_value", "25000.50") });

			var stats = await _service.BuildAsync(Dept, Author, _year);
			var csv = _service.ToCsv(stats, CultureInfo.InvariantCulture);
			var lines = csv.TrimStart('﻿').Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

			lines[0].Should().Be("USLA category,Field,Total,Individual reports");
			lines.Should().Contain(l => l.StartsWith("Beach Attendance,", StringComparison.Ordinal) && l.Contains(",12000,"));
			lines.Should().Contain(l => l.StartsWith("Boat - Vessel Value,", StringComparison.Ordinal) && l.Contains("25000.5"));
			lines.Should().Contain(l => l.StartsWith("North Beach,1,12000,", StringComparison.Ordinal));
			lines.Count(l => !string.IsNullOrEmpty(l)).Should().Be(1 + RecordTemplateCatalog.LifeguardUslaCountFields.Count + 2);

			var html = _service.Html(stats, new Department { Name = "Bay <Lifeguards>" }, CultureInfo.GetCultureInfo("en"));
			html.Should().Contain("Bay &lt;Lifeguards&gt;").And.Contain("Beach Attendance").And.Contain("does not submit");
		}

		[Test]
		public async Task A_scheduled_delivery_checks_the_task_and_the_subscriber_then_mails_a_pdf()
		{
			var task = new ScheduledTask { ScheduledTaskId = 5, DepartmentId = Dept, UserId = Author, Active = true, TaskType = (int)TaskTypes.ReportDelivery, Data = ((int)ReportTypes.UslaAnnualStatistics).ToString(CultureInfo.InvariantCulture) };
			_tasks.Setup(t => t.GetScheduledTaskByIdAsync(5)).ReturnsAsync(task);
			_h.Departments.Setup(d => d.GetDepartmentMemberAsync(Author, Dept, true)).ReturnsAsync(new DepartmentMember { DepartmentId = Dept, UserId = Author });
			_users.Setup(u => u.GetUserById(Author, true)).Returns(new Resgrid.Model.Identity.IdentityUser { Id = Author, Email = "chief@example.com" });
			_pdf.Setup(p => p.ConvertHtmlToPdf(It.IsAny<string>())).Returns(System.Text.Encoding.ASCII.GetBytes("%PDF-1.7 test"));

			Func<Task> unavailable = () => _service.BuildScheduledAsync(new ScheduledTask { ScheduledTaskId = 5, DepartmentId = Dept, UserId = Author });
			await unavailable.Should().ThrowAsync<UslaStatisticsUnavailableException>("the department has no lifeguard daily log yet");

			await DefineAsync("tower-log", RecordTemplateCatalog.LifeguardDailyLogKey);
			var mail = await _service.BuildScheduledAsync(new ScheduledTask { ScheduledTaskId = 5, DepartmentId = Dept, UserId = Author });
			mail.To.Should().Be("chief@example.com");
			mail.AttachmentName.Should().StartWith("usla-statistics-").And.EndWith(".pdf");
			mail.AttachmentData.Should().NotBeEmpty();

			Func<Task> otherSubscriber = () => _service.BuildScheduledAsync(new ScheduledTask { ScheduledTaskId = 5, DepartmentId = Dept, UserId = "someone-else" });
			await otherSubscriber.Should().ThrowAsync<UnauthorizedAccessException>();
			task.Data = ((int)ReportTypes.ErtManagement).ToString(CultureInfo.InvariantCulture);
			Func<Task> otherReport = () => _service.BuildScheduledAsync(new ScheduledTask { ScheduledTaskId = 5, DepartmentId = Dept, UserId = Author });
			await otherReport.Should().ThrowAsync<UnauthorizedAccessException>();
		}

		[TestCase(2027, 1, 15, 2026)]
		[TestCase(2027, 2, 1, 2027)]
		[TestCase(2026, 12, 31, 2026)]
		public void A_January_delivery_covers_the_year_just_ended(int year, int month, int day, int expected)
		{
			_service.ScheduledYear(new DateTime(year, month, day)).Should().Be(expected);
		}
	}
}
