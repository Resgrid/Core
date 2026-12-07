using System;
using System.Collections.Generic;

namespace Resgrid.Model.Roster
{
	/// <summary>
	/// Where a roster segment came from (shifts plan §4.3). Values 0–3 equal <see cref="ShiftRosterSources"/> so a shift-day roster entry
	/// maps one to one. Never renumber: the values reach the v4 API, workflow payloads and SM7 timecards.
	/// </summary>
	public enum RosterSegmentSources
	{
		/// <summary>On the shift's standing roster (ShiftPersons).</summary>
		Standing = 0,

		/// <summary>Signed up for the day.</summary>
		Signup = 1,

		/// <summary>Put on the day by a supervisor.</summary>
		SupervisorAssigned = 2,

		/// <summary>Working the slot because a completed trade moved it to them.</summary>
		Trade = 3,

		/// <summary>On a static (unit) shift's crew (D6).</summary>
		Static = 4,

		/// <summary>On a shift day's Dispatcher Desk roster (D7: desk tables kept, merged here).</summary>
		Dispatcher = 5,

		/// <summary>Filled an open vacancy through an offer or recall (SM5).</summary>
		Callback = 6,

		/// <summary>Held over past the end of their own segment (SM4).</summary>
		Holdover = 7,

		/// <summary>Came in before the start of their own segment (SM4).</summary>
		EarlyRelief = 8,

		/// <summary>Works part of a day (SM4).</summary>
		Partial = 9
	}

	/// <summary>Whether a segment puts its member on duty. Never renumber.</summary>
	public enum RosterSegmentStates
	{
		Confirmed = 0,

		/// <summary>Waiting for supervisor approval: listed, never on duty, never fills a need.</summary>
		Pending = 1
	}

	/// <summary>A certification gap on a segment (SF-21; warn only in SM1, Block is SM3's per-department option).</summary>
	public sealed class RosterCertificationWarning
	{
		/// <summary>The personnel role whose certification requirement the member does not meet.</summary>
		public int RoleId { get; set; }

		/// <summary>The certification types the member lacks or let lapse for the role (each type's code, else its name), comma separated: data, not text.</summary>
		public string Reason { get; set; }
	}

	/// <summary>The kind of thing a segment overlaps for the same member (SF-22, warn only).</summary>
	public enum RosterConflictKinds
	{
		/// <summary>Another roster segment (a second shift, a static crew, a desk row) for the same member.</summary>
		Segment = 1,

		/// <summary>A deployment the member is on.</summary>
		Deployment = 2,

		/// <summary>A calendar item the member is signed up for or required at.</summary>
		CalendarItem = 3,

		/// <summary>A training class session the member is enrolled in.</summary>
		TrainingSession = 4
	}

	/// <summary>One overlap found for a segment's member. Holds ids, names of content and instants only (operational data).</summary>
	public sealed class RosterConflict
	{
		public RosterConflictKinds Kind { get; set; }

		/// <summary>The id of what it overlaps, as text (shift day, deployment, calendar item or class session id).</summary>
		public string SubjectId { get; set; }

		/// <summary>A display label: the other shift's name, the calendar item's title, the class name.</summary>
		public string Label { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }
	}

	/// <summary>
	/// One member on duty (or listed) for one window, computed by <see cref="RosterResolver"/> from every source and never stored as truth
	/// (shifts plan §4.3). Every consumer reads these: on duty, dispatch, shift-driven staffing, coverage, timecards.
	/// </summary>
	public sealed class RosterSegment
	{
		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		public int? ShiftId { get; set; }

		public int? ShiftDayId { get; set; }

		/// <summary>The shift's (or static shift's) display name.</summary>
		public string ShiftName { get; set; }

		/// <summary>Static shifts (<see cref="RosterSegmentSources.Static"/>): the workshift and its day.</summary>
		public string WorkshiftId { get; set; }

		public string WorkshiftDayId { get; set; }

		/// <summary>The department group (station or team) the member fills a slot for; null when the slot is not tied to one.</summary>
		public int? GroupId { get; set; }

		/// <summary>The named position the member fills (SM3).</summary>
		public int? PositionId { get; set; }

		/// <summary>The personnel role the slot is for, when known (a static crew's unit role is not a personnel role and leaves this null).</summary>
		public int? RoleId { get; set; }

		/// <summary>Static crews: the unit.</summary>
		public int? UnitId { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public RosterSegmentSources Source { get; set; }

		public RosterSegmentStates State { get; set; }

		public int? ShiftSignupId { get; set; }

		/// <summary>The trade that put the member here (<see cref="RosterSegmentSources.Trade"/>).</summary>
		public int? TradeId { get; set; }

		/// <summary>For a traded slot, whose slot it was.</summary>
		public string TradedFromUserId { get; set; }

		/// <summary>The vacancy offer that filled it (SM5).</summary>
		public string OfferId { get; set; }

		/// <summary>
		/// On off-duty leave (approved time off or a leave of absence, D45) when the window starts or now: listed as "Off" (never the type,
		/// D14), not on duty.
		/// </summary>
		public bool OnLeave { get; set; }

		/// <summary>The member is hidden in the department: kept for coverage, flagged for display (SF-02).</summary>
		public bool IsHiddenMember { get; set; }

		public List<RosterCertificationWarning> CertificationWarnings { get; set; } = new List<RosterCertificationWarning>();

		public List<RosterConflict> Conflicts { get; set; } = new List<RosterConflict>();

		/// <summary>True when the segment puts the member on duty: confirmed and not on leave.</summary>
		public bool IsOnDuty => State == RosterSegmentStates.Confirmed && !OnLeave;

		/// <summary>True when <paramref name="utc"/> falls in [StartsOnUtc, EndsOnUtc).</summary>
		public bool Covers(DateTime utc) => StartsOnUtc <= utc && utc < EndsOnUtc;

		/// <summary>True when the segment runs at some moment of [fromUtc, toUtc).</summary>
		public bool Overlaps(DateTime fromUtc, DateTime toUtc) => StartsOnUtc < toUtc && EndsOnUtc > fromUtc;

		/// <summary>Elapsed hours (DST-correct).</summary>
		public decimal Hours => ShiftTimes.ElapsedHours(StartsOnUtc, EndsOnUtc);

		/// <summary>True for the sources that come from a Shift's days (standing, sign-up, supervisor, trade).</summary>
		public bool IsShiftDaySource => Source == RosterSegmentSources.Standing || Source == RosterSegmentSources.Signup ||
		                                Source == RosterSegmentSources.SupervisorAssigned || Source == RosterSegmentSources.Trade;
	}
}
