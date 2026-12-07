using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Resolves content audience rules (<see cref="ContentAudienceKinds"/>) to active members. Shared by Training (T0) and
	/// Protocols (P1): neither owner's rules live here, only the resolution. Only active members are returned (not deleted,
	/// disabled, hidden or dormant); user ids compare without regard to case.
	/// </summary>
	public interface IContentAudienceService
	{
		/// <summary>The active members the rules resolve to, and the picked users (User rules) that were skipped and why.</summary>
		Task<ContentAudienceResolution> ResolveAsync(int departmentId, IEnumerable<IContentAudienceRule> rules);

		/// <summary>What one member belongs to, read once, for testing them against many rule sets.</summary>
		Task<ContentAudienceMemberFacts> GetMemberFactsAsync(int departmentId, string userId);

		Task<bool> IsUserInAudienceAsync(int departmentId, string userId, IEnumerable<IContentAudienceRule> rules);

		/// <summary>Why each of the picked users cannot be addressed (not in the department, deleted, disabled, hidden, dormant).</summary>
		Task<List<ContentAudienceSkip>> ExplainSkippedAsync(int departmentId, IEnumerable<string> pickedUserIds);
	}

	/// <summary>
	/// Queues a membership change for worker 83 (group, role, shift, certification, unit crew, joining the department).
	/// Never throws: a failed enqueue is logged and must not fail the membership write.
	/// </summary>
	public interface IContentAudienceChangeQueue
	{
		/// <summary>Queues one member (or the whole department when <paramref name="userId"/> is null).</summary>
		Task EnqueueAsync(int departmentId, string userId, ContentAudienceChangeSources source, CancellationToken cancellationToken = default);

		Task EnqueueManyAsync(int departmentId, IEnumerable<string> userIds, ContentAudienceChangeSources source, CancellationToken cancellationToken = default);
	}

	/// <summary>
	/// The shared "member is away" record (D45): leave of absence entered on the training page (R-C2) and approved Shifts time off
	/// (SM4). Training reads the periods that pause training; Shifts, staffing automation and approval routing read the off-duty ones.
	/// </summary>
	public interface IMemberLeaveService
	{
		Task<List<MemberLeavePeriod>> GetForDepartmentAsync(int departmentId);

		Task<List<MemberLeavePeriod>> GetForMemberAsync(int departmentId, string userId);

		/// <summary>The department's leave periods by member (case-insensitive ids).</summary>
		Task<Dictionary<string, List<MemberLeavePeriod>>> GetByMemberAsync(int departmentId);

		/// <summary>The department's off-duty periods overlapping [<paramref name="fromUtc"/>, <paramref name="toUtc"/>).</summary>
		Task<List<MemberLeavePeriod>> GetOffDutyOverlappingAsync(int departmentId, DateTime fromUtc, DateTime toUtc);

		/// <summary>
		/// Saves a manual leave period from department-local dates (start of the first day to end of the last). Audited. A period
		/// written by time off cannot be edited here (null). <paramref name="offDuty"/> defaults from the kind (light duty works).
		/// </summary>
		Task<MemberLeavePeriod> SaveAsync(int departmentId, string userId, DateTime startLocalDate, DateTime endLocalDate, MemberLeaveKinds kind, string note,
			string actingUserId, int memberLeavePeriodId = 0, CancellationToken cancellationToken = default, bool? offDuty = null);

		/// <summary>Removes a manual period. A period written by time off is removed only through its request (false).</summary>
		Task<bool> DeleteAsync(int departmentId, int memberLeavePeriodId, string actingUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Writes (or updates) the period of an approved time-off request: off duty, pausing training as its type says, with no kind,
		/// type or reason (D14). Audited. Null when the member is not a current member of the department.
		/// </summary>
		Task<MemberLeavePeriod> SyncTimeOffAsync(int departmentId, int timeOffRequestId, string userId, DateTime startsOnUtc, DateTime endsOnUtc, bool pausesTraining,
			string actingUserId, CancellationToken cancellationToken = default);

		/// <summary>Removes the period of a time-off request that was cancelled, withdrawn or reversed. True when one was removed.</summary>
		Task<bool> RemoveTimeOffAsync(int departmentId, int timeOffRequestId, string actingUserId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Writes the off-duty period of a relief (Kelly) day (SM3): off duty, never pausing training, no kind or note. Not audited one by one
		/// (the relief ledger and the rule change are). Null when the member is not a current member of the department.
		/// </summary>
		Task<MemberLeavePeriod> SaveReliefAsync(int departmentId, string userId, DateTime startsOnUtc, DateTime endsOnUtc, string actingUserId,
			CancellationToken cancellationToken = default);

		/// <summary>Removes a relief day's period. False when it is not a relief period of the department.</summary>
		Task<bool> RemoveReliefAsync(int departmentId, int memberLeavePeriodId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Writes or moves the off-duty period of a deployment hold (SM5, VS45): off duty, never pausing training, no kind or note. Updates the
		/// hold's period when <paramref name="memberLeavePeriodId"/> names a Deployment period of the department, else writes a new one. Not
		/// audited one by one (the hold is the record). Null when the member is not a current member of the department.
		/// </summary>
		Task<MemberLeavePeriod> SyncDeploymentAsync(int departmentId, int? memberLeavePeriodId, string userId, DateTime startsOnUtc, DateTime endsOnUtc,
			string actingUserId, CancellationToken cancellationToken = default);

		/// <summary>Removes a deployment hold's period. False when it is not a deployment period of the department.</summary>
		Task<bool> RemoveDeploymentAsync(int departmentId, int memberLeavePeriodId, CancellationToken cancellationToken = default);
	}

	/// <summary>The member's My Training page (web and v4): assignments by state, the catalog and certifications due.</summary>
	public interface IMyTrainingService
	{
		Task<MyTrainingOverview> GetOverviewAsync(int departmentId, string userId, DateTime utcNow);

		Task<bool> PinCertificationAsync(int departmentId, string userId, int personnelCertificationId, bool pinned, CancellationToken cancellationToken = default);
	}
}
