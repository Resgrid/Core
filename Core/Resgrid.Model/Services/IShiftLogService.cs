using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Workforce Pro SM12 Shift log and handover (shifts-scheduling-modernization-plan.md §11.3, §11.6). The gate on every member:
	/// <list type="bullet">
	/// <item>read (lists, a log, its digest): Workforce.Pro offered, Workforce.ShiftLog on (fresh, fail closed) and an active member who is on the
	/// log's crew, in its group, on the next crew, or a manager (department admin or the group's admin); 404 ShiftLogUnavailable otherwise;</item>
	/// <item>add an entry, edit the handover summary, acknowledge a handover: licensed (402 WorkforceProRequired; read-only after a lapse,
	/// D34) and a crew member (the next crew for the acknowledgement) or a seated manager;</item>
	/// <item>sign the outgoing handover (L1, subject ShiftLogHandover): licensed and the crew lead (a crew member who is the group's admin, or
	/// any crew member when none is) or a seated manager;</item>
	/// <item>finalize: licensed and a seat held by the acting member (D33), as crew lead or manager; reopen: a seated manager;</item>
	/// <item>mark a finalized log reviewed (§11.5, §11.6): licensed and a seated manager of the log's group who neither signed its handover off
	/// nor finalized it (403 SeparationOfDuties);</item>
	/// <item>anchors: licensed, a seated department administrator.</item>
	/// </list>
	/// Nothing is created for windows that started before an anchor existed or long before a sweep (no backfill, REQ-G2-07).
	/// </summary>
	public interface IShiftLogService
	{
		Task<ShiftLogModuleAccess> GetAccessAsync(DepartmentTaskActor actor);

		Task<List<ShiftLogAnchorView>> ListAnchorsAsync(DepartmentTaskActor actor);

		/// <summary>Creates (Revision 0) or edits an anchor; installs and publishes the Shift log definition on first use.</summary>
		Task<ShiftLogAnchorView> SaveAnchorAsync(DepartmentTaskActor actor, string anchorId, ShiftLogAnchorInput input);
		/// <summary>The SM3 crew labels bound now, for a Crew anchor (empty when the rotations are off); the shift log read gate.</summary>
		Task<List<string>> GetCrewLabelsAsync(DepartmentTaskActor actor);

		/// <summary>The current and recent logs of each anchor the member can see (newest first, <paramref name="perAnchor"/> per anchor).</summary>
		Task<List<ShiftLogSummary>> ListLogsAsync(DepartmentTaskActor actor, string anchorId = null, int perAnchor = 5);

		Task<ShiftLogDetail> GetLogAsync(DepartmentTaskActor actor, string logId);

		Task<ShiftLogDetail> GetLogByRecordAsync(DepartmentTaskActor actor, string recordId);

		/// <summary>Opens the anchor's current window by hand (a seated manager), when the sweep did not (an outage).</summary>
		Task<ShiftLogDetail> OpenCurrentAsync(DepartmentTaskActor actor, string anchorId);

		Task<ShiftLogDetail> AddEntryAsync(DepartmentTaskActor actor, string logId, ShiftLogEntryInput input);

		Task<ShiftLogDetail> SaveHandoverSummaryAsync(DepartmentTaskActor actor, string logId, string summary);

		/// <summary>The outgoing L1 sign-off through ISignatureService; <paramref name="proof"/> is built by the web layer from server-side evidence.</summary>
		Task<ShiftLogDetail> SignHandoverAsync(DepartmentTaskActor actor, string logId, SignatureProof proof, string statement);

		Task<ShiftLogDetail> AcknowledgeHandoverAsync(DepartmentTaskActor actor, string logId);

		/// <summary>
		/// Finalizes the record (the digest's references and counts are frozen into it) and the link. A finalize whose link write failed after
		/// Records committed is completed by the next call; the member who started it stays the finalizer (separation of duties), the member who
		/// completes it is the audit row's actor. A completion is refused (409 Conflict) once Records no longer holds that finalized revision.
		/// </summary>
		Task<ShiftLogDetail> FinalizeAsync(DepartmentTaskActor actor, string logId);

		/// <summary>Opens a Records amendment of a finalized log (the frozen digest stays frozen); a review of the earlier finalized log is cleared.</summary>
		Task<ShiftLogDetail> ReopenAsync(DepartmentTaskActor actor, string logId);

		/// <summary>
		/// The supervisor review of a finalized log (§11.6 "Finalize puts the log in the SM11 inbox"): licensed (402), the acting member's seat
		/// (403 SeatRequired), a manager of the log's group (403 PermissionRequired), neither the handover's signer nor the finalizer
		/// (403 SeparationOfDuties); only a finalized log (409 LogNotFinalized) not yet reviewed (409 AlreadyReviewed), at the link's
		/// <paramref name="revision"/> as read (409 Conflict). Records who and when on the link and an audit row (ids only). There is no note:
		/// the link holds operational values only and the finalized record takes no new text.
		/// </summary>
		Task<ShiftLogDetail> MarkReviewedAsync(DepartmentTaskActor actor, string logId, int revision);

		/// <summary>
		/// The finalized, unreviewed logs the actor may mark reviewed (§11.5 lane "Shift logs"), oldest finalized first, at most
		/// <paramref name="take"/>. Null when the actor reviews nothing here (not licensed, no seat, not a manager); 404 ShiftLogUnavailable while
		/// Workforce.Pro or Workforce.ShiftLog is off.
		/// </summary>
		Task<ShiftLogReviewQueue> ListAwaitingReviewAsync(DepartmentTaskActor actor, int take = 50);

		/// <summary>The activity digest of a shift-log record (live while open, frozen once finalized); null when the record is not a shift log.</summary>
		Task<ShiftLogDigestView> GetDigestAsync(DepartmentTaskActor actor, string recordId);

		/// <summary>Opens every log whose window has started (licensed and Workforce.ShiftLog on only; idempotent; no backfill).</summary>
		Task<ShiftLogSweepResult> SweepDepartmentAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Departments with an active anchor, after <paramref name="afterDepartmentId"/> (the sweep's work list).</summary>
		Task<List<int>> SweepDepartmentsAsync(int afterDepartmentId, int take = 500);
	}

	/// <summary>Computes shift-log digests from module data (references and counts only; each source fails on its own).</summary>
	public interface IShiftLogDigestService
	{
		/// <summary>The digest of <paramref name="kind"/> (<see cref="ShiftLogDigestKinds"/>) for a link, computed now.</summary>
		Task<ShiftLogDigest> ComputeAsync(ShiftLogLink link, string kind, CancellationToken cancellationToken = default);

		/// <summary>
		/// A digest for a page: each reference with a live label and the path to the live item. Task numbers and titles are labelled only for
		/// tasks <paramref name="viewer"/> may read under the Tasks read policy (none without a viewer); other task lines keep their ids.
		/// </summary>
		Task<ShiftLogDigestView> ViewAsync(int departmentId, string recordId, ShiftLogDigest digest, bool frozen, DepartmentTaskActor viewer = null);
	}

	/// <summary>
	/// The Records seam for computed <c>RmsFieldType.ActivityDigest</c> fields: while a record is a draft the field's value is computed on read,
	/// and at finalize it is computed once more and stored (references and counts only, never module text).
	/// </summary>
	public interface IRecordActivityDigestSource
	{
		/// <summary>
		/// The stored form of the field (digest JSON) for the record, or null when the record has no such value (not a shift log, or a draft read
		/// while the module is hidden). <paramref name="freezing"/> is finalize storing the value, which computes whatever the module's child flag.
		/// </summary>
		Task<string> ComputeAsync(int departmentId, string recordId, string digestKind, CancellationToken cancellationToken = default, bool freezing = false);
	}

	/// <summary>
	/// The LMS layer's training sessions for a shift log's activity digest (classes in the window that a crew member is enrolled in), so the digest
	/// never depends on course types (§17.3). The LMS layer applies nothing beyond the department; the digest keeps its own module gate.
	/// </summary>
	public interface IShiftLogTrainingSource
	{
		/// <summary>References (session id, start) to the sessions overlapping [start, end) with a crew member enrolled, at most <paramref name="take"/>.</summary>
		Task<List<ShiftLogDigestReference>> SessionsForCrewAsync(int departmentId, System.DateTime startUtc, System.DateTime endUtc, IReadOnlyCollection<string> crewUserIds, int take,
			CancellationToken cancellationToken = default);
	}
}
