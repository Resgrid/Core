using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Calendar;
using Resgrid.Web.Areas.User.Models.Connect;
using Resgrid.Web.Areas.User.Models.Reports.Personnel;
using Resgrid.Web.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;
using File = System.IO.File;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Stored times are UTC: pages show them in the department's time zone, and forms turn what was typed back into UTC.</summary>
	[TestFixture]
	[NonParallelizable]
	public class DepartmentTimeDisplayTests
	{
		private const int DepartmentId = 41;
		private static readonly Department Pacific = new Department { DepartmentId = DepartmentId, TimeZone = "Pacific Standard Time" };

		private Dictionary<Type, Mock> _mocks;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(Pacific);
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
				_mocks[typeof(T)] = mock = new Mock<T>();

			return (Mock<T>)mock;
		}

		private T Build<T>() where T : Controller
		{
			var constructor = typeof(T).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
					_mocks[p.ParameterType] = mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));

				return mock.Object;
			}).ToArray();
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, "caller-1"), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (T)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		private async Task<(DateTime In, DateTime? Out)> SaveCheckInAsync(CalendarItemCheckIn stored, DateTime postedIn, DateTime? postedOut)
		{
			(DateTime, DateTime?) saved = default;
			M<IAuthorizationService>().Setup(x => x.CanUserEditCalendarCheckInAsync("caller-1", "check-1")).ReturnsAsync(true);
			M<ICalendarService>().Setup(x => x.GetCheckInByIdAsync("check-1")).ReturnsAsync(stored);
			M<ICalendarService>().Setup(x => x.UpdateCheckInTimesAsync("check-1", It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((string _, DateTime checkIn, DateTime? checkOut, string __, string ___, CancellationToken ____) => saved = (checkIn, checkOut))
				.ReturnsAsync(stored);

			var model = new EditCalendarCheckInView { CheckIn = new CalendarItemCheckIn { CalendarItemCheckInId = "check-1", CheckInTime = postedIn, CheckOutTime = postedOut } };
			(await Build<CalendarController>().EditCheckIn(model, CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();
			return saved;
		}

		[Test]
		public async Task Edited_check_in_times_are_stored_as_utc()
		{
			var stored = new CalendarItemCheckIn { CalendarItemCheckInId = "check-1", DepartmentId = DepartmentId, CheckInTime = new DateTime(2026, 12, 1, 18, 0, 0) };

			var saved = await SaveCheckInAsync(stored, new DateTime(2026, 12, 1, 9, 30, 0), new DateTime(2026, 12, 1, 17, 0, 0));

			saved.In.Should().Be(new DateTime(2026, 12, 1, 17, 30, 0));
			saved.Out.Should().Be(new DateTime(2026, 12, 2, 1, 0, 0));
		}

		[Test]
		public async Task A_check_in_time_nobody_changed_keeps_its_stored_value()
		{
			// 1:30 AM happened twice that night; this is the second one, which a conversion back from local time would not find.
			var secondHalfPastOne = new DateTime(2026, 11, 1, 9, 30, 42);
			var stored = new CalendarItemCheckIn { CalendarItemCheckInId = "check-1", DepartmentId = DepartmentId, CheckInTime = secondHalfPastOne };

			(await SaveCheckInAsync(stored, new DateTime(2026, 11, 1, 1, 30, 0), null)).In.Should().Be(secondHalfPastOne);
		}

		[Test]
		public async Task Connect_posts_store_utc_and_list_department_time()
		{
			DepartmentProfileArticle article = null;
			M<IDepartmentProfileService>().Setup(x => x.GetOrInitializeDepartmentProfile(DepartmentId)).Returns(new DepartmentProfile { DepartmentProfileId = 7 });
			M<IDepartmentProfileService>().Setup(x => x.SaveArticle(It.IsAny<DepartmentProfileArticle>())).Callback((DepartmentProfileArticle a) => article = a);

			await Build<ConnectController>().AddPost(new AddPostView
			{
				Article = new DepartmentProfileArticle { StartOn = new DateTime(2026, 12, 1, 9, 0, 0), ExpiresOn = new DateTime(2026, 12, 5, 17, 0, 0) }
			}, null);

			article.StartOn.Should().Be(new DateTime(2026, 12, 1, 17, 0, 0));
			article.ExpiresOn.Should().Be(new DateTime(2026, 12, 6, 1, 0, 0));
		}

		[Test]
		public async Task The_staffing_report_shows_when_a_person_was_staffed_in_department_time()
		{
			M<IDepartmentsService>().Setup(x => x.GetAllUsersForDepartmentUnlimitedMinusDisabledAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = "ann", UserName = "ann", UserId = "ann" } });
			M<IDepartmentsService>().Setup(x => x.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = "ann", UserName = "ann", UserId = "ann" } });
			M<IAuthorizationService>().Setup(x => x.CanUserViewPersonViaMatrixAsync("ann", "caller-1", DepartmentId)).ReturnsAsync(true);
			M<IPersonnelRolesService>().Setup(x => x.GetRolesForUserAsync("ann", DepartmentId)).ReturnsAsync(new List<PersonnelRole>());
			M<IUserStateService>().Setup(x => x.GetLastUserStateByUserIdAsync("ann"))
				.ReturnsAsync(new UserState { UserId = "ann", State = 0, Timestamp = new DateTime(2026, 12, 2, 1, 15, 0) });

			var result = (await Build<ReportsController>().StaffingReport()).Should().BeOfType<ViewResult>().Which;

			result.Model.Should().BeOfType<StaffingReportView>().Which.Rows.Should().ContainSingle().Which.StaffingTimestamp.Should().Be("12/01/2026 5:15:00 PM");
		}

		private static string ViewsRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			directory.Should().NotBeNull("the repository root should be locatable from the test directory");
			return Path.Combine(directory!.FullName, "Web", "Resgrid.Web", "Areas", "User", "Views");
		}

		[Test]
		public void No_page_shows_the_servers_own_time_zone()
		{
			Directory.GetFiles(ViewsRoot(), "*.cshtml", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains(".ToLocalTime()"))
				.Should().BeEmpty("ToLocalTime() is the server's zone (UTC in a container); use DepartmentTime.From(ViewData).Local(value)");
		}

		[Test]
		public void Inventory_due_dates_stay_the_day_that_was_typed()
		{
			var markup = File.ReadAllText(Path.Combine(ViewsRoot(), "Inventory", "Operations.cshtml"));

			markup.Should().Contain("@alert.DueOn.Value.ToString(\"d\", CultureInfo.CurrentCulture)", "an expiry or return date is a calendar day stored at midnight UTC");
			markup.Should().NotContain("Local(alert.DueOn");
		}

		private const string Billing = @"(PurchaseOn|EffectiveOn|EndingOn|PaidThroughOn|GraceEndsOn|EndsOn|GraceEndsUtc|PaidThroughUtc|NextBillingUtc)(\.Value)?\.ToString\(";

		// FormatForDepartment only formats. These values reach the page as stored, in UTC, so the page has to convert them first.
		[TestCase("Reports/LogReport.cshtml", @"(StartedOn|EndedOn|LoggedOn|Dispatched|Enroute|OnScene|Released|InQuarters)(\.Value)?\.(FormatForDepartment|ToShortDateString)\(")]
		[TestCase("Reports/PersonnelHoursDetailReport.cshtml", @"(response|training)\.(Start|End)\.FormatForDepartment\(")]
		[TestCase("Reports/EventAttendanceDetailReport.cshtml", @"(CheckInTime|CheckOutTime|RunOn)(\.Value)?\.FormatForDepartment\(")]
		[TestCase("Reports/EventAttendanceReport.cshtml", @"RunOn\.FormatForDepartment\(")]
		[TestCase("Connect/Index.cshtml", @"CreatedOn\.FormatForDepartment\(")]
		[TestCase("Subscription/BuyAddon.cshtml", @"EndingOn\.FormatForDepartment\(")]
		[TestCase("Subscription/ViewInvoice.cshtml", Billing)]
		[TestCase("Subscription/UnableToPurchase.cshtml", Billing)]
		[TestCase("Subscription/ManageAdpAddon.cshtml", Billing)]
		[TestCase("Shared/_AddonBilling.cshtml", Billing)]
		[TestCase("Shared/_AddonCard.cshtml", Billing)]
		[TestCase("Shared/_LmsSettingsSummary.cshtml", Billing)]
		[TestCase("WorkforceProSeats/Index.cshtml", Billing)]
		[TestCase("Tasks/_Shell.cshtml", Billing)]
		[TestCase("Wellness/_Shell.cshtml", Billing)]
		public void Utc_values_are_converted_before_they_are_formatted(string view, string unconverted)
		{
			var markup = File.ReadAllText(Path.Combine(ViewsRoot(), view.Replace('/', Path.DirectorySeparatorChar)));
			var converted = Regex.Matches(markup, @"\.TimeConverter\(|DepartmentTime\.From\(ViewData\)\.Local\(").Count;

			converted.Should().BeGreaterThan(0);
			Regex.Matches(markup, unconverted).Select(m => m.Value).Should().BeEmpty();
		}
	}
}
