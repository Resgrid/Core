using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;

namespace Resgrid.Services
{
	public sealed partial class ChecklistReviewService
	{
		/// <summary>Departments with a pending review past its due time that was not raised yet (the Workforce Pro sweep's work list).</summary>
		public Task<List<int>> SweepDepartmentsAsync(int afterDepartmentId, int take = 500) =>
			_rows.DepartmentsWithDueReviewsAsync(Now, afterDepartmentId, Math.Clamp(take, 1, 5000));

		/// <summary>
		/// The department's review sweep (§11.5 escalation, §11.3 system writes): nothing unless licensed and Workforce.Reviews is on (no backfill,
		/// nothing queued). Each pending review past its due time is raised once: OverdueRaisedOn is set under the department lock with an Overdue
		/// action (Step 1, the reviewers told as its subject count) before F13 Overdue and the overdue notice to the reviewers go out, so a re-run or
		/// a concurrent sweep sends nothing twice. Returns how many reviews were raised.
		/// </summary>
		public async Task<int> SweepDepartmentAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0) return 0;
			var access = await WorkforceProAsync(departmentId);
			if (!access.Licensed || !await ReviewsFlagAsync(departmentId)) return 0;

			var now = Now;
			var due = await _rows.DueReviewsAsync(departmentId, now) ?? new List<ChecklistReview>();
			var raised = 0;
			foreach (var candidate in due)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (candidate?.DepartmentId != departmentId || !ChecklistReviewRules.IsOpen(candidate) || candidate.OverdueRaisedOn != null || candidate.DueOn == null || candidate.DueOn > now)
					continue;
				try
				{
					if (await RaiseOverdueAsync(access, departmentId, candidate.Id, now)) raised++;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
				catch (Exception ex) { Framework.Logging.LogException(ex, $"Checklist review sweep failed for department {departmentId}."); }
			}
			return raised;
		}

		private Task<bool> RaiseOverdueAsync(WorkforceProAccess access, int departmentId, string reviewId, DateTime now) =>
			WriteAsync(departmentId, async after =>
			{
				var review = await _rows.GetAsync<ChecklistReview>(departmentId, reviewId);
				if (review == null || review.DepartmentId != departmentId || !ChecklistReviewRules.IsOpen(review) || review.OverdueRaisedOn != null || review.DueOn == null || review.DueOn > now)
					return false;
				review.OverdueRaisedOn = now;
				var expected = review.Revision; review.Revision = expected + 1; review.UpdatedOn = now;
				// A reviewer who decided meanwhile wins: nothing is raised for a review that moved.
				if (!await _rows.UpdateAsync(review, expected)) return false;
				var reviewers = await ReviewerUsersAsync(access, review);
				await AppendActionAsync(new DepartmentTaskActor { DepartmentId = departmentId }, review, ChecklistReviewActionKinds.Overdue, step: 1,
					subjectUserId: reviewers.Count == 1 ? reviewers.First() : null);
				var snapshot = Copy(review);
				after.Add(() => NotifyAsync(departmentId, reviewers, NotifyOverdueKey, snapshot));
				after.Add(() => { Publish(access, Workflow(snapshot, ChecklistReviewWorkflowChanges.Overdue, ForReviewer(snapshot))); return Task.CompletedTask; });
				return true;
			});
	}
}
