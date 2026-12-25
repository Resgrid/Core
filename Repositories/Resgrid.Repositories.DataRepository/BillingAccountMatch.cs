using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>Picks the add-on billing account a provider event belongs to.</summary>
	public static class BillingAccountMatch
	{
		/// <summary>
		/// Departments can share a provider customer (Paddle keeps one per email), so the subscription decides first, then the checkout.
		/// The customer alone decides only when a single account is on it; otherwise nobody is picked, and a payment for an add-on no
		/// account claims is reported by the caller.
		/// That single account is picked even when it now holds another subscription: a late refund or chargeback on the department's previous
		/// subscription is found only this way. The pick is a lookup, not proof of ownership; the billing backends check the subscription,
		/// checkout attempt and stored payment before they write anything.
		/// </summary>
		public static T Pick<T>(IReadOnlyCollection<T> matches, Func<T, string> subscriptionOf, Func<T, string> checkoutOf, string subscriptionId, string checkoutId, string addonName) where T : class
		{
			var exact = subscriptionId == null ? new List<T>() : matches.Where(m => subscriptionOf(m) == subscriptionId).ToList();
			if (exact.Count == 0 && checkoutId != null)
				exact = matches.Where(m => checkoutOf(m) == checkoutId).ToList();
			if (exact.Count > 1)
				throw new InvalidOperationException($"{addonName} billing ownership is ambiguous.");

			return exact.FirstOrDefault() ?? (matches.Count == 1 ? matches.First() : null);
		}
	}
}
