using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	// Shifts SM4 time off (shifts plan §4.7). Every query is department-scoped.

	public interface ITimeOffTypesRepository : IRepository<TimeOffType>
	{
		Task<List<TimeOffType>> GetForDepartmentAsync(int departmentId);
	}

	public interface ITimeOffPoliciesRepository : IRepository<TimeOffPolicy>
	{
		Task<List<TimeOffPolicy>> GetForDepartmentAsync(int departmentId);

		Task<bool> DeleteForDepartmentAsync(int departmentId, int timeOffPolicyId, CancellationToken cancellationToken = default);
	}

	public interface ITimeOffBlackoutsRepository : IRepository<TimeOffBlackout>
	{
		Task<List<TimeOffBlackout>> GetForDepartmentAsync(int departmentId);

		Task<bool> DeleteForDepartmentAsync(int departmentId, int timeOffBlackoutId, CancellationToken cancellationToken = default);

		Task<int> DeleteForPolicyAsync(int departmentId, int timeOffPolicyId, CancellationToken cancellationToken = default);
	}

	public interface ITimeOffRequestsRepository : IRepository<TimeOffRequest>
	{
		Task<TimeOffRequest> GetForDepartmentAsync(int departmentId, int timeOffRequestId);

		/// <summary>The member's requests overlapping [fromUtc, toUtc) (any state), newest start first.</summary>
		Task<List<TimeOffRequest>> GetForMemberAsync(int departmentId, string userId, DateTime fromUtc, DateTime toUtc);

		/// <summary>Requests in <paramref name="states"/> overlapping [fromUtc, toUtc); all members, or one when <paramref name="userId"/> is set.</summary>
		Task<List<TimeOffRequest>> GetOverlappingAsync(int departmentId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<int> states, string userId = null);

		Task<List<TimeOffRequest>> GetPendingAsync(int departmentId);

		Task<TimeOffRequest> GetForApprovalRequestAsync(int departmentId, int approvalRequestId);

		/// <summary>
		/// Across departments, the rows the sweep has work on: approved and started with leave staffing not yet decided; approved, ended
		/// and leave staffing applied with return staffing not yet decided; pending in Supervisors mode and not escalated. Bounded to rows
		/// whose window touches [nowUtc - lookback, ∞).
		/// </summary>
		Task<List<TimeOffRequest>> GetSweepCandidatesAsync(DateTime nowUtc, TimeSpan lookback, int take);

		/// <summary>
		/// Compare-and-set the state (the one write that settles a race between two approvers or an approver and a withdrawal). Approved or
		/// Denied stamps DecidedOn/DecidedByUserId; Cancelled or Withdrawn stamps CancelledOn/CancelledByUserId; back to Pending clears the
		/// decision stamps. AwaitingStep is cleared unless the target is Pending. Every other column is left alone.
		/// </summary>
		Task<bool> TryMoveStateAsync(int departmentId, int timeOffRequestId, int fromState, int toState, string actorUserId, DateTime nowUtc,
			CancellationToken cancellationToken = default);

		// Targeted writes (never a full-row update after submission, so the sweep, attachments and decisions cannot overwrite each other).

		Task<bool> SetApprovalRoutingAsync(int departmentId, int timeOffRequestId, int approvalMode, int? approvalRequestId, DateTime nowUtc, CancellationToken cancellationToken = default);

		Task<bool> MarkEscalatedAsync(int departmentId, int timeOffRequestId, DateTime nowUtc, CancellationToken cancellationToken = default);

		Task<bool> MarkLeaveStaffingAsync(int departmentId, int timeOffRequestId, DateTime appliedOnUtc, int? userStateId, bool alsoReturn, CancellationToken cancellationToken = default);

		Task<bool> MarkReturnStaffingAsync(int departmentId, int timeOffRequestId, DateTime appliedOnUtc, CancellationToken cancellationToken = default);

		Task<bool> SetHasDocumentAsync(int departmentId, int timeOffRequestId, bool hasDocument, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Moves the end of approved time off (end early) with its re-measured hours; only while Approved.</summary>
		Task<bool> SetApprovedEndAsync(int departmentId, int timeOffRequestId, DateTime endsOnUtc, decimal hours, int shiftDays, DateTime nowUtc, CancellationToken cancellationToken = default);
	}

	public interface ITimeOffDecisionsRepository : IRepository<TimeOffDecision>
	{
		Task<List<TimeOffDecision>> GetForRequestAsync(int departmentId, int timeOffRequestId);
	}

	public interface ITimeOffRequestFilesRepository : IRepository<TimeOffRequestFile>
	{
		/// <summary>The request's files without their content.</summary>
		Task<List<TimeOffRequestFile>> GetHeadersForRequestAsync(int departmentId, int timeOffRequestId);

		/// <summary>One file with its content.</summary>
		Task<TimeOffRequestFile> GetForDepartmentAsync(int departmentId, int timeOffRequestFileId);

		Task<bool> DeleteForDepartmentAsync(int departmentId, int timeOffRequestFileId, CancellationToken cancellationToken = default);
	}

	public interface ITimeOffSlotClaimsRepository : IRepository<TimeOffSlotClaim>
	{
		/// <summary>Claims per local date for one scope, dates within [fromLocalDate, toLocalDate].</summary>
		Task<Dictionary<DateTime, int>> CountAsync(int departmentId, string scopeKey, DateTime fromLocalDate, DateTime toLocalDate);

		/// <summary>
		/// Takes one of <paramref name="limit"/> places for the request on the date (idempotent: true when the request already holds one).
		/// False when every place is taken. Two approvals racing for the last place: the unique key lets exactly one in.
		/// </summary>
		Task<bool> TryClaimAsync(int departmentId, int timeOffRequestId, string scopeKey, DateTime localDate, int limit, DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>Releases the request's places on <paramref name="fromLocalDate"/> and later (all of them when null).</summary>
		Task<int> ReleaseAsync(int departmentId, int timeOffRequestId, DateTime? fromLocalDate, CancellationToken cancellationToken = default);
	}
}
