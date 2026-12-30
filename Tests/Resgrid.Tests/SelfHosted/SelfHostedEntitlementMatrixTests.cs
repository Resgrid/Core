using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.IncidentLogistics;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.IncidentLogistics;

namespace Resgrid.Tests.SelfHosted
{
	/// <summary>
	/// G2 (industrial-ert-self-hosted-gap-plan.md, AO1): the hosted / self-hosted matrix for every add-on gate. Billing is a strict mock
	/// throughout: in self-hosted mode and on an open-source install without the switch no billing call may be made at all, and on a hosted
	/// cluster the gates answer exactly as before (a live PaymentAddons window, never the synthesized SYSTEM row).
	/// </summary>
	[TestFixture, NonParallelizable]
	public class SelfHostedEntitlementMatrixTests
	{
		private const int DepartmentId = 4242;
		private const string Member = "member-a";
		private const string Unseated = "member-b";

		public enum Modes
		{
			/// <summary>Billing configured, a live paid window.</summary>
			HostedPaid,
			/// <summary>Billing configured, no live window.</summary>
			HostedUnpaid,
			/// <summary>No billing, switch off: the open-source default before G2.</summary>
			OpenSourceNoSwitch,
			/// <summary>No billing, switch on.</summary>
			SelfHosted,
			/// <summary>Switch on while billing is configured: startup refuses, and the gates still answer from billing.</summary>
			MisconfiguredHostedPaid
		}

		private string _billingUrl, _billingKey, _aiDepartments;
		private bool _switch;
		private Mock<ISubscriptionsService> _billing;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IDepartmentSettingsService> _settings;
		private DepartmentModuleSettings _modules;
		private HashSet<string> _offFlags;

