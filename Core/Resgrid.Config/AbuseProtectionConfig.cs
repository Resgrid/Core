namespace Resgrid.Config
{
	/// <summary>
	/// Per-department caps on actions that make Resgrid send mail, texts or calls on a department's behalf. They exist because a
	/// department admin controls who gets those sends (December 2026: a one-hour-old free department pointed member accounts at
	/// outside addresses and messaged them, about 41,000 phishing emails). Member sends now go only to verified addresses and
	/// numbers (VerificationConfig); these caps bound everything else: sends to addresses and numbers a department types (invites,
	/// e-sign links, records packets, learners, invoices), inbound mail turned into member mail, verification codes, and the
	/// volume of member broadcasts from a department that is days old. The caps are fixed windows over the shared cache
	/// (<c>DepartmentAbuseLimiter</c>); a cache outage lets the action through. A cap of 0 turns that cap off. Override as usual
	/// (e.g. RESGRID:AbuseProtectionConfig:NewDepartmentMessagesPerDay).
	/// </summary>
	public static class AbuseProtectionConfig
	{
		/// <summary>A department younger than this many days gets the new-department caps below. 0 turns them off.</summary>
		public static int NewDepartmentAgeDays = 30;

		// ── Member broadcasts (compose, chatbot send and poll, communication tests) ───────────

		/// <summary>Messages a new department may send per hour (one per send whatever the recipient count).</summary>
		public static int NewDepartmentMessagesPerHour = 30;

		/// <summary>Messages a new department may send per day.</summary>
		public static int NewDepartmentMessagesPerDay = 100;

		/// <summary>
		/// Messages any department may send per day. Off by default: an established department's volume is not capped, so an
		/// integration or an emergency is never stopped by it. Set it only to contain an incident.
		/// </summary>
		public static int DepartmentMessagesPerDay = 0;

		/// <summary>
		/// Emergency recalls any department may start per day. Recalls are not counted as messages, so ordinary message use never
		/// blocks one; this only stops a department repeating them without end (each may send texts and voice calls past the caps).
		/// </summary>
		public static int DepartmentEmergencyRecallsPerDay = 50;

		// ── Inbound mail turned into member mail (group message addresses, distribution lists) ──

		/// <summary>
		/// Inbound emails any department's group message addresses and distribution lists may pass on to members per day. Anyone
		/// on the internet can write to those addresses, so this one applies to established departments too; a new department
		/// also counts them against its message caps above.
		/// </summary>
		public static int DepartmentInboundMessagesPerDay = 500;

		// ── Sends to addresses and numbers a department typed (not verified members) ─────────

		/// <summary>
		/// Emails a new department may send per day to addresses that are not its members' verified addresses: invitations,
		/// new-member welcome mail, e-sign links, records packets, learner invitations, invoices and bids. One per recipient.
		/// A department on the free plan keeps this cap whatever its age.
		/// </summary>
		public static int NewDepartmentExternalEmailsPerDay = 50;

		/// <summary>The same, for any department.</summary>
		public static int DepartmentExternalEmailsPerDay = 1000;

		/// <summary>Texts and voice calls a new department may send per day to numbers it typed (e-sign links, dispatcher callbacks).</summary>
		public static int NewDepartmentExternalTextsPerDay = 20;

		/// <summary>The same, for any department.</summary>
		public static int DepartmentExternalTextsPerDay = 300;

		// ── Verification codes ─────────────────────────────────────────────────────────────

		/// <summary>Verification codes (email, text, voice) a new department's members may have sent per day, all members together.</summary>
		public static int NewDepartmentVerificationSendsPerDay = 30;

		/// <summary>The same, for any department.</summary>
		public static int DepartmentVerificationSendsPerDay = 300;

		/// <summary>
		/// Verification codes one email address or phone number may receive per day, whichever accounts and departments ask for
		/// them, so many accounts cannot bomb one person or pump texts to one premium number.
		/// </summary>
		public static int VerificationSendsPerDestinationPerDay = 6;

		/// <summary>Learner portal account emails (confirm address, reset password, sign-in reminder) one address may receive per day.</summary>
		public static int LearnerAccountEmailsPerDestinationPerDay = 6;

		/// <summary>The same, for all addresses of one department's portal together.</summary>
		public static int DepartmentLearnerAccountEmailsPerDay = 500;

		// ── Automatic replies ─────────────────────────────────────────────────────────────────

		/// <summary>
		/// Automatic acknowledgements a department's call intake mailbox may send per day. The reply goes to the inbound From
		/// address, which a sender can forge, so this bounds how much mail a forger can bounce off the department.
		/// </summary>
		public static int DepartmentIntakeAcknowledgementsPerDay = 200;

		// ── Account changes ───────────────────────────────────────────────────────────────────

		/// <summary>Account email address changes made through a department's profile editor per day, own changes included.</summary>
		public static int DepartmentEmailChangesPerDay = 30;

		// ── Paid lookups ──────────────────────────────────────────────────────────────────────

		/// <summary>
		/// Address lookups (geocoder calls, each one paid unless cached) a department's imports may make per day. Rows that give a
		/// position cost nothing. Lookups past it wait for the next window and the import carries on then. 0 turns the cap off.
		/// </summary>
		public static int DepartmentGeocodeLookupsPerDay = 5000;

		/// <summary>The same for a department on the free plan.</summary>
		public static int FreePlanGeocodeLookupsPerDay = 500;

		/// <summary>
		/// Address and what3words lookups a department's members and apps may make by hand per day (dispatch forms, map searches), counted
		/// apart from the import budget above. 0 turns the cap off.
		/// </summary>
		public static int DepartmentInteractiveLookupsPerDay = 10000;

		/// <summary>The same for a department on the free plan.</summary>
		public static int FreePlanInteractiveLookupsPerDay = 1000;

		/// <summary>
		/// Static map images (each one a paid render or several tiles) a department's signed map links may render per day. A call list shows
		/// several at once and the same picture is served from memory for a while, so this is far above normal use. 0 turns the cap off.
		/// </summary>
		public static int DepartmentStaticMapsPerDay = 20000;
	}
}
