namespace Resgrid.Model
{
	/// <summary>
	/// What a <see cref="ShiftSignup"/> row is (shifts plan §4.3, D20/SF-05, M0446). Persisted in ShiftSignups.Kind; never renumber.
	/// </summary>
	public enum ShiftSignupKinds
	{
		/// <summary>The member asked for the day (pending, approved, or denied; a denial affects only this request).</summary>
		Signup = 0,

		/// <summary>A supervisor took the member off this day, in this row's group only (the standing slot or a signup).</summary>
		Removal = 1,

		/// <summary>A supervisor put the member on this day.</summary>
		SupervisorAssigned = 2,

		/// <summary>
		/// The member asked to be on this day's waitlist (shifts plan SM2): not on the roster and never counted as filling a need. When a
		/// seat opens (a withdrawal or removal), the first waitlisted member for the group is offered it in sign-up order; an approval turns the
		/// row into an approved <see cref="Signup"/>.
		/// </summary>
		Waitlist = 3
	}
}