		[SetUp]
		public void SetUp()
		{
			_billingUrl = SystemBehaviorConfig.BillingApiBaseUrl;
			_billingKey = ApiConfig.BackendInternalApikey;
			_switch = SystemBehaviorConfig.SelfHostedEntitlements;
			_aiDepartments = AiConfig.SelfHostedDepartmentIds;
			AiConfig.SelfHostedDepartmentIds = "";
			_offFlags = new HashSet<string>();
			_modules = new DepartmentModuleSettings();
			_flags = new Mock<IFeatureToggleService>(MockBehavior.Strict);
			_flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), DepartmentId))
				.ReturnsAsync((string key, int _) => new FeatureFlagEvaluation { IsEnabled = !_offFlags.Contains(key) });
			_settings = new Mock<IDepartmentSettingsService>(MockBehavior.Strict);
			_settings.Setup(s => s.GetDepartmentModuleSettingsAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _modules);
		}

		[TearDown]
		public void TearDown()
		{
			SystemBehaviorConfig.BillingApiBaseUrl = _billingUrl;
			ApiConfig.BackendInternalApikey = _billingKey;
			SystemBehaviorConfig.SelfHostedEntitlements = _switch;
			AiConfig.SelfHostedDepartmentIds = _aiDepartments;
		}

		/// <summary>Sets the configuration for a mode and a strict billing mock that only answers where billing is configured.</summary>
		private void Use(Modes mode)
		{
			var billed = mode is Modes.HostedPaid or Modes.HostedUnpaid or Modes.MisconfiguredHostedPaid;
			SystemBehaviorConfig.BillingApiBaseUrl = billed ? "https://billing.example.invalid" : "";
			ApiConfig.BackendInternalApikey = billed ? "unit-test-only" : "";
			SystemBehaviorConfig.SelfHostedEntitlements = mode is Modes.SelfHosted or Modes.MisconfiguredHostedPaid;

			_billing = new Mock<ISubscriptionsService>(MockBehavior.Strict);
			if (!billed)
				return;

			var paid = mode != Modes.HostedUnpaid;
			_billing.Setup(s => s.GetAllAddonPlansByTypeAsync(It.IsAny<PlanAddonTypes>(), It.IsAny<bool>()))
				.ReturnsAsync((PlanAddonTypes type, bool _) => new List<PlanAddon> { new PlanAddon { PlanAddonId = "plan-" + (int)type, AddonType = (int)type } });
			_billing.Setup(s => s.GetCurrentPaymentAddonsForDepartmentAsync(DepartmentId, It.IsAny<List<string>>()))
				.ReturnsAsync((int _, List<string> ids) => paid
					? ids.Select(id => new PaymentAddon
					{
						DepartmentId = DepartmentId, PlanAddonId = id, TransactionId = "paid-invoice", Quantity = 2,
						PurchaseOn = DateTime.UtcNow.AddDays(-2), EffectiveOn = DateTime.UtcNow.AddDays(-1), EndingOn = DateTime.UtcNow.AddDays(20)
					}).ToList()
					// The open-source fallback row: never an entitlement for a paid add-on.
					: ids.Select(id => new PaymentAddon
					{
						DepartmentId = DepartmentId, PlanAddonId = id, TransactionId = "SYSTEM",
						EffectiveOn = DateTime.UtcNow.AddDays(-1), EndingOn = DateTime.MaxValue
					}).ToList());
		}

		private static bool ExpectedEntitled(Modes mode, PlanAddonTypes addon) => mode switch
		{
			Modes.HostedPaid or Modes.MisconfiguredHostedPaid => true,
			Modes.SelfHosted => SelfHostedAddonEligibility.IsIncluded(addon),
			_ => false
		};

		private void VerifyBilling(Modes mode)
		{
			if (mode is Modes.SelfHosted or Modes.OpenSourceNoSwitch)
				_billing.VerifyNoOtherCalls();
		}

		// ---------------------------------------------------------------- the switch and the startup guard

		[TestCase(false, "", "", false)]
		[TestCase(true, "", "", true)]
		[TestCase(true, "", "key", true)]
		[TestCase(true, "https://billing", "", false)]
		[TestCase(true, "https://billing", "key", false)]
		[TestCase(false, "https://billing", "key", false)]
		public void Self_hosted_mode_needs_the_switch_and_no_billing_url(bool on, string url, string key, bool active)
		{
			SystemBehaviorConfig.SelfHostedEntitlements = on;
			SystemBehaviorConfig.BillingApiBaseUrl = url;
			ApiConfig.BackendInternalApikey = key;

			SelfHostedMode.IsActive.Should().Be(active);
		}

		[TestCase(false, "", false)]
		[TestCase(true, "", false)]
		[TestCase(false, "https://billing", false)]
		[TestCase(true, "https://billing", true)]
		[TestCase(true, "   ", false)]
		public void Startup_refuses_the_switch_on_a_server_with_billing(bool on, string url, bool refuses)
		{
			SystemBehaviorConfig.SelfHostedEntitlements = on;
			SystemBehaviorConfig.BillingApiBaseUrl = url;
			ApiConfig.BackendInternalApikey = "key";

			Action start = SelfHostedMode.EnsureConsistentAtStartup;
			if (refuses)
			{
				start.Should().Throw<InvalidOperationException>().WithMessage("*SelfHostedEntitlements*BillingApiBaseUrl*");
				SelfHostedMode.GetStartupError().Should().NotBeNull();
			}
			else
			{
				start.Should().NotThrow();
				SelfHostedMode.GetStartupError().Should().BeNull();
			}
		}

		[Test]
		public void Every_web_api_and_worker_host_runs_the_startup_guard_after_loading_configuration()
		{
			var root = RepoRoot();
			foreach (var host in new[]
			{
				"Web/Resgrid.Web/Program.cs", "Web/Resgrid.Web/Startup.cs", "Web/Resgrid.Web.Services/Program.cs", "Web/Resgrid.Web.Services/Startup.cs",
				"Web/Resgrid.Web.Eventing/Program.cs", "Web/Resgrid.Web.Eventing/Startup.cs", "Web/Resgrid.Web.Mcp/Program.cs",
				"Workers/Resgrid.Workers.Console/Program.cs", "Workers/Resgrid.Workers.Events.Console/Program.cs"
			})
			{
				var source = System.IO.File.ReadAllText(Path.Combine(root, host));
				var load = source.IndexOf("ConfigProcessor.LoadAndProcessEnvVariables(", StringComparison.Ordinal);
				var guard = source.IndexOf("SelfHostedMode.EnsureConsistentAtStartup()", StringComparison.Ordinal);
				load.Should().BeGreaterThan(-1, host);
				guard.Should().BeGreaterThan(load, host + " must check after the environment variables are applied");
			}
		}

		// ---------------------------------------------------------------- the one entitlement decision

		private static IEnumerable<TestCaseData> AddonModes() =>
			from addon in Enum.GetValues(typeof(PlanAddonTypes)).Cast<PlanAddonTypes>()
			from mode in Enum.GetValues(typeof(Modes)).Cast<Modes>()
			select new TestCaseData(addon, mode).SetName($"Entitlement_{addon}_{mode}");

		[TestCaseSource(nameof(AddonModes))]
		public async Task Entitlement_matrix(PlanAddonTypes addon, Modes mode)
		{
			Use(mode);
			var result = await new AddonEntitlementService(_billing.Object).GetAsync(DepartmentId, addon);

			result.IsEntitled.Should().Be(ExpectedEntitled(mode, addon));
			result.Source.Should().Be(mode switch
			{
				Modes.SelfHosted => AddonEntitlementSources.SelfHosted,
				Modes.OpenSourceNoSwitch => AddonEntitlementSources.None,
				_ => AddonEntitlementSources.Billing
			});
			if (mode == Modes.SelfHosted)
			{
				result.Unlimited.Should().Be(result.IsEntitled);
				result.Reason.Should().Be(SelfHostedAddonEligibility.For(addon) switch
				{
					SelfHostedAddonAvailability.HostedOnly => AddonEntitlementReasons.HostedOnly,
					SelfHostedAddonAvailability.NotYetAvailable => AddonEntitlementReasons.NotYetAvailable,
					_ => AddonEntitlementReasons.IncludedOnThisServer
				});
			}
			if (mode == Modes.OpenSourceNoSwitch)
				result.Reason.Should().Be(AddonEntitlementReasons.BillingUnconfigured);
			VerifyBilling(mode);
		}

		[Test]
		public void Self_hosted_eligibility_matches_the_owner_decision()
		{
			// Owner 2026-11-26: free unless it relies on a system Resgrid pays for or manages. ADP waits for AO4 (the site's own key service).
			SelfHostedAddonEligibility.For(PlanAddonTypes.ReadinessPro).Should().Be(SelfHostedAddonAvailability.Included);
			SelfHostedAddonEligibility.For(PlanAddonTypes.Lms).Should().Be(SelfHostedAddonAvailability.Included);
			SelfHostedAddonEligibility.For(PlanAddonTypes.WorkforcePro).Should().Be(SelfHostedAddonAvailability.Included);
			SelfHostedAddonEligibility.For(PlanAddonTypes.BusinessOperations).Should().Be(SelfHostedAddonAvailability.Included);
			SelfHostedAddonEligibility.For(PlanAddonTypes.IncidentBackOffice).Should().Be(SelfHostedAddonAvailability.Included);
			SelfHostedAddonEligibility.For(PlanAddonTypes.EnhancedAi).Should().Be(SelfHostedAddonAvailability.IncludedWithPrerequisite);
			SelfHostedAddonEligibility.For(PlanAddonTypes.DedicatedNumber).Should().Be(SelfHostedAddonAvailability.HostedOnly);
			SelfHostedAddonEligibility.For(PlanAddonTypes.ADP).Should().Be(SelfHostedAddonAvailability.NotYetAvailable);
			SelfHostedAddonEligibility.For((PlanAddonTypes)999).Should().Be(SelfHostedAddonAvailability.HostedOnly, "an unknown add-on fails closed");
			SelfHostedAddonEligibility.All.Keys.Should().BeEquivalentTo(Enum.GetValues(typeof(PlanAddonTypes)).Cast<PlanAddonTypes>(),
				"every add-on is classified on purpose");
		}

		[Test]
		public void Unlimited_seats_never_overflow_seat_arithmetic()
		{
			var packs = SelfHostedAddonEligibility.UnlimitedPacks(LmsAddonConfig.PackSize);
			checked
			{
				var seats = packs * Math.Max(1, LmsAddonConfig.PackSize);
				seats.Should().BeGreaterThan(100_000);
				// The LMS external-learner fair use multiplies seats by a percentage.
				Action fairUse = () => _ = Resgrid.Model.Lms.LmsExternalLearnerRules.Allowance(seats);
				fairUse.Should().NotThrow();
				_ = seats * 100;
			}
		}

		// ---------------------------------------------------------------- Enhanced AI departments (ERT-D16)

		[TestCase(false, "", 5, false)]
		[TestCase(false, "5, 6", 5, true)]
		[TestCase(false, "6", 5, false)]
		[TestCase(true, "", 5, true)]
		[TestCase(true, "5", 5, true)]
		[TestCase(true, "6,7", 5, false)]
		[TestCase(true, "abc, 0", 5, true)]
		public void Operator_model_departments(bool selfHosted, string listed, int departmentId, bool allowed)
		{
			Use(selfHosted ? Modes.SelfHosted : Modes.OpenSourceNoSwitch);
			AiConfig.SelfHostedDepartmentIds = listed;

			SelfHostedMode.IsOperatorModelDepartment(departmentId).Should().Be(allowed);
		}

		[Test]
		public async Task Self_hosted_enhanced_ai_restricted_by_the_list_is_not_entitled_elsewhere()
		{
			Use(Modes.SelfHosted);
			AiConfig.SelfHostedDepartmentIds = "1, 2";

			var result = await new AddonEntitlementService(_billing.Object).GetAsync(DepartmentId, PlanAddonTypes.EnhancedAi);

			result.IsEntitled.Should().BeFalse();
			result.Reason.Should().Be(AddonEntitlementReasons.DepartmentNotListed);
			_billing.VerifyNoOtherCalls();
		}

		// ---------------------------------------------------------------- every gate, hosted and self-hosted

		private static IEnumerable<TestCaseData> GateModes() =>
			from mode in Enum.GetValues(typeof(Modes)).Cast<Modes>()
			select new TestCaseData(mode);

		[TestCaseSource(nameof(GateModes))]
		public async Task Readiness_pro_work_orders_and_fire_protection(Modes mode)
		{
			Use(mode);
			var gate = new ReadinessAccessService(_flags.Object, _settings.Object, new AddonEntitlementService(_billing.Object));

			(await gate.CanUseMaintenanceAsync(DepartmentId)).Should().Be(ExpectedEntitled(mode, PlanAddonTypes.ReadinessPro));
			(await gate.CanUseFireProtectionAsync(DepartmentId)).Should().Be(ExpectedEntitled(mode, PlanAddonTypes.ReadinessPro));
			(await gate.CanUseChecklistsAsync(DepartmentId)).Should().BeTrue("checklists are free everywhere");
			VerifyBilling(mode);
		}

		[TestCase(FeatureFlagKeys.MaintenanceWorkOrders)]
		[TestCase(FeatureFlagKeys.ReadinessFireWatch)]
		public async Task Self_hosted_readiness_still_obeys_the_flag_setup_switches(string flag)
		{
			Use(Modes.SelfHosted);
			_offFlags.Add(flag);
			var gate = new ReadinessAccessService(_flags.Object, _settings.Object, new AddonEntitlementService(_billing.Object));

			(await gate.CanUseFireProtectionAsync(DepartmentId)).Should().BeFalse();
			if (flag == FeatureFlagKeys.MaintenanceWorkOrders)
				(await gate.CanUseMaintenanceAsync(DepartmentId)).Should().BeFalse();
			else
				(await gate.CanUseMaintenanceAsync(DepartmentId)).Should().BeTrue();
			_billing.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Self_hosted_readiness_still_obeys_the_department_module_switch()
		{
			Use(Modes.SelfHosted);
			_modules.MaintenanceDisabled = true;
			var gate = new ReadinessAccessService(_flags.Object, _settings.Object, new AddonEntitlementService(_billing.Object));

			(await gate.CanUseMaintenanceAsync(DepartmentId)).Should().BeFalse();
			(await gate.CanUseFireProtectionAsync(DepartmentId)).Should().BeFalse();
			_billing.VerifyNoOtherCalls();
		}

		[TestCaseSource(nameof(GateModes))]
		public async Task Incident_back_office(Modes mode)
		{
			Use(mode);
			var activations = new Mock<IIncidentLedgerRepository<IncidentActivation>>(MockBehavior.Strict);
			activations.Setup(a => a.CountAsync(DepartmentId, It.IsAny<IncidentLedgerQuery>(), It.IsAny<System.Threading.CancellationToken>())).ReturnsAsync(0);
			var gate = new IncidentBackOfficeAccessService(_flags.Object, _settings.Object, new AddonEntitlementService(_billing.Object), activations.Object);

			var expected = ExpectedEntitled(mode, PlanAddonTypes.IncidentBackOffice);
			(await gate.HasActiveAddonAsync(DepartmentId)).Should().Be(expected);
			var access = await gate.GetAccessAsync(DepartmentId);
			access.Licensed.Should().Be(expected);
			access.Level.Should().Be(expected ? IncidentBackOfficeAccessLevels.Full : IncidentBackOfficeAccessLevels.None);
			VerifyBilling(mode);
		}

		[TestCaseSource(nameof(GateModes))]
		public async Task Business_operations_without_pay_links(Modes mode)
		{
			Use(mode);
			var gate = new BusinessOperationsAccessService(_flags.Object, _settings.Object, new AddonEntitlementService(_billing.Object));

			var expected = ExpectedEntitled(mode, PlanAddonTypes.BusinessOperations);
			(await gate.CanUseInvoicingAsync(DepartmentId)).Should().Be(expected);
			(await gate.CanUseContractorBillingAsync(DepartmentId)).Should().Be(expected);
			(await gate.CanUseWorkforceOrThrowAsync(DepartmentId)).Should().Be(expected);
			(await gate.HasActiveAddonAsync(DepartmentId)).Should().Be(expected);
			VerifyBilling(mode);
		}

		[Test]
		public void Self_hosted_never_includes_the_stripe_connect_pay_links()
		{
			// Pay links use Resgrid's Stripe Connect platform account: a separate flag the setup catalog excludes, never an add-on entitlement.
			var folder = new DirectoryInfo(RepoRoot());
			while (folder != null && !Directory.Exists(Path.Combine(folder.FullName, "resgrid-setup")))
				folder = folder.Parent;
			var catalog = folder == null ? null : Path.Combine(folder.FullName, "resgrid-setup", "features", "catalog.ini");
			if (catalog == null || !System.IO.File.Exists(catalog))
				Assert.Ignore("resgrid-setup is not checked out next to Core.");
			var text = System.IO.File.ReadAllText(catalog);
			var business = Regex.Match(text, @"\[business\](?<body>[\s\S]*?)(\r?\n\[|\z)").Groups["body"].Value;
			business.Should().Contain("exclude=").And.Contain(FeatureFlagKeys.PaymentsStripeConnect);
		}

		[TestCaseSource(nameof(GateModes))]
		public async Task Enhanced_ai(Modes mode)
		{
			Use(mode);
			var gate = new EnhancedAiAccessService(_flags.Object, _settings.Object, new AddonEntitlementService(_billing.Object),
				new Mock<IDepartmentDataProtectionService>(MockBehavior.Strict).Object);

			var expected = ExpectedEntitled(mode, PlanAddonTypes.EnhancedAi);
			(await gate.CanUseAsync(DepartmentId, FeatureFlagKeys.AiKnowledge)).Should().Be(expected);
			(await gate.GetActiveAddonStateAsync(DepartmentId)).Should().Be(expected);
			VerifyBilling(mode);
		}

		[TestCaseSource(nameof(GateModes))]
		public async Task Workforce_pro_seats_every_active_member_on_self_hosted(Modes mode)
		{
			Use(mode);
			var self = mode == Modes.SelfHosted;
			// Self-hosted reads no seat rows and records no billing state at all: strict mocks with no setup prove it.
			var seats = new Mock<IWorkforceProSeatsRepository>(self ? MockBehavior.Strict : MockBehavior.Default);
			if (!self)
				seats.Setup(s => s.GetForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<WorkforceProSeat>
				{
					new WorkforceProSeat { DepartmentId = DepartmentId, UserId = Member }
				});
			var states = new Mock<IWorkforceProAddonStatesRepository>(self ? MockBehavior.Strict : MockBehavior.Default);
			var departments = new Mock<IDepartmentsService>(MockBehavior.Strict);
			departments.Setup(d => d.GetActiveMemberUserIdsAsync(DepartmentId))
				.ReturnsAsync(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Member, Unseated });
			var gate = new WorkforceProAccessService(_flags.Object, new AddonEntitlementService(_billing.Object), seats.Object, states.Object, departments.Object);

			var access = await gate.GetAccessAsync(DepartmentId);
			var expected = ExpectedEntitled(mode, PlanAddonTypes.WorkforcePro);
			access.Licensed.Should().Be(expected);
			(await gate.HasActiveAddonAsync(DepartmentId)).Should().Be(expected);
			access.SelfHosted.Should().Be(self);
			if (self)
			{
				access.HoldsSeat(Member).Should().BeTrue();
				access.HoldsSeat(Unseated).Should().BeTrue("every active member is seated on a self-hosted server");
				access.PurchasedSeats.Should().BeGreaterThan(100_000);
				states.VerifyNoOtherCalls();
				seats.VerifyNoOtherCalls();
			}
			else if (expected)
			{
				access.HoldsSeat(Member).Should().BeTrue();
				access.HoldsSeat(Unseated).Should().BeFalse("hosted seats are switched on per member");
			}
			VerifyBilling(mode);
		}

		[TestCaseSource(nameof(GateModes))]
		public async Task Lms_seats_every_active_member_and_never_records_a_lapse_on_self_hosted(Modes mode)
		{
			Use(mode);
			var self = mode == Modes.SelfHosted;
			var states = new Mock<ILmsAddonStatesRepository>(self ? MockBehavior.Strict : MockBehavior.Default);
			var lapses = new Mock<ILmsAddonLapsesRepository>(self ? MockBehavior.Strict : MockBehavior.Default);
			var seats = new Mock<ILmsMemberSeatsRepository>(self ? MockBehavior.Strict : MockBehavior.Default);
			if (!self)
				seats.Setup(s => s.GetForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<LmsMemberSeat>
				{
					new LmsMemberSeat { LmsMemberSeatId = 1, DepartmentId = DepartmentId, UserId = Member, EnabledOn = DateTime.UtcNow.AddDays(-3) }
				});
			var departments = new Mock<IDepartmentsService>(MockBehavior.Strict);
			departments.Setup(d => d.GetActiveMemberUserIdsAsync(DepartmentId))
				.ReturnsAsync(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Member, Unseated });
			var gate = new LmsAccessService(_flags.Object, _settings.Object, new AddonEntitlementService(_billing.Object), states.Object, lapses.Object,
				seats.Object, departments.Object, Mock.Of<Resgrid.Model.Providers.IEventAggregator>(), new Lazy<ILmsSponsorshipService>(() => null));

			var expected = ExpectedEntitled(mode, PlanAddonTypes.Lms);
			var subscription = await gate.GetSubscriptionAsync(DepartmentId);
			subscription.IsEntitled.Should().Be(expected);
			subscription.SelfHosted.Should().Be(self);
			(await gate.CanAuthorAndManageAsync(DepartmentId)).Should().Be(expected);
			(await gate.CanBeTrainedAsync(DepartmentId, Member)).Should().Be(expected);
			if (self)
			{
				(await gate.CanBeTrainedAsync(DepartmentId, Unseated)).Should().BeTrue("every active member is seated on a self-hosted server");
				(await gate.CanBeTrainedAsync(DepartmentId, "not-a-member")).Should().BeFalse();
				(await gate.GetLearnerSeatHoldersAsync(DepartmentId)).Should().BeEquivalentTo(new[] { Member, Unseated });
				(subscription.Packs * LmsAddonConfig.PackSize).Should().BeGreaterThan(100_000);
				states.VerifyNoOtherCalls();
				lapses.VerifyNoOtherCalls();
				seats.VerifyNoOtherCalls();
			}
			VerifyBilling(mode);
		}

		[TestCaseSource(nameof(GateModes))]
		public async Task Dedicated_number_stays_hosted_only(Modes mode)
		{
			Use(mode);
			var gate = new DedicatedNumberAccessService(_flags.Object, _billing.Object, new Mock<IDepartmentsService>(MockBehavior.Strict).Object,
				new Mock<IAddressService>(MockBehavior.Strict).Object, new AddonEntitlementService(_billing.Object));

			// Self-hosted and open-source: unknown, so the number lifecycle never acts and nothing is offered.
			(await gate.GetActiveAddonStateAsync(DepartmentId)).Should().Be(mode switch
			{
				Modes.HostedPaid or Modes.MisconfiguredHostedPaid => true,
				Modes.HostedUnpaid => false,
				_ => (bool?)null
			});
			if (mode is Modes.SelfHosted or Modes.OpenSourceNoSwitch)
			{
				var access = await gate.GetAccessAsync(DepartmentId);
				access.IsOffered.Should().BeFalse();
				access.HasActiveAddon.Should().BeFalse();
			}
			VerifyBilling(mode);
		}

		[Test]
		public async Task Academy_add_on_lessons_follow_the_same_entitlement()
		{
			Use(Modes.SelfHosted);
			var academy = new LmsEntitlementService(_settings.Object, _flags.Object, new AddonEntitlementService(_billing.Object));

			var result = await academy.GetEntitlementsAsync(DepartmentId, new[] { "addon:ReadinessPro", "addon:DedicatedNumber", "addon:Lms" });

			result.Addons.Should().Contain(new[] { "ReadinessPro", "Lms" });
			result.Addons.Should().NotContain("DedicatedNumber");
			_billing.VerifyNoOtherCalls();
		}

		[Test]
		public async Task The_admin_plan_widget_shows_included_add_ons_without_reading_add_on_payments()
		{
			Use(Modes.SelfHosted);
			const int dept = Resgrid.Tests.Dashboard.Widgets.AgentDWidgetTestSupport.Dept;
			const string user = Resgrid.Tests.Dashboard.Widgets.AgentDWidgetTestSupport.User;
			// Strict: the plan block reads the plan and payment as before; add-on plans and payments are never read.
			var billing = new Mock<ISubscriptionsService>(MockBehavior.Strict);
			billing.Setup(s => s.GetCurrentPlanForDepartmentAsync(dept, false)).ReturnsAsync(new Plan { PlanId = 1, Name = "Free" });
			billing.Setup(s => s.GetCurrentPaymentForDepartmentAsync(dept, false)).ReturnsAsync((Payment)null);
			var limits = new Mock<ILimitsService>();
			limits.Setup(l => l.GetLimitsForEntityPlanWithFallbackAsync(dept, false)).ReturnsAsync(new DepartmentLimits { PersonnelLimit = 10, PersonnelCount = 4 });
			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(a => a.CanUserManageSubscriptionAsync(user, dept)).ReturnsAsync(true);
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.IsEnabledAsync(It.IsAny<string>(), dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);
			var widget = new Resgrid.Services.Dashboard.Widgets.Administration.AdminPlanWidgetProvider(billing.Object, limits.Object, authorization.Object,
				flags.Object, new AddonEntitlementService(billing.Object));

			var data = (Resgrid.Model.Dashboard.Widgets.Administration.AdminPlanWidgetData)await widget.GetDataAsync(
				Resgrid.Tests.Dashboard.Widgets.AgentDWidgetTestSupport.Context("admin.plan", Resgrid.Tests.Dashboard.Widgets.AgentDWidgetTestSupport.Viewer(admin: true)),
				System.Threading.CancellationToken.None);

			data.Addons.Where(a => a.Held).Select(a => a.Key).Should()
				.BeEquivalentTo("PTT", "ReadinessPro", "BusinessOperations", "IncidentBackOffice", "EnhancedAi", "WorkforcePro");
			data.Addons.Where(a => !a.Held).Select(a => a.Key).Should().BeEquivalentTo("DedicatedNumber", "ADP");
			data.Addons.Should().OnlyContain(a => !a.Cancelled && a.EndsOn == null);
		}

		// ---------------------------------------------------------------- one code path (REQ-G2-06)

		[Test]
		public void No_gate_reads_add_on_payments_itself()
		{
			// The entitlement service is the only reader of add-on payments for a gate. The remaining readers are listed with why.
			var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				["Core/Resgrid.Services/AddonEntitlementService.cs"] = "the one decision",
				["Core/Resgrid.Services/SubscriptionsService.cs"] = "the Billing API client",
				["Core/Resgrid.Services/VoiceService.cs"] = "PTT, free on self-hosted through the synthesized SYSTEM row by design",
				["Core/Resgrid.Services/DepartmentDataProtectionService.cs"] = "ADP, self-hosted profile AO4 not built; hosted-only until then",
				["Web/Resgrid.Web/Areas/User/Controllers/SubscriptionController.cs"] = "hosted add-on cards and the ADP purchase page; self-hosted returns before reading",
				["Core/Resgrid.Services/Dashboard/Widgets/Administration/AdminPlanWidgetProvider.cs"] = "display of held, cancelled and end dates on hosted; self-hosted asks the entitlement service"
			};
			var root = RepoRoot();
			var offenders = new List<string>();
			foreach (var folder in new[] { "Core", "Web", "Workers", "Providers", "Repositories" })
				foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
				{
					var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
					if (relative.Contains("/bin/") || relative.Contains("/obj/") || relative.EndsWith("/ISubscriptionsService.cs", StringComparison.Ordinal))
						continue;
					if (System.IO.File.ReadAllText(file).Contains("GetCurrentPaymentAddonsForDepartmentAsync(", StringComparison.Ordinal) && !allowed.ContainsKey(relative))
						offenders.Add(relative);
				}

			offenders.Should().BeEmpty("add-on gates ask IAddonEntitlementService (G2, REQ-G2-06)");
		}

		[Test]
		public void The_entitlement_service_is_registered()
		{
			var module = System.IO.File.ReadAllText(Path.Combine(RepoRoot(), "Core", "Resgrid.Services", "ServicesModule.cs"));
			module.Should().Contain("RegisterType<AddonEntitlementService>().As<IAddonEntitlementService>()");
		}

		private static string RepoRoot()
		{
			var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (root != null && !System.IO.File.Exists(Path.Combine(root.FullName, "Resgrid.sln")))
				root = root.Parent;
			Assert.That(root, Is.Not.Null);
			return root.FullName;
		}
	}
}
