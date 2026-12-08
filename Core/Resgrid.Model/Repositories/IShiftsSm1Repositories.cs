using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Model.ShiftSharing;

namespace Resgrid.Model.Repositories
{
	// Shifts SM1 notification preferences and queue, and roster share tokens (M0454, shifts plan SM1/SM2). Department-scoped except the
	// worker's cross-department due read and the anonymous token lookup by hash.

	public interface IShiftNotificationPreferencesRepository : IRepository<ShiftNotificationPreference>
	{
		Task<ShiftNotificationPreference> GetForUserAsync(int departmentId, string userId);

		Task<List<ShiftNotificationPreference>> GetForDepartmentAsync(int departmentId);
	}

	public interface IShiftNotificationQueueRepository : IRepository<ShiftNotificationQueueEntry>
	{
		/// <summary>Held notices due at or before <paramref name="nowUtc"/>, oldest first, across departments (the worker's pass).</summary>
		Task<List<ShiftNotificationQueueEntry>> GetDueAsync(DateTime nowUtc, int max, CancellationToken cancellationToken = default);

		Task<List<ShiftNotificationQueueEntry>> GetForUserAsync(int departmentId, string userId);

		/// <summary>Removes the given entries (sent, or folded into a digest).</summary>
		Task<int> DeleteByIdsAsync(IEnumerable<int> ids, CancellationToken cancellationToken = default);

		/// <summary>Removes anything created before <paramref name="beforeUtc"/> (retention).</summary>
		Task<int> DeleteOlderThanAsync(DateTime beforeUtc, CancellationToken cancellationToken = default);
	}

	public interface IRosterShareTokensRepository : IRepository<RosterShareToken>
	{
		/// <summary>The token with this hash, in any department and state (the caller checks kind, expiry and revocation).</summary>
		Task<RosterShareToken> GetByHashAsync(string tokenHash);

		Task<RosterShareToken> GetByIdForDepartmentAsync(int departmentId, int rosterShareTokenId);

		/// <summary>Every token of <paramref name="kind"/> in the department, newest first (revoked included).</summary>
		Task<List<RosterShareToken>> GetForDepartmentAsync(int departmentId, int kind);

		/// <summary>The member's tokens of <paramref name="kind"/> (newest first, revoked included).</summary>
		Task<List<RosterShareToken>> GetForUserAsync(int departmentId, string userId, int kind);

		/// <summary>Counts one use: LastUsedOnUtc and UseCount. Best effort.</summary>
		Task<int> TouchAsync(int rosterShareTokenId, DateTime nowUtc, CancellationToken cancellationToken = default);
	}
}
