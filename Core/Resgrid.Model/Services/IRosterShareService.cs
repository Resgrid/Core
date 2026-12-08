using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftSharing;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Roster share tokens (shifts plan SM1 VS49 calendar feeds, SM2 VS7 live roster links and station displays; M0454 RosterShareTokens,
	/// M0455 RosterShareViews). A token is a bearer secret: only its SHA-256 hash is stored, the token itself is returned once by
	/// <see cref="IssueAsync"/> / <see cref="RotateAsync"/>. Every change is audited with ids, kind and scope (never the token or its hash).
	/// </summary>
	public interface IRosterShareService
	{
		/// <summary>What the member may share (permission 152, group lock, department admin), and whether Shifts and the workspace flag are on.</summary>
		Task<RosterShareAccess> GetAccessAsync(int departmentId, string userId);

		/// <summary>The department's tokens of <paramref name="kind"/>, newest first (revoked and expired included, so the list shows history).</summary>
		Task<List<RosterShareToken>> GetTokensAsync(int departmentId, RosterShareKinds kind);

		/// <summary>The member's active calendar feed token, or null.</summary>
		Task<RosterShareToken> GetMemberCalendarAsync(int departmentId, string userId);

		/// <summary>
		/// Issues a token. A member calendar is the caller's own (a previous active one is revoked: one per member); department feeds, links and
		/// displays need permission 152 (a group-locked holder only over their own groups). Links default to 90 days.
		/// </summary>
		Task<RosterShareOutcome> IssueAsync(RosterShareRequest request, string userId, CancellationToken cancellationToken = default);

		/// <summary>Replaces an active token's value (the old URL stops working at once); scope, name and expiry stay.</summary>
		Task<RosterShareOutcome> RotateAsync(int departmentId, int rosterShareTokenId, string userId, CancellationToken cancellationToken = default);

		/// <summary>Revokes a token (idempotent for an already revoked one).</summary>
		Task<RosterShareOutcome> RevokeAsync(int departmentId, int rosterShareTokenId, string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// The token behind an anonymous request, or null (unknown, wrong kind, revoked, expired, department gone, Shifts off, the workspace flag
		/// off for links and displays, or a member calendar whose member left). Counts the use (best effort).
		/// </summary>
		Task<RosterShareResolution> ResolveAsync(string token, RosterShareKinds kind, CancellationToken cancellationToken = default);

		/// <summary>Counts one view of a link or display on the department's local day (best effort; never throws).</summary>
		Task RecordViewAsync(RosterShareToken token, Department department, CancellationToken cancellationToken = default);

		/// <summary>Views per token over the last <paramref name="days"/> department-local days (today included).</summary>
		Task<Dictionary<int, int>> GetViewCountsAsync(int departmentId, int days);

		/// <summary>
		/// A member left the department (shifts plan §12.5 "feed tokens revoked"): revokes their calendar feed. Department tokens they created stay
		/// (they belong to the department). Returns how many were revoked. Never throws for a missing token.
		/// </summary>
		Task<int> RevokeForMemberAsync(int departmentId, string userId, string actorUserId, CancellationToken cancellationToken = default);
	}

	/// <summary>
	/// What a share token shows, built from <see cref="IRosterService"/> (the one roster read model) and projected by
	/// <see cref="SharedRosterProjection"/>: iCal feeds (RFC 5545, UTC instants), the live roster, a station display and the printable day roster.
	/// </summary>
	public interface IShiftRosterPublishingService
	{
		/// <summary>The roster of the scope from the start of the department's today for the scope's days ahead, without the tours that have already ended.</summary>
		Task<SharedRosterView> GetSharedRosterAsync(Department department, RosterShareScope scope, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>The shifts that start on a department-local day (printouts: names on, pending and off members listed); optional one group.</summary>
		Task<SharedRosterView> GetDayRosterAsync(Department department, DateTime localDate, int? groupId, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>The station display: the station's shift on now and the next one.</summary>
		Task<StationDisplayView> GetStationDisplayAsync(Department department, RosterShareScope scope, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>The member's shift days as an iCal calendar (VEVENT per shift day and member, stable UID).</summary>
		Task<string> GetMemberCalendarAsync(RosterShareToken token, Department department, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>A department feed's shift days as an iCal calendar (VEVENT per shift day, names per the scope, never contact data).</summary>
		Task<string> GetDepartmentCalendarAsync(RosterShareToken token, Department department, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>The map image of a group (station) in the department's map style (roster map, VS6), or null when the group has no location.</summary>
		Task<StaticMapImage> GetGroupMapAsync(Department department, int groupId, CancellationToken cancellationToken = default);
	}
}
