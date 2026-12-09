using System;

namespace Resgrid.Model
{
	public enum ShiftRosterSources
	{
		/// <summary>On the shift's standing roster (ShiftPersons) for every day of an Assigned shift.</summary>
		Assigned = 0,

		/// <summary>Signed up for the day themselves.</summary>
		Signup = 1,

		/// <summary>A supervisor put them on this one day.</summary>
		SupervisorAssigned = 2,

		/// <summary>Working this slot because a trade moved it to them.</summary>
		Trade = 3
	}

	/// <summary>
	/// One person on a specific shift day after standing roster, signups, single-day supervisor edits and completed
	/// trades have all been applied. Built by the shifts service; not persisted.
	/// </summary>
	public class ShiftDayRosterEntry
	{
		public string UserId { get; set; }

		/// <summary>The department group (team) the person fills a slot for, when the slot is tied to one.</summary>
		public int? DepartmentGroupId { get; set; }

		public ShiftRosterSources Source { get; set; }

		/// <summary>The signup backing this entry; null for standing-roster entries.</summary>
		public int? ShiftSignupId { get; set; }

		public DateTime? AssignedStartsOnUtc { get; set; }

		public DateTime? AssignedEndsOnUtc { get; set; }

		public bool Covers(DateTime utcNow) =>
			(!AssignedStartsOnUtc.HasValue || AssignedStartsOnUtc.Value <= utcNow) &&
			(!AssignedEndsOnUtc.HasValue || AssignedEndsOnUtc.Value > utcNow);

		/// <summary>
		/// Waiting for supervisor approval. Pending entries are shown on the day but are not on duty and do not fill needs.
		/// </summary>
		public bool ApprovalPending { get; set; }

		/// <summary>For <see cref="ShiftRosterSources.Trade"/>, whose slot this was before the trade.</summary>
		public string TradedFromUserId { get; set; }

		/// <summary>The trade that put this person here, for <see cref="ShiftRosterSources.Trade"/>.</summary>
		public int? ShiftSignupTradeId { get; set; }

		/// <summary>
		/// On approved time off or other off-duty leave for the day (D45): still shown on the day as "Off" (never the type, D14), but not on
		/// duty, does not fill needs and is not dispatched.
		/// </summary>
		public bool OnLeave { get; set; }

		/// <summary>The member is hidden in the department: kept on the roster for coverage and flagged for display (SF-02, SM1).</summary>
		public bool IsHiddenMember { get; set; }

		/// <summary>Certification gaps for the group's required roles the member holds (SF-21; warn only in SM1).</summary>
		public System.Collections.Generic.List<Resgrid.Model.Roster.RosterCertificationWarning> CertificationWarnings { get; set; } =
			new System.Collections.Generic.List<Resgrid.Model.Roster.RosterCertificationWarning>();

		/// <summary>Overlaps for the member during the day (SF-22): another shift, a deployment, a calendar item or a class session.</summary>
		public System.Collections.Generic.List<Resgrid.Model.Roster.RosterConflict> Conflicts { get; set; } =
			new System.Collections.Generic.List<Resgrid.Model.Roster.RosterConflict>();

		public bool IsOnDuty()
		{
			return !ApprovalPending && !OnLeave;
		}
	}
}
