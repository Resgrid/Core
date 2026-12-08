using System.Collections.Generic;

namespace Resgrid.Web.Areas.User.Models.ShiftSchedule
{
	/// <summary>
	/// What the Shifts workspace pages of <c>ShiftScheduleController</c> (Calendar, Sign-ups, My schedule, Approvals; shifts plan §5.3, SM2) hand to
	/// their React element: the element's tag, its localized strings and its configuration (department zone, culture, routes, switches).
	/// </summary>
	public sealed class ShiftSchedulePageView
	{
		/// <summary>Calendar, Signups, MySchedule or Approvals (the active workspace tab).</summary>
		public string Section { get; set; }

		public string Title { get; set; }

		public string Subtitle { get; set; }

		/// <summary>rg-shifts-calendar, rg-shift-signup-board, rg-shift-my-schedule or rg-shift-approvals.</summary>
		public string Element { get; set; }

		/// <summary>Serialized to the element's strings attribute: every key of the page's prefixes in the member's language.</summary>
		public Dictionary<string, string> Strings { get; set; } = new Dictionary<string, string>();

		/// <summary>Serialized to the element's config attribute.</summary>
		public ShiftScheduleClientConfig Config { get; set; } = new ShiftScheduleClientConfig();

		/// <summary>The loading text shown inside the element until React mounts.</summary>
		public string LoadingText { get; set; }
	}

	/// <summary>Which of this controller's pages the member may open (the approvals inbox only with something to decide).</summary>
	public sealed class ShiftScheduleShellView
	{
		public bool ShowApprovals { get; set; }
	}

	/// <summary>
	/// The client configuration of the schedule elements. Every time the elements show is a department wall-clock value; the zone fields only
	/// label it (and convert the UTC instants some v4 rows carry), so the browser's own zone never moves a shift.
	/// </summary>
	public sealed class ShiftScheduleClientConfig
	{
		/// <summary>The member's department (the realtime hub group).</summary>
		public int DepartmentId { get; set; }

		/// <summary>The JSON feed of shift days (<c>/User/ShiftSchedule/Days</c>).</summary>
		public string DaysUrl { get; set; }

		/// <summary>My schedule: one page of the member's past days (<c>/User/ShiftSchedule/MyHistory</c>, <c>?end=yyyy-MM-dd</c>).</summary>
		public string HistoryUrl { get; set; }

		/// <summary>My schedule: the days the member was taken off or turned down for (<c>/User/ShiftSchedule/MyRemoved</c>).</summary>
		public string RemovedUrl { get; set; }

		/// <summary>A shift day's page; <c>{id}</c> is replaced by the ShiftDayId.</summary>
		public string DayUrl { get; set; }

		/// <summary>A static shift day's page; <c>{id}</c> is replaced by the WorkshiftDayId.</summary>
		public string StaticDayUrl { get; set; }

		/// <summary>Where an open sign-up day goes when clicked on the calendar (the classic sign-up page); <c>{id}</c> is replaced by the ShiftDayId.</summary>
		public string SignupDayUrl { get; set; }

		/// <summary>"Subscribe to my shifts" (the member calendar feed page); empty hides the link.</summary>
		public string SubscribeUrl { get; set; }

		/// <summary>"My shift notifications"; empty hides the link.</summary>
		public string NotificationsUrl { get; set; }

		/// <summary>New time-off request; empty when time off is off.</summary>
		public string TimeOffNewUrl { get; set; }

		/// <summary>A time-off request; <c>{id}</c> is replaced by the TimeOffRequestId.</summary>
		public string TimeOffDetailUrl { get; set; }

		/// <summary>A trade the member was asked to take or started; <c>{id}</c> is replaced by the ShiftSignupTradeId.</summary>
		public string TradeUrl { get; set; }

		/// <summary>A trade the member started (choose who takes it); <c>{id}</c> is replaced by the ShiftSignupTradeId.</summary>
		public string FinishTradeUrl { get; set; }

		/// <summary>The member's callback offers page; empty when callbacks are off.</summary>
		public string OffersUrl { get; set; }

		/// <summary>The sign-up board, the My schedule page and the calendar (for cross links).</summary>
		public string SignupsUrl { get; set; }

		public string MyScheduleUrl { get; set; }

		public string CalendarUrl { get; set; }

		/// <summary>A .NET culture name (de-DE); the elements pick the matching date-fns locale and week start.</summary>
		public string Culture { get; set; }

		public bool Rtl { get; set; }

		/// <summary>The department's zone id as stored (Windows or IANA), for display.</summary>
		public string TimeZone { get; set; }

		/// <summary>The department zone as an IANA id, for Intl formatting of UTC instants.</summary>
		public string IanaTimeZone { get; set; }

