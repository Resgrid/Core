using System;
using System.Collections.Generic;
using System.Linq;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <summary>
	/// ProtoBuf-serialized <see cref="DepartmentSettingTypes.ShiftStaffingAutomation"/> (shifts plan §13, slice SA): set a member's
	/// staffing when a shift day they are rostered on starts, and again when it ends, so nobody has to change it in the app. Every
	/// bool defaults to false and every list starts empty, so nothing depends on ProtoBuf writing a default value; the targets are
	/// stored only when chosen and read through <see cref="GetStartTarget"/> / <see cref="GetEndTarget"/>. A missing or unreadable
	/// row means off.
	/// </summary>
	[ProtoContract]
	public class ShiftStaffingAutomationConfig
	{
		/// <summary>The most minutes a start may run early or an end late.</summary>
		public const int MaxLeadMinutes = 120;

		/// <summary>The longest holdover a department can choose (12 hours).</summary>
		public const int MaxHoldoverMinutes = 720;

		/// <summary>The holdover the settings page suggests the first time the automation is switched on.</summary>
		public const int SuggestedHoldoverMinutes = 240;

		/// <summary>The most shifts a department can choose; more than any department's shift list.</summary>
		public const int MaxShifts = 500;

		/// <summary>The start target when none is stored: the On Shift meaning.</summary>
		public static readonly string DefaultStartTarget = StatusMatch.BaseTypeToken((int)StaffingBaseTypes.OnShift);

		/// <summary>The end target when none is stored: the Off Duty meaning.</summary>
		public static readonly string DefaultEndTarget = StatusMatch.BaseTypeToken((int)StaffingBaseTypes.OffDuty);

		/// <summary>Master switch.</summary>
		[ProtoMember(1)]
		public bool Enabled { get; set; }

		/// <summary>False: every shift. True: only <see cref="ShiftIds"/>.</summary>
		[ProtoMember(2)]
		public bool SelectedShiftsOnly { get; set; }

		/// <summary>The shifts covered when <see cref="SelectedShiftsOnly"/> is on; ignored otherwise.</summary>
		[ProtoMember(3)]
		public List<int> ShiftIds { get; set; } = new List<int>();

		/// <summary>The staffing set at the start: a meaning token ("b4") or a specific option id. Null or blank = <see cref="DefaultStartTarget"/>.</summary>
		[ProtoMember(4)]
		public string StartTarget { get; set; }

		/// <summary>The staffing set at the end: a meaning token ("b5") or a specific option id. Null or blank = <see cref="DefaultEndTarget"/>.</summary>
		[ProtoMember(5)]
		public string EndTarget { get; set; }

		/// <summary>Minutes before the shift starts that the start change is made (0–<see cref="MaxLeadMinutes"/>).</summary>
		[ProtoMember(6)]
		public int StartLeadMinutes { get; set; }

		/// <summary>Minutes after the shift ends that the end change is made (0–<see cref="MaxLeadMinutes"/>).</summary>
		[ProtoMember(7)]
		public int EndLagMinutes { get; set; }

		/// <summary>
		/// Staffing meanings (<see cref="StaffingBaseTypes"/> values) the automation never overrides when the member set them
		/// themselves (D41): a member who marked themselves Unavailable before the shift stays Unavailable. Empty = protect nothing.
		/// </summary>
		[ProtoMember(8)]
		public List<int> ProtectedMeanings { get; set; } = new List<int>();

		/// <summary>
		/// How long the end change waits while the member is on a call (D42); 0 = no holdover (0–<see cref="MaxHoldoverMinutes"/>).
		/// </summary>
		[ProtoMember(9)]
		public int HoldoverMaxMinutes { get; set; }

		/// <summary>
		/// SM1 (D6 follow-up): static (unit) shift crews get the same start and end changes as shift days. Off by default, so a department
		/// that turned the automation on before static crews were supported sees no change. Covers every static shift; the chosen-shifts list
		/// applies to ordinary shifts only.
		/// </summary>
		[ProtoMember(10)]
		public bool IncludeStaticShifts { get; set; }

		public string GetStartTarget() => String.IsNullOrWhiteSpace(StartTarget) ? DefaultStartTarget : StartTarget.Trim();

		public string GetEndTarget() => String.IsNullOrWhiteSpace(EndTarget) ? DefaultEndTarget : EndTarget.Trim();

		/// <summary>True when the automation is on and covers at least one shift.</summary>
		public bool IsOn()
		{
			return Enabled && (IncludeStaticShifts || !SelectedShiftsOnly || (ShiftIds != null && ShiftIds.Any(x => x > 0)));
		}

		/// <summary>True when the automation is on and covers the window's source: a static shift day when static shifts are included, else its shift.</summary>
		public bool CoversWindow(int sourceKind, int shiftId)
		{
			if (sourceKind == (int)DutyWindowSourceKinds.StaticShiftDay)
				return Enabled && IncludeStaticShifts;

			return CoversShift(shiftId);
		}

		/// <summary>True when the automation is on and covers <paramref name="shiftId"/>.</summary>
		public bool CoversShift(int shiftId)
		{
			if (!Enabled)
				return false;

			return !SelectedShiftsOnly || (ShiftIds != null && ShiftIds.Contains(shiftId));
		}

		/// <summary>Adds or removes <paramref name="shiftId"/> from the chosen shifts; true when that changed them.</summary>
		public bool SetShiftCovered(int shiftId, bool covered)
		{
			if (shiftId <= 0)
				return false;

			ShiftIds = ShiftIds ?? new List<int>();
			var has = ShiftIds.Contains(shiftId);

			if (covered == has)
				return false;

			if (covered)
				ShiftIds.Add(shiftId);
			else
				ShiftIds.RemoveAll(x => x == shiftId);

			return true;
		}

		/// <summary>
		/// The revision of a stored setting (a hash of its stored text); null when nothing is stored. The settings page saves only
		/// against the revision it loaded, so a newer change (another admin, a shift's own checkbox) is never overwritten.
		/// </summary>
		public static string RevisionOf(string stored)
		{
			if (String.IsNullOrEmpty(stored))
				return null;

			using var sha = System.Security.Cryptography.SHA256.Create();
			return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(stored)));
		}

		/// <summary>
		/// A copy fit to store: minutes within their ranges, positive distinct shift ids, known
		/// meanings, and trimmed targets (blank when they equal the default, so a later default change follows).
		/// </summary>
		public ShiftStaffingAutomationConfig Normalized()
		{
			var start = GetStartTarget();
			var end = GetEndTarget();

			return new ShiftStaffingAutomationConfig
			{
				Enabled = Enabled,
				SelectedShiftsOnly = SelectedShiftsOnly,
				// Kept while every shift is covered too, so switching back to chosen shifts restores the choice.
				ShiftIds = (ShiftIds ?? new List<int>()).Where(x => x > 0).Distinct().Take(MaxShifts).ToList(),
				StartTarget = start == DefaultStartTarget ? null : start,
				EndTarget = end == DefaultEndTarget ? null : end,
				StartLeadMinutes = Math.Clamp(StartLeadMinutes, 0, MaxLeadMinutes),
				EndLagMinutes = Math.Clamp(EndLagMinutes, 0, MaxLeadMinutes),
				ProtectedMeanings = (ProtectedMeanings ?? new List<int>())
					.Where(x => x != (int)StaffingBaseTypes.None && Enum.IsDefined(typeof(StaffingBaseTypes), x)).Distinct().OrderBy(x => x).ToList(),
				HoldoverMaxMinutes = Math.Clamp(HoldoverMaxMinutes, 0, MaxHoldoverMinutes),
				IncludeStaticShifts = IncludeStaticShifts
			};
		}
	}
}
