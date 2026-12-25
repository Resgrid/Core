using System;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Repositories.DataRepository;

namespace Resgrid.Tests.Repositories
{
	[TestFixture]
	public class BillingAccountMatchTests
	{
		private static AdpBillingAccount Account(int departmentId, string subscriptionId, string checkoutId = null) =>
			new AdpBillingAccount { DepartmentId = departmentId, CustomerId = "ctm_shared", SubscriptionId = subscriptionId, CheckoutId = checkoutId };

		private static int? Pick(string subscriptionId, string checkoutId, params AdpBillingAccount[] matches) =>
			BillingAccountMatch.Pick(matches, m => m.SubscriptionId, m => m.CheckoutId, subscriptionId, checkoutId, "ADP")?.DepartmentId;

		[Test]
		public void The_subscription_then_the_checkout_decides_on_a_shared_customer()
		{
			var first = Account(10, "sub_10", "chk_10");
			var second = Account(20, null, "chk_20");

			Pick("sub_10", "chk_20", first, second).Should().Be(10);
			Pick("sub_20", "chk_20", first, second).Should().Be(20, "a first payment names a subscription no account holds yet");
			Pick("sub_unknown", null, first, second).Should().BeNull("the customer alone cannot tell two departments apart");
			Pick(null, null).Should().BeNull();
		}

		[Test]
		public void A_late_event_on_a_previous_subscription_still_finds_the_only_account_on_the_customer()
		{
			Pick("sub_previous", "txn_refunded", Account(10, "sub_current", "chk_current")).Should().Be(10,
				"the billing backend revokes the old paid interval from this; returning nothing would lose the refund");
		}

		[Test]
		public void Two_accounts_on_one_subscription_are_ambiguous()
		{
			FluentActions.Invoking(() => Pick("sub_10", null, Account(10, "sub_10"), Account(20, "sub_10"))).Should().Throw<InvalidOperationException>();
		}
	}
}
