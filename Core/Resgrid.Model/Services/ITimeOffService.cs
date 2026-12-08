using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Approvals;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM4 time off (free tier, shifts plan §4.7, §12.4, D14, D45): department time-off types, policies with slot limits and
	/// blackouts, member requests decided by supervisors or the department's approval chain, escalation to backup approvers, an ADP-protected
	/// reason, workflow triggers 327-329, and the employees-off view. Approved time off writes the shared leave record
	/// (<see cref="IMemberLeaveService.SyncTimeOffAsync"/>) that rosters, staffing automation, approvals and training honour.
	/// </summary>
	public interface ITimeOffService
	{
		/// <summary>The Shifts.TimeOff flag is on for the department (fails closed).</summary>
		Task<bool> IsEnabledAsync(int departmentId);

		// ---- Types ----

		Task<List<TimeOffType>> GetTypesAsync(int departmentId, bool includeArchived = false);

		Task<TimeOffType> GetTypeAsync(int departmentId, int timeOffTypeId);

		/// <summary>Creates or updates a type (department admins; the caller checks). Audited. An update keeps the archived state
		/// (<see cref="SetTypeArchivedAsync"/> archives and restores).</summary>
		Task<TimeOffType> SaveTypeAsync(TimeOffType type, string userId, CancellationToken cancellationToken = default);

		Task<bool> SetTypeArchivedAsync(int departmentId, int timeOffTypeId, bool archived, string userId, CancellationToken cancellationToken = default);

		/// <summary>Seeds Vacation, Sick and Personal when the department has no types yet; returns the active types.</summary>
		Task<List<TimeOffType>> EnsureDefaultTypesAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		// ---- Policies and blackouts ----

		Task<List<TimeOffPolicy>> GetPoliciesAsync(int departmentId);

		/// <summary>The member's policy: their group's, else the department's, else <see cref="TimeOffPolicy.BuiltIn"/>.</summary>
		Task<TimeOffPolicy> GetPolicyForMemberAsync(int departmentId, string userId);

		/// <summary>
		/// Creates or updates a policy (department admins). Audited. One policy per scope (the department default, or a group): a new policy
		/// for a scope another policy already holds returns null, and an update keeps the policy's scope (the posted group is ignored).
		/// </summary>
		Task<TimeOffPolicy> SavePolicyAsync(TimeOffPolicy policy, string userId, CancellationToken cancellationToken = default);

		Task<bool> DeletePolicyAsync(int departmentId, int timeOffPolicyId, string userId, CancellationToken cancellationToken = default);

		Task<List<TimeOffBlackout>> GetBlackoutsAsync(int departmentId);

		Task<TimeOffBlackout> SaveBlackoutAsync(TimeOffBlackout blackout, string userId, CancellationToken cancellationToken = default);

		Task<bool> DeleteBlackoutAsync(int departmentId, int timeOffBlackoutId, string userId, CancellationToken cancellationToken = default);

		// ---- Who ----

		/// <summary>The acting member's rights (department admin, group admin of, roles, Approve Time Off).</summary>
		Task<TimeOffActor> GetActorAsync(int departmentId, string userId);

		/// <summary>The member holds Approve Time Off (142) or is a department admin (the v4 rights flag).</summary>
		Task<bool> CanApproveAnyAsync(int departmentId, string userId);

		// ---- Requests ----

		/// <summary>What the request would do (refusal, hours, rostered days, slot places, auto-approval) without saving.</summary>
		Task<TimeOffPreview> PreviewAsync(TimeOffSubmitInput input);

		/// <summary>
		/// Submits (or, when <see cref="TimeOffSubmitInput.ActingUserId"/> is an approver of the member, records and approves) a request.
		/// Approved at once when the type needs no approval or it is under the policy's auto-approve hours and the slots are clear; sent to
		/// the department's approval chain when it has an active one; otherwise waits for the policy's approvers.
		/// </summary>
		Task<TimeOffResult> SubmitAsync(TimeOffSubmitInput input, CancellationToken cancellationToken = default);

		/// <summary>Approve or deny (policy approvers in Supervisors mode; Approve Time Off holders outside the chain, audited).</summary>
		Task<TimeOffResult> DecideAsync(TimeOffDecideInput input, CancellationToken cancellationToken = default);

		/// <summary>The member withdraws a pending request or cancels approved time off (within the policy's window); an approver cancels
		/// approved time off before it starts.</summary>
		Task<TimeOffResult> CancelAsync(int departmentId, int timeOffRequestId, string actingUserId, string note, CancellationToken cancellationToken = default);

		/// <summary>Running approved time off ends now (the member came back): the leave record, slots and roster follow.</summary>
		Task<TimeOffResult> EndEarlyAsync(int departmentId, int timeOffRequestId, string actingUserId, CancellationToken cancellationToken = default);

		Task<TimeOffRequest> GetRequestAsync(int departmentId, int timeOffRequestId);

		/// <summary>The request as <paramref name="viewerUserId"/> may see it; null when they may not see it at all.</summary>
		Task<TimeOffRequestView> GetRequestViewAsync(int departmentId, int timeOffRequestId, string viewerUserId);

		/// <summary>
		/// The member's own request as the request page shows it to them (the same redaction), whether or not time off is on for the department:
		/// the GDPR export includes the requests the department still holds after time off was turned off. Null for anyone else's request.
		/// </summary>
		Task<TimeOffRequestView> GetMemberExportViewAsync(int departmentId, int timeOffRequestId, string userId);

		/// <summary>The member's own requests overlapping [fromUtc, toUtc), newest first, with their types.</summary>
		Task<List<TimeOffRequest>> GetMemberRequestsAsync(int departmentId, string userId, DateTime fromUtc, DateTime toUtc);

		/// <summary>Pending requests <paramref name="userId"/> may decide (in policy or as a backup approver), oldest first.</summary>
		Task<List<TimeOffRequest>> GetApprovalQueueAsync(int departmentId, string userId);

		/// <summary>Approved time off overlapping [fromUtc, toUtc) (all members, or one). Read by Workforce Pro SM7 timecards; never carries meaning
		/// beyond the request row (the reason stays private).</summary>
		Task<List<TimeOffRequest>> GetApprovedInRangeAsync(int departmentId, DateTime fromUtc, DateTime toUtc, string userId = null);

		/// <summary>Who is off between two local dates (at most <see cref="TimeOffRules.MaxRangeDays"/>): approved for everyone; pending and the
		/// type only where <paramref name="viewerUserId"/> sees details.</summary>
		Task<List<TimeOffOffEntry>> GetEmployeesOffAsync(int departmentId, string viewerUserId, DateTime fromLocalDate, DateTime toLocalDate);

		// ---- Files ----

		/// <summary>Attaches a document (the member or an approver, while pending or approved). Private: ADP in protected departments.</summary>
		Task<TimeOffResult> AttachFileAsync(int departmentId, int timeOffRequestId, string actingUserId, string fileName, string contentType, byte[] data,
			CancellationToken cancellationToken = default);

		/// <summary>The file and its bytes for a reader who sees details; null otherwise (or when ADP withheld it).</summary>
		Task<(TimeOffRequestFile File, byte[] Data)> GetFileAsync(int departmentId, int timeOffRequestFileId, string viewerUserId);

		Task<bool> DeleteFileAsync(int departmentId, int timeOffRequestFileId, string actingUserId, CancellationToken cancellationToken = default);

		// ---- Approvals engine (TimeOffRequestApproval subject source) ----

		Task<ApprovalSubjectInfo> DescribeForApprovalAsync(int departmentId, int timeOffRequestId);

		Task<List<ApprovalSubjectInfo>> GetApprovalCandidatesAsync(int departmentId, int take);

		Task OnChainApprovedAsync(ApprovalRequest approval, string approverUserId, CancellationToken cancellationToken = default);

		Task OnChainRejectedAsync(ApprovalRequest approval, string userId, string reason, CancellationToken cancellationToken = default);

		// ---- Sweep ----

		/// <summary>
		/// Worker pass (StaffingScheduleTask): writes the type's leave staffing when time off starts, the return staffing when it ends (only
		/// when the member still has the staffing the leave set), escalates requests past the policy's hours to the backup approvers, and applies
		/// again a chain decision whose callback could not apply it (a full day, a missing document, a failed write). Returns the rows acted on.
		/// </summary>
		Task<int> SweepAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>
		/// SM3 relief as time off (§4.4): grants one relief day as an approved request of <paramref name="timeOffTypeId"/> (Source = Relief; no
		/// approval, notice, blackout or slot limits; no notification or trigger) and writes the shared leave period it owns. Returns the leave
		/// period, or null when time off is off, the type is missing or archived, or the member is no longer current (nothing is written).
		/// </summary>
		Task<MemberLeavePeriod> GrantReliefAsync(int departmentId, string userId, int timeOffTypeId, DateTime startsOnUtc, DateTime endsOnUtc, string actingUserId,
			CancellationToken cancellationToken = default);

		/// <summary>Cancels a relief request (the relief ledger cancelled the day) and removes its leave period. True when it is cancelled.</summary>
		Task<bool> RevokeReliefAsync(int departmentId, int timeOffRequestId, string actingUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Workforce Pro SM8 vacation picks (§4.16): grants whole department-local days as an approved request of <paramref name="timeOffTypeId"/>
		/// (Source = Bid, <see cref="TimeOffRequest.SourceKey"/> = <paramref name="sourceKey"/>) and writes the shared leave period it owns (D45).
		/// The round's order and caps are the approval: no approval, notice, blackout or policy limits, no notification or trigger; the days are
		/// still counted against the policy's daily places, and a type tied to a leave bank that cannot go negative is checked against the
		/// balance (InsufficientBalance). Refused when time off is off (NotAllowed), the type is missing or archived, the member is not current
		/// or already has live time off on those days (Overlaps). Idempotent on the key: a key already granted returns its request. Joins the
		/// caller's transaction.
		/// </summary>
		Task<TimeOffResult> GrantBidAsync(int departmentId, string userId, int timeOffTypeId, DateTime firstLocalDate, DateTime lastLocalDate, string sourceKey,
			string actingUserId, CancellationToken cancellationToken = default);

		/// <summary>Cancels the request a bid pick wrote (the pick was voided) and removes its leave period and places. True when none is left live.</summary>
		Task<bool> RevokeBidAsync(int departmentId, string sourceKey, string actingUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// The department's approved time off touching [<paramref name="firstLocalDate"/>, <paramref name="lastLocalDate"/>] as local day spans
		/// (member, days and source key only), for the daily places of bid rounds. A system read: no actor, no detail.
		/// </summary>
		Task<List<TimeOffDaySpan>> GetApprovedDaysAsync(int departmentId, DateTime firstLocalDate, DateTime lastLocalDate);
	}
}
