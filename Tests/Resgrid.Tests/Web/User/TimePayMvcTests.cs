using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Web.Areas.User.Models.TimePay;
using Resgrid.Web.Helpers;
using MvcControllers = Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// The Workforce Pro time and pay pages (MVC) around a mocked <see cref="IWorkforcePayService"/>: my timecard reads an existing card
	/// without a seat; a blank comp-time election and a correction without its time are refused before the service; the clock's range
	/// survives the extreme dates and offers corrections only where the service accepts them; a line opened for change keeps its stored
	/// quantity and times to the second; the line form's own entry id never stands in for the card in the route.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public sealed class TimePayMvcTests
	{
		private const int Dept = 41;
		private const string Member = "supervisor-1";
		private const string Other = "member-2";
		private const string CardId = "card-1";

		private Mock<IWorkforcePayService> _pay;

		[SetUp]
		public void SetUp()
		{
			_pay = new Mock<IWorkforcePayService>();
			_pay.Setup(p => p.GetBoardAsync(It.IsAny<WorkforcePayActor>(), null, null)).ReturnsAsync(new WorkforceTimecardBoardView
			{
				Rows = new List<WorkforceTimecardBoardRow> { new WorkforceTimecardBoardRow { UserId = Other, Name = "Member Two" }, new WorkforceTimecardBoardRow { UserId = Member, Name = "Supervisor" } }
			});
			_pay.Setup(p => p.GetScopedMembersAsync(It.IsAny<WorkforcePayActor>())).ReturnsAsync(new List<WorkforcePayScopedMember>
			{
				new WorkforcePayScopedMember { UserId = Other, Name = "Member Two" }, new WorkforcePayScopedMember { UserId = Member, Name = "Supervisor" }
			});
			_pay.Setup(p => p.GetPunchStatusAsync(It.IsAny<WorkforcePayActor>())).ReturnsAsync(new WorkforcePunchStatus { Enabled = true });
			_pay.Setup(p => p.GetPunchesAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<WorkforceTimePunch>());
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private MvcControllers.TimePayController Controller(WorkforcePayModuleAccess access = null)
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, Member), new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()) }, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.TimePay.TimePay>>();
			strings.Setup(s => s[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			var controller = new MvcControllers.TimePayController(_pay.Object, Mock.Of<IWorkforceProAccessService>(), Mock.Of<IProtectedGrantContext>(), Mock.Of<IPersonnelRolesService>(), strings.Object, Mock.Of<IDepartmentGroupsService>())
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
			// What [DepartmentLocalTime] and OnActionExecutionAsync would have set up.
			controller.ViewData[nameof(DepartmentTime)] = new DepartmentTime(new Resgrid.Model.Department { DepartmentId = Dept, TimeZone = "UTC" });
			typeof(MvcControllers.TimePayController).GetField("_access", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(controller, access);
			return controller;
		}

		private static WorkforcePayModuleAccess Supervisor(bool admin = false) => new WorkforcePayModuleAccess
		{
			Offered = true, Writable = true, HoldsSeat = true, TimecardsEnabled = true, TimeClockEnabled = true, CanApproveTimecards = true, IsDepartmentAdmin = admin
		};

		private static WorkforceTimecardDetailView Card() => new WorkforceTimecardDetailView
		{
			Access = new WorkforcePayModuleAccess(), MemberName = "Member Two",
			Timecard = new WorkforceTimecard { Id = CardId, UserId = Other, PeriodStart = new DateTime(2026, 11, 29), PeriodEnd = new DateTime(2026, 12, 12) }
		};

		[Test]
		public async Task My_timecard_reads_an_existing_card_without_a_seat_and_says_so_only_when_there_is_none()
		{
			_pay.Setup(p => p.GetMyTimecardAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<DateTime?>())).ReturnsAsync(Card());
			var withCard = (await Controller(new WorkforcePayModuleAccess { Offered = true, TimecardsEnabled = true }).Index()).Should().BeOfType<ViewResult>().Subject;
			var home = withCard.Model.Should().BeOfType<TimePayHomeView>().Subject;
			home.Notice.Should().BeNull("a member who lost their seat still reads the card they already have");
			home.Card.Detail.Timecard.Id.Should().Be(CardId);

			_pay.Setup(p => p.GetMyTimecardAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<DateTime?>())).ThrowsAsync(new WorkforcePayException(404, "SeatRequired"));
			var withoutCard = (await Controller(new WorkforcePayModuleAccess { Offered = true, TimecardsEnabled = true }).Index()).Should().BeOfType<ViewResult>().Subject;
			withoutCard.Model.Should().BeOfType<TimePayHomeView>().Which.Notice.Should().Be("SeatRequired");
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("two")]
		public async Task A_blank_or_unreadable_comp_election_is_refused_before_the_service(string hours)
		{
			var controller = Controller(Supervisor());

			var result = await controller.CompElection(CardId, hours);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Timecard");
			controller.TempData[MvcControllers.TimePayController.ErrorKey].Should().Be("ErrorInvalidInput");
			_pay.Verify(p => p.SetCompElectionAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<decimal>()), Times.Never);
		}

		[Test]
		public async Task An_explicit_zero_still_clears_the_comp_election()
		{
			_pay.Setup(p => p.SetCompElectionAsync(It.IsAny<WorkforcePayActor>(), CardId, 0m)).ReturnsAsync(Card());

			await Controller(Supervisor()).CompElection(CardId, "0");

			_pay.Verify(p => p.SetCompElectionAsync(It.IsAny<WorkforcePayActor>(), CardId, 0m), Times.Once);
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("yesterday")]
		public async Task A_correction_without_its_time_is_refused_before_the_service(string punchedOn)
		{
			var controller = Controller(Supervisor());

			var result = await controller.CorrectPunch(Other, (int)TimePunchKinds.In, punchedOn, "punch-1", false, "Wrong time");

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Clock");
			controller.TempData[MvcControllers.TimePayController.ErrorKey].Should().Be("ErrorInvalidInput");
			_pay.Verify(p => p.PunchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<WorkforcePunchInput>()), Times.Never);
		}

		[Test]
		public async Task A_void_needs_no_time_and_a_correction_carries_its_own()
		{
			var inputs = new List<WorkforcePunchInput>();
			_pay.Setup(p => p.PunchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<WorkforcePunchInput>())).Callback<WorkforcePayActor, WorkforcePunchInput>((_, input) => inputs.Add(input))
				.ReturnsAsync(new WorkforcePunchStatus());

			await Controller(Supervisor()).CorrectPunch(Other, (int)TimePunchKinds.In, null, "punch-1", true, "Duplicate");
			await Controller(Supervisor()).CorrectPunch(Other, (int)TimePunchKinds.Out, "2026-12-02T07:30:15", "punch-2", false, "Forgot to clock out");

			inputs.Should().HaveCount(2);
			inputs[0].Void.Should().BeTrue();
			inputs[0].PunchedOnLocal.Should().BeNull();
			inputs[1].PunchedOnLocal.Should().Be(new DateTime(2026, 12, 2, 7, 30, 15));
			inputs[1].Source.Should().Be((int)TimePunchSources.Supervisor);
		}

		[TestCase("0001-01-01", null)]
		[TestCase("9999-12-31", null)]
		[TestCase(null, "0001-01-01")]
		[TestCase("9999-12-31", "9999-12-31")]
		public async Task The_clock_range_survives_the_extreme_dates(string to, string from)
		{
			var result = await Controller(Supervisor()).Clock(Other, from, to);

			var view = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TimePayClockView>().Subject;
			view.To.Year.Should().BeInRange(1900, 2200);
			view.From.Year.Should().BeInRange(1900, 2200);
			_pay.Verify(p => p.GetPunchesAsync(It.IsAny<WorkforcePayActor>(), Other, view.From, view.To.AddDays(1).AddTicks(-1)), Times.Once);
		}

		[Test]
		public async Task The_clock_offers_corrections_only_where_the_service_takes_them()
		{
			View(await Controller(Supervisor()).Clock(Other)).CanCorrect.Should().BeTrue("a supervisor corrects a member in scope");
			View(await Controller(Supervisor()).Clock(Member)).CanCorrect.Should().BeFalse("the service refuses a supervisor's correction of their own punches");
			View(await Controller(Supervisor(admin: true)).Clock(Member)).CanCorrect.Should().BeTrue("a department admin may correct their own punches");
			View(await Controller(Supervisor()).Clock()).CanCorrect.Should().BeFalse("no member is selected");

			static TimePayClockView View(IActionResult result) => result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TimePayClockView>().Subject;
		}

		[Test]
		public async Task A_line_opened_for_change_keeps_its_stored_quantity_and_times_to_the_second()
		{
			var card = Card();
			card.Entries.Add(new WorkforceTimeEntryView
			{
				Entry = new WorkforceTimeEntry { Id = "entry-1", WorkDate = new DateTime(2026, 12, 1), Hours = 7.125m, Units = 1.0625m, PayCodeId = "code-1" },
				StartsOnLocal = new DateTime(2026, 12, 1, 6, 0, 37), EndsOnLocal = new DateTime(2026, 12, 1, 13, 8, 7)
			});
			_pay.Setup(p => p.GetTimecardAsync(It.IsAny<WorkforcePayActor>(), CardId)).ReturnsAsync(card);

			var result = await Controller(Supervisor()).Timecard(CardId, "entry-1");

			var form = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<TimecardPageView>().Which.EntryForm;
			form.Hours.Should().Be("7.125");
			form.Units.Should().Be("1.0625");
			form.StartsOn.Should().Be("2026-12-01T06:00:37");
			form.EndsOn.Should().Be("2026-12-01T13:08:07");
		}

		[Test]
		public void The_line_form_cannot_name_the_card()
		{
			// The line form posts its own entry "Id"; form values bind before route values, so the card id must come from the route only.
			var id = typeof(MvcControllers.TimePayController).GetMethod(nameof(MvcControllers.TimePayController.SaveEntry))!.GetParameters().Single(p => p.Name == "id");

			id.GetCustomAttribute<FromRouteAttribute>().Should().NotBeNull();
		}
	}
}
