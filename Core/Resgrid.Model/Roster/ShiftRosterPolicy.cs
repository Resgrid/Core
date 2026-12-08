using System.ComponentModel;
using ProtoBuf;

namespace Resgrid.Model.Roster
{
	/// <summary>How seat qualification (certification currency, SF-21, D10) is applied to roster entries. Persisted; never renumber.</summary>
	public enum RosterQualificationModes
	{
		/// <summary>Default: a member whose certification for a required role is missing or lapsed stays on the roster with a warning.</summary>
		Warn = 0,

		/// <summary>No certification check on roster entries.</summary>
		Off = 1,

		/// <summary>
		/// SM3: a member who fails the check does not fill a shift position's seat (still listed, flagged), whatever the position's own mode.
		/// Warnings show either way; the roster entry itself is never removed.
		/// </summary>
		Block = 2
	}

	/// <summary>
	/// ProtoBuf-serialized <see cref="DepartmentSettingTypes.ShiftRosterPolicy"/> (shifts plan §4.3, SM1): department options for the roster
	/// resolver. A missing or unreadable row means the defaults. <see cref="StaticCrewsOnDuty"/> defaults to true, so it carries a matching
	/// <see cref="DefaultValueAttribute"/>: ProtoBuf never writes a member equal to its default, and without the attribute a saved false
	/// would come back true.
	/// </summary>
	[ProtoContract]
	public class ShiftRosterPolicy
	{
		/// <summary>
		/// D6 (decided 2026-12-07: merge and count, default on): static (unit) shift crews count as on duty, so shift-based dispatch, nearest
		/// unit and on-duty lists include them. Off: static crews are listed on their own pages only, as before SM1. Shift-driven staffing
		/// follows shift days either way.
		/// </summary>
		[ProtoMember(1), DefaultValue(true)]
		public bool StaticCrewsOnDuty { get; set; } = true;

		/// <summary>Certification checks on roster entries (<see cref="RosterQualificationModes"/>); Warn by default.</summary>
		[ProtoMember(2)]
		public int QualificationMode { get; set; }

		/// <summary>Turns off the overlap check (another shift, a deployment, a calendar item or a class) on day views. Off by default (checks run).</summary>
		[ProtoMember(3)]
		public bool HideConflicts { get; set; }

		public RosterQualificationModes Qualification =>
			QualificationMode == (int)RosterQualificationModes.Off ? RosterQualificationModes.Off :
			QualificationMode == (int)RosterQualificationModes.Block ? RosterQualificationModes.Block : RosterQualificationModes.Warn;

		public ShiftRosterPolicy Normalized()
		{
			return new ShiftRosterPolicy
			{
				StaticCrewsOnDuty = StaticCrewsOnDuty,
				QualificationMode = (int)Qualification,
				HideConflicts = HideConflicts
			};
		}

		public ShiftRosterPolicy Clone() => Normalized();
	}
}
