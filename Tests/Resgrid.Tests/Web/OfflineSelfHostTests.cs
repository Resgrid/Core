using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Web.Helpers;
using Resgrid.Web.Models.AccountViewModels;
using Resgrid.Web.Models.LmsLearn;
using Resgrid.WebCore.Attributes;
using Resgrid.WebCore.Models;
using WebAccountController = Resgrid.Web.Controllers.AccountController;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// A self-hosted install can run on a LAN with no internet access and without the Resgrid Billing API. Sign Up must be possible
	/// there (opt-in, SystemBehaviorConfig.AllowSignupWithoutBilling), the public forms must work without Google reCAPTCHA once the
	/// install opts out (WebConfig.RecaptchaDisabled), the hosted-region switcher must not send users to resgrid.com, and the shared
	/// layouts must load their core libraries from the site itself rather than a CDN.
	/// Blank reCAPTCHA keys alone never turn the check off (owner decision 2026-11-25, LmsLearnerPortalCaptchaTests): only the flag does.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class OfflineSelfHostTests
	{
		private const string NotARobotMessage =
			"Please complete the \"I'm not a robot\" check, then send the form again. If you already did, the check expired: tick it again.";

		private string _privateKey;
		private string _publicKey;
		private bool _recaptchaDisabled;
		private string _billingApiBaseUrl;
		private string _backendInternalApikey;
		private bool _allowSignupWithoutBilling;
		private string _resgridBaseUrl;

		private sealed class CaptchaModel : GoogleReCaptchaModelBase
		{
		}

		[SetUp]
		public void SetUp()
		{
			_privateKey = WebConfig.RecaptchaPrivateKey;
			_publicKey = WebConfig.RecaptchaPublicKey;
			_recaptchaDisabled = WebConfig.RecaptchaDisabled;
			_billingApiBaseUrl = SystemBehaviorConfig.BillingApiBaseUrl;
			_backendInternalApikey = ApiConfig.BackendInternalApikey;
			_allowSignupWithoutBilling = SystemBehaviorConfig.AllowSignupWithoutBilling;
			_resgridBaseUrl = SystemBehaviorConfig.ResgridBaseUrl;
		}

		[TearDown]
		public void TearDown()
		{
			WebConfig.RecaptchaPrivateKey = _privateKey;
			WebConfig.RecaptchaPublicKey = _publicKey;
			WebConfig.RecaptchaDisabled = _recaptchaDisabled;
			SystemBehaviorConfig.BillingApiBaseUrl = _billingApiBaseUrl;
			ApiConfig.BackendInternalApikey = _backendInternalApikey;
			SystemBehaviorConfig.AllowSignupWithoutBilling = _allowSignupWithoutBilling;
			SystemBehaviorConfig.ResgridBaseUrl = _resgridBaseUrl;
		}

		#region Sign Up without the Billing API

		[Test]
		public void The_self_hosted_opt_ins_are_off_by_default()
		{
			// Every test that turns them on puts them back, so these are the values a deployment gets when it sets nothing.
			_allowSignupWithoutBilling.Should().BeFalse("SystemBehaviorConfig.AllowSignupWithoutBilling is opt-in");
			_recaptchaDisabled.Should().BeFalse("WebConfig.RecaptchaDisabled is opt-in");
		}

		[TestCase("https://billing.local", "internal-key", false, true, false, TestName = "Hosted: billing configured")]
		[TestCase("", "internal-key", false, false, false, TestName = "Self-hosted: no billing, not opted in")]
		[TestCase("", "internal-key", true, true, true, TestName = "Self-hosted: no billing, opted in")]
		[TestCase("", "", true, false, false, TestName = "Self-hosted: opted in but no internal API key")]
		[TestCase("https://billing.local", "", false, false, false, TestName = "Billing URL without internal API key")]
		public void Sign_up_needs_billing_or_the_self_hosted_opt_in(string billingApiBaseUrl, string backendInternalApikey,
			bool allowSignupWithoutBilling, bool available, bool selfHostedSignup)
		{
			SystemBehaviorConfig.BillingApiBaseUrl = billingApiBaseUrl;
			ApiConfig.BackendInternalApikey = backendInternalApikey;
			SystemBehaviorConfig.AllowSignupWithoutBilling = allowSignupWithoutBilling;

			SignupAvailability.IsAvailable.Should().Be(available);
			SignupAvailability.IsSelfHostedSignupEnabled.Should().Be(selfHostedSignup);
		}

		[Test]
		public void Without_billing_the_register_page_is_offered_only_after_the_self_hosted_opt_in()
		{
			SystemBehaviorConfig.BillingApiBaseUrl = "";
			ApiConfig.BackendInternalApikey = "internal-key";

			SystemBehaviorConfig.AllowSignupWithoutBilling = false;
			Controller().Register().Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("LogOn");

			SystemBehaviorConfig.AllowSignupWithoutBilling = true;
			Controller().Register().Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<RegisterViewModel>();
		}

		// PR #598: with plan selection required and no Billing API, a self-hosted signup could never reach a paid plan, so the
		// filter sent every User-area page to the plan picker for good. Without billing the filter stands aside (and Register
		// provisions the free plan); with billing it still enforces the choice.
		// Round 3 (A14): only a missing Billing API URL lets departments through. A URL without the internal API key is a hosted
		// install whose sign up is off; the plan is still enforced there (from the local payments), as before PR #598.
		[TestCase("", "internal-key", false, TestName = "Plan selection required, no Billing API: the department is let through")]
		[TestCase("", "", false, TestName = "Plan selection required, no Billing API or internal API key: the department is let through")]
		[TestCase("https://billing.local", "internal-key", true, TestName = "Plan selection required, Billing API configured: no plan goes to the picker")]
		[TestCase("https://billing.local", "", true, TestName = "Plan selection required, Billing API URL without the internal API key: no plan goes to the picker")]
		public async System.Threading.Tasks.Task Required_plan_selection_is_only_enforced_when_billing_can_take_the_payment(string billingApiBaseUrl,
			string backendInternalApikey, bool redirected)
		{
			var requirePlanSelection = SystemBehaviorConfig.RequirePlanSelectionDuringSignup;
			try
			{
				SystemBehaviorConfig.RequirePlanSelectionDuringSignup = true;
				SystemBehaviorConfig.AllowSignupWithoutBilling = true;
				SystemBehaviorConfig.BillingApiBaseUrl = billingApiBaseUrl;
				ApiConfig.BackendInternalApikey = backendInternalApikey;

				var subscriptions = new Moq.Mock<Resgrid.Model.Services.ISubscriptionsService>();
				subscriptions.Setup(x => x.GetCurrentPaymentForDepartmentAsync(7, Moq.It.IsAny<bool>()))
					.Returns(System.Threading.Tasks.Task.FromResult((Resgrid.Model.Payment)null));

				var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
				Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services, subscriptions.Object);
				using var serviceProvider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);

				var httpContext = new DefaultHttpContext
				{
					User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
						new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.PrimaryGroupSid, "7") }, "test")),
					RequestServices = serviceProvider
				};

				var routeData = new Microsoft.AspNetCore.Routing.RouteData();
				routeData.Values["area"] = "User";
				routeData.Values["controller"] = "Home";
				routeData.Values["action"] = "Dashboard";

				var actionContext = new ActionContext(httpContext, routeData, new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
				var filters = new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>();
				var executing = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(actionContext, filters, new Dictionary<string, object>(), null);

				var reachedAction = false;
				await new Resgrid.Web.Filters.RequireActivePlanFilter().OnActionExecutionAsync(executing, () =>
				{
					reachedAction = true;
					return System.Threading.Tasks.Task.FromResult(new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(actionContext, filters, null));
				});

				reachedAction.Should().Be(!redirected);
				if (redirected)
					executing.Result.Should().BeOfType<RedirectToRouteResult>().Which.RouteValues["action"].Should().Be("SelectRegistrationPlan");
				else
					executing.Result.Should().BeNull();
			}
			finally
			{
				SystemBehaviorConfig.RequirePlanSelectionDuringSignup = requirePlanSelection;
			}
		}

		[TestCase("https://app.resgrid.com", true)]
		[TestCase("https://APP.resgrid.com/", true)]
		[TestCase("https://app-eu-central.resgrid.com", true)]
		[TestCase("https://rg.mylocal", false)]
		[TestCase("http://192.168.4.1", false)]
		[TestCase("", false)]
		[TestCase(null, false)]
		public void Region_switcher_is_only_for_hosted_locations(string resgridBaseUrl, bool hosted)
		{
			SystemBehaviorConfig.ResgridBaseUrl = resgridBaseUrl;

			InfoConfig.IsHostedLocation().Should().Be(hosted);
		}

		// QA (qaapp.resgrid.dev) is not one of InfoConfig.Locations and config cannot override that list, so the switcher
		// is gated on "Resgrid runs this deployment" instead: hosted locations plus resgrid.com / resgrid.dev hosts.
		[TestCase("https://app.resgrid.com", true)]
		[TestCase("https://app-eu-central.resgrid.com/", true)]
		[TestCase("https://qaapp.resgrid.dev", true)]
		[TestCase("https://QAAPP.resgrid.dev/", true)]
		[TestCase("https://sjweb.resgrid.dev", true)]
		[TestCase("https://resgrid.dev", true)]
		[TestCase("https://resgrid.local", false)]
		[TestCase("https://rg.mylocal", false)]
		[TestCase("http://192.168.4.1", false)]
		[TestCase("https://notresgrid.com", false)]
		[TestCase("https://resgrid.com.example.net", false)]
		[TestCase("qaapp.resgrid.dev", false)]
		[TestCase("", false)]
		[TestCase(null, false)]
		public void Region_switcher_shows_on_resgrid_operated_deployments_including_qa(string resgridBaseUrl, bool operated)
		{
			SystemBehaviorConfig.ResgridBaseUrl = resgridBaseUrl;

			InfoConfig.IsResgridOperated().Should().Be(operated);
		}

		#endregion

		#region reCAPTCHA: blank keys still refuse; only WebConfig.RecaptchaDisabled turns it off

		[TestCase("")]
		[TestCase("   ")]
		[TestCase(null)]
		[TestCase("configured-secret")]
		public void Without_the_opt_out_a_missing_answer_is_refused_whatever_the_keys(string privateKey)
		{
			WebConfig.RecaptchaDisabled = false;
			WebConfig.RecaptchaPrivateKey = privateKey;
			WebConfig.RecaptchaPublicKey = privateKey;
			var model = new CaptchaModel();

			model.ReCaptchaEnabled.Should().BeTrue("blank keys do not turn reCAPTCHA off");
			GoogleReCaptchaValidationAttribute.IsEnabled.Should().BeTrue();
			// A missing answer fails before any call to Google is made, with the message a person can act on.
			Validate(model).Should().ContainSingle().Which.ErrorMessage.Should().Be(NotARobotMessage);
			new GoogleReCaptchaValidationAttribute().GetValidationResult(null, NewContext(model))
				.ErrorMessage.Should().Be(NotARobotMessage);
		}

		[TestCase("")]
		[TestCase("configured-secret")]
		public void With_the_opt_out_the_answer_is_not_required_and_never_sent_to_google(string privateKey)
		{
			WebConfig.RecaptchaDisabled = true;
			WebConfig.RecaptchaPrivateKey = privateKey;
			var model = new CaptchaModel();

			model.ReCaptchaEnabled.Should().BeFalse();
			GoogleReCaptchaValidationAttribute.IsEnabled.Should().BeFalse();
			Validate(model).Should().BeEmpty();
			// A posted value is not sent to Google either (a call would fail offline and refuse the form).
			new GoogleReCaptchaValidationAttribute().GetValidationResult("token", NewContext(model)).Should().Be(ValidationResult.Success);
			new GoogleReCaptchaValidationAttribute().GetValidationResult(null, NewContext(model)).Should().Be(ValidationResult.Success);
		}

		[Test]
		public void The_opt_out_covers_account_recovery_and_the_learner_portal_forms_and_turning_it_back_on_restores_the_check()
		{
			var forms = new GoogleReCaptchaModelBase[]
			{
				new ForgotPasswordViewModel { Email = "pat@example.org" },
				new LmsLearnForgotModel { Email = "pat@example.org" },
				new LmsLearnResendModel { Email = "pat@example.org" }
			};

			WebConfig.RecaptchaDisabled = true;
			foreach (var form in forms)
				Validate(form).Should().BeEmpty(form.GetType().Name + " needs no reCAPTCHA answer once the install opted out");

			WebConfig.RecaptchaDisabled = false;
			WebConfig.RecaptchaPrivateKey = "";
			foreach (var form in forms)
				Validate(form).Should().ContainSingle(form.GetType().Name)
					.Which.MemberNames.Should().Contain(nameof(GoogleReCaptchaModelBase.GoogleReCaptchaResponse));
		}

		[Test]
		public void The_register_page_model_tells_the_view_whether_to_render_the_widget()
		{
			SystemBehaviorConfig.BillingApiBaseUrl = "https://billing.local";
			ApiConfig.BackendInternalApikey = "internal-key";

			WebConfig.RecaptchaDisabled = false;
			Form(Controller().Register()).ReCaptchaEnabled.Should().BeTrue();

			WebConfig.RecaptchaDisabled = true;
			Form(Controller().Register()).ReCaptchaEnabled.Should().BeFalse();
		}

		/// <summary>The Google script and the widget are only rendered inside the opt-out check, on every page that has them.</summary>
		[TestCase("Web/Resgrid.Web/Views/Account/Register.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/Account/ForgotPassword.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/LmsLearn/Register.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/LmsLearn/Forgot.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/LmsLearn/Resend.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/LmsLearn/_Captcha.cshtml")]
		public void The_captcha_widget_and_google_script_are_only_rendered_when_recaptcha_is_enabled(string view)
		{
			// Razor comments describe the scripts by name; only markup that renders counts.
			var markup = Regex.Replace(File.ReadAllText(FindRepositoryFile(view)), @"@\*.*?\*@", "", RegexOptions.Singleline);
			var guarded = Regex.Matches(markup,
					@"@if \((?:Model\.ReCaptchaEnabled|Resgrid\.WebCore\.Attributes\.GoogleReCaptchaValidationAttribute\.IsEnabled)\)\s*\{(?<body>[^{}]*)\}")
				.Select(m => m.Groups["body"].Value)
				.ToList();

			foreach (var needle in new[] { "https://www.google.com/recaptcha/api.js", "class=\"g-recaptcha\"", "resgrid.recaptcha-field.js" })
			{
				var total = Regex.Matches(markup, Regex.Escape(needle)).Count;
				guarded.Sum(b => Regex.Matches(b, Regex.Escape(needle)).Count)
					.Should().Be(total, $"every {needle} in {view} is inside the reCAPTCHA check");
			}

			guarded.Should().NotBeEmpty();
		}

		#endregion

		#region Core libraries from this site

		[TestCase("Web/Resgrid.Web/Areas/User/Views/Shared/_UserLayout.cshtml")]
		[TestCase("Web/Resgrid.Web/Areas/User/Views/Shared/_MinimalLayout.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/Account/LogOn.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/Shared/_ScriptsPartial.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/Shared/_StylePartial.cshtml")]
		public void Shared_pages_load_scripts_and_styles_from_existing_local_files(string view)
		{
			var markup = File.ReadAllText(FindRepositoryFile(view));

			Regex.Matches(markup, @"<(script|link)\b[^>]*\b(src|href)=""(https?:)?//", RegexOptions.IgnoreCase)
				.Should().BeEmpty($"{view} should not load scripts or styles from another host");

			// Some libraries are not committed under wwwroot/lib but restored by libman when the site is
			// published (see the Dockerfile), so a reference is valid if the file exists or its folder is a
			// libman destination.
			var libmanDestinations = Regex.Matches(File.ReadAllText(FindRepositoryFile("Web/Resgrid.Web/libman.json")),
					@"""destination""\s*:\s*""wwwroot/(?<dir>lib/[^""]+?)/?""")
				.Select(m => m.Groups["dir"].Value + "/")
				.ToList();

			foreach (Match asset in Regex.Matches(markup, @"\b(?:src|href|asp-fallback-src|asp-fallback-href)=""~/(?<path>lib/[^""?]+)"""))
			{
				var path = asset.Groups["path"].Value;
				(File.Exists(FindRepositoryFile("Web/Resgrid.Web/wwwroot/" + path)) || libmanDestinations.Any(d => path.StartsWith(d, StringComparison.Ordinal)))
					.Should().BeTrue($"{view} references ~/{path}");
			}
		}

		/// <summary>
		/// The layouts carry the same integrity as _ScriptsPartial for the same local file (AccountPageScriptsTests pins those to the
		/// files). A stale hash makes the browser refuse the file, which is how the CDN 1.12.3 hash once left pages with no jQuery.
		/// </summary>
		[TestCase("Web/Resgrid.Web/Areas/User/Views/Shared/_UserLayout.cshtml")]
		[TestCase("Web/Resgrid.Web/Areas/User/Views/Shared/_MinimalLayout.cshtml")]
		[TestCase("Web/Resgrid.Web/Views/Account/LogOn.cshtml")]
		public void Layout_jquery_and_bootstrap_carry_the_integrity_pinned_in_the_scripts_partial(string view)
		{
			const string tag = @"<script\s+src=""~/(?<src>[^""]+)""[^>]*?integrity=""(?<integrity>sha384-[^""]+)""";
			var pinned = Regex.Matches(File.ReadAllText(FindRepositoryFile("Web/Resgrid.Web/Views/Shared/_ScriptsPartial.cshtml")), tag, RegexOptions.Singleline)
				.ToDictionary(m => m.Groups["src"].Value, m => m.Groups["integrity"].Value);
			var tags = Regex.Matches(File.ReadAllText(FindRepositoryFile(view)), tag, RegexOptions.Singleline)
				.ToDictionary(m => m.Groups["src"].Value, m => m.Groups["integrity"].Value);

			tags.Keys.Should().Contain(new[] { "lib/jquery/dist/jquery.min.js", "lib/bootstrap/dist/js/bootstrap.min.js" });
			foreach (var script in tags)
			{
				pinned.Should().ContainKey(script.Key);
				script.Value.Should().Be(pinned[script.Key], $"{view} loads ~/{script.Key}");
			}
		}

		#endregion

		private static WebAccountController Controller() =>
			new WebAccountController(userManager: null, signInManager: null, departmentsService: null,
				usersService: null, emailService: null, invitesService: null, userProfileService: null,
				subscriptionsService: null, affiliateService: null, eventAggregator: null,
				systemAuditsService: null, serviceProvider: null, departmentSsoService: null, secLocalizer: null,
				userSessionService: null, externalIdentityLinkService: null, passwordRecoveryService: null, limitsService: null,
				mfaEvidenceService: null, securityNotices: null, mfaActivity: null, loginTransactions: null, passkeys: null, approvals: null,
				mfaPolicy: null, twoFactorLocalizer: null, ssoBroker: null, ssoReturnTargets: null, dataProtection: null, adpStepUp: null, mfaState: null,
				userStore: null, recoveries: null, passkeyRows: null, challenges: null, approvalRows: null, sharedSessions: null, importActivation: null,
				loginThrottle: null, formLimits: null, cacheProvider: null, departmentActivation: new Moq.Mock<Resgrid.Model.Services.IDepartmentActivationService>().Object, contactVerification: new Moq.Mock<Resgrid.Model.Services.IContactVerificationService>().Object)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
			};

		private static RegisterViewModel Form(IActionResult result) =>
			result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<RegisterViewModel>().Subject;

		private static List<ValidationResult> Validate(object model)
		{
			var results = new List<ValidationResult>();
			Validator.TryValidateObject(model, new ValidationContext(model), results, validateAllProperties: true);
			return results;
		}

		private static ValidationContext NewContext(object model)
		{
			return new ValidationContext(model) { MemberName = nameof(GoogleReCaptchaModelBase.GoogleReCaptchaResponse) };
		}

		private static string FindRepositoryFile(string relativePath)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);

			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			if (directory == null)
				throw new InvalidOperationException("Unable to locate the repository root.");

			return Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
		}
	}
}
