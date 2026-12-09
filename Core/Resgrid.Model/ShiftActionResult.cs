namespace Resgrid.Model
{
	/// <summary>
	/// Why a shift signup, trade or roster change was refused. Serialized to API clients as snake_case codes.
	/// </summary>
	public enum ShiftActionErrors
	{
		None = 0,
		NotFound,
		NotAllowed,
		AlreadySignedUp,
		InvalidGroup,
		DayInPast,
		NotOnShift,
		TradeExists,
		NoUsers,
		InvalidOffer,
		NotPending,
		AlreadyOnRoster,
		InvalidRequest,

		/// <summary>The caller does not meet the requirements to take the slot (roles, already on the day).</summary>
		NotEligible,

		/// <summary>Every slot the group offers for the roles the member holds is taken (see <see cref="ShiftSignupEligibility"/>).</summary>
		GroupFull,

		/// <summary>The group lists the roles it needs and the member holds none of them.</summary>
		RoleRequired,

		/// <summary>The department's trade rules need more notice before the shift starts (<see cref="ShiftTradePolicy.LeadTimeHours"/>).</summary>
		TradeLeadTime,

		/// <summary>The member already has as many open trade requests as the department allows.</summary>
		TradeLimitReached,

		/// <summary>The member owes more trade hours than the department allows before asking for another trade.</summary>
		TradeHoursOwedLimit,

		/// <summary>The member is already on the day's waitlist for the group (SM2).</summary>
		AlreadyWaitlisted,

		/// <summary>The group has a seat the member fits (or takes anyone): sign up instead of joining the waitlist (SM2).</summary>
		SeatAvailable,

		/// <summary>The member is not on the day's waitlist (SM2).</summary>
		NotOnWaitlist,

		/// <summary>A waitlist promotion could not finish its labor check and should be attempted again.</summary>
		RetryAdmission
	}

	public class ShiftActionResult<T>
	{
		public T Item { get; set; }

		public Services.LaborRuleGate LaborGate { get; set; }
		public int RecordedOverrides { get; set; }

		public ShiftActionErrors Error { get; set; }

		public bool Success => Error == ShiftActionErrors.None;

		public static ShiftActionResult<T> Ok(T item)
		{
			return new ShiftActionResult<T> { Item = item, Error = ShiftActionErrors.None };
		}

		public static ShiftActionResult<T> Fail(ShiftActionErrors error)
		{
			return new ShiftActionResult<T> { Error = error };
		}
	}
}
