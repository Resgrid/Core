using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Onboarding;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Helpers;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Add Person sends a welcome email to an address the administrator typed, so it counts against the department's daily
	/// external email cap before the account is made; and a free plan's new member gets no SMS options whatever the form posted
	/// (worked out from the department's payment on the server, never from a posted field).
	/// </summary>
	[TestFixture, NonParallelizable]
	public class PersonnelAddPersonExternalCapTests
	{
		private const int DepartmentId = 61;
		private const string Caller = "CALLER-CAP";
		private const string NewUserId = "NEW-CAP";

		private IHttpContextAccessor _previousAccessor;
		private Mock<IMemberProvisioningService> _provisioning;
		private Mock<IDepartmentAbuseLimiter> _limiter;
		private Mock<ISubscriptionsService> _subscriptions;
		private MemberProvisioningRequest _provisioned;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			_provisioned = null;

			_provisioning = new Mock<IMemberProvisioningService>();
			_provisioning.Setup(x => x.ProvisionAsync(It.IsAny<MemberProvisioningRequest>(), It.IsAny<ImportEffectPolicy>(), It.IsAny<CancellationToken>()))
				.Callback((MemberProvisioningRequest r, ImportEffectPolicy p, CancellationToken c) => _provisioned = r)
				.ReturnsAsync(new MemberProvisioningResult { Succeeded = true, UserId = NewUserId });

			_limiter = new Mock<IDepartmentAbuseLimiter>();
			_limiter.Setup(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			_subscriptions = new Mock<ISubscriptionsService>();
			_subscriptions.Setup(x => x.IsPlanRestrictedOrFree(1)).Returns(true);
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		private PersonnelController Build()
		{
			var authorization = new Mock<Resgrid.Model.Services.IAuthorizationService>();
			authorization.Setup(x => x.CanUserAddNewUserAsync(DepartmentId, Caller)).ReturnsAsync(true);
			var limits = new Mock<ILimitsService>();
			limits.Setup(x => x.CanDepartmentAddNewUserAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(true);
			var users = new Mock<IUsersService>();
			users.Setup(x => x.GetUserById(NewUserId, It.IsAny<bool>())).Returns(new IdentityUser { Id = NewUserId, UserName = "newperson" });
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(x => x.GetAllGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<DepartmentGroup>());
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Cap Test" });
			departments.Setup(x => x.GetDepartmentByUserIdAsync(Caller, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Cap Test" });
			var phones = new Mock<IPhoneNumberProcesserProvider>();
			phones.Setup(x => x.Process(It.IsAny<string>(), It.IsAny<string>()))
				.Returns((string n, string c) => new PhoneNumberResult { IsValid = true, InternationalNumber = n });
			var localizer = new Mock<IStringLocalizer<Resgrid.Localization.Common>>();
			localizer.Setup(x => x[It.IsAny<string>()]).Returns((string name) => new LocalizedString(name, name));
			var userManager = new Mock<UserManager<IdentityUser>>(Mock.Of<IUserStore<IdentityUser>>(), null, null, null, null, null, null, null, null);
			userManager.Setup(x => x.FindByIdAsync(NewUserId)).ReturnsAsync(new IdentityUser { Id = NewUserId, UserName = "newperson", Email = "new@example.com" });

			var known = new Dictionary<Type, object>
			{
				[typeof(Resgrid.Model.Services.IAuthorizationService)] = authorization.Object,
				[typeof(ILimitsService)] = limits.Object,
				[typeof(IUsersService)] = users.Object,
				[typeof(IDepartmentGroupsService)] = groups.Object,
				[typeof(IDepartmentsService)] = departments.Object,
				[typeof(IMemberProvisioningService)] = _provisioning.Object,
				[typeof(IDepartmentAbuseLimiter)] = _limiter.Object,
				[typeof(ISubscriptionsService)] = _subscriptions.Object,
				[typeof(IPhoneNumberProcesserProvider)] = phones.Object,
				[typeof(IStringLocalizer<Resgrid.Localization.Common>)] = localizer.Object,
				[typeof(UserManager<IdentityUser>)] = userManager.Object
			};

			var constructor = typeof(PersonnelController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p => known.TryGetValue(p.ParameterType, out var value) ? value :
				((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType))).Object).ToArray();
			var controller = (PersonnelController)constructor.Invoke(arguments);

			var claims = new List<Claim>
			{
				new Claim(ClaimTypes.PrimarySid, Caller), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()),
				new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update)
			};
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
			http.Connection.RemoteIpAddress = IPAddress.Loopback;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			controller.TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>());
			return controller;
		}

		private static AddPersonModel Posted(bool welcomeEmail, bool sms = false) => new AddPersonModel
		{
			Username = "newperson",
			FirstName = "New",
			LastName = "Person",
			Email = "new@example.com",
			NewPassword = "Password123",
			ConfirmPassword = "Password123",
			Carrier = sms ? MobileCarriers.Verizon : MobileCarriers.None,
			Profile = sms
				? new UserProfile { MobileNumber = "+15555550100", SendSms = true, SendMessageSms = true, SendNotificationSms = true }
				: new UserProfile(),
			SendAccountCreationNotification = welcomeEmail
		};

		private static Task<IActionResult> Post(PersonnelController controller, AddPersonModel model) =>
			controller.AddPerson(model, new FormCollection(new Dictionary<string, StringValues>()), CancellationToken.None);

		[Test]
		public async Task A_welcome_email_past_the_external_email_cap_creates_no_account()
		{
			_limiter.Setup(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
			var controller = Build();

			var result = await Post(controller, Posted(welcomeEmail: true));

			result.Should().BeOfType<ViewResult>();
			controller.ModelState.IsValid.Should().BeFalse();
			controller.ModelState[string.Empty].Errors.Select(e => e.ErrorMessage).Should().Contain("ExternalEmailLimitReached");
			_provisioning.Verify(x => x.ProvisionAsync(It.IsAny<MemberProvisioningRequest>(), It.IsAny<ImportEffectPolicy>(), It.IsAny<CancellationToken>()), Times.Never);
			_limiter.Verify(x => x.TryAcquireExternalEmailAsync(It.Is<Department>(d => d.DepartmentId == DepartmentId), 1, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Adding_a_person_without_the_welcome_email_spends_no_cap()
		{
			_limiter.Setup(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

			await Post(Build(), Posted(welcomeEmail: false));

			_provisioning.Verify(x => x.ProvisionAsync(It.IsAny<MemberProvisioningRequest>(), It.IsAny<ImportEffectPolicy>(), It.IsAny<CancellationToken>()), Times.Once);
			_limiter.Verify(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_free_plan_member_is_created_with_every_sms_option_off()
		{
			_subscriptions.Setup(x => x.GetCurrentPaymentForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Payment { PlanId = 1 });

			await Post(Build(), Posted(welcomeEmail: false, sms: true));

			_provisioned.Should().NotBeNull();
			_provisioned.Profile.SendSms.Should().BeFalse();
			_provisioned.Profile.SendMessageSms.Should().BeFalse();
			_provisioned.Profile.SendNotificationSms.Should().BeFalse();
		}

		[Test]
		public async Task A_paid_plan_member_keeps_the_sms_options_the_form_posted()
		{
			_subscriptions.Setup(x => x.GetCurrentPaymentForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Payment { PlanId = 20 });

			await Post(Build(), Posted(welcomeEmail: false, sms: true));

			_provisioned.Should().NotBeNull();
			_provisioned.Profile.SendSms.Should().BeTrue();
			_provisioned.Profile.SendMessageSms.Should().BeTrue();
			_provisioned.Profile.SendNotificationSms.Should().BeTrue();
		}
	}
}
