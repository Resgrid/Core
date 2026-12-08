using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Date-bounded reads for the roster resolver (shifts plan §4.3, SF-08): shift definitions without their history, and only the days in a
	/// range, replacing the department JSON query (every day, sign-up and admin ever) on the on-duty path. Every method throws on a database
	/// error (SF-13): a failed read is never an empty roster.
	/// </summary>
	public interface IRosterReadRepository
	{
		/// <summary>
		/// The department's shifts with Personnel, Groups (each with Roles and DepartmentGroup) and Admins loaded; Days and Signups are left
		/// empty (read the days you need with <see cref="GetShiftDaysInRangeAsync"/>).
		/// </summary>
		Task<List<Shift>> GetShiftDefinitionsAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>The department's shift days whose local date is in [fromLocalDate, toLocalDate] (dates only).</summary>
		Task<List<ShiftDay>> GetShiftDaysInRangeAsync(int departmentId, DateTime fromLocalDate, DateTime toLocalDate, CancellationToken cancellationToken = default);

		/// <summary>
		/// The department's shift days whose local date is in [fromLocalDate, toLocalDate] and whose stored end instant is after
		/// <paramref name="endsAfterUtc"/>: days stamped with longer instants than their shift's current times (the shift was shortened
		/// after they were stamped) that are still running. Days without stored instants are left out (they follow their shift's times).
		/// </summary>
		Task<List<ShiftDay>> GetShiftDaysEndingAfterAsync(int departmentId, DateTime fromLocalDate, DateTime toLocalDate, DateTime endsAfterUtc,
			CancellationToken cancellationToken = default);

		/// <summary>Every day of one shift (for recomputing future days when its times change).</summary>
		Task<List<ShiftDay>> GetShiftDaysForShiftAsync(int shiftId, CancellationToken cancellationToken = default);

		/// <summary>Writes a day's instants (null clears them, so the day follows the shift's times again).</summary>
		Task<int> UpdateShiftDayInstantsAsync(int shiftDayId, DateTime? startsOnUtc, DateTime? endsOnUtc, CancellationToken cancellationToken = default);

		/// <summary>Writes a shift's start minute and duration columns and the StartTime/EndTime text kept beside them.</summary>
		Task<int> UpdateShiftTimesAsync(int shiftId, int startMinuteOfDay, int durationMinutes, string startTime, string endTime, CancellationToken cancellationToken = default);
	}
}
