using System;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Repositories;
using Resgrid.Model.Security;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.TwoFactor;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;
using TwoFactorController = Resgrid.Web.Areas.User.Controllers.TwoFactorController;
using WebClaims = Resgrid.Web.Helpers.ClaimsAuthorizationHelper;

namespace Resgrid.Tests.Security
{
	/// <summary>A department's encryption key is derived once per process: the derivation is slow by design and some callers are anonymous.</summary>
	[TestFixture, NonParallelizable]
	public class EncryptionKeyReuseTests
	{
		private (string Key, string Salt, int Iterations) _saved;

		[SetUp]
		public void SetUp()
		{
			_saved = (SecurityConfig.EncryptionKey, SecurityConfig.EncryptionSaltValue, SecurityConfig.Pbkdf2Iterations);
			(SecurityConfig.EncryptionKey, SecurityConfig.EncryptionSaltValue, SecurityConfig.Pbkdf2Iterations) = ("reuse-test-key-" + Guid.NewGuid(), "reuse-test-salt-1234", 1000);
		}

		[TearDown]
		public void TearDown() => (SecurityConfig.EncryptionKey, SecurityConfig.EncryptionSaltValue, SecurityConfig.Pbkdf2Iterations) = _saved;

		private static int Derivations() =>
			(int)typeof(EncryptionService).GetProperty("Derivations", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

		[Test]
		public void Many_tokens_for_one_department_cost_one_derivation()
		{
			var before = Derivations();
			var cipher = new EncryptionService().EncryptForDepartment("value", 7, "CODE");
			for (var i = 0; i < 20; i++)
				new EncryptionService().DecryptForDepartment(cipher, 7, "CODE").Should().Be("value");

			(Derivations() - before).Should().Be(1);
		}

		[Test]
		public void Another_department_and_a_changed_key_never_share_a_key()
		{
			var service = new EncryptionService();
			var cipher = service.EncryptForDepartment("value", 7, "CODE");

			service.Invoking(s => s.DecryptForDepartment(cipher, 8, "CODE")).Should().Throw<System.Security.Cryptography.CryptographicException>();

			SecurityConfig.EncryptionKey += "-rotated";
			service.Invoking(s => s.DecryptForDepartment(cipher, 7, "CODE")).Should().Throw<System.Security.Cryptography.CryptographicException>();
		}
	}

	/// <summary>One inbox is one address, however it is written, and a typed name never turns our mail into someone else's message.</summary>
	[TestFixture]
	public class PlainEmailAddressTests
	{
		[TestCase("person@example.com", true)]
		[TestCase(" Person.Name+tag@example.com ", true)]
		[TestCase("x <victim@example.com>", false)]
		[TestCase("<victim@example.com>", false)]
		[TestCase("\"a b\"@example.com", false)]
		[TestCase("one@example.com, two@example.com", false)]
		[TestCase("not-an-address", false)]
		[TestCase("", false)]
		[TestCase(null, false)]
		public void Only_a_bare_address_is_accepted(string value, bool expected) => StringHelpers.IsPlainEmailAddress(value).Should().Be(expected);

		[Test]
		public void A_display_name_does_not_give_an_inbox_a_second_allowance()
		{
			var plain = DepartmentAbuseLimiter.DestinationKey("victim@example.com");

			DepartmentAbuseLimiter.DestinationKey("Someone <Victim@Example.com>").Should().Be(plain);
			DepartmentAbuseLimiter.DestinationKey("other@example.com").Should().NotBe(plain);
		}

		[TestCase("Ada", "Ada")]
		[TestCase("Anne-Marie", "Anne-Marie")]
		[TestCase("visit http://evil.example", "")]
		[TestCase("www.evil.example", "")]
		[TestCase("write to a@evil.example", "")]
		[TestCase("line\r\nbreak", "")]
		public void A_first_name_that_is_really_a_message_is_left_out(string name, string expected) =>
			(EmailService.SafeGreetingName(name) ?? string.Empty).Should().Be(expected);
	}

	/// <summary>Codes typed on the "turn off two-factor" page share the account lockout, so a password alone does not buy unlimited guesses.</summary>
	[TestFixture, NonParallelizable]
	public class DisableTwoFactorLockoutTests
	{
		private const string UserId = "user-1";
		private IHttpContextAccessor _previous;
		private IdentityUser _user;
		private Mock<UserManager<IdentityUser>> _users;

		[SetUp]
		public void SetUp()
		{
			_previous = WebClaims._httpContextAccessor;
			_user = new IdentityUser { Id = UserId, UserName = UserId };
			_users = new Mock<UserManager<IdentityUser>>(Mock.Of<IUserStore<IdentityUser>>(), null, null, null, null, null, null, null, null);
			_users.Object.Options = new IdentityOptions();
			_users.Setup(m => m.GetUserAsync(It.IsAny<ClaimsPrincipal>())).ReturnsAsync(_user);
		}

		[TearDown]
		public void TearDown() => WebClaims._httpContextAccessor = _previous;

		private TwoFactorController Controller()
		{
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, UserId), new Claim(ClaimTypes.PrimaryGroupSid, "42"),
				new Claim(SessionClaimTypes.SessionId, "session-1") }, "test")) };
			WebClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			var localizer = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.TwoFactor.TwoFactor>>();
			localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));
			var evidence = new Mock<IMfaEvidenceService>();
			evidence.Setup(e => e.HasFreshFirstFactorAsync(UserId, It.IsAny<string>(), It.IsAny<long>(), It.IsAny<TimeSpan>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			return new TwoFactorController(_users.Object, null, Mock.Of<ISystemAuditsService>(), UrlEncoder.Default, localizer.Object, Mock.Of<IUserStore<IdentityUser>>(),
				Mock.Of<IUserMfaStateRepository>(), Mock.Of<IUserSessionService>(), evidence.Object, Mock.Of<IMfaPolicyService>(), Mock.Of<IUserPasskeyRepository>(),
				Mock.Of<ISecurityNoticeService>(), Mock.Of<IMfaActivityService>(), Mock.Of<IPasskeyService>(), Mock.Of<IMfaApprovalService>(), Mock.Of<ISsoBrokerService>(),
				Mock.Of<ISsoReturnTargetRegistry>(), Mock.Of<IDepartmentSsoService>(), Mock.Of<IDepartmentsService>(), Mock.Of<Resgrid.Model.Providers.ICacheProvider>(),
				new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider())
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
		}

		[Test]
		public async Task A_wrong_code_counts_towards_the_lockout()
		{
			var controller = Controller();

			(await controller.Disable2FA(new Disable2FAViewModel { Code = "000000" }, CancellationToken.None)).Should().BeOfType<ViewResult>();

			_users.Verify(m => m.AccessFailedAsync(_user), Times.Once);
			_users.Verify(m => m.SetTwoFactorEnabledAsync(_user, false), Times.Never);
		}

		[Test]
		public async Task A_locked_account_gets_no_further_guesses_even_with_the_right_code()
		{
			_users.Setup(m => m.IsLockedOutAsync(_user)).ReturnsAsync(true);
			_users.Setup(m => m.VerifyTwoFactorTokenAsync(_user, It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
			var controller = Controller();

			(await controller.Disable2FA(new Disable2FAViewModel { Code = "123456" }, CancellationToken.None)).Should().BeOfType<ViewResult>();

			controller.ModelState[nameof(Disable2FAViewModel.Code)].Errors.Should().ContainSingle().Which.ErrorMessage.Should().Be("CodeLockedOutError");
			_users.Verify(m => m.SetTwoFactorEnabledAsync(_user, false), Times.Never);
		}
	}
}