		/// <summary>The department zone's UTC offset right now, in minutes (the zone label shows when the browser's differs).</summary>
		public int OffsetMinutes { get; set; }

		public bool Use24HourTime { get; set; }

		/// <summary>yyyy-MM-dd, department-local.</summary>
		public string TodayLocal { get; set; }

		/// <summary>yyyy-MM-ddTHH:mm:ss, department-local.</summary>
		public string NowLocal { get; set; }

		/// <summary>The calendar opens filtered to this shift (the per-shift calendar page); 0 for every shift.</summary>
		public int ShiftId { get; set; }

		public bool LaborRules { get; set; }

		public bool TimeOff { get; set; }

		public bool Vacancies { get; set; }

		public bool Coverage { get; set; }

		/// <summary>The waitlist endpoints exist (shifts plan SM2 VS waitlist, ShiftSignupKinds.Waitlist).</summary>
		public bool Waitlist { get; set; }

		public bool IsSupervisor { get; set; }

		/// <summary>Trade approver authority or a supervisor scope: the approvals inbox lists sign-ups and trades.</summary>
		public bool HasShiftApprovals { get; set; }

		/// <summary>The member decides time off for someone (an approver or an Approve Time Off holder).</summary>
		public bool HasTimeOffApprovals { get; set; }
	}

	/// <summary>The JSON of <c>GET /User/ShiftSchedule/Days</c>.</summary>
	public sealed class ShiftScheduleDaysJson
	{
		public string TimeZone { get; set; }

		public string IanaTimeZone { get; set; }

		public int OffsetMinutes { get; set; }

		/// <summary>The department shows 24-hour times (hosts without a config read it here).</summary>
		public bool Use24HourTime { get; set; }

		/// <summary>yyyy-MM-dd, department-local.</summary>
		public string TodayLocal { get; set; }

		/// <summary>yyyy-MM-ddTHH:mm:ss, department-local.</summary>
		public string NowLocal { get; set; }

		/// <summary>The range actually read (yyyy-MM-dd, inclusive) after defaults and the cap.</summary>
		public string From { get; set; }

		public string To { get; set; }

		/// <summary>The caller's personnel roles (for "only where I'm eligible").</summary>
		public List<int> MyRoleIds { get; set; } = new List<int>();

		/// <summary>Every shift of the department (the shift filter), and every static shift.</summary>
		public List<ShiftScheduleOptionJson> Shifts { get; set; } = new List<ShiftScheduleOptionJson>();

		/// <summary>Groups that appear on the department's shifts (the group filter).</summary>
		public List<ShiftScheduleOptionJson> Groups { get; set; } = new List<ShiftScheduleOptionJson>();

		/// <summary>Coverage alerts are counted on the days (the member may see coverage).</summary>
		public bool CoverageVisible { get; set; }

		public List<ShiftScheduleDayJson> Days { get; set; } = new List<ShiftScheduleDayJson>();
	}

	public sealed class ShiftScheduleOptionJson
	{
		/// <summary>The shift id or group id as text; a static shift is "w:{WorkshiftId}".</summary>
		public string Id { get; set; }

		public string Name { get; set; }

		public string Color { get; set; }
	}

	/// <summary>One shift day (or static shift day) on the calendar, the sign-up board and the coverage strip.</summary>
	public sealed class ShiftScheduleDayJson
	{
		/// <summary>"s:{ShiftDayId}" or "w:{WorkshiftDayId}".</summary>
		public string Key { get; set; }

		public int? ShiftDayId { get; set; }

		public int? ShiftId { get; set; }

		public string WorkshiftId { get; set; }

		public string WorkshiftDayId { get; set; }

		public string Name { get; set; }

		public string Color { get; set; }

		/// <summary>0 assigned, 1 sign-up, 2 static shift.</summary>
		public int Kind { get; set; }

		/// <summary>The department-local date the day belongs to (yyyy-MM-dd).</summary>
		public string LocalDay { get; set; }

		/// <summary>Department wall clock, yyyy-MM-ddTHH:mm:ss, no offset (never read as device-local).</summary>
		public string Start { get; set; }

		/// <summary>Department wall clock; after <see cref="Start"/>, the next morning for a night shift.</summary>
		public string End { get; set; }

		/// <summary>ISO 8601 UTC instant (Z).</summary>
		public string StartUtc { get; set; }

		public string EndUtc { get; set; }

		public bool AllDay { get; set; }

		/// <summary>filled, short, open (nobody counted yet) or none (the day asks for no roles).</summary>
		public string Fill { get; set; }

		/// <summary>People the day's groups ask for (sum of role minimums).</summary>
		public int Required { get; set; }

		/// <summary>People still needed.</summary>
		public int Needed { get; set; }

		/// <summary>People on duty (approved, not on leave).</summary>
		public int OnDuty { get; set; }

