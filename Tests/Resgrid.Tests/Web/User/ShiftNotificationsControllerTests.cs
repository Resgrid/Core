using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.ShiftNotifications;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Shifts SM1 notification pages: the department settings (department admins only, every policy field saved through the notification
	/// service, which audits) and My shift notifications (every member: unchecked categories become opt-outs, the digest only when allowed).
	/// </summary>
	[TestFixture]
	public class ShiftNotificationsControllerTests
	{
		private const int DepartmentId = 12;
		private const string Me = "member-user";

		private IHttpContextAccessor _previousAccessor;
		private Mock<IShiftNotificationService> _notices;
		private Mock<IPersonnelRolesService> _roles;
		private ShiftNotificationPolicy _stored;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			_stored = new ShiftNotificationPolicy();
			_notices = new Mock<IShiftNotificationService>();
			_notices.Setup(x => x.GetPolicyAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _stored);
			_roles = new Mock<IPersonnelRolesService>();
			_roles.Setup(x => x.GetRolesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<PersonnelRole>
			{
				new PersonnelRole { PersonnelRoleId = 5, Name = "Captain" }, new PersonnelRole { PersonnelRoleId = 6, Name = "Battalion Chief" }
			});
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private ShiftNotificationsController Build(bool departmentAdmin)
		{
			var claims = new List<Claim>
			{
				new Claim(ClaimTypes.PrimarySid, Me),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			};
			if (departmentAdmin)
				claims.Add(new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));

			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) };
			http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.ShiftNotifications.ShiftNotifications>>();
			strings.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			return new ShiftNotificationsController(_notices.Object, _roles.Object, strings.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
		}

		[Test]
		public async Task Only_department_admins_see_or_save_the_department_settings()
		{
			var controller = Build(false);

			(await controller.Index()).Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");
			(await controller.Index(new ShiftNotificationSettingsView { DigestAllowed = true, DigestTime = "18:00" }, CancellationToken.None))
				.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");
			_notices.Verify(x => x.SavePolicyAsync(It.IsAny<int>(), It.IsAny<ShiftNotificationPolicy>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task The_settings_page_shows_the_stored_policy_and_the_department_roles()
		{
			_stored = new ShiftNotificationPolicy { DigestMinuteOfDay = 17 * 60 + 30, QuietHoursEnabled = true, ApproverRoleIds = new List<int> { 6 }, StartingLeadMinutes = 45 };

			var view = (await Build(true).Index()).Should().BeOfType<ViewResult>().Subject;

			var model = view.Model.Should().BeOfType<ShiftNotificationSettingsView>().Subject;
			model.DigestTime.Should().Be("17:30");
			model.QuietStart.Should().Be("22:00");
			model.QuietEnd.Should().Be("07:00");
			model.QuietHoursEnabled.Should().BeTrue();
			model.ApproverRoleIds.Should().Equal(6);
			model.StartingLeadMinutes.Should().Be(45);
			model.Roles.Select(x => x.Name).Should().Equal("Battalion Chief", "Captain");
			model.Shell.CanManageDepartment.Should().BeTrue();
			model.Shell.Section.Should().Be("Index");
		}

		[Test]
		public async Task Saving_the_settings_sends_every_field_to_the_service_with_the_actor()
		{
			ShiftNotificationPolicy saved = null;
			string actor = null, ip = null;
			_notices.Setup(x => x.SavePolicyAsync(DepartmentId, It.IsAny<ShiftNotificationPolicy>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<CancellationToken>()))
				.Callback((int _, ShiftNotificationPolicy p, string a, string i, string __, CancellationToken ___) => { saved = p; actor = a; ip = i; })
				.ReturnsAsync((int _, ShiftNotificationPolicy p, string __, string ___, string ____, CancellationToken _____) => p);

			var result = await Build(true).Index(new ShiftNotificationSettingsView
			{
				DigestAllowed = true,
				DigestTime = "06:15",
				QuietHoursEnabled = true,
				QuietStart = "23:00",
				QuietEnd = "05:30",
				ExemptFromStaffingSuppression = true,
				ApproverRoleIds = new List<int> { 5, 6 },
				RemindersEnabled = false,
				StartingLeadMinutes = 90
			}, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			saved.DigestAllowed.Should().BeTrue();
			saved.DigestMinuteOfDay.Should().Be(6 * 60 + 15);
			saved.QuietHoursEnabled.Should().BeTrue();
			saved.QuietStartMinute.Should().Be(23 * 60);
			saved.QuietEndMinute.Should().Be(5 * 60 + 30);
			saved.ExemptFromStaffingSuppression.Should().BeTrue();
			saved.ApproverRoleIds.Should().Equal(5, 6);
			saved.RemindersEnabled.Should().BeFalse();
			saved.StartingLeadMinutes.Should().Be(90);
			actor.Should().Be(Me);
			ip.Should().NotBeNullOrEmpty();
		}

		[Test]
		public async Task Missing_times_where_they_are_used_and_an_out_of_range_lead_are_refused()
		{
			var controller = Build(true);

			var result = await controller.Index(new ShiftNotificationSettingsView
			{
				DigestAllowed = true, DigestTime = "", QuietHoursEnabled = true, QuietStart = "25:00", QuietEnd = "07:00", StartingLeadMinutes = 5000
			}, CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			controller.ModelState.ErrorCount.Should().Be(3);
			_notices.Verify(x => x.SavePolicyAsync(It.IsAny<int>(), It.IsAny<ShiftNotificationPolicy>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task My_notifications_lists_every_category_and_says_assignments_inside_24_hours_are_always_sent()
		{
			_notices.Setup(x => x.GetChoicesAsync(DepartmentId, Me)).ReturnsAsync(new ShiftNotificationChoices
			{
				OptOutCategories = (int)ShiftNotificationCategories.Trades, DigestAllowed = false, RemindersEnabled = false, DigestMinuteOfDay = 18 * 60
			});

			var model = (await Build(false).Mine()).Should().BeOfType<ViewResult>().Subject.Model.Should().BeOfType<MyShiftNotificationsView>().Subject;

			model.Categories.Select(x => x.Key).Should().Equal("ShiftChanges", "Assignments", "SignupDecisions", "Trades", "Approvals", "Reminders");
			model.Categories.Single(x => x.Key == "Trades").Receive.Should().BeFalse();
			model.Categories.Single(x => x.Key == "Assignments").Note.Should().Be("AssignmentsAlwaysSent");
			model.Categories.Single(x => x.Key == "Reminders").Note.Should().Be("RemindersOffNote");
			model.DigestAllowed.Should().BeFalse("the digest choice is shown only when the department allows it");
			model.Shell.CanManageDepartment.Should().BeFalse();
		}

		[Test]
		public async Task Saving_my_notifications_opts_out_of_every_category_left_unchecked()
		{
			int? optOut = null;
			bool? digest = null;
			_notices.Setup(x => x.SaveChoicesAsync(DepartmentId, Me, It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback((int _, string __, int mask, bool d, CancellationToken ___) => { optOut = mask; digest = d; })
				.ReturnsAsync(new ShiftNotificationChoices());

			var result = await Build(false).Mine(new MyShiftNotificationsView
			{
				Receive = new List<int> { (int)ShiftNotificationCategories.Assignments, (int)ShiftNotificationCategories.Reminders, 1 << 20 },
				Digest = true
			}, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Mine");
			optOut.Should().Be((int)(ShiftNotificationCategories.ShiftChanges | ShiftNotificationCategories.SignupDecisions | ShiftNotificationCategories.Trades |
			                         ShiftNotificationCategories.Approvals));
			digest.Should().BeTrue();
		}
	}
}
