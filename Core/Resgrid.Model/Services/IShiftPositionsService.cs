using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Rotations;
using Resgrid.Model.Roster;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM3 positions (free tier D28, shifts plan SM3: R09, R10, R22, VS16): seats on a shift, the role coverage hierarchy with acting,
	/// and each shift day's seat fill with qualification in Warn or Block mode (SF-21). Gated by Shifts.Rotations; managing needs Manage
	/// Rotations (147).
	/// </summary>
	public interface IShiftPositionsService
	{
		Task<List<ShiftPosition>> GetPositionsAsync(int departmentId, int shiftId);

		Task<RotationOutcome<ShiftPosition>> SavePositionAsync(ShiftPosition position, string userId, CancellationToken cancellationToken = default);

		Task<RotationOutcome<bool>> DeletePositionAsync(int departmentId, int shiftPositionId, string userId, CancellationToken cancellationToken = default);

		Task<List<PersonnelRoleCoverage>> GetCoveragesAsync(int departmentId);

		Task<RotationOutcome<PersonnelRoleCoverage>> SaveCoverageAsync(PersonnelRoleCoverage coverage, string userId, CancellationToken cancellationToken = default);

		Task<RotationOutcome<bool>> DeleteCoverageAsync(int departmentId, int personnelRoleCoverageId, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Seats the day's on-duty roster in the shift's positions. <paramref name="atUtc"/> picks the time-of-day window (null: the day's
		/// start); a moment inside the day also seats only who is on duty then (partial days, holdovers, early relief, leave at that moment)
		/// instead of the whole-day roster. Null when the day is not found or rotations are off. Seat qualification overrides for the day seat
		/// their members (with a warning). <paramref name="includeSuggestions"/> also works out move-up and backfill suggestions for every
		/// short seat (§4.5; <see cref="PositionFill.Suggestions"/>); it reads leave, the department roster and availability, so only pages that
		/// show suggestions ask for it.
		/// </summary>
		Task<ShiftDayPositions> EvaluateDayAsync(int departmentId, int shiftDayId, DateTime? atUtc = null, bool includeSuggestions = false);

		/// <summary>Whole-day seats for an already resolved roster window. Null when rotations are off or the window is invalid.</summary>
		Task<Dictionary<int, ShiftDayPositions>> EvaluateRangeAsync(int departmentId, IReadOnlyCollection<ShiftDaySchedule> schedules, ShiftRosterPolicy policy, CancellationToken cancellationToken = default);

		/// <summary>
		/// Seats a member the seat keeps out on one shift day (Block mode, qualification not current) with a warning (§12.3
		/// SeatQualificationOverridden; audited with IP, user agent and the member). Needs Manage Rotations for the shift. NotBlocked when the
		/// member is not kept out (not on the day, cannot sit through their roles, Warn mode, or qualified). An existing override is returned.
		/// </summary>
		Task<RotationOutcome<ShiftSeatOverride>> OverrideSeatAsync(int departmentId, int shiftDayId, int shiftPositionId, string memberUserId, string userId,
			string ipAddress = null, string userAgent = null, CancellationToken cancellationToken = default);

		/// <summary>Removes a seat qualification override (audited, same type, After null).</summary>
		Task<RotationOutcome<bool>> RemoveSeatOverrideAsync(int departmentId, int shiftSeatOverrideId, string userId, string ipAddress = null,
			string userAgent = null, CancellationToken cancellationToken = default);
	}

	/// <summary>A shift day's seats and who fills them.</summary>
	public sealed class ShiftDayPositions
	{
		public int ShiftId { get; set; }

		public int ShiftDayId { get; set; }

		public DateTime StartsOnUtc { get; set; }

		public DateTime EndsOnUtc { get; set; }

		public List<PositionFill> Positions { get; set; } = new List<PositionFill>();

		/// <summary>Seats still empty on required, active positions.</summary>
		public int RequiredShortfall { get; set; }

		/// <summary>Suggestions were worked out (asked for, a seat is short, and the reads succeeded).</summary>
		public bool HasSuggestions { get; set; }

		/// <summary>
		/// The standing seat holders (SM8 position bids) could not be read, so the seats were filled as if there were none: a member may sit in
		/// another seat than the one they hold. Callers that need the real seat (the ECC same-position pairing check) treat the fill as unavailable.
		/// </summary>
		public bool SeatHoldersUnavailable { get; set; }
	}
}