		/// <summary>Waitlisted requests (not on the roster, never counted).</summary>
		public int Waitlisted { get; set; }

		public List<int> GroupIds { get; set; } = new List<int>();

		public List<ShiftScheduleGroupJson> Groups { get; set; } = new List<ShiftScheduleGroupJson>();

		/// <summary>The caller is on the day (on duty, pending approval or waitlisted).</summary>
		public bool Mine { get; set; }

		/// <summary>0 none, 1 on duty, 2 pending approval, 3 denied, 4 waitlisted, 5 on leave.</summary>
		public int MyState { get; set; }

		/// <summary>The caller's own sign-up (withdraw), when the caller signed up.</summary>
		public int? MySignupId { get; set; }

		/// <summary>The caller's waitlist row (leave the waitlist).</summary>
		public int? MyWaitlistId { get; set; }

		public int? MyGroupId { get; set; }

		/// <summary>ShiftRosterSources of the caller's entry (0 assigned, 1 sign-up, 2 supervisor, 3 trade); null when not on the roster.</summary>
		public int? MySource { get; set; }

		public bool RequireApproval { get; set; }

		/// <summary>The caller may ask for the day (not over, not already on it, the shift takes sign-ups or has groups).</summary>
		public bool CanSignup { get; set; }

		/// <summary>Department-local now is past the start: withdrawing is closed.</summary>
		public bool Started { get; set; }

		public bool IsOver { get; set; }

		/// <summary>Open coverage alert shortfall on the day (0 when the member may not see coverage).</summary>
		public int AlertShortfall { get; set; }
	}

	/// <summary>
	/// The JSON of <c>GET /User/ShiftSchedule/MyHistory</c>: one page of the member's past days (<see cref="ShiftScheduleDays.InHistory"/>),
	/// newest first, paged backwards from today.
	/// </summary>
	public sealed class ShiftScheduleHistoryJson
	{
		/// <summary>yyyy-MM-dd, department-local.</summary>
		public string TodayLocal { get; set; }

		/// <summary>The page's department-local dates (yyyy-MM-dd, inclusive).</summary>
		public string From { get; set; }

		public string To { get; set; }

		/// <summary>The end of the next older page (yyyy-MM-dd, the <c>end</c> to ask for), or null when this page reaches the oldest day kept.</summary>
		public string Older { get; set; }

		/// <summary>How far back history reaches, in days before today.</summary>
		public int MaxDaysBack { get; set; }

		public List<ShiftScheduleDayJson> Days { get; set; } = new List<ShiftScheduleDayJson>();
	}

	/// <summary>
	/// The JSON of <c>GET /User/ShiftSchedule/MyRemoved</c>: the days the member was taken off or turned down for (the classic Your shifts
	/// rule, <see cref="Resgrid.Model.Roster.RemovedShiftDays"/>), from a week back to <see cref="DaysAhead"/> days ahead.
	/// </summary>
	public sealed class ShiftScheduleRemovedJson
	{
		public string TodayLocal { get; set; }

		public string From { get; set; }

		public string To { get; set; }

		public int DaysAhead { get; set; }

		public List<ShiftScheduleRemovedDayJson> Days { get; set; } = new List<ShiftScheduleRemovedDayJson>();
	}

	public sealed class ShiftScheduleRemovedDayJson
	{
		/// <summary>"s:{ShiftDayId}".</summary>
		public string Key { get; set; }

		public int ShiftDayId { get; set; }

		public int ShiftId { get; set; }

		public int ShiftSignupId { get; set; }

		public string Name { get; set; }

		public string Color { get; set; }

		public string LocalDay { get; set; }

		/// <summary>Department wall clock, yyyy-MM-ddTHH:mm:ss, no offset.</summary>
		public string Start { get; set; }

		public string End { get; set; }

		public bool AllDay { get; set; }

		public int? GroupId { get; set; }

		public string GroupName { get; set; }

		/// <summary>True: a supervisor took the member off the day; false: the member's request was turned down.</summary>
		public bool Removed { get; set; }

		/// <summary>The reviewer's note to the member (may be empty).</summary>
		public string Note { get; set; }

		public bool IsOver { get; set; }
	}

	public sealed class ShiftScheduleGroupJson
	{
		public int GroupId { get; set; }

		public string Name { get; set; }

		public int Required { get; set; }

		public int Needed { get; set; }

		public int Waitlisted { get; set; }

		public List<ShiftScheduleNeedJson> Needs { get; set; } = new List<ShiftScheduleNeedJson>();
	}

	public sealed class ShiftScheduleNeedJson
	{
		public int RoleId { get; set; }

		public string Name { get; set; }

		public int Required { get; set; }

		public int Needed { get; set; }
	}
}
