using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public sealed class CallRenumberJobService(ICallRenumberJobsRepository jobs, ICallNumberingService numbering,
		IUnitOfWork unit, IAuthorizationService authorization, ICallsRepository calls, ICacheProvider cache,
		ISearchProjectionService search, IDepartmentsService departments = null, IEventAggregator events = null) : ICallRenumberJobService
	{
		public async Task<bool> CanManageAsync(string userId, int departmentId)
		{
			if (departments == null || string.IsNullOrWhiteSpace(userId)
				|| !await authorization.CanUserModifyDepartmentAsync(userId, departmentId))
				return false;
			var department = await departments.GetDepartmentByIdAsync(departmentId, bypassCache: true);
			if (department == null)
				return false;
			var member = department.Members?.FirstOrDefault(m => m.UserId == userId);
			return member?.IsDeleted != true && member?.IsDisabled != true
				&& (member?.IsAdmin == true || department.ManagingUserId == userId);
		}

		public async Task<Guid> SaveReviewAsync(int departmentId, string userId, CallNumberRenumberPreview preview,
			DateTime? referenceUtc, Guid? reverseJobId, CancellationToken cancellationToken)
		{
			if (preview.Fingerprint?.Length != 64 || !await CanManageAsync(userId, departmentId))
				return Guid.Empty;

			var review = new CallRenumberReview
			{
				JobId = Guid.NewGuid(), DepartmentId = departmentId, UserId = userId, Fingerprint = preview.Fingerprint,
				ReferenceUtc = referenceUtc, ReverseJobId = reverseJobId, IsReassignment = preview.IsReassignment,
				ExpiresOn = DateTime.UtcNow.AddMinutes(15)
			};
			await InTransactionAsync(async () =>
			{
				await jobs.SaveReviewAsync(review, cancellationToken);
				await jobs.AppendAuditAsync(departmentId, review.JobId, userId, "Reviewed", null, cancellationToken);
				return true;
			}, cancellationToken);
			return review.JobId;
		}

		public async Task<CallRenumberJob> ApproveAsync(int departmentId, string userId, Guid jobId, string reason,
			bool approveReassignment, CancellationToken cancellationToken)
		{
			if (jobId == Guid.Empty || string.IsNullOrWhiteSpace(reason) || reason.Length > 400)
				return null;

			var review = await jobs.GetReviewAsync(departmentId, userId, jobId, cancellationToken);
			var authorized = await CanManageAsync(userId, departmentId);
			if (!authorized || (review?.IsReassignment == true && !approveReassignment))
			{
				if (review != null)
					await jobs.AppendAuditAsync(departmentId, jobId, userId, "ApprovalDenied", reason.Trim(), cancellationToken);
				return null;
			}

			var existing = await jobs.GetAsync(departmentId, jobId, cancellationToken);
			if (existing?.UserId == userId)
				return existing;
			if (review == null)
				return null;

			var now = DateTime.UtcNow;
			var job = new CallRenumberJob
			{
				JobId = jobId, DepartmentId = departmentId, UserId = userId, Reason = reason.Trim(), Fingerprint = review.Fingerprint,
				ReferenceUtc = review.ReferenceUtc ?? now, ReferenceIsCurrent = !review.ReferenceUtc.HasValue,
				ReverseJobId = review.ReverseJobId, IsReassignment = review.IsReassignment,
				CreatedOn = now, ApprovedOn = now, ExpiresOn = review.ExpiresOn, NextAttemptOn = now
			};
			if (!CanRun(job) || job.ExpiresOn <= now)
			{
				await jobs.AppendAuditAsync(departmentId, jobId, userId, "ApprovalUnavailable", job.Reason, cancellationToken);
				return null;
			}

			return await InTransactionAsync(async () =>
			{
				if (await jobs.EnqueueAsync(job, cancellationToken))
				{
					await jobs.AppendAuditAsync(departmentId, jobId, userId, "Approved", job.Reason, cancellationToken);
					return job;
				}

				var submitted = await jobs.GetAsync(departmentId, jobId, cancellationToken);
				return submitted?.UserId == userId ? submitted : null;
			}, cancellationToken);
		}

		public async Task CancelAsync(int departmentId, string userId, Guid jobId, CancellationToken cancellationToken)
		{
			if (!await CanManageAsync(userId, departmentId))
				return;

			await InTransactionAsync(async () =>
			{
				var canceled = await jobs.CancelAsync(departmentId, jobId, DateTime.UtcNow, cancellationToken);
				if (canceled)
					await jobs.AppendAuditAsync(departmentId, jobId, userId, "Canceled", null, cancellationToken);
				return canceled;
			}, cancellationToken);
		}

		public async Task ResumeRefreshAsync(int departmentId, string userId, Guid jobId, CancellationToken cancellationToken)
		{
			if (!await CanManageAsync(userId, departmentId))
				return;

			await InTransactionAsync(async () =>
			{
				var resumed = await jobs.ResumeRefreshAsync(departmentId, jobId, DateTime.UtcNow, cancellationToken);
				if (resumed)
					await jobs.AppendAuditAsync(departmentId, jobId, userId, "RefreshResumed", null, cancellationToken);
				return resumed;
			}, cancellationToken);
		}

		private async Task<T> InTransactionAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
		{
			await unit.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				var result = await operation();
				unit.CommitChanges();
				return result;
			}
			finally
			{
				if (unit.Transaction != null)
					unit.DiscardChanges();
			}
		}

		public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
		{
			var now = DateTime.UtcNow;
			CallRenumberJob job = null;
			await unit.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				job = await jobs.LockNextAsync(now, cancellationToken);
				if (job == null)
					return false;

				var progress = job.State == CallRenumberJobState.Queued
					? await ExecuteAsync(job, now, cancellationToken)
					: await RefreshAsync(job, cancellationToken);

				await jobs.SaveProgressAsync(progress, cancellationToken);
				if (progress.State != job.State)
				{
					var action = progress.State == CallRenumberJobState.Refreshing ? "Committed" : progress.State.ToString();
					await jobs.AppendAuditAsync(job.DepartmentId, job.JobId, job.UserId, action, job.Reason, cancellationToken);
				}
				unit.CommitChanges();
				return true;
			}
			catch (Exception ex) when (!cancellationToken.IsCancellationRequested && job != null)
			{
				unit.DiscardChanges();
				using var departmentContext = Serilog.Context.LogContext.PushProperty("DepartmentId", job.DepartmentId);
				using var jobContext = Serilog.Context.LogContext.PushProperty("JobId", job.JobId);
				using var operationContext = Serilog.Context.LogContext.PushProperty("Operation",
					job.State == CallRenumberJobState.Queued ? "ApplyCallRenumbering" : "RefreshCallNumbering");
				Logging.LogError(ex, "Call renumbering job failed.");
				await InTransactionAsync(async () =>
				{
					await jobs.RecordFailureAsync(job, DateTime.UtcNow, cancellationToken);
					return true;
				}, cancellationToken);
				return true;
			}
			finally
			{
				if (unit.Transaction != null)
					unit.DiscardChanges();
			}
		}

		private async Task<CallRenumberJob> ExecuteAsync(CallRenumberJob job, DateTime now, CancellationToken cancellationToken)
		{
			var progress = Copy(job);
			if (!CanRun(job))
				progress.State = CallRenumberJobState.Canceled;
			else if (job.ExpiresOn <= now || (job.IsReassignment && !job.ApprovedOn.HasValue))
				progress.State = CallRenumberJobState.Stale;
			else if (!await CanManageAsync(job.UserId, job.DepartmentId))
				progress.State = CallRenumberJobState.Denied;
			else
			{
				var result = await numbering.ApplyQueuedRenumberAsync(job, cancellationToken);
				progress.State = !result.Renumbered ? CallRenumberJobState.Stale :
					result.Changed == 0 ? CallRenumberJobState.Completed : CallRenumberJobState.Refreshing;
				progress.Calls = result.Calls;
				progress.Changed = result.Changed;
				progress.FromDate = result.From;
			}
			progress.FinishedOn = progress.State == CallRenumberJobState.Refreshing ? null : DateTime.UtcNow;
			return progress;
		}

		private static bool CanRun(CallRenumberJob job) => WorkerConfig.CallRenumberingEnabled
			&& (!job.IsReassignment || WorkerConfig.CallNumberReassignmentEnabled);

		private async Task<CallRenumberJob> RefreshAsync(CallRenumberJob job, CancellationToken cancellationToken)
		{
			const int batchSize = 50;
			var progress = Copy(job);
			var lastNotifiedCallId = job.LastNotifiedCallId ?? job.LastProjectedCallId;
			progress.LastNotifiedCallId = lastNotifiedCallId;
			if (lastNotifiedCallId < job.LastProjectedCallId)
			{
				// Committed history supplies the durable notification records. A delivery has its own progress
				// transaction so a failure for a later call cannot roll back this acknowledgement.
				var pending = await jobs.GetChangesAsync(job.DepartmentId, job.JobId, lastNotifiedCallId, 1, cancellationToken);
				var change = pending.Single();
				var call = await calls.GetByIdAsync(change.CallId);
				if (events != null && call?.DepartmentId == job.DepartmentId)
					await events.SendMessageAsync(new CallNumberChangedEvent(job.DepartmentId, call.CallId, job.JobId));
				progress.LastNotifiedCallId = change.CallId;
				return progress;
			}

			var page = await jobs.GetChangesAsync(job.DepartmentId, job.JobId, job.LastProjectedCallId, batchSize, cancellationToken);
			foreach (var change in page)
			{
				if (SystemBehaviorConfig.CacheEnabled &&
					!await cache.SetStringAsync(CallsService.GetCallNumberVersionKey(change.CallId), job.JobId.ToString("N"), TimeSpan.FromDays(7)))
					throw new InvalidOperationException("Call number cache invalidation failed.");
				var call = await calls.GetByIdAsync(change.CallId);
				if (call?.DepartmentId == job.DepartmentId)
					await search.ProjectCallForMaintenanceAsync(call, cancellationToken);
				progress.LastProjectedCallId = change.CallId;
			}
			if (events == null)
				progress.LastNotifiedCallId = progress.LastProjectedCallId;
			if (page.Count < batchSize && progress.LastNotifiedCallId == progress.LastProjectedCallId)
			{
				progress.State = CallRenumberJobState.Completed;
				progress.FinishedOn = DateTime.UtcNow;
			}
			return progress;
		}

		private static CallRenumberJob Copy(CallRenumberJob job) => new()
		{
			JobId = job.JobId, DepartmentId = job.DepartmentId, State = job.State, FromDate = job.FromDate,
			Calls = job.Calls, Changed = job.Changed, NextAttemptOn = DateTime.UtcNow, LastProjectedCallId = job.LastProjectedCallId,
			LastNotifiedCallId = job.LastNotifiedCallId
		};
	}
}
