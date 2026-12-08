using System;
using System.Collections.Generic;

namespace Resgrid.Model.Roster
{
	/// <summary>Optional checks the resolver runs for day views (not on the dispatch path).</summary>
	[Flags]
	public enum RosterChecks
	{
		None = 0,

		/// <summary>Certification currency for the roles a member fills (SF-21, warn).</summary>
		Certifications = 1,

		/// <summary>Overlaps with another shift, a static crew, a desk row, a deployment, a calendar item or a class (SF-22, warn).</summary>
		Conflicts = 2,

		All = Certifications | Conflicts,

		/// <summary>
		/// Every requested check must complete: a check source that fails throws <see cref="RosterUnavailableException"/> instead of being
		/// logged and skipped, so a count read from the schedules is never a zero from a failed check (Admin Assist evidence). Not part of
		/// <see cref="All"/>: day views stay advisory.
		/// </summary>
		Strict = 4
	}

	/// <summary>What <c>IRosterService.ResolveAsync</c> includes.</summary>
	public sealed class RosterResolveOptions
	{
		/// <summary>Static (unit) shift crews: null follows the department's <see cref="ShiftRosterPolicy.StaticCrewsOnDuty"/> (D6).</summary>
		public bool? IncludeStatic { get; set; }

		/// <summary>Dispatcher Desk rows (D7).</summary>
		public bool IncludeDispatchers { get; set; }

		public RosterChecks Checks { get; set; }

		/// <summary>Only this shift's days (null: every shift).</summary>
		public int? ShiftId { get; set; }

		/// <summary>The instant leave is checked at for a running day; null means now.</summary>
		public DateTime? NowUtc { get; set; }
	}

	/// <summary>A resolved window: the shift days running in it (for day views and needs) and every segment (for "who is on").</summary>
	public sealed class RosterWindow
	{
		public int DepartmentId { get; set; }

		/// <summary>The department's IANA or Windows zone id, so API clients show local times in the department's zone (§4.2).</summary>
		public string TimeZone { get; set; }

		public DateTime FromUtc { get; set; }

		public DateTime ToUtc { get; set; }

		public ShiftRosterPolicy Policy { get; set; } = new ShiftRosterPolicy();

		public List<ShiftDaySchedule> Schedules { get; set; } = new List<ShiftDaySchedule>();

		public List<RosterSegment> Segments { get; set; } = new List<RosterSegment>();
	}

	/// <summary>
	/// A roster read failed (SF-13). Callers on the dispatch path apply the one fallback policy (page the whole group); pages show an error.
	/// Never read as an empty roster.
	/// </summary>
	public sealed class RosterUnavailableException : Exception
	{
		public int DepartmentId { get; }

		public RosterUnavailableException(int departmentId, Exception inner)
			: base($"The roster for department {departmentId} could not be read.", inner)
		{
			DepartmentId = departmentId;
		}
	}
}
