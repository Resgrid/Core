using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model.Availability
{
	/// <summary>Why an availability, labor class or segment change was refused. Persisted nowhere; the web and v4 map these to text and codes.</summary>
	public enum AvailabilityErrors
	{
		None = 0,

		/// <summary>The Shifts module or the Shifts.Availability flag is off for the department.</summary>
		Disabled = 1,

		NotFound = 2,

		/// <summary>The actor may not do this (not the member, not their supervisor, not a department admin).</summary>
		NotAllowed = 3,

		/// <summary>The member is not a current member of the department.</summary>
		NotAMember = 4,

		InvalidKind = 5,

		/// <summary>Day bits outside 1–127 for a weekly window.</summary>
		InvalidDays = 6,

		/// <summary>A weekly start outside 0–1439 minutes.</summary>
		InvalidStartMinute = 7,

		/// <summary>A weekly length outside 15 minutes – 14 days, or a one-off window longer than 14 days.</summary>
		InvalidDuration = 8,

		/// <summary>The last effective date is before the first.</summary>
		InvalidEffectiveDates = 9,

		/// <summary>A one-off window without both ends, or ending at or before it starts.</summary>
		InvalidWindow = 10,

		/// <summary>A response time on a window that is not stand-by.</summary>
		ResponseNotStandby = 11,

		/// <summary>A response time outside 0 – 24 hours.</summary>
		InvalidResponseMinutes = 12,

		/// <summary>Not one of the department's staffing levels.</summary>
		InvalidStaffingLevel = 13,

		/// <summary>An unknown labor class, or effective dates in the wrong order.</summary>
		InvalidLaborClass = 14,

		/// <summary>A department-defined class without a name (or one over 50 characters).</summary>
		InvalidCustomName = 15,

		InvalidSegmentKind = 16,

		/// <summary>A partial outside the day (or the whole day), a holdover not starting at the day's end, an early relief not ending at its start.</summary>
		InvalidSegmentWindow = 17,

		/// <summary>A holdover or early relief longer than 24 hours.</summary>
		SegmentTooLong = 18,

		/// <summary>The member is not on the shift day's roster.</summary>
		NotOnShiftDay = 19,

		/// <summary>The member has no active staffing schedules that can be converted.</summary>
		NothingToConvert = 20,

		/// <summary>A date range in the wrong order or longer than the view allows.</summary>
		InvalidRange = 21
	}

	/// <summary>A change's result: the value, or why it was refused.</summary>
	public sealed class AvailabilityOutcome<T>
	{
		public T Value { get; set; }

		public AvailabilityErrors Error { get; set; }

		public bool Succeeded => Error == AvailabilityErrors.None;

		public static AvailabilityOutcome<T> Ok(T value) => new AvailabilityOutcome<T> { Value = value };

		public static AvailabilityOutcome<T> Fail(AvailabilityErrors error) => new AvailabilityOutcome<T> { Error = error };
	}

	/// <summary>
	/// What a member may do with availability (shifts plan §4.6): everyone edits their own windows; a department admin, or a group admin of a
	/// group the member is in, reads and edits a member's windows (audited) and sees the team view for those members; only department
	/// admins manage labor classes.
	/// </summary>
	public sealed class AvailabilityAccess
	{
		public bool Enabled { get; set; }

		/// <summary>A current member of the department.</summary>
		public bool IsMember { get; set; }

		public bool IsDepartmentAdmin { get; set; }

		/// <summary>Groups the member is a group admin of.</summary>
		public HashSet<int> AdminOfGroupIds { get; set; } = new HashSet<int>();

		/// <summary>Reads and edits other members' windows (all of them, or the members of their groups) and the team view.</summary>
		public bool CanSupervise => Enabled && IsMember && (IsDepartmentAdmin || AdminOfGroupIds.Count > 0);

		public bool CanManageLaborClasses => Enabled && IsMember && IsDepartmentAdmin;
	}

	/// <summary>The pure validation of availability windows, labor classes and segment adjustments.</summary>
	public static class AvailabilityRules
	{
		/// <summary>The longest team view.</summary>
		public const int MaxTeamDays = 62;

		/// <summary>
		/// A window's shape: a defined kind; a weekly window with day bits 1–127, a start minute 0–1439, a length 15 minutes – 14 days and its
		/// effective dates in order; or a one-off window (day bits 0) ending after it starts and at most 14 days long; a response time only on
		/// stand-by and at most 24 hours; a staffing level only when <paramref name="isStaffingLevel"/> accepts it.
		/// </summary>
		public static AvailabilityErrors Validate(MemberAvailability window, Func<int, bool> isStaffingLevel)
		{
			if (window == null)
				return AvailabilityErrors.NotFound;
			if (!Enum.IsDefined(typeof(MemberAvailabilityKinds), window.Kind))
				return AvailabilityErrors.InvalidKind;
			if (window.DaysOfWeek < 0 || window.DaysOfWeek > AvailabilityExpander.AllDays)
				return AvailabilityErrors.InvalidDays;

			if (window.DaysOfWeek != 0)
			{
				if (!window.StartMinuteOfDay.HasValue || window.StartMinuteOfDay.Value < 0 || window.StartMinuteOfDay.Value >= AvailabilityExpander.MinutesPerDay)
					return AvailabilityErrors.InvalidStartMinute;
				if (!window.DurationMinutes.HasValue || window.DurationMinutes.Value < AvailabilityExpander.MinDurationMinutes ||
				    window.DurationMinutes.Value > MemberAvailability.MaxDurationMinutes)
					return AvailabilityErrors.InvalidDuration;
				if (window.EffectiveFrom.HasValue && window.EffectiveTo.HasValue && window.EffectiveTo.Value.Date < window.EffectiveFrom.Value.Date)
					return AvailabilityErrors.InvalidEffectiveDates;
			}
			else
			{
				if (!window.StartsOnUtc.HasValue || !window.EndsOnUtc.HasValue || window.EndsOnUtc.Value <= window.StartsOnUtc.Value)
					return AvailabilityErrors.InvalidWindow;
				if ((window.EndsOnUtc.Value - window.StartsOnUtc.Value).TotalMinutes > MemberAvailability.MaxDurationMinutes)
					return AvailabilityErrors.InvalidDuration;
			}

			if (window.ResponseMinutes.HasValue)
			{
				if (window.Kind != (int)MemberAvailabilityKinds.Standby)
					return AvailabilityErrors.ResponseNotStandby;
				if (window.ResponseMinutes.Value < 0 || window.ResponseMinutes.Value > MemberAvailability.MaxResponseMinutes)
					return AvailabilityErrors.InvalidResponseMinutes;
			}

			if (window.StaffingLevel.HasValue && (isStaffingLevel == null || !isStaffingLevel(window.StaffingLevel.Value)))
				return AvailabilityErrors.InvalidStaffingLevel;

			return AvailabilityErrors.None;
		}

		/// <summary>Clears the fields the other shape uses (a weekly window keeps no instants; a one-off keeps no days, minute or dates).</summary>
		public static void Normalize(MemberAvailability window)
		{
			if (window == null)
				return;
			if (window.DaysOfWeek != 0)
			{
				window.StartsOnUtc = null;
				window.EndsOnUtc = null;
				window.EffectiveFrom = window.EffectiveFrom?.Date;
				window.EffectiveTo = window.EffectiveTo?.Date;
			}
			else
			{
				window.StartMinuteOfDay = null;
				window.DurationMinutes = null;
				window.EffectiveFrom = null;
				window.EffectiveTo = null;
				window.StartsOnUtc = window.StartsOnUtc.HasValue ? DateTime.SpecifyKind(window.StartsOnUtc.Value, DateTimeKind.Utc) : (DateTime?)null;
				window.EndsOnUtc = window.EndsOnUtc.HasValue ? DateTime.SpecifyKind(window.EndsOnUtc.Value, DateTimeKind.Utc) : (DateTime?)null;
			}
		}

		/// <summary>A labor class: a defined kind, a custom name (1–50 characters) exactly when the kind is Custom, effective dates in order.</summary>
		public static AvailabilityErrors ValidateLaborClass(MemberLaborClass laborClass)
		{
			if (laborClass == null)
				return AvailabilityErrors.NotFound;
			if (!Enum.IsDefined(typeof(MemberLaborClassKinds), laborClass.ClassKind))
				return AvailabilityErrors.InvalidLaborClass;
			var name = (laborClass.CustomName ?? string.Empty).Trim();
			if (laborClass.ClassKind == (int)MemberLaborClassKinds.Custom && (name.Length == 0 || name.Length > MemberLaborClass.MaxCustomNameLength))
				return AvailabilityErrors.InvalidCustomName;
			if (laborClass.EffectiveFrom.HasValue && laborClass.EffectiveTo.HasValue && laborClass.EffectiveTo.Value.Date < laborClass.EffectiveFrom.Value.Date)
				return AvailabilityErrors.InvalidLaborClass;
			return AvailabilityErrors.None;
		}

		/// <summary>The labor class applies on a department-local date (inside its effective dates).</summary>
		public static bool LaborClassAppliesOn(MemberLaborClass laborClass, DateTime localDate) =>
			laborClass != null &&
			(!laborClass.EffectiveFrom.HasValue || localDate.Date >= laborClass.EffectiveFrom.Value.Date) &&
			(!laborClass.EffectiveTo.HasValue || localDate.Date <= laborClass.EffectiveTo.Value.Date);

		/// <summary>
		/// A segment adjustment against its shift day's instants (SF-35): a Partial inside the day and shorter than it; a Holdover starting at
		/// the day's end; an EarlyRelief ending at the day's start; holdover and early relief at most 24 hours.
		/// </summary>
		public static AvailabilityErrors ValidateSegment(int kind, DateTime startUtc, DateTime endUtc, DateTime dayStartUtc, DateTime dayEndUtc)
		{
			if (!Enum.IsDefined(typeof(ShiftSegmentAdjustmentKinds), kind))
				return AvailabilityErrors.InvalidSegmentKind;
			if (endUtc <= startUtc || dayEndUtc <= dayStartUtc)
				return AvailabilityErrors.InvalidSegmentWindow;

			switch ((ShiftSegmentAdjustmentKinds)kind)
			{
				case ShiftSegmentAdjustmentKinds.Partial:
					if (startUtc < dayStartUtc || endUtc > dayEndUtc || (startUtc == dayStartUtc && endUtc == dayEndUtc))
						return AvailabilityErrors.InvalidSegmentWindow;
					return AvailabilityErrors.None;
				case ShiftSegmentAdjustmentKinds.Holdover:
					if (startUtc != dayEndUtc)
						return AvailabilityErrors.InvalidSegmentWindow;
					break;
				case ShiftSegmentAdjustmentKinds.EarlyRelief:
					if (endUtc != dayStartUtc)
						return AvailabilityErrors.InvalidSegmentWindow;
					break;
			}

			return (endUtc - startUtc).TotalMinutes > ShiftSegmentAdjustment.MaxExtensionMinutes ? AvailabilityErrors.SegmentTooLong : AvailabilityErrors.None;
		}

		/// <summary>
		/// A holdover always starts at the day's end and an early relief always ends at its start: the other end is the only one a supervisor
		/// gives. Partial windows are left as given.
		/// </summary>
		public static void AnchorSegment(ShiftSegmentAdjustment adjustment, DateTime dayStartUtc, DateTime dayEndUtc)
		{
			if (adjustment == null)
				return;
			adjustment.StartsOnUtc = DateTime.SpecifyKind(adjustment.StartsOnUtc, DateTimeKind.Utc);
			adjustment.EndsOnUtc = DateTime.SpecifyKind(adjustment.EndsOnUtc, DateTimeKind.Utc);
			if (adjustment.Kind == (int)ShiftSegmentAdjustmentKinds.Holdover)
				adjustment.StartsOnUtc = dayEndUtc;
			else if (adjustment.Kind == (int)ShiftSegmentAdjustmentKinds.EarlyRelief)
				adjustment.EndsOnUtc = dayStartUtc;
		}
	}
}
