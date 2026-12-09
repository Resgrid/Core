using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Web.Areas.User.Models.LaborAnalytics;
using Resgrid.Web.Helpers;
using File = System.IO.File;
using MvcControllers = Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.LaborAnalytics
{
	/// <summary>
	/// PR #602 review fixes (fork E2) to the SM9 labor analytics web pages. Every protected figure the page shows in plain text keeps the grant's
	/// expiry and conceal hook: a partial budgets reveal (one envelope unreadable), and the overtime forecast's revealed budget, which the pay
	/// amounts' flag never covered. A revealed page keeps the banner for its Conceal button. A budget form binds the write grant where the
	/// department seals new writes, so a new budget can be saved. Typed figures read a decimal comma as the point and refuse what is not a
	/// number. The tagging page's select-all stops at the per-request limit and says so.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public sealed class LaborAnalyticsWebPr602E2Tests
	{
		private const int Dept = 63;
		private const string Member = "labor-admin";
		private const string Grant = "labor-grant";

		private static string RepositoryFile(string relative)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull();
			return Path.Combine(directory!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
		}

		private static string View(string name) => File.ReadAllText(RepositoryFile("Web/Resgrid.Web/Areas/User/Views/LaborAnalytics/" + name));

		// ---------------------------------------------------------------- CR071: typed figures

		[TestCase("12.5", 12.5)]
		[TestCase("12,5", 12.5)]
		[TestCase(" 1,500 ", 1500)]
		[TestCase("1,234.5", 1234.5)]
		[TestCase("1,234,567", 1234567)]
		[TestCase("0,75", 0.75)]
		[TestCase(".5", 0.5)]
		[TestCase("-3", -3)]
		[TestCase("200", 200)]
		public void UnderEnglish_ADecimalCommaIsThePoint_AndGroupsOfThreeAreThousands(string text, double expected)
		{
			LaborForm.Decimal(text, CultureInfo.GetCultureInfo("en-US")).Should().Be((decimal)expected);
		}

		[TestCase("1.234,5")]
		[TestCase("12,50,0")]
		[TestCase("1,23.5")]
		[TestCase("12.")]
		[TestCase("12a")]
		[TestCase("1e3")]
		[TestCase("$12")]
		[TestCase("--1")]
		[TestCase("")]
		[TestCase("   ")]
		[TestCase(null)]
		public void UnderEnglish_AnythingElseIsRefused_NeverGuessed(string text)
		{
			LaborForm.Decimal(text, CultureInfo.GetCultureInfo("en-US")).Should().BeNull();
		}

		[Test]
		public void UnderACommaCulture_ItsOwnGroupingAndThePlainPointBothRead()
		{
			var de = CultureInfo.GetCultureInfo("de-DE");
			LaborForm.Decimal("1.234,5", de).Should().Be(1234.5m);
			LaborForm.Decimal("12,5", de).Should().Be(12.5m);
			LaborForm.Decimal("12.5", de).Should().Be(12.5m, "the pages' own invariant values still read");
			var fr = CultureInfo.GetCultureInfo("fr-FR");
			LaborForm.Decimal("1 234,5", fr).Should().Be(1234.5m);
			LaborForm.Decimal("1\u202F234,5", fr).Should().Be(1234.5m);
		}

		// ---------------------------------------------------------------- CR072 / CR194: which pages show protected figures

		private static LaborAnalyticsAccess MoneyReader => new LaborAnalyticsAccess { Offered = true, IsMember = true, CanRead = true, CanSeeMoney = true, CanManage = true };
		private static LaborAnalyticsAccess HoursReader => new LaborAnalyticsAccess { Offered = true, IsMember = true, CanRead = true };

		private static LaborOvertimeForecastReport Forecast(bool budgetWithheld, bool moneyIncluded = false, bool moneyWithheld = false) => new LaborOvertimeForecastReport
		{
			View = LaborAnalyticsViews.OvertimeForecast, MoneyIncluded = moneyIncluded, MoneyWithheld = moneyWithheld, BudgetWithheld = budgetWithheld,
			Budget = new LaborBudgetSummary { Id = "budget-1", Name = "FY27" }
		};

		[Test]
		public void TheOvertimeForecastsRevealedBudget_IsAProtectedFigure_EvenWithNoPayAmountsOnThePage()
		{
			LaborReportPage.ShowsProtectedFigures(Forecast(budgetWithheld: false), MoneyReader).Should().BeTrue();
			LaborReportPage.ShowsProtectedFigures(Forecast(budgetWithheld: true), MoneyReader).Should().BeFalse();
			LaborReportPage.ShowsProtectedFigures(Forecast(budgetWithheld: false), HoursReader).Should().BeFalse("an hours reader is never shown budget figures");
			LaborReportPage.ShowsProtectedFigures(new LaborOvertimeForecastReport { View = LaborAnalyticsViews.OvertimeForecast }, MoneyReader).Should().BeFalse("no budget picked");
			LaborReportPage.ShowsProtectedFigures(new LaborOvertimeSpendReport { View = LaborAnalyticsViews.OvertimeSpend, MoneyIncluded = true }, HoursReader).Should().BeTrue();
			LaborReportPage.ShowsProtectedFigures(null, MoneyReader).Should().BeFalse();
		}

		[Test]
		public void AWithheldForecastBudget_OffersTheReveal_UntilThePageIsRevealed()
		{
			Page(Forecast(budgetWithheld: true), MoneyReader).Withheld.Should().BeTrue();
			Page(Forecast(budgetWithheld: true), MoneyReader, Grant).Withheld.Should().BeFalse();
			Page(Forecast(budgetWithheld: true), HoursReader).Withheld.Should().BeFalse("a reader who may not see figures has nothing to reveal");
			Page(Forecast(budgetWithheld: false, moneyWithheld: true), MoneyReader).Withheld.Should().BeTrue();
			Page(new LaborEqualizationReport { View = LaborAnalyticsViews.Equalization, MoneyWithheld = true }, MoneyReader).Withheld.Should().BeFalse("not a money view");
		}

		private static LaborReportPage Page(LaborReportBase report, LaborAnalyticsAccess access, string grant = null) =>
			new LaborReportPage { View = report.View, Report = report, Access = access, ProtectedGrant = grant };

		[Test]
		public void ABudgetShowsFigures_OnlyWhenRevealedAndCarryingAny()
		{
			LaborBudgetsView.ShowsFigures(new LaborBudgetView { OvertimeAmount = 5000m }).Should().BeTrue();
			LaborBudgetsView.ShowsFigures(new LaborBudgetView { Note = "Council approved" }).Should().BeTrue();
			LaborBudgetsView.ShowsFigures(new LaborBudgetView { Withheld = true }).Should().BeFalse();
			LaborBudgetsView.ShowsFigures(new LaborBudgetView { FiguresHidden = true, OvertimeAmount = 5000m }).Should().BeFalse();
			LaborBudgetsView.ShowsFigures(new LaborBudgetView()).Should().BeFalse();
		}

		// ---------------------------------------------------------------- controller: the grant stays on every page that shows figures

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private Mock<ILaborAnalyticsService> _analytics;
		private Mock<IDepartmentDataProtectionService> _protection;

		[SetUp]
		public void SetUp()
		{
			_analytics = new Mock<ILaborAnalyticsService>();
			_protection = new Mock<IDepartmentDataProtectionService>();
		}

		private MvcControllers.LaborAnalyticsController Controller(LaborAnalyticsAccess access, Dictionary<string, StringValues> form = null)
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Member), new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()) }, "test"))
			};
			if (form != null)
			{
				http.Request.Method = "POST";
				http.Request.ContentType = "application/x-www-form-urlencoded";
				http.Request.Form = new FormCollection(form);
			}
			else http.Request.Method = "GET";
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.LaborAnalytics.LaborAnalytics>>();
			strings.Setup(s => s[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentGroup>());
			var controller = new MvcControllers.LaborAnalyticsController(_analytics.Object, Mock.Of<IWorkforceProAccessService>(), Mock.Of<IProtectedGrantContext>(), groups.Object,
				strings.Object, _protection.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
			controller.ViewData[nameof(DepartmentTime)] = new DepartmentTime(new Department { DepartmentId = Dept, TimeZone = "Pacific Standard Time" });
			// OnActionExecutionAsync loads the reader's access before an action runs.
			typeof(MvcControllers.LaborAnalyticsController).GetField("_access", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(controller, access);
			return controller;
		}

		private static Dictionary<string, StringValues> GrantForm() => new Dictionary<string, StringValues>
		{
			[HttpProtectedGrantContext.FormFieldName] = Grant, [HttpProtectedGrantContext.ExpiresOnFormFieldName] = "2030-01-01T00:00:00Z"
		};

		private static T Model<T>(IActionResult result) => result.Should().BeOfType<ViewResult>().Subject.Model.Should().BeOfType<T>().Subject;

		[Test]
		public async Task APartialBudgetsReveal_KeepsTheGrantsExpiry_ForTheFiguresItDidShow()
		{
			_analytics.Setup(a => a.GetBudgetsAsync(It.IsAny<WorkforcePayActor>(), false)).ReturnsAsync(new List<LaborBudgetView>
			{
				new LaborBudgetView { Id = "a", Name = "Unreadable", Withheld = true },
				new LaborBudgetView { Id = "b", Name = "Readable", OvertimeAmount = 5000m, OvertimeHours = 200m }
			});

			var page = Model<LaborBudgetsView>(await Controller(MoneyReader, GrantForm()).BudgetsRevealed());

			page.ProtectedGrant.Should().Be(Grant, "the readable budget's figures are on the page in plain text");
			page.ProtectedGrantExpiresOnUtc.Should().Be(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
		}

		[Test]
		public async Task ABudgetsRevealThatShowedNothing_RendersWithheld()
		{
			_analytics.Setup(a => a.GetBudgetsAsync(It.IsAny<WorkforcePayActor>(), false)).ReturnsAsync(new List<LaborBudgetView>
			{
				new LaborBudgetView { Id = "a", Name = "Unreadable", Withheld = true }
			});

			var page = Model<LaborBudgetsView>(await Controller(MoneyReader, GrantForm()).BudgetsRevealed());

			page.ProtectedGrant.Should().BeNull();
			page.ProtectedGrantExpiresOnUtc.Should().BeNull();
		}

		[Test]
		public async Task TheForecastRevealedForItsBudgetAlone_KeepsTheGrantsExpiry()
		{
			_analytics.Setup(a => a.GetOvertimeForecastAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<LaborReportFilter>())).ReturnsAsync(Forecast(budgetWithheld: false));

			var page = Model<LaborReportPage>(await Controller(MoneyReader, GrantForm()).Revealed(LaborAnalyticsViews.OvertimeForecast, new LaborFilterForm()));

			page.Revealed.Should().BeTrue();
			page.ProtectedGrantExpiresOnUtc.Should().Be(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
		}

		[Test]
		public async Task ANewBudgetForm_BindsTheWriteGrant_WhereTheDepartmentSealsNewWrites()
		{
			_protection.Setup(p => p.ShouldEncryptNewWritesAsync(Dept)).ReturnsAsync(true);

			var page = Model<LaborBudgetEditView>(await Controller(MoneyReader).Budget());

			page.FiguresNeedGrant.Should().BeTrue();
			page.ProtectedGrant.Should().BeNull("nothing was revealed");
			var year = new DepartmentTime(new Department { TimeZone = "Pacific Standard Time" }).Now.Year;
			page.Budget.StartDate.Should().Be(new DateTime(year, 1, 1), "a new budget defaults to the department's calendar year");

			Model<LaborBudgetEditView>(await Controller(HoursReader).Budget()).FiguresNeedGrant.Should().BeFalse("a reader who may not enter figures never seals any");
			_protection.Setup(p => p.ShouldEncryptNewWritesAsync(Dept)).ReturnsAsync(false);
			Model<LaborBudgetEditView>(await Controller(MoneyReader).Budget()).FiguresNeedGrant.Should().BeFalse();
			_protection.Setup(p => p.ShouldEncryptNewWritesAsync(Dept)).ThrowsAsync(new InvalidOperationException("kms down"));
			Model<LaborBudgetEditView>(await Controller(MoneyReader).Budget()).FiguresNeedGrant.Should().BeFalse();
		}

		[Test]
		public async Task SavingABudget_ReadsADecimalComma_AndRefusesAnAmountThatIsNotANumber()
		{
			LaborBudgetInput sent = null;
			_analytics.Setup(a => a.SaveBudgetAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<LaborBudgetInput>()))
				.Callback((WorkforcePayActor _, LaborBudgetInput input) => sent = input).ReturnsAsync(new LaborBudgetView());

			await Controller(MoneyReader, new Dictionary<string, StringValues>()).SaveBudget(new LaborBudgetForm
			{
				Name = "FY27", StartDate = "2026-11-01", EndDate = "2027-10-31", OvertimeAmount = "12500,50", OvertimeHours = "200,5"
			});
			sent.OvertimeAmount.Should().Be(12500.50m);
			sent.OvertimeHours.Should().Be(200.5m);

			sent = null;
			var refused = await FluentActions.Awaiting(() => Controller(MoneyReader, new Dictionary<string, StringValues>()).SaveBudget(new LaborBudgetForm
			{
				Id = "budget-1", Name = "FY27", StartDate = "2026-11-01", EndDate = "2027-10-31", OvertimeAmount = "12.500,50", Revision = 3
			})).Should().ThrowAsync<LaborAnalyticsException>();
			refused.Which.Code.Should().Be("InvalidAmount");
			sent.Should().BeNull("an unreadable amount is never sent as blank, which would keep the sealed figures");

			await FluentActions.Awaiting(() => Controller(MoneyReader, new Dictionary<string, StringValues>()).SaveBudget(new LaborBudgetForm
			{
				Name = "FY27", StartDate = "2026-11-01", EndDate = "2027-10-31", OvertimeAmount = "5000", OvertimeHours = "lots"
			})).Should().ThrowAsync<LaborAnalyticsException>();
			sent.Should().BeNull();
		}

		// ---------------------------------------------------------------- CR154 / CR070 / CR155: the views

		[TestCase("Budgets.cshtml")]
		[TestCase("Budget.cshtml")]
		[TestCase("_ReportToolbar.cshtml")]
		public void ARevealedPage_KeepsTheBanner_ForItsConcealButton(string view)
		{
			var source = View(view);
			source.Should().MatchRegex(@"@if \((withheld \|\| revealed|Model\.Withheld \|\| Model\.Revealed)\)\s*\{\s*(@\*[^*]*\*@\s*)?<partial name=""_AdpRevealBanner""",
				"the banner renders on a revealed page too, not only a withheld one");
		}

		[TestCase("Budgets.cshtml", "revealed")]
		[TestCase("Budget.cshtml", "revealed")]
		[TestCase("_ReportScripts.cshtml", "Model.Revealed")]
		public void ARevealedPage_ShowsConceal_AfterTheModuleInitializes(string view, string condition)
		{
			var source = View(view);
			var module = source.IndexOf("<partial name=\"_AdpRevealScripts\"", StringComparison.Ordinal);
			var swap = source.IndexOf("<partial name=\"_RevealedBannerScript\"", StringComparison.Ordinal);
			module.Should().BeGreaterThan(0);
			swap.Should().BeGreaterThan(module, "the module hides Conceal while it initializes, so the swap must run after it");
			source.Substring(module, swap - module).Should().Contain("@if (" + condition + ")");

			var script = View("_RevealedBannerScript.cshtml");
			script.Should().Contain("$('#adpConcealButton').show()").And.Contain("$('#adpRevealButton').hide()");
		}

		[Test]
		public void TheBudgetForm_BindsTheWriteGrant_WhenItsFiguresNeedOne()
		{
			var source = View("Budget.cshtml");
			source.Should().Contain("var bindForm = revealed || Model.FiguresNeedGrant;");
			source.Should().Contain("BindForms = bindForm ? new List<string> { \"#labor-budget-form\" }");
			source.Should().Contain("@if (withheld || revealed || bindForm)", "the module loads for a form it must bind");
			source.Should().Contain("id=\"labor-budget-form\"");
			// An edit that types no new amount seals nothing: its listener runs before the module's (registered at ready) and skips the step-up.
			var skip = source.IndexOf("@if (Model.FiguresNeedGrant && !revealed && !Model.IsNew)", StringComparison.Ordinal);
			skip.Should().BeGreaterThan(0);
			source.IndexOf("e.stopImmediatePropagation()", skip, StringComparison.Ordinal).Should()
				.BeLessThan(source.IndexOf("<partial name=\"_AdpRevealScripts\"", StringComparison.Ordinal)).And.BeGreaterThan(skip);
		}

		[Test]
		public void TheTaggingPage_SelectsNoMoreThanOneRequestCarries_AndHoldsASubmitOverTheLimit()
		{
			var source = View("Tagging.cshtml");
			source.Should().Contain("id=\"labor-tag-limit\" data-max=\"@Resgrid.Model.LaborAnalytics.LaborTagInput.MaxEntries\"");
			source.Should().Contain("boxes[i].checked = all.checked && (max <= 0 || i < max);");
			source.Should().Contain("if (max > 0 && checked > max)").And.Contain("e.preventDefault();");
			source.Should().Contain("id=\"labor-tag-form\"");
			LaborTagInput.MaxEntries.Should().BeLessThan(LaborTaggingPage.MaxEntries, "the page lists more entries than one request carries");
		}
	}
}
