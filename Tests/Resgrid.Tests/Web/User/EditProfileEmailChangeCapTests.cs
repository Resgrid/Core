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
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Security;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Helpers;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Account email changes on the profile editor count against the department's daily cap (AbuseProtectionConfig). A
	/// department once pointed its member accounts at outside addresses about 41,000 times in a day and messaged each one.
	/// The cap is checked last, so only a change that would otherwise be made spends it, and past it nothing is saved.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class EditProfileEmailChangeCapTests
	{
		private const int Dept = 72;
		private const string Admin = "dept-admin";
		private const string Member = "member";
		private IHttpContextAccessor _previousAccessor;
		private DefaultHttpContext _http;
		private Mock<IDepartmentsService> _departments;
		private Mock<IUserProfileService> _profiles;
		private Mock<IDepartmentAbuseLimiter> _limiter;
		private HomeController _controller;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			_http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
				new Claim(ClaimTypes.PrimarySid, Admin),
				new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()) }, "Test")) };
			_http.User.AddIdentity(new ClaimsIdentity(new[] { new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update) }));
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _http };

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentMemberAsync(Member, Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentMember { DepartmentId = Dept, UserId = Member });
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin });
			var users = new Mock<IUsersService>();
			users.Setup(u => u.GetUserById(Member, It.IsAny<bool>())).Returns(new IdentityUser { Id = Member, Email = "member@example.com" });
			var authorization = new Mock<Resgrid.Model.Services.IAuthorizationService>();
			authorization.Setup(a => a.CanUserEditProfileAsync(Admin, Dept, Member)).ReturnsAsync(true);
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentGroup>());
			var links = new Mock<IExternalIdentityLinkService>();
			links.Setup(l => l.GetSsoManagementStateAsync(Member, It.IsAny<CancellationToken>())).ReturnsAsync(new SsoManagementState());
			_profiles = new Mock<IUserProfileService>();
			_limiter = new Mock<IDepartmentAbuseLimiter>();
			_limiter.Setup(l => l.TryAcquireEmailChangeAsync(Dept, It.IsAny<CancellationToken>())).ReturnsAsync(false);
			var factory = new Mock<IStringLocalizerFactory>();
			factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<string>())).Returns(Mock.Of<IStringLocalizer>());
			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Home.EditProfile>>();
			strings.Setup(s => s[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			_controller = new HomeController(departmentsService: _departments.Object, usersService: users.Object, actionLogsService: null,
				userStateService: null, departmentGroupsService: groups.Object, authorizationService: authorization.Object,
				userProfileService: _profiles.Object, callsService: null, geoLocationProvider: null, departmentSettingsService: new Mock<IDepartmentSettingsService>().Object,
				unitsService: null, addressService: null, personnelRolesService: null, pushService: null, limitsService: Mock.Of<ILimitsService>(),
				customStateService: null, eventAggregator: null, appOptionsAccessor: null, userManager: null,
				factory: factory.Object, subscriptionsService: Mock.Of<ISubscriptionsService>(), contactVerificationService: null,
				userDefinedFieldsService: new Mock<IUserDefinedFieldsService>().Object, udfRenderingService: null, departmentSsoService: null,
				secLocalizer: null, gdprDataExportService: null, systemAuditsService: null, phoneNumberProcesser: null,
				securityPinService: null, encryptionService: null, externalIdentityLinkService: links.Object, userSessionService: null,
				emergencyContactService: null, protectedReadService: null, memberSensitiveDataService: null, dataProtectionService: null,
				editProfileLocalizer: strings.Object, dispatchScopeService: Mock.Of<IDispatchScopeService>(),
				emailMarketingService: Mock.Of<IEmailMarketingService>(),
				featureToggleService: Mock.Of<IFeatureToggleService>(), dashboardService: Mock.Of<IDashboardService>(), dashboardLocalizer: null, dashboardWidgetsLocalizer: null,
				departmentAbuseLimiter: _limiter.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = _http },
				TempData = new TempDataDictionary(_http, Mock.Of<ITempDataProvider>())
			};
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private static EditProfileModel Posted(string email, bool withOtherError = false) => new EditProfileModel
		{
			UserId = Member,
			Email = email,
			// Telephone alerting with no number is an unrelated validation error; it keeps the post off the save path.
			Profile = new UserProfile { UserId = Member, VoiceForCall = withOtherError, VoiceCallMobile = withOtherError }
		};

		private Task<IActionResult> PostAsync(EditProfileModel model) =>
			_controller.EditUserProfile(model, new FormCollection(new Dictionary<string, StringValues>()), CancellationToken.None);

		private string[] EmailErrors() =>
			_controller.ModelState.TryGetValue("Email", out var entry) ? entry.Errors.Select(e => e.ErrorMessage).ToArray() : new string[0];

		[Test]
		public async Task An_email_change_past_the_cap_is_refused_and_nothing_is_saved()
		{
			var result = await PostAsync(Posted("someone-else@example.com"));

			result.Should().BeOfType<ViewResult>();
			EmailErrors().Should().Equal("EmailChangeLimitReached");
			_limiter.Verify(l => l.TryAcquireEmailChangeAsync(Dept, It.IsAny<CancellationToken>()), Times.Once);
			_profiles.Verify(p => p.SaveProfileAsync(It.IsAny<int>(), It.IsAny<UserProfile>(), It.IsAny<CancellationToken>()), Times.Never);
			_profiles.Verify(p => p.ResetEmailVerificationAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_form_refused_for_another_reason_does_not_spend_the_cap()
		{
			await PostAsync(Posted("someone-else@example.com", withOtherError: true));

			EmailErrors().Should().BeEmpty();
			_limiter.Verify(l => l.TryAcquireEmailChangeAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}
	}
}
