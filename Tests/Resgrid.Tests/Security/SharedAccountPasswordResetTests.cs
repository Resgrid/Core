using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Security;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Profile;
using Resgrid.Web.Helpers;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Security
{
	/// <summary>An administrator never sets the password of an account another department uses too, whatever the form carries.</summary>
	[TestFixture, NonParallelizable]
	public class SharedAccountPasswordResetTests
	{
		private const int Dept = 55;
		private const string Admin = "admin-1";
		private const string Person = "person-1";

		private IHttpContextAccessor _previousAccessor;
		private DepartmentMember _member;
		private Mock<IDepartmentsService> _departments;
		private Mock<UserManager<IdentityUser>> _userManager;
		private ProfileController _controller;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
				new Claim(ClaimTypes.PrimarySid, Admin), new Claim(ClaimTypes.PrimaryGroupSid, Dept.ToString()) }, "Test")) };
			http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			http.Items["mfa_verified_at"] = DateTime.UtcNow;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			_member = new DepartmentMember { DepartmentId = Dept, UserId = Person };
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentMemberAsync(Person, Dept, It.IsAny<bool>())).ReturnsAsync(() => _member);
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, Name = "Station 55", ManagingUserId = Admin });
			_departments.Setup(d => d.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).ReturnsAsync(true);

			var person = new IdentityUser { Id = Person, UserName = Person, Email = "person@example.com" };
			_userManager = new Mock<UserManager<IdentityUser>>(Mock.Of<IUserStore<IdentityUser>>(), null, null, null, null, null, null, null, null);
			_userManager.Setup(m => m.FindByIdAsync(Person)).ReturnsAsync(person);
			_userManager.Setup(m => m.ResetPasswordAsync(person, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(IdentityResult.Success);

			var links = new Mock<IExternalIdentityLinkService>();
			links.Setup(l => l.GetSsoManagementStateAsync(Person, It.IsAny<CancellationToken>())).ReturnsAsync(new SsoManagementState());

			_controller = new ProfileController(
				departmentsService: _departments.Object, usersService: null, authorizationService: null,
				userProfileService: Mock.Of<IUserProfileService>(), scheduledTasksService: null, certificationService: null,
				customStateService: null, imageService: null, appOptionsAccessor: null,
				emailService: Mock.Of<IEmailService>(), userManager: _userManager.Object, signInManager: null,
				departmentSsoService: Mock.Of<IDepartmentSsoService>(), secLocalizer: null, deleteService: null,
				externalIdentityLinkService: links.Object, userSessionService: Mock.Of<IUserSessionService>(), systemAuditsService: Mock.Of<ISystemAuditsService>(),
				departmentGroupsService: Mock.Of<IDepartmentGroupsService>(), departmentSettingsService: Mock.Of<IDepartmentSettingsService>(), passwordRecoveryService: null,
				eventAggregator: Mock.Of<Resgrid.Model.Providers.IEventAggregator>(), protectedReadService: null, businessOperationsAccess: null,
				limitsService: null, profileLocalizer: null, mfaPolicyService: null, mfaEvidenceService: null, ssoBroker: null,
				ssoReturnTargets: null, joinCodeThrottle: null)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private static ResetPasswordForUserView Posted() => new ResetPasswordForUserView { UserId = Person, Password = "Chosen-by-admin-1", ConfirmPassword = "Chosen-by-admin-1" };

		private void VerifyPasswordReset(Times times) =>
			_userManager.Verify(m => m.ResetPasswordAsync(It.IsAny<IdentityUser>(), It.IsAny<string>(), It.IsAny<string>()), times);

		[Test]
		public async Task A_posted_password_for_a_shared_account_is_ignored()
		{
			var result = await _controller.ResetPasswordForUser(Posted(), CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ResetPasswordForUserView>().Subject;
			model.IsSharedAccount.Should().BeTrue();
			model.UseEmailResetLink.Should().BeTrue();
			model.Password.Should().BeNull();
			VerifyPasswordReset(Times.Never());
		}

		[Test]
		public async Task The_departments_own_account_still_gets_the_password()
		{
			_departments.Setup(d => d.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).ReturnsAsync(false);

			await _controller.ResetPasswordForUser(Posted(), CancellationToken.None);

			VerifyPasswordReset(Times.Once());
		}

		[Test]
		public async Task Someone_removed_from_the_department_is_out_of_its_reach()
		{
			_departments.Setup(d => d.IsAccountSharedOutsideDepartmentAsync(Dept, Person)).ReturnsAsync(false);
			_member.IsDeleted = true;

			(await _controller.ResetPasswordForUser(Posted(), CancellationToken.None)).Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");
			(await _controller.ResetPasswordForUser(Person)).Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");
			VerifyPasswordReset(Times.Never());
		}
	}
}
