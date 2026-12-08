using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Workforce Pro SM11 Supervisor review (shifts-scheduling-modernization-plan.md §11.5, §12). Gate: Workforce.Pro and Workforce.Reviews
	/// on to read (404 <c>ReviewsUnavailable</c>); licensed to write (402 <c>WorkforceProRequired</c>, read-only after a lapse, D34);
	/// reviewing needs the reviewer rule of the policy AND a Workforce Pro seat held by the reviewer (D33, 403 <c>SeatRequired</c>);
	/// configuring a policy needs Manage Checklists (112) and a seat. The reviewer is never the submitter unless the policy allows it
	/// (403 <c>SeparationOfDuties</c>). Submitted answers and the submission hash never change; a return asks the submitter for a new
	/// correction run that is linked to the returned one. Comments are ADP-sealed private text.
	/// </summary>
	public interface IChecklistReviewService
	{
		Task<ChecklistReviewPolicy> GetPolicyAsync(DepartmentTaskActor actor, string definitionId);
		Task<ChecklistReviewPolicy> SavePolicyAsync(DepartmentTaskActor actor, string definitionId, ChecklistReviewPolicyInput input);
		/// <summary>The SM3 crew labels bound now, for a CrewLead reviewer choice (empty when the rotations are off); the reviews read gate.</summary>
		Task<List<string>> GetCrewLabelsAsync(DepartmentTaskActor actor);

		/// <summary>
		/// Called by the Checklists service after a run is submitted and committed. Opens a review when the definition has a policy that
		/// applies and Workforce Pro (with Workforce.Reviews) is licensed; links a correction run (<paramref name="correctsCompletionId"/>)
		/// to the returned review. Never throws: a failure is logged and the submission stands.
		/// </summary>
		Task OnRunSubmittedAsync(int departmentId, string completionId, string submitterUserId, string correctsCompletionId = null, CancellationToken cancellationToken = default);

		/// <summary>
		/// The durable retry of <see cref="OnRunSubmittedAsync"/>, driven by the run's ChecklistCompleted outbox row (written in the transaction that
		/// made the run Submitted): opens the review the same way, idempotently, but throws on any failure so the outbox delivers the row again.
		/// True when a review was opened (or a correction linked) by this call.
		/// </summary>
		Task<bool> EnsureReviewForRunAsync(int departmentId, string completionId, CancellationToken cancellationToken = default);

		Task<ChecklistReviewView> GetForCompletionAsync(DepartmentTaskActor actor, string completionId);
		Task<ChecklistReview> AcknowledgeAsync(DepartmentTaskActor actor, string reviewId, int revision, string note);
		Task<ChecklistReview> ApproveAsync(DepartmentTaskActor actor, string reviewId, int revision, string note, string signatureId = null);

		/// <summary>
		/// Approve with the signing step in one call (the web panel and v4, as task completion signs): when the review's policy asks for an
		/// approval signature, the acting reviewer signs <c>ChecklistReview</c> over the approval artifact with <paramref name="proof"/> (L1 the
		/// session; L2 needs fresh step-up evidence, 403 SignatureStepUpRequired otherwise) and the approval binds that signature. A review
		/// without a signature level approves as <see cref="ApproveAsync"/> does and ignores the proof.
		/// </summary>
		Task<ChecklistReview> ApproveSignedAsync(DepartmentTaskActor actor, string reviewId, int revision, string note, SignatureProof proof, string statement = null,
			CancellationToken cancellationToken = default);
		Task<ChecklistReview> ReturnAsync(DepartmentTaskActor actor, string reviewId, int revision, string note);
		/// <summary>Acknowledges every listed pending review that has no failed item; returns how many were acknowledged.</summary>
		Task<int> BatchAcknowledgeAsync(DepartmentTaskActor actor, IReadOnlyCollection<string> reviewIds);

		/// <summary>
		/// The submitter of a Returned run starts its correction: a new run of the same checklist and target (through the Checklists service's
		/// run start, as the submitter), pre-filled from the returned answers, whose completion id is recorded on the review
		/// (<c>CorrectedByCompletionId</c>) so the two are linked when it is submitted. Returns the new completion id; a retry returns the same run.
		/// Licensed (402 WorkforceProRequired); the submitter only (403 SubmitterOnly); a review that is not Returned answers 409 ReviewNotReturned.
		/// </summary>
		Task<string> StartCorrectionAsync(DepartmentTaskActor actor, string reviewId);

		/// <summary>The "My reviews" inbox: every lane the actor may see, each with its own module's gate (§11.5 table).</summary>
		Task<ReviewInbox> GetInboxAsync(DepartmentTaskActor actor, int perLane = 10);

		/// <summary>Sweep for one department: review overdue (raised once) and reminder/escalation to the reviewers. Licensed only.</summary>
		Task<int> SweepDepartmentAsync(int departmentId, CancellationToken cancellationToken = default);
		Task<List<int>> SweepDepartmentsAsync(int afterDepartmentId, int take = 500);
	}

	/// <summary>
	/// One module's part of a "My reviews" lane, provided by that module's own layer (the LMS grading queue for the Training lane), so the review
	/// inbox never depends on the module's types. The source applies its module's gate and the member's rights itself and answers null when the
	/// member handles nothing there (or the module is off). Items carry operational labels only.
	/// </summary>
	public interface IReviewInboxLaneSource
	{
		ReviewInboxLanes Lane { get; }

		Task<ReviewInboxLaneContribution> GetAsync(int departmentId, string userId, int take, CancellationToken cancellationToken = default);
	}

	/// <summary>What a lane source contributes: the waiting count, up to the asked number of items, and the page that handles them.</summary>
	public sealed class ReviewInboxLaneContribution
	{
		public int Count { get; set; }
		public List<ReviewInboxItem> Items { get; set; } = new List<ReviewInboxItem>();
		public string Path { get; set; }
	}
}
