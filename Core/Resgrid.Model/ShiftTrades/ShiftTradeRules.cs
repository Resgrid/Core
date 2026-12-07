using System;
using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>
	/// The department's trade rules as pure checks (shifts plan §4.9, R06): lead time, open requests and hours owed when a member asks
	/// for a trade, and whether a pick waits for an approver. No I/O; ShiftsService supplies the counts.
	/// </summary>
	public static class ShiftTradeRules
	{
		/// <summary>The validation errors of a policy (codes; empty when valid).</summary>
		public static List<string> Validate(ShiftTradePolicy policy)
		{
			var errors = new List<string>();
			if (policy == null)
			{
				errors.Add("policy_required");
				return errors;
			}

			if (!Enum.IsDefined(typeof(ShiftTradeApprovalModes), policy.ApprovalMode))
				errors.Add("approval_mode_invalid");
			if (policy.ApprovalAboveHoursOwed.HasValue && (policy.ApprovalAboveHoursOwed < 0 || policy.ApprovalAboveHoursOwed > ShiftTradePolicy.MaxHoursLimit))
				errors.Add("approval_hours_invalid");
			if (policy.MaxOpenRequests.HasValue && (policy.MaxOpenRequests < 1 || policy.MaxOpenRequests > ShiftTradePolicy.MaxOpenRequestsLimit))
				errors.Add("max_open_invalid");
			if (policy.MaxHoursOwed.HasValue && (policy.MaxHoursOwed < 0 || policy.MaxHoursOwed > ShiftTradePolicy.MaxHoursLimit))
				errors.Add("max_hours_invalid");
			if (policy.LeadTimeHours.HasValue && (policy.LeadTimeHours < 0 || policy.LeadTimeHours > ShiftTradePolicy.MaxLeadTimeHours))
				errors.Add("lead_time_invalid");
			if (policy.RepaymentDays.HasValue && (policy.RepaymentDays < 1 || policy.RepaymentDays > ShiftTradePolicy.MaxRepaymentDays))
				errors.Add("repayment_days_invalid");
			return errors;
		}

		/// <summary>
		/// Whether a member may ask to trade a shift that starts at <paramref name="shiftStartUtc"/>.
		/// </summary>
		/// <param name="openRequests">The member's trade requests not yet completed (open or waiting for approval).</param>
		/// <param name="hoursOwed">Hours the member owes everyone now (from the ledger).</param>
		public static ShiftActionErrors CheckRequest(ShiftTradePolicy policy, DateTime nowUtc, DateTime? shiftStartUtc, int openRequests, decimal hoursOwed)
		{
			if (policy == null)
				return ShiftActionErrors.None;

			if (policy.LeadTimeHours.HasValue && policy.LeadTimeHours > 0 && shiftStartUtc.HasValue && shiftStartUtc.Value - nowUtc < TimeSpan.FromHours(policy.LeadTimeHours.Value))
				return ShiftActionErrors.TradeLeadTime;

			if (policy.MaxOpenRequests.HasValue && openRequests >= policy.MaxOpenRequests.Value)
				return ShiftActionErrors.TradeLimitReached;

			// Owing exactly the limit is allowed; anything above it is not (the new trade would only add to it).
			if (policy.MaxHoursOwed.HasValue && hoursOwed > policy.MaxHoursOwed.Value)
				return ShiftActionErrors.TradeHoursOwedLimit;

			return ShiftActionErrors.None;
		}

		/// <summary>
		/// Whether a pick waits for an approver: the shift requires approval, the department requires it for every trade, or the pick would
		/// leave the requester owing more than the threshold.
		/// </summary>
		/// <param name="requesterOwedAfter">Hours the requester would owe once the trade completes.</param>
		public static bool NeedsApproval(ShiftTradePolicy policy, bool shiftRequiresApproval, decimal requesterOwedAfter)
		{
			if (shiftRequiresApproval)
				return true;
			if (policy == null)
				return false;
			if (policy.ApprovalMode == (int)ShiftTradeApprovalModes.Always)
				return true;
			return policy.ApprovalAboveHoursOwed.HasValue && requesterOwedAfter > policy.ApprovalAboveHoursOwed.Value;
		}

		/// <summary>The date a debt worked on <paramref name="workDate"/> is due back, or null when the department has no window.</summary>
		public static DateTime? DueOn(ShiftTradePolicy policy, DateTime workDate) =>
			policy?.RepaymentDays > 0 ? workDate.Date.AddDays(policy.RepaymentDays.Value) : (DateTime?)null;
	}
}
