using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Security;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Security;
using Resgrid.Web.Helpers;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// Confirming the account's password so a department's provider may link to it (Profile/AllowSingleSignOn). A department that
	/// requires SSO refuses a password sign-in, but its member has no SSO sign-in to use before the link exists.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class WebReauthenticateLinkTests
	{
		private const string UserId = "user-1";
		private const int Current = 3;
		private const int Target = 7;

		private IHttpContextAccessor _previousAccessor;
		private Mock<IDepartmentsService> _departments;
		private Mock<IExternalIdentityLinkService> _links;
		private Mock<IMfaEvidenceService> _evidence;
		private AccountSecurityController _controller;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId), new Claim(ClaimTypes.NameIdentifier, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, Current.ToString()), new Claim(SessionClaimTypes.SessionId, "session-9")
				}, "Test"))
			};
			http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var user = new IdentityUser { Id = UserId, UserName = "sam", AuthenticationGeneration = 4 };
			var users = new Mock<UserManager<IdentityUser>>(Mock.Of<IUserStore<IdentityUser>>(), null, null, null, null, null, null, null, null);
			users.Setup(m => m.FindByIdAsync(UserId)).ReturnsAsync(user);
			var signIn = new Mock<SignInManager<IdentityUser>>(users.Object, Mock.Of<IHttpContextAccessor>(), Mock.Of<IUserClaimsPrincipalFactory<IdentityUser>>(), null, null, null, null);
			signIn.Setup(s => s.CheckPasswordSignInAsync(user, "own password", true)).ReturnsAsync(Microsoft.AspNetCore.Identity.SignInResult.Success);

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.IsMemberOfDepartmentAsync(Target, UserId)).ReturnsAsync(true);
			var sso = new Mock<IDepartmentSsoService>();
			sso.Setup(s => s.IsSsoEnabledForDepartmentAsync(Target, It.IsAny<CancellationToken>())).ReturnsAsync(true);
			sso.Setup(s => s.IsRequireSsoPolicyActiveAsync(Target, It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_links = new Mock<IExternalIdentityLinkService>();
			_links.Setup(l => l.IsLocalLoginAllowedAsync(UserId, Target, It.IsAny<CancellationToken>())).ReturnsAsync(true);
			_evidence = new Mock<IMfaEvidenceService>();
			var url = new Mock<IUrlHelper>();
			url.Setup(u => u.IsLocalUrl(It.IsAny<string>())).Returns(true);

			_controller = new AccountSecurityController(Mock.Of<IUserSessionService>(), Mock.Of<ISystemAuditsService>(), users.Object, sso.Object, _links.Object,
				_departments.Object, signIn.Object, _evidence.Object, Mock.Of<ISsoBrokerService>(), Mock.Of<ISsoReturnTargetRegistry>())
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				Url = url.Object
			};
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private async Task<ReauthenticateView> PageAsync(int? entry = null, int? link = null) =>
			(await _controller.Reauthenticate("/back", CancellationToken.None, entry: entry, link: link)).Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<ReauthenticateView>().Subject;

		[Test]
		public async Task A_department_that_requires_sso_takes_the_password_to_link_but_not_to_enter()
		{
			(await PageAsync(entry: Target)).PasswordNotAllowed.Should().BeTrue();

			var page = await PageAsync(link: Target);
			page.PasswordNotAllowed.Should().BeFalse();
			page.LinkDepartmentId.Should().Be(Target);
		}

		[Test]
		public async Task The_confirmation_to_link_counts_for_that_department_only()
		{
			var result = await _controller.Reauthenticate(new ReauthenticateView { Password = "own password", ReturnUrl = "/back", LinkDepartmentId = Target }, CancellationToken.None);

			result.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/back");
			_evidence.Verify(e => e.RecordAsync(UserId, It.IsAny<string>(), It.IsAny<UserSessionClientApplication>(), MfaEvidenceKind.FirstFactor, MfaEvidenceMethod.Password,
				MfaEvidencePurpose.SsoLink, It.IsAny<DateTime>(), 4, Target, null, It.IsAny<CancellationToken>()), Times.Once);
		}

		[TestCase(false, true)]
		[TestCase(true, false)]
		public async Task Naming_a_department_does_not_get_around_the_ordinary_rules(bool member, bool localLoginAllowed)
		{
			_departments.Setup(d => d.IsMemberOfDepartmentAsync(Target, UserId)).ReturnsAsync(member);
			_links.Setup(l => l.IsLocalLoginAllowedAsync(UserId, Target, It.IsAny<CancellationToken>())).ReturnsAsync(localLoginAllowed);

			var page = await PageAsync(link: Target);

			page.LinkDepartmentId.Should().BeNull();
			page.PasswordNotAllowed.Should().BeTrue("the session's own department decides, and it does not allow a password here");
		}
	}
}
