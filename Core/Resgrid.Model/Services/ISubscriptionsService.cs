using Stripe;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Stripe.Checkout;
using Resgrid.Model.Billing.Api;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Interface ISubscriptionsService
	/// </summary>
	public interface ISubscriptionsService
	{
		/// <summary>
		/// Gets the current plan for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="byPassCache">if set to <c>true</c> [by pass cache].</param>
		/// <returns>Task&lt;Plan&gt;.</returns>
		Task<Model.Plan> GetCurrentPlanForDepartmentAsync(int departmentId, bool byPassCache = true);

		/// <summary>
		/// The department's current plan only when the Billing API actually answered: its plan, or the free plan when it reports no
		/// subscription (404) or billing is unconfigured. Null when the read failed (timeout, fault, empty payload), where
		/// <see cref="GetCurrentPlanForDepartmentAsync"/> substitutes the free plan; for callers that act on a plan being lost.
		/// </summary>
		Task<Model.Plan> GetCurrentPlanForDepartmentIfKnownAsync(int departmentId);

		/// <summary>
		/// Gets the plan counts for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;DepartmentPlanCount&gt;.</returns>
		Task<DepartmentPlanCount> GetPlanCountsForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the current payment for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="byPassCache">if set to <c>true</c> [by pass cache].</param>
		/// <returns>Task&lt;Payment&gt;.</returns>
		Task<Payment> GetCurrentPaymentForDepartmentAsync(int departmentId, bool byPassCache = true);

		/// <summary>
		/// Whether the department's plan includes text messages and phone calls. Billing that could not be reached is
		/// <see cref="TextAndVoiceAccess.Unknown"/>, never "not included". Remembered for a few minutes per process, so a broadcast
		/// asks the Billing API once and not once per recipient.
		/// </summary>
		Task<TextAndVoiceAccess> GetTextAndVoiceAccessAsync(int departmentId);


		/// <summary>
		/// Gets the previous non free payment for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="paymentId">The payment identifier.</param>
		/// <returns>Task&lt;Payment&gt;.</returns>
		Task<Payment> GetPreviousNonFreePaymentForDepartmentAsync(int departmentId, int paymentId);


		Task<Payment> GetUpcomingPaymentForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the payment by transaction identifier asynchronous.
		/// </summary>
		/// <param name="transactionId">The transaction identifier.</param>
		/// <returns>Task&lt;Payment&gt;.</returns>
		Task<Payment> GetPaymentByTransactionIdAsync(string transactionId);

		/// <summary>
		/// Gets the plan by identifier asynchronous.
		/// </summary>
		/// <param name="planId">The plan identifier.</param>
		/// <param name="byPassCache">if set to <c>true</c> [by pass cache].</param>
		/// <returns>Task&lt;Plan&gt;.</returns>
		Task<Plan> GetPlanByIdAsync(int planId, bool byPassCache = false);

		/// <summary>
		/// Gets the plan by external identifier asynchronous.
		/// </summary>
		/// <param name="externalId">The external identifier.</param>
		/// <param name="byPassCache">if set to <c>true</c> [by pass cache].</param>
		/// <returns>Task&lt;Plan&gt;.</returns>
		Task<Plan> GetPlanByExternalIdAsync(string externalId, bool byPassCache = false);

		/// <summary>
		/// Gets the payment by identifier asynchronous.
		/// </summary>
		/// <param name="paymentId">The payment identifier.</param>
		/// <returns>Task&lt;Payment&gt;.</returns>
		Task<Payment> GetPaymentByIdAsync(int paymentId);

		/// <summary>
		/// Validates the user selectable buy now plan.
		/// </summary>
		/// <param name="planId">The plan identifier.</param>
		/// <returns><c>true</c> if XXXX, <c>false</c> otherwise.</returns>
		bool ValidateUserSelectableBuyNowPlan(int planId);

		/// <summary>
		/// Saves the payment asynchronous.
		/// </summary>
		/// <param name="payment">The payment.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Payment&gt;.</returns>
		Task<Payment> SavePaymentAsync(Payment payment,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Updates the payment asynchronous.
		/// </summary>
		/// <param name="payment">The payment.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Payment&gt;.</returns>
		Task<Payment> UpdatePaymentAsync(Payment payment,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Inserts the payment asynchronous.
		/// </summary>
		/// <param name="payment">The payment.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Payment&gt;.</returns>
		Task<Payment> InsertPaymentAsync(Payment payment,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Clears the cache for current payment.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		void ClearCacheForCurrentPayment(int departmentId);

		/// <summary>
		/// Gets all payments for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Payment&gt;&gt;.</returns>
		Task<List<Payment>> GetAllPaymentsForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets all non free payments for department asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <returns>Task&lt;List&lt;Payment&gt;&gt;.</returns>
		Task<List<Payment>> GetAllNonFreePaymentsForDepartmentAsync(int departmentId);

		/// <summary>
		/// Gets the possible upgrades for plan.
		/// </summary>
		/// <param name="planId">The plan identifier.</param>
		/// <returns>List&lt;System.Int32&gt;.</returns>
		List<int> GetPossibleUpgradesForPlan(int planId);

		/// <summary>
		/// Gets the possible downgrades for plan.
		/// </summary>
		/// <param name="planId">The plan identifier.</param>
		/// <returns>List&lt;System.Int32&gt;.</returns>
		List<int> GetPossibleDowngradesForPlan(int planId);

		/// <summary>
		/// Determines whether [is plan restricted or free] [the specified plan identifier].
		/// </summary>
		/// <param name="planId">The plan identifier.</param>
		/// <returns><c>true</c> if [is plan restricted or free] [the specified plan identifier]; otherwise, <c>false</c>.</returns>
		bool IsPlanRestrictedOrFree(int planId);

		/// <summary>
		/// Gets the adjusted upgrade price asynchronous.
		/// </summary>
		/// <param name="paymentId">The payment identifier.</param>
		/// <param name="planId">The plan identifier.</param>
		/// <returns>Task&lt;System.Double&gt;.</returns>
		Task<double> GetAdjustedUpgradePriceAsync(int paymentId, int planId);

		/// <summary>
		/// Calculates the cycles till first bill.
		/// </summary>
		/// <param name="balance">The balance.</param>
		/// <param name="cost">The cost.</param>
		/// <returns>Tuple&lt;System.Int32, System.Double&gt;.</returns>
		Tuple<int, double> CalculateCyclesTillFirstBill(double balance, double cost);

		/// <summary>
		/// Creates the free plan payment asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="userId">The user identifier.</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Task&lt;Payment&gt;.</returns>
		Task<Payment> CreateFreePlanPaymentAsync(int departmentId, string userId,
			CancellationToken cancellationToken = default(CancellationToken));

		/// <summary>
		/// Gets a current addon payment by department identifier asynchronous.
		/// </summary>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="planAddonIds">The addon plan identifiers.</param>
		/// <returns>Task&lt;List&lt;PaymentAddon&gt;&gt;.</returns>
		Task<List<PaymentAddon>> GetCurrentPaymentAddonsForDepartmentAsync(int departmentId, List<string> planAddonIds);

		/// <summary>
		/// Gets all plan addons by plan addon type asynchronous.
		/// </summary>
		/// <param name="planAddonType">The type of plan addon.</param>
		/// <returns>Task&lt;List&lt;PlanAddon&gt;&gt;.</returns>
		Task<List<PlanAddon>> GetAllAddonPlansByTypeAsync(PlanAddonTypes planAddonType, bool bypassCache = false);

		/// <summary>
		/// Gets all plan addons active for a subscription asynchronous.
		/// </summary>
		/// <param name="departmentId">The department id to get info for.</param>
		/// <returns>Task&lt;List&lt;PlanAddon&gt;&gt;.</returns>
		Task<List<PlanAddon>> GetCurrentPlanAddonsForDepartmentFromStripeAsync(int departmentId);

		/// <summary>
		/// Gets the current PTT plan addon active for a subscription asynchronous.
		/// </summary>
		/// <param name="departmentId">The department id to get info for.</param>
		/// <returns>Task&lt;PlanAddon&gt;.</returns>
		Task<PlanAddon> GetPTTAddonPlanForDepartmentFromStripeAsync(int departmentId);

		Task<PlanAddon> GetPlanAddonByExternalIdAsync(string externalId);

		Task<PaymentAddon> InsertPaymentAddonAsync(PaymentAddon paymentAddon, CancellationToken cancellationToken = default(CancellationToken));

		Task<bool> HasActiveSubForDepartmentFromStripeAsync(int departmentId);

		Task<PlanAddon> GetPTTAddonForCurrentSubAsync(int departmentId);

		Task<PlanAddon> GetPlanAddonByIdAsync(string planAddonId);

		Task<PlanAddon> AddAddonAddedToExistingSub(int departmentId, Plan plan, PlanAddon addon);
		Task<bool> CancelPlanAddonByTypeFromStripeAsync(int departmentId, int addonType);

		Task<GetCanceledPlanFromStripeData> GetCanceledPlanFromStripeAsync(int departmentId);

		Task<List<PlanAddon>> GetAllAddonPlansAsync();

		Task<PaymentAddon> SavePaymentAddonAsync(PaymentAddon paymentAddon, CancellationToken cancellationToken = default(CancellationToken));

		bool CanPlanSendMessageSms(int planId);

		bool CanPlanSendCallSms(int planId);

		Task<CreateStripeSessionForUpdateData> CreateStripeSessionForUpdate(int departmentId, string stripeCustomerId, string email, string departmentName);

		Task<GetCanceledPlanFromStripeData> GetActiveStripeSubscriptionAsync(string stripeCustomerId);

		Task<GetCanceledPlanFromStripeData> GetActivePTTStripeSubscriptionAsync(string stripeCustomerId);

		Task<bool> ModifyPTTAddonSubscriptionAsync(string stripeCustomerId, long quantity, PlanAddon planAddon);

		Task<bool> CancelSubscriptionAsync(string stripeCustomerId);

		Task<CreateStripeBillingPortalSessionData> CreateStripeSessionForCustomerPortal(int departmentId, string stripeCustomerId, string customerConfigId, string email,
			string departmentName);

		Task<PaymentProviderEvent> SavePaymentEventAsync(PaymentProviderEvent providerEvent, CancellationToken cancellationToken = default(CancellationToken));

		Task<CreateStripeSessionForUpdateData> CreateStripeSessionForSub(int departmentId, string stripeCustomerId, string stripePlanId, int planId, string email, string departmentName, int count, string discountCode = null);

		Task<ChangeActiveSubscriptionData> ChangeActiveSubscriptionAsync(string stripeCustomerId, string stripePlanId);

		Task<CreatePaddleCheckoutData> CreatePaddleCheckoutForSub(int departmentId, string paddleCustomerId, string paddleProductId, int planId, string email, string departmentName, int count, string discountCode = null);

		/// <summary>
		/// Applies a discount code a department entered after signup to its active subscription (Billing API resolves the Stripe
		/// promotion code or Paddle discount). Never null: <see cref="DiscountCodeOutcomes.Unavailable"/> when billing is unreachable.
		/// </summary>
		Task<ApplyDiscountCodeData> ApplyDiscountCodeToDepartmentAsync(int departmentId, string code);

		Task<CreatePaddleCheckoutData> CreatePaddleCheckoutForUpdate(int departmentId, string paddleCustomerId, string email, string departmentName);

		/// <summary>
		/// The department's open Paddle plan subscription. Departments can share one Paddle customer (Paddle keeps one per email), so the
		/// department decides which subscription is meant here and in the Paddle calls below; the customer id may be empty.
		/// </summary>
		Task<GetActivePaddleSubscriptionData> GetActivePaddleSubscriptionAsync(string paddleCustomerId, int departmentId);

		Task<GetActivePaddleSubscriptionData> GetActivePTTPaddleSubscriptionAsync(string paddleCustomerId, int departmentId);

		Task<bool> ChangePaddleSubscriptionAsync(string paddleCustomerId, string paddlePriceId, int departmentId);

		Task<bool> ModifyPaddlePTTAddonSubscriptionAsync(string paddleCustomerId, long quantity, PlanAddon planAddon, int departmentId);

		Task<bool> CancelPaddleSubscriptionAsync(string paddleCustomerId, int departmentId);
	}
}
