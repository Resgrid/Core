using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Shifts
{
	/// <summary>
	/// The resolved roster for a window (Shifts SM1, shifts plan §4.3): one segment per member per shift day (and per static crew day when the
	/// department counts static crews as on duty), with UTC instants and the department's time zone id so clients show local times in the
	/// department's zone.
	/// </summary>
	public class RosterResult : StandardApiResponseV4Base
	{
		/// <summary>Response Data</summary>
		public RosterResultData Data { get; set; } = new RosterResultData();
	}

	/// <summary>A resolved roster window</summary>
	public class RosterResultData
	{
		/// <summary>The department's time zone id (Windows or IANA, as stored on the department)</summary>
		public string TimeZone { get; set; }

		/// <summary>Window start, UTC, ISO 8601</summary>
		public string FromUtc { get; set; }

		/// <summary>Window end (exclusive), UTC, ISO 8601</summary>
		public string ToUtc { get; set; }

		/// <summary>True when static (unit) crews count as on duty in this department (roster settings)</summary>
		public bool StaticCrewsOnDuty { get; set; }

		/// <summary>Roster segments, ordered by start then member</summary>
		public List<RosterSegmentResultData> Segments { get; set; } = new List<RosterSegmentResultData>();
	}

	/// <summary>
	/// One member on (or listed for) one window. A member can have more than one segment for the same shift day: a partial window, a
	/// holdover after its end or an early relief before its start each come back as their own segment.
	/// </summary>
	public class RosterSegmentResultData
	{
		/// <summary>Member user id</summary>
		public string UserId { get; set; }

		/// <summary>Member display name</summary>
		public string Name { get; set; }

		/// <summary>Shift id (shift days)</summary>
		public string ShiftId { get; set; }

		/// <summary>Shift day id (shift days)</summary>
		public string ShiftDayId { get; set; }

		/// <summary>Shift or static shift name</summary>
		public string ShiftName { get; set; }

		/// <summary>Static shift id (static crews)</summary>
		public string WorkshiftId { get; set; }

		/// <summary>Department group (station or team) id, when the slot is tied to one</summary>
		public string GroupId { get; set; }

		/// <summary>Personnel role id, when known</summary>
		public string RoleId { get; set; }

		/// <summary>Unit id (static crews)</summary>
		public string UnitId { get; set; }

		/// <summary>Start, UTC, ISO 8601</summary>
		public string StartsOnUtc { get; set; }

		/// <summary>End (exclusive), UTC, ISO 8601</summary>
		public string EndsOnUtc { get; set; }

		/// <summary>Elapsed hours between the instants (daylight-saving correct)</summary>
		public decimal Hours { get; set; }

		/// <summary>
		/// 0 Standing, 1 Signup, 2 Supervisor assigned, 3 Trade, 4 Static crew, 5 Dispatcher, 6 Callback, 7 Holdover (after the shift day's
		/// end), 8 Early relief (before the shift day's start), 9 Partial (part of the shift day)
		/// </summary>
		public int Source { get; set; }

		/// <summary>0 Confirmed, 1 Waiting for approval</summary>
		public int State { get; set; }

		/// <summary>Confirmed and not on leave</summary>
		public bool OnDuty { get; set; }

		/// <summary>
		/// On off-duty leave for the window; shown as Off, never the leave type. A window that has not started is on leave when off-duty
		/// leave covers any part of it; a running window when leave covers its start or now; an ended window when leave covered its start.
		/// </summary>
		public bool OnLeave { get; set; }

		/// <summary>The member is hidden in the department (shift supervisors only; false for everyone else)</summary>
		public bool IsHiddenMember { get; set; }
	}
}
