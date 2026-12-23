using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Localization.Areas.User.ActivityPoints;
using Resgrid.Localization.Areas.User.ResponseObjectives;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Profile;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 pack reports: the scheduled deliveries (ReportTypes 22 and 23) and who may receive them, the program year a delivery covers,
	/// the files' wording (how often an objective was met, never compliance; the not-legal-advice notice with the preset's source), and the
	/// localized text every enum and preset name needs in the ten languages.
	/// </summary>
	[TestFixture]
	public class ShiftPackReportsTests
	{
		private static readonly string[] Languages = { "en", "ar", "de", "el", "es", "fr", "it", "pl", "sv", "uk" };

		[TestCase(2027, 1, 10, 1, 2026)]
		[TestCase(2027, 2, 1, 1, 2027)]
		[TestCase(2026, 7, 15, 7, 2025)]
		[TestCase(2026, 8, 1, 7, 2026)]
		[TestCase(2026, 6, 30, 7, 2025)]
		public void A_delivery_in_the_first_month_of_a_program_year_covers_the_year_just_ended(int y, int m, int d, int startMonth, int expected)
		{
			ShiftPackScheduledReportService.DeliveryYear(new DateTime(y, m, d), startMonth).Should().Be(expected);
		}

		[Test]
		public void Only_report_types_22_and_23_are_pack_reports()
		{
			((int)ReportTypes.VolunteerServiceCredit).Should().Be(22);
			((int)ReportTypes.ResponseObjectives).Should().Be(23);
			ShiftPackScheduledReportService.IsPackReport("22").Should().BeTrue();
			ShiftPackScheduledReportService.IsPackReport("23").Should().BeTrue();
			ShiftPackScheduledReportService.IsPackReport("21").Should().BeFalse();
			ShiftPackScheduledReportService.IsPackReport(null).Should().BeFalse();
		}

		// ---------------------------------------------------------------- who may receive them

		private const int Dept = 63;
		private const string User = "U1";

		private static ShiftPackScheduledReportService Scheduled(Mock<IShiftPacksService> packs) => new ShiftPackScheduledReportService(packs.Object,
			Mock.Of<IActivityPointsService>(), Mock.Of<IResponseObjectivesService>(), Mock.Of<IScheduledTasksService>(), Mock.Of<IUsersService>(),
			Mock.Of<IUserProfileService>(), ActiveMember(), Mock.Of<IPdfProvider>());

		/// <summary>The subscriber is an active member (CanReceiveScheduledAsync applies the delivery's membership rule).</summary>
		private static IDepartmentsService ActiveMember() => Mock.Of<IDepartmentsService>(d =>
			d.GetDepartmentMemberAsync(User, Dept, true) == Task.FromResult(new DepartmentMember { DepartmentId = Dept, UserId = User }));

		private static Mock<IShiftPacksService> Packs(bool activityOn, bool objectivesOn, ShiftPackAccess access)
		{
			var packs = new Mock<IShiftPacksService>();
			packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.ActivityPoints)).ReturnsAsync(activityOn);
			packs.Setup(p => p.IsPackEnabledAsync(Dept, ShiftPackKeys.ResponseObjectives)).ReturnsAsync(objectivesOn);
			packs.Setup(p => p.GetAccessAsync(Dept, User)).ReturnsAsync(access);
			return packs;
		}

		[Test]
		public async Task The_service_credit_report_goes_to_points_managers_while_the_pack_is_on()
		{
			var manager = new ShiftPackAccess { IsMember = true, ActivityPoints = true, CanManageActivityPoints = true };
			(await Scheduled(Packs(true, true, manager)).CanReceiveScheduledAsync(Dept, User, ReportTypes.VolunteerServiceCredit)).Should().BeTrue();
			(await Scheduled(Packs(false, true, manager)).CanReceiveScheduledAsync(Dept, User, ReportTypes.VolunteerServiceCredit)).Should().BeFalse();
			(await Scheduled(Packs(true, true, new ShiftPackAccess { IsMember = true, ActivityPoints = true })).CanReceiveScheduledAsync(Dept, User, ReportTypes.VolunteerServiceCredit))
				.Should().BeFalse("a member who only sees their own points gets no department report");
			(await Scheduled(Packs(true, true, manager)).CanReceiveScheduledAsync(Dept, User, ReportTypes.ResponseObjectives)).Should().BeFalse("not a department admin");
		}

		[Test]
		public async Task The_response_objectives_report_goes_to_department_admins_while_the_pack_is_on()
		{
			var admin = new ShiftPackAccess { IsMember = true, IsDepartmentAdmin = true, ResponseObjectives = true };
			(await Scheduled(Packs(true, true, admin)).CanReceiveScheduledAsync(Dept, User, ReportTypes.ResponseObjectives)).Should().BeTrue();
			(await Scheduled(Packs(true, false, admin)).CanReceiveScheduledAsync(Dept, User, ReportTypes.ResponseObjectives)).Should().BeFalse();
			(await Scheduled(Packs(true, true, new ShiftPackAccess { IsMember = false, IsDepartmentAdmin = true, ResponseObjectives = true }))
				.CanReceiveScheduledAsync(Dept, User, ReportTypes.ResponseObjectives)).Should().BeFalse();
			(await Scheduled(Packs(true, true, admin)).CanReceiveScheduledAsync(Dept, User, ReportTypes.WorkforceLaborHours)).Should().BeFalse();
		}

		[Test]
		public async Task A_queued_delivery_that_is_no_longer_a_pack_report_is_refused()
		{
			var tasks = new Mock<IScheduledTasksService>();
			tasks.Setup(t => t.GetScheduledTaskByIdAsync(9)).ReturnsAsync(new ScheduledTask
			{
				ScheduledTaskId = 9, DepartmentId = Dept, UserId = User, TaskType = (int)TaskTypes.ReportDelivery, Data = "21", Active = true
			});
			var service = new ShiftPackScheduledReportService(Packs(true, true, new ShiftPackAccess()).Object, Mock.Of<IActivityPointsService>(), Mock.Of<IResponseObjectivesService>(),
				tasks.Object, Mock.Of<IUsersService>(), Mock.Of<IUserProfileService>(), Mock.Of<IDepartmentsService>(), Mock.Of<IPdfProvider>());

			var act = () => service.BuildScheduledAsync(new ScheduledTask { ScheduledTaskId = 9, DepartmentId = Dept, UserId = User });

			(await act.Should().ThrowAsync<ShiftPackException>()).Which.StatusCode.Should().Be(403);
		}

		// ---------------------------------------------------------------- the files

		[TestCase("en")]
		[TestCase("de")]
		[TestCase("fr")]
		public void The_objectives_files_say_how_often_and_never_claim_compliance(string language)
		{
			var culture = CultureInfo.GetCultureInfo(language);
			var report = new ResponseObjectivesReport
			{
				From = new DateTime(2026, 1, 1), To = new DateTime(2026, 1, 31), Calls = 10, SetName = "Set", PresetKey = ResponseObjectivePresets.Nfpa1710Style,
				Results = new List<ResponseObjectiveResult>
				{
					new() { Key = "t", Name = "Turnout", Metric = 2, Seconds = 80, TargetPercent = 90m, CallsInScope = 10, Samples = 10, MetCount = 7, MetPercent = 70m, TimeAtTargetSeconds = 100 },
					new() { Key = "s", Name = "Rural", Metric = 6, Seconds = 840, TargetPercent = 80m, MinimumStaff = 4, CallsInScope = 2, Samples = 2, NeverAssembled = 1, MetCount = 1, MetPercent = 50m }
				}
			};

			var html = ShiftPackReportDocuments.ResponseObjectivesHtml(report, new Department { Name = "Station 9" }, culture);
			var csv = ShiftPackReportDocuments.ResponseObjectivesCsv(report, culture);

			// The legal notice itself says the report is not a statement of compliance; everything before it never uses the word.
			var results = html.Substring(0, html.IndexOf("<p class=\"notice\">", StringComparison.Ordinal));
			foreach (var text in new[] { results, csv })
				text.Should().NotContainEquivalentOf("complian").And.NotContainEquivalentOf("konform").And.NotContainEquivalentOf("conformité");
			html.Should().Contain(System.Net.WebUtility.HtmlEncode(ShiftPackReportDocuments.ResponseObjectivesLegalNotice(ResponseObjectivePresets.Nfpa1710Style, culture)));
			if (language == "en")
			{
				html.Should().Contain("Met the objective 70% of the time (target 90%).").And.Contain("1:20 for 90% of calls").And.Contain("1 calls never reached the staff minimum");
				csv.Split("\r\n")[1].Should().StartWith("\"Turnout\",");
			}
		}

		[Test]
		public void Every_legal_notice_says_it_is_not_legal_advice_and_names_the_presets_source()
		{
			var en = CultureInfo.GetCultureInfo("en");

			var points = ShiftPackReportDocuments.ActivityPointsLegalNotice(ActivityPointsPresets.LosapStyle, en);
			points.Should().Contain("not legal advice").And.Contain("§217(c)");
			ShiftPackReportDocuments.ActivityPointsLegalNotice(ActivityPointsPresets.Custom, en).Should().NotContain("Preset source");
			ShiftPackReportDocuments.ResponseObjectivesLegalNotice(ResponseObjectivePresets.Nfpa1720Style, en).Should().Contain("not legal advice").And.Contain("NFPA 1720");
			ShiftPackReportDocuments.ResponseObjectivesLegalNotice(ResponseObjectivePresets.Nfpa1710Style, CultureInfo.GetCultureInfo("de")).Should().Contain("keine Rechtsberatung")
				.And.Contain("NFPA 1710");
		}

		[Test]
		public void The_service_credit_csv_has_one_row_per_member_and_category_with_invariant_numbers()
		{
			var program = ActivityPointsPresets.Build(ActivityPointsPresets.LosapStyle);
			var member = ActivityPointsEngine.Calculate(program, new Dictionary<string, decimal> { ["drills"] = 25m, ["training"] = 2.5m }, 0, "u", "=Pat, \"Sam\"");
			var report = new ActivityPointsReport
			{
				Year = 2026, Start = new DateTime(2026, 1, 1), End = new DateTime(2027, 1, 1), Threshold = 50m, Categories = program.Categories, Members = { member }
			};

			var lines = ShiftPackReportDocuments.ActivityPointsCsv(report, CultureInfo.GetCultureInfo("de")).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

			lines.Should().HaveCount(1 + program.Categories.Count);
			lines[0].Should().StartWith("\"Mitglied\",");
			lines.Should().Contain(l => l.Contains("\"2.5\",,\"2.5\",\"2.5\",") && l.EndsWith(",\"2026-01-01/2026-12-31\",\"Ja\","));
			lines[1].Should().StartWith("\"'=Pat, \"\"Sam\"\"\",", "a name is quoted and cannot run as a formula");
		}

		[Test]
		public void The_service_credit_page_marks_capped_categories_and_carries_the_notice()
		{
			var program = ActivityPointsPresets.Build(ActivityPointsPresets.LosapStyle);
			var report = new ActivityPointsReport
			{
				Year = 2026, Start = new DateTime(2026, 1, 1), End = new DateTime(2027, 1, 1), Threshold = 50m, PresetKey = program.PresetKey, Categories = program.Categories,
				Members = { ActivityPointsEngine.Calculate(program, new Dictionary<string, decimal> { ["drills"] = 25m }, 0, "u", "<b>Pat</b>") }, YearInProgress = true
			};

			var html = ShiftPackReportDocuments.ActivityPointsHtml(report, new Department { Name = "Dept" }, CultureInfo.GetCultureInfo("en"));

			html.Should().Contain("20 *").And.Contain("&lt;b&gt;Pat&lt;/b&gt;").And.NotContain("<b>Pat</b>");
			html.Should().Contain("not legal advice").And.Contain("still in progress").And.Contain("Resgrid calculates; your department confirms.");
		}

		// ---------------------------------------------------------------- text

		[Test]
		public void Every_enum_preset_and_error_has_text_in_every_language()
		{
			var keys = new List<string>();
			keys.AddRange(Enum.GetNames<ActivityKinds>().Select(n => "Kind." + n));
			keys.AddRange(Enum.GetNames<ActivityCreditUnits>().Select(n => "Unit." + n));
			keys.AddRange(Enum.GetNames<ActivityCreditSourceKinds>().Select(n => "Source." + n));
			keys.AddRange(Enum.GetNames<ActivityCorrectionStates>().Select(n => "State." + n));
			keys.AddRange(Enum.GetNames<ActivityPointsModes>().Select(n => "Mode." + n));
			keys.AddRange(ActivityPointsPresets.All.Select(p => "Preset." + p + ".Title"));
			foreach (var preset in ActivityPointsPresets.All)
				keys.AddRange(ActivityPointsPresets.Build(preset).Categories.Select(c => "Preset." + preset + "." + c.Key));
			keys.AddRange(new[] { "Preset.losap-style.Source", "Preset.DefaultName", "LegalNotice", "ScheduleName", "ScheduleUnavailable", "Error.Generic" });

			var objectiveKeys = new List<string>();
			objectiveKeys.AddRange(Enum.GetNames<ResponseObjectiveMetrics>().Select(n => "Metric." + n));
			foreach (var preset in ResponseObjectivePresets.All)
			{
				objectiveKeys.Add("Preset." + preset + ".Title");
				objectiveKeys.Add("Preset." + preset + ".Name");
				objectiveKeys.AddRange(ResponseObjectivePresets.Build(preset).Objectives.Select(o => "Preset." + preset + "." + o.Key));
			}
			objectiveKeys.AddRange(new[] { "Preset.nfpa-1710-style.Source", "Preset.nfpa-1720-style.Source", "LegalNotice", "MetSentenceFormat", "ScheduleName", "Error.Generic" });

			var neutralPoints = KeysIn(typeof(Resgrid.Localization.Areas.User.ActivityPoints.ActivityPoints), CultureInfo.InvariantCulture);
			var neutralObjectives = KeysIn(typeof(Resgrid.Localization.Areas.User.ResponseObjectives.ResponseObjectives), CultureInfo.InvariantCulture);
			keys.Except(neutralPoints).Should().BeEmpty("every activity points enum, preset and notice has text");
			objectiveKeys.Except(neutralObjectives).Should().BeEmpty("every response objectives metric, preset and notice has text");
			foreach (var language in Languages)
			{
				var culture = CultureInfo.GetCultureInfo(language);
				neutralPoints.Except(KeysIn(typeof(Resgrid.Localization.Areas.User.ActivityPoints.ActivityPoints), culture)).Should().BeEmpty("activity points text is missing in " + language);
				neutralObjectives.Except(KeysIn(typeof(Resgrid.Localization.Areas.User.ResponseObjectives.ResponseObjectives), culture))
					.Should().BeEmpty("response objectives text is missing in " + language);
			}
		}

		/// <summary>The keys of one language's own resources (no fallback to the neutral ones).</summary>
		private static HashSet<string> KeysIn(Type marker, CultureInfo culture)
		{
			var resources = new System.Resources.ResourceManager(marker.FullName!, marker.Assembly).GetResourceSet(culture, true, false);
			return resources == null
				? new HashSet<string>()
				: resources.Cast<System.Collections.DictionaryEntry>().Select(e => (string)e.Key).ToHashSet(StringComparer.Ordinal);
		}

		[Test]
		public void Preset_names_follow_the_readers_language()
		{
			var points = new ActivityPointsService(null, null, null, null, null, null, null, null, null, null, null, null, null);
			var german = points.BuildPreset(ActivityPointsPresets.LosapStyle, null, CultureInfo.GetCultureInfo("de"));

			german.Name.Should().Be("Dienstzeitpunkte");
			german.Category("drills").Name.Should().Be("Übungen");
			points.BuildPreset(ActivityPointsPresets.LosapStyle, "Our plan", CultureInfo.GetCultureInfo("de")).Name.Should().Be("Our plan");

			var objectives = new ResponseObjectivesService(null, null, null, null, null, null, null, null, null);
			var french = objectives.BuildPreset(ResponseObjectivePresets.Nfpa1720Style, CultureInfo.GetCultureInfo("fr"));
			french.Name.Should().Be("Objectifs d'intervention (style NFPA 1720)");
			french.Objectives.Single(o => o.Key == "rural").Name.Should().Be("Zone rurale");
		}
	}

	/// <summary>
	/// Profile → scheduled reports for the SM9 pack reports (ReportTypes 22, 23): offered, saved and reactivated only while the member can
	/// receive them (the same check delivery makes on every run).
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class ProfilePackReportScheduleTests
	{
		private const int DepartmentId = 77;
		private const int ScheduleId = 411;
		private const string UserId = "pack-report-owner";
		private Mock<IScheduledTasksService> _tasks;
		private Mock<IShiftPackScheduledReportService> _packReports;
		private ProfileController _controller;
		private IHttpContextAccessor _previousAccessor;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "Test"))
			};
			http.Request.Method = "POST";
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_tasks = new Mock<IScheduledTasksService>(MockBehavior.Strict);
			var authorization = new Mock<Resgrid.Model.Services.IAuthorizationService>(MockBehavior.Strict);
			authorization.Setup(a => a.CanUserEditProfileAsync(UserId, DepartmentId, UserId)).ReturnsAsync(true);
			_packReports = new Mock<IShiftPackScheduledReportService>();
			_controller = new ProfileController(
				departmentsService: new Mock<IDepartmentsService>().Object, usersService: new Mock<IUsersService>().Object, authorizationService: authorization.Object,
				userProfileService: null, scheduledTasksService: _tasks.Object, certificationService: null,
				customStateService: new Mock<ICustomStateService>().Object, imageService: null, appOptionsAccessor: null,
				emailService: null, userManager: null, signInManager: null,
				departmentSsoService: null, secLocalizer: null, deleteService: null,
				externalIdentityLinkService: null, userSessionService: null, systemAuditsService: null,
				departmentGroupsService: null, departmentSettingsService: null, passwordRecoveryService: null,
				eventAggregator: null, protectedReadService: null, businessOperationsAccess: Mock.Of<IBusinessOperationsAccessService>(),
				limitsService: null, profileLocalizer: null, mfaPolicyService: null, mfaEvidenceService: null, ssoBroker: null, ssoReturnTargets: null, joinCodeThrottle: null,
				uslaStatistics: new Mock<IUslaStatisticsService>().Object, laborReports: new Mock<IWorkforceLaborScheduledReportService>().Object, packReports: _packReports.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private static readonly string ServiceCredit = ((int)ReportTypes.VolunteerServiceCredit).ToString();
		private static readonly string Objectives = ((int)ReportTypes.ResponseObjectives).ToString();

		private void Eligible(ReportTypes type, bool eligible) => _packReports.Setup(p => p.CanReceiveScheduledAsync(DepartmentId, UserId, type)).ReturnsAsync(eligible);

		private void VerifyNoMutation()
		{
			_tasks.Verify(s => s.EnableScheduledTaskByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
			_tasks.Verify(s => s.SaveScheduledTaskAsync(It.IsAny<ScheduledTask>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Pack_reports_are_offered_only_to_members_who_can_receive_them()
		{
			Eligible(ReportTypes.VolunteerServiceCredit, false);
			Eligible(ReportTypes.ResponseObjectives, true);
			var model = (await _controller.AddNewScheduledReport()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<NewScheduledReportView>().Which;
			model.ReportTypes.Select(i => i.Value).Should().NotContain(ServiceCredit).And.Contain(Objectives);

			_packReports.Setup(p => p.CanReceiveScheduledAsync(DepartmentId, UserId, It.IsAny<ReportTypes>())).ThrowsAsync(new InvalidOperationException("down"));
			var failed = (await _controller.AddNewScheduledReport()).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<NewScheduledReportView>().Which;
			failed.ReportTypes.Select(i => i.Value).Should().NotContain(new[] { ServiceCredit, Objectives });
		}

		[TestCase(ReportTypes.VolunteerServiceCredit)]
		[TestCase(ReportTypes.ResponseObjectives)]
		public async Task Creating_a_pack_schedule_the_member_cannot_receive_explains_why_and_saves_nothing(ReportTypes type)
		{
			Eligible(type, false);
			var model = new NewScheduledReportView { ReportType = type, Time = "08:00", Monday = true };

			(await _controller.AddNewScheduledReport(model, CancellationToken.None)).Should().BeOfType<ViewResult>().Which.Model.Should().BeSameAs(model);

			model.ReportTypes.Should().Contain(i => i.Value == ((int)type).ToString() && i.Selected, "the form keeps the selection");
			var expected = type == ReportTypes.VolunteerServiceCredit
				? ActivityPointsText.Get("ScheduleUnavailable", CultureInfo.CurrentUICulture)
				: ResponseObjectivesText.Get("ScheduleUnavailable", CultureInfo.CurrentUICulture);
			_controller.ModelState[""].Errors.Select(e => e.ErrorMessage).Should().Equal(expected);
			VerifyNoMutation();
		}

		[Test]
		public async Task Reactivating_a_pack_schedule_needs_the_same_eligibility_as_creating_one()
		{
			var schedule = new ScheduledTask
			{
				ScheduledTaskId = ScheduleId, DepartmentId = DepartmentId, UserId = UserId, TaskType = (int)TaskTypes.ReportDelivery, Data = Objectives, Active = false
			};
			_tasks.Setup(s => s.GetScheduledTaskByIdAsync(ScheduleId)).ReturnsAsync(schedule);
			Eligible(ReportTypes.ResponseObjectives, false);

			(await _controller.ActivateScheduledReport(ScheduleId, CancellationToken.None)).Should().BeOfType<NotFoundResult>();
			VerifyNoMutation();

			Eligible(ReportTypes.ResponseObjectives, true);
			_tasks.Setup(s => s.EnableScheduledTaskByIdAsync(ScheduleId, CancellationToken.None)).ReturnsAsync(schedule);
			(await _controller.ActivateScheduledReport(ScheduleId, CancellationToken.None)).Should().BeOfType<EmptyResult>();
			_tasks.Verify(s => s.EnableScheduledTaskByIdAsync(ScheduleId, CancellationToken.None), Times.Once);
		}
	}
}
