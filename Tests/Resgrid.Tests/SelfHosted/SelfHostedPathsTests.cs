using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.SelfHosted
{
	/// <summary>
	/// G2 paths around the gates: the plan-gated flag defect (FeatureToggleService, G12 d) and the Workforce Pro pay and bid sweeps, which find
	/// their departments through billing state that a self-hosted server never records.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class SelfHostedPathsTests
	{
		private const int DepartmentId = 31;
		private string _billingUrl, _billingKey;
		private bool _switch;

		[SetUp]
		public void SetUp()
		{
			_billingUrl = SystemBehaviorConfig.BillingApiBaseUrl;
			_billingKey = ApiConfig.BackendInternalApikey;
			_switch = SystemBehaviorConfig.SelfHostedEntitlements;
			SystemBehaviorConfig.BillingApiBaseUrl = "";
			ApiConfig.BackendInternalApikey = "";
		}

		[TearDown]
		public void TearDown()
		{
			SystemBehaviorConfig.BillingApiBaseUrl = _billingUrl;
			ApiConfig.BackendInternalApikey = _billingKey;
			SystemBehaviorConfig.SelfHostedEntitlements = _switch;
		}

		private static FeatureToggleService Toggles(FeatureFlag flag, ISubscriptionsService subscriptions)
		{
			var flags = new Mock<IFeatureFlagRepository>();
			flags.Setup(x => x.GetAllAsync()).ReturnsAsync(() => new List<FeatureFlag> { flag });
			var overrides = new Mock<IFeatureFlagOverrideRepository>();
			overrides.Setup(x => x.GetAllByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new List<FeatureFlagOverride>());
			overrides.Setup(x => x.GetAllAsync()).ReturnsAsync(new List<FeatureFlagOverride>());
			var rules = new Mock<IFeatureFlagTargetingRuleRepository>();
			rules.Setup(x => x.GetAllAsync()).ReturnsAsync(new List<FeatureFlagTargetingRule>());
			var prerequisites = new Mock<IFeatureFlagPrerequisiteRepository>();
			prerequisites.Setup(x => x.GetAllAsync()).ReturnsAsync(new List<FeatureFlagPrerequisite>());
			return new FeatureToggleService(flags.Object, overrides.Object, rules.Object, prerequisites.Object, new Mock<IFeatureFlagUsageRepository>().Object,
				new Mock<ICacheProvider>().Object, new Mock<IEventAggregator>().Object, subscriptions, new Mock<IDepartmentsService>().Object);
		}

		[Test]
		public async Task A_plan_gated_flag_setup_switched_on_works_on_a_self_hosted_server()
		{
			SystemBehaviorConfig.SelfHostedEntitlements = true;
			var flag = new FeatureFlag { FeatureFlagId = 9, FlagKey = "Readiness.FireWatch", Name = "Fire protection", IsEnabledGlobally = true, MinimumPlanType = 30 };
			// Strict and unset: self-hosted mode never asks billing for the plan.
			var subscriptions = new Mock<ISubscriptionsService>(MockBehavior.Strict);

			var evaluation = await Toggles(flag, subscriptions.Object).EvaluateFreshAsync(flag.FlagKey, DepartmentId);

			evaluation.IsEnabled.Should().BeTrue();
			subscriptions.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Without_the_switch_the_synthesized_free_plan_still_gates_the_flag()
		{
			SystemBehaviorConfig.SelfHostedEntitlements = false;
			var flag = new FeatureFlag { FeatureFlagId = 9, FlagKey = "Readiness.FireWatch", Name = "Fire protection", IsEnabledGlobally = true, MinimumPlanType = 30 };
			var subscriptions = new Mock<ISubscriptionsService>(MockBehavior.Strict);
			subscriptions.Setup(x => x.GetCurrentPlanForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Plan { PlanId = 1 });

			var evaluation = await Toggles(flag, subscriptions.Object).EvaluateFreshAsync(flag.FlagKey, DepartmentId);

			evaluation.IsEnabled.Should().BeFalse("hosted and open-source behaviour is unchanged (REQ-G2-06)");
			evaluation.Source.Should().Be(FeatureFlagEvaluationSource.PlanGate);
		}

		private static WorkforceProStateAnnouncer Announcer(IWorkforceProAddonStatesRepository states, IDepartmentsService departments) =>
			new WorkforceProStateAnnouncer(new Mock<IWorkforceProAccessService>(MockBehavior.Strict).Object, states,
				new Mock<IAuditLogsRepository>(MockBehavior.Strict).Object, new Mock<IEventAggregator>(MockBehavior.Strict).Object,
				new Mock<Resgrid.Model.Repositories.Queries.IUnitOfWork>(MockBehavior.Strict).Object, departments);

		[Test]
		public async Task Self_hosted_pay_and_bid_sweeps_visit_every_department_in_pages()
		{
			SystemBehaviorConfig.SelfHostedEntitlements = true;
			var states = new Mock<IWorkforceProAddonStatesRepository>(MockBehavior.Strict);
			var departments = new Mock<IDepartmentsService>(MockBehavior.Strict);
			departments.Setup(d => d.GetAllAsync()).ReturnsAsync(new List<Department>
			{
				new Department { DepartmentId = 9 }, new Department { DepartmentId = 2 }, new Department { DepartmentId = 5 }, null
			});
			var announcer = Announcer(states.Object, departments.Object);

			(await announcer.SweepDepartmentsAsync(0, 2)).Should().Equal(2, 5);
			(await announcer.SweepDepartmentsAsync(5, 2)).Should().Equal(9);
			(await announcer.SweepDepartmentsAsync(9, 2)).Should().BeEmpty();
			states.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Hosted_pay_and_bid_sweeps_still_visit_the_departments_with_billing_state()
		{
			SystemBehaviorConfig.SelfHostedEntitlements = false;
			SystemBehaviorConfig.BillingApiBaseUrl = "https://billing.example.invalid";
			ApiConfig.BackendInternalApikey = "unit-test-only";
			var states = new Mock<IWorkforceProAddonStatesRepository>(MockBehavior.Strict);
			states.Setup(s => s.DepartmentIdsAsync(0, 2)).ReturnsAsync(new List<int> { 7 });
			var departments = new Mock<IDepartmentsService>(MockBehavior.Strict);

			(await Announcer(states.Object, departments.Object).SweepDepartmentsAsync(0, 2)).Should().Equal(7);
			departments.VerifyNoOtherCalls();
		}
	}
}
