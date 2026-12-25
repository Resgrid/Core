using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// A paid entity plan covers exactly the packs bought, without the free plan's 10 entities on top, and any paid plan, even one for the
	/// 10 entities the free plan also covers, unlocks what the free plan does not have.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class SmallestPaidPlanTests
	{
		private const int Dept = 53;
		private bool _redirectHomeToLogin;

		[SetUp]
		public void SetUp()
		{
			_redirectHomeToLogin = Resgrid.Config.SystemBehaviorConfig.RedirectHomeToLogin;
			Resgrid.Config.SystemBehaviorConfig.RedirectHomeToLogin = false; // true (self-hosted) means no plan limits at all
		}

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.RedirectHomeToLogin = _redirectHomeToLogin;

		private static Plan EntityPlan(int planId, long packs) => new Plan
		{
			PlanId = planId, Quantity = packs,
			PlanLimits = new List<PlanLimit> { new PlanLimit { LimitType = (int)PlanLimitTypes.Entities, LimitValue = 10 } }
		};

		private static LimitsService Limits(Plan plan, int users = 0, int units = 0)
		{
			var subscriptions = new Mock<ISubscriptionsService>();
			subscriptions.Setup(s => s.GetCurrentPlanForDepartmentAsync(Dept, It.IsAny<bool>())).ReturnsAsync(plan);
			subscriptions.Setup(s => s.GetCurrentPlanForDepartmentIfKnownAsync(Dept)).ReturnsAsync(plan);
			subscriptions.Setup(s => s.GetPlanCountsForDepartmentAsync(Dept)).ReturnsAsync(new DepartmentPlanCount { UsersCount = users, UnitsCount = units });
			subscriptions.Setup(s => s.IsPlanRestrictedOrFree(It.IsAny<int>())).Returns((int id) => id == 1 || id == 6 || id == 7 || id == 8);
			return new LimitsService(subscriptions.Object, Mock.Of<ICacheProvider>());
		}

		[TestCase(36)]
		[TestCase(37)]
		public async Task One_pack_unlocks_the_paid_features(int planId)
		{
			var plan = EntityPlan(planId, 1);
			var limits = Limits(plan);

			plan.IsFree.Should().BeFalse();
			(await limits.CanDepartmentProvisionNumberAsync(Dept)).Should().BeTrue("text messaging comes with any paid plan");
			(await limits.CanDepartmentUseVoiceAsync(Dept)).Should().BeTrue();
			(await limits.CanDepartmentUseLinksAsync(Dept)).Should().BeTrue();
			(await limits.CanDepartmentCreateOrdersAsync(Dept)).Should().BeTrue();
		}

		[Test]
		public async Task The_free_plan_stays_limited()
		{
			var limits = Limits(EntityPlan(1, 1));

			(await limits.CanDepartmentProvisionNumberAsync(Dept)).Should().BeFalse();
			(await limits.CanDepartmentUseVoiceAsync(Dept)).Should().BeFalse();
			(await limits.CanDepartmentUseLinksAsync(Dept)).Should().BeFalse();
		}

		[TestCase(1, 10)]
		[TestCase(4, 40)]
		public async Task A_paid_plan_covers_exactly_the_packs_bought(int packs, int entities)
		{
			(await Limits(EntityPlan(36, packs), entities - 1).CanDepartmentAddNewUserAsync(Dept, true)).Should().BeTrue();
			(await Limits(EntityPlan(36, packs), entities - 1, 1).CanDepartmentAddNewUserAsync(Dept, true)).Should().BeFalse("the free plan's 10 entities are not added on top");
		}

		[TestCase("Index.cshtml")]
		[TestCase("SelectRegistrationPlan.cshtml")]
		public void Checkout_sells_every_pack_that_is_chosen(string view)
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			var source = System.IO.File.ReadAllText(Path.Combine(directory!.FullName, "Web", "Resgrid.Web", "Areas", "User", "Views", "Subscription", view));
			source.Should().Contain("packs = amount / 10;");
			source.Should().NotContain("/ 10) - 1", "every pack is billed").And.NotContain("costPerUser: 0.0").And.NotContain("at no charge");
		}
	}
}
