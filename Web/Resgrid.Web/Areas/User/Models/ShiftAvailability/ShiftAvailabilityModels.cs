using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Resgrid.Web.Areas.User.Models.ShiftAvailability
{
	// Shifts → Availability (SM4): my availability, a member's availability for a supervisor, the team view, labor classes and a shift
	// day's segment adjustments. Times on the pages are department-local; the service stores UTC instants.

	public sealed class AvailabilityShellView
	{
		public bool CanSupervise { get; set; }

		public bool CanManageLaborClasses { get; set; }

		public string Message { get; set; }

		public string Error { get; set; }
	}

	/// <summary>A window as the availability form posts it.</summary>
	public sealed class AvailabilityInput
	{
		public int Id { get; set; }

		/// <summary>The member the window is for (blank: the signed-in member).</summary>
		public string UserId { get; set; }

		public int Kind { get; set; }

		/// <summary>A dated window instead of a weekly one.</summary>
		public bool OneOff { get; set; }

		/// <summary>Weekly: the days (0 Sunday … 6 Saturday).</summary>
		public List<int> Days { get; set; } = new List<int>();

		/// <summary>Weekly: "HH:mm" department-local.</summary>
		public string StartTime { get; set; }

		/// <summary>Weekly: "HH:mm"; at or before the start means the next day.</summary>
		public string EndTime { get; set; }

		/// <summary>Weekly: whole days the window runs past the end time (0 to 13), for a window longer than a day.</summary>
		public int ExtraDays { get; set; }

		/// <summary>Weekly: "yyyy-MM-dd" first date (optional).</summary>
		public string EffectiveFrom { get; set; }

		/// <summary>Weekly: "yyyy-MM-dd" last date (optional).</summary>
		public string EffectiveTo { get; set; }

		/// <summary>One-off: "yyyy-MM-ddTHH:mm" department-local.</summary>
		public string StartsOn { get; set; }

		/// <summary>One-off: "yyyy-MM-ddTHH:mm" department-local.</summary>
		public string EndsOn { get; set; }

		public int? ResponseMinutes { get; set; }

		public int? StaffingLevel { get; set; }
	}

	public sealed class AvailabilityRow
	{
		public int Id { get; set; }

		public int Kind { get; set; }

		public string KindName { get; set; }

		public bool IsRecurring { get; set; }

		/// <summary>"Mon, Tue 18:00–06:00 (next day)" or a dated range.</summary>
		public string When { get; set; }

		/// <summary>Effective dates of a weekly window ("from … to …"), blank when open.</summary>
		public string Effective { get; set; }

		public int? ResponseMinutes { get; set; }

		public string StaffingLevelName { get; set; }

		public string SourceName { get; set; }

		/// <summary>The fields the edit form starts with.</summary>
		public AvailabilityInput Input { get; set; }
	}

	public sealed class AvailabilityIndexView
	{
		public string SubjectUserId { get; set; }

		public string SubjectName { get; set; }

		public bool IsSelf { get; set; }

		public List<AvailabilityRow> Windows { get; set; } = new List<AvailabilityRow>();

		public List<SelectListItem> Kinds { get; set; } = new List<SelectListItem>();

		public List<SelectListItem> StaffingLevels { get; set; } = new List<SelectListItem>();

		/// <summary>Day choices in the reader's culture (value 0 Sunday … 6 Saturday), starting on the culture's first day.</summary>
		public List<SelectListItem> Days { get; set; } = new List<SelectListItem>();

		/// <summary>Active Staffing Schedules the member has (the convert button shows when there are any and the reader may convert).</summary>
		public int StaffingScheduleCount { get; set; }

		public bool CanConvert { get; set; }

		public AvailabilityInput Input { get; set; } = new AvailabilityInput();

		public List<string> Errors { get; set; } = new List<string>();
	}

	public sealed class TeamMemberWindow
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public int Kind { get; set; }

		public string KindName { get; set; }

		public string When { get; set; }

		public int? ResponseMinutes { get; set; }
	}

	public sealed class TeamDayRow
	{
		public string Date { get; set; }

		public bool IsToday { get; set; }

		/// <summary>Members per kind (Available, Unavailable, Preferred, Standby).</summary>
		public Dictionary<int, int> Counts { get; set; } = new Dictionary<int, int>();

		public List<TeamMemberWindow> Windows { get; set; } = new List<TeamMemberWindow>();
	}

	public sealed class TeamAvailabilityView
	{
		public string From { get; set; }

		public string To { get; set; }

		public int? GroupId { get; set; }

		public List<SelectListItem> Groups { get; set; } = new List<SelectListItem>();

		public List<SelectListItem> Kinds { get; set; } = new List<SelectListItem>();

		public List<TeamDayRow> Days { get; set; } = new List<TeamDayRow>();

		/// <summary>Members the reader supervises, for the "edit a member's availability" links.</summary>
		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();

		public List<string> Errors { get; set; } = new List<string>();
	}

	public sealed class LaborClassInput
	{
		public int Id { get; set; }

		public string UserId { get; set; }

		public int ClassKind { get; set; }

		public string CustomName { get; set; }

		/// <summary>"yyyy-MM-dd" (optional).</summary>
		public string EffectiveFrom { get; set; }

		/// <summary>"yyyy-MM-dd" (optional).</summary>
		public string EffectiveTo { get; set; }
	}

	public sealed class LaborClassRow
	{
		public int Id { get; set; }

		public string UserId { get; set; }

		public string MemberName { get; set; }

		public string ClassName { get; set; }

		public string EffectiveFrom { get; set; }

		public string EffectiveTo { get; set; }

		public bool InEffect { get; set; }
	}

	public sealed class LaborClassesView
	{
		public List<LaborClassRow> Rows { get; set; } = new List<LaborClassRow>();

		public List<SelectListItem> Members { get; set; } = new List<SelectListItem>();

		public List<SelectListItem> Kinds { get; set; } = new List<SelectListItem>();

		public LaborClassInput Input { get; set; } = new LaborClassInput();

		public List<string> Errors { get; set; } = new List<string>();
	}

	public sealed class SegmentInput
	{
		public int Id { get; set; }

		public int ShiftDayId { get; set; }

		/// <summary>"userId|groupId" (groupId blank for a slot with no group).</summary>
		public string Slot { get; set; }

		public int Kind { get; set; }

		/// <summary>"yyyy-MM-ddTHH:mm" department-local (Partial and EarlyRelief).</summary>
		public string StartsOn { get; set; }

		/// <summary>"yyyy-MM-ddTHH:mm" department-local (Partial and Holdover).</summary>
		public string EndsOn { get; set; }
	}

	public sealed class SegmentRow
	{
		public int Id { get; set; }

		public string MemberName { get; set; }

		public int Kind { get; set; }

		public string KindName { get; set; }

		public string GroupName { get; set; }

		public string From { get; set; }

		public string To { get; set; }

		public string Length { get; set; }

		public bool CanDelete { get; set; }
	}

	public sealed class SegmentsView
	{
		public int ShiftDayId { get; set; }

		public string ShiftName { get; set; }

		public string Day { get; set; }

		public string DayStarts { get; set; }

		public string DayEnds { get; set; }

		/// <summary>The day's start and end as "yyyy-MM-ddTHH:mm" (form defaults).</summary>
		public string DayStartsValue { get; set; }

		public string DayEndsValue { get; set; }

		public bool CanAdjust { get; set; }

		public List<SegmentRow> Rows { get; set; } = new List<SegmentRow>();

		/// <summary>The slots the reader may adjust ("userId|groupId" → "Name (Group)").</summary>
		public List<SelectListItem> Slots { get; set; } = new List<SelectListItem>();

		public List<SelectListItem> Kinds { get; set; } = new List<SelectListItem>();

		public SegmentInput Input { get; set; } = new SegmentInput();

		public List<string> Errors { get; set; } = new List<string>();
	}
}
