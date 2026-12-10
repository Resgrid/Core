using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	public sealed class CallRenumberJobsRepository(IConnectionProvider connection, SqlConfiguration config, IUnitOfWork unit,
		IQueryFactory queries) : RmsRepositoryBase<DocumentNumberSequence>(connection, config, unit, queries), ICallRenumberJobsRepository
	{
		private string Jobs => Tbl("CallRenumberJobs");
		private string Reviews => Tbl("CallNumberReviews");
		private string Audit => Tbl("CallRenumberAudit");

		public async Task SaveReviewAsync(CallRenumberReview review, CancellationToken cancellationToken)
		{
			await ExecuteAsync($"DELETE FROM {Reviews} WHERE {Col("ExpiresOn")} < @Now",
				new { Now = DatabaseTimestamp(DateTime.UtcNow) }, cancellationToken);
			await ExecuteAsync($"INSERT INTO {Reviews} ({Cols("JobId", "DepartmentId", "UserId", "Fingerprint", "ReferenceUtc", "ReverseJobId", "IsReassignment", "ExpiresOn")}) " +
				"VALUES (@JobId, @DepartmentId, @UserId, @Fingerprint, @ReferenceUtc, @ReverseJobId, @IsReassignment, @ExpiresOn)",
				new { review.JobId, review.DepartmentId, review.UserId, review.Fingerprint, review.ReverseJobId, review.IsReassignment,
					ReferenceUtc = review.ReferenceUtc.HasValue ? DatabaseTimestamp(review.ReferenceUtc.Value) : (DateTime?)null,
					ExpiresOn = DatabaseTimestamp(review.ExpiresOn) }, cancellationToken);
		}

		public async Task<CallRenumberReview> GetReviewAsync(int departmentId, string userId, Guid jobId, CancellationToken cancellationToken)
		{
			var review = await QueryFirstOrDefaultAsync<CallRenumberReview>($"SELECT * FROM {Reviews} WHERE {Col("DepartmentId")} = @DepartmentId " +
				$"AND {Col("JobId")} = @JobId AND {Col("UserId")} = @UserId",
				new { DepartmentId = departmentId, JobId = jobId, UserId = userId }, cancellationToken);
			return review?.UserId == userId ? review : null;
		}

		public Task AppendAuditAsync(int departmentId, Guid jobId, string userId, string action, string reason, CancellationToken cancellationToken)
			=> ExecuteAsync($"INSERT INTO {Audit} ({Cols("DepartmentId", "JobId", "UserId", "Action", "Reason", "OccurredOn")}) " +
				"VALUES (@DepartmentId, @JobId, @UserId, @Action, @Reason, @OccurredOn)",
				new { DepartmentId = departmentId, JobId = jobId, UserId = userId, Action = action, Reason = reason,
					OccurredOn = DatabaseTimestamp(DateTime.UtcNow) }, cancellationToken);

		public async Task<IReadOnlyList<CallRenumberAuditEntry>> ReadAuditAsync(int departmentId, Guid jobId, CancellationToken cancellationToken)
			=> (await QueryAsync<CallRenumberAuditEntry>($"SELECT {Cols("OccurredOn", "UserId", "Action", "Reason")} FROM {Audit} " +
				$"WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("JobId")} = @JobId ORDER BY {Col("AuditId")} DESC",
				new { DepartmentId = departmentId, JobId = jobId }, cancellationToken)).ToList();

		public async Task<bool> EnqueueAsync(CallRenumberJob job, CancellationToken cancellationToken)
		{
			if (UnitOfWork.Transaction == null)
				throw new InvalidOperationException("Job admission requires a transaction.");
			if (IsPostgres)
				await ExecuteAsync("SELECT pg_advisory_xact_lock(470, @DepartmentId)", new { job.DepartmentId }, cancellationToken);
			const string fields = "@JobId, @DepartmentId, @UserId, @Reason, @Fingerprint, @ReferenceUtc, @ReferenceIsCurrent, @IsReassignment, @CreatedOn, @ApprovedOn, @ExpiresOn, @NextAttemptOn, @ReverseJobId, 0, 0, 0, 0, 0, 0";
			var columns = Cols("JobId", "DepartmentId", "UserId", "Reason", "Fingerprint", "ReferenceUtc", "ReferenceIsCurrent", "IsReassignment", "CreatedOn", "ApprovedOn", "ExpiresOn",
				"NextAttemptOn", "ReverseJobId", "Calls", "Changed", "LastProjectedCallId", "LastNotifiedCallId", "Failures", "State");
			var admissionLock = IsPostgres ? "" : " WITH (UPDLOCK, HOLDLOCK)";
			var sql = $"INSERT INTO {Jobs} ({columns}) SELECT {fields} WHERE NOT EXISTS " +
				$"(SELECT 1 FROM {Jobs}{admissionLock} WHERE {Col("JobId")} = @JobId OR ({Col("DepartmentId")} = @DepartmentId AND {Col("State")} IN (0, 1, @RefreshFailed)))";
			return await ExecuteAsync(sql, new
			{
				job.JobId, job.DepartmentId, job.UserId, job.Reason, job.Fingerprint, job.ReverseJobId, job.ReferenceIsCurrent, job.IsReassignment,
				RefreshFailed = CallRenumberJobState.RefreshFailed,
				ReferenceUtc = DatabaseTimestamp(job.ReferenceUtc), CreatedOn = DatabaseTimestamp(job.CreatedOn),
				ApprovedOn = job.ApprovedOn.HasValue ? DatabaseTimestamp(job.ApprovedOn.Value) : (DateTime?)null,
				ExpiresOn = DatabaseTimestamp(job.ExpiresOn), NextAttemptOn = DatabaseTimestamp(job.NextAttemptOn)
			}, cancellationToken) == 1;
		}

		public Task<CallRenumberJob> GetAsync(int departmentId, Guid jobId, CancellationToken cancellationToken)
			=> QueryFirstOrDefaultAsync<CallRenumberJob>($"SELECT * FROM {Jobs} WHERE {Col("JobId")} = @JobId AND {Col("DepartmentId")} = @DepartmentId",
				new { JobId = jobId, DepartmentId = departmentId }, cancellationToken);

		public async Task<IReadOnlyList<CallRenumberJob>> ListAsync(int departmentId, CancellationToken cancellationToken)
			=> (await QueryAsync<CallRenumberJob>($"{(IsPostgres ? "SELECT" : "SELECT TOP (50)")} * FROM {Jobs} " +
				$"WHERE {Col("DepartmentId")} = @DepartmentId ORDER BY {Col("CreatedOn")} DESC{(IsPostgres ? " LIMIT 50" : "")}",
				new { DepartmentId = departmentId }, cancellationToken)).ToList();

		public Task<CallRenumberJob> LockNextAsync(DateTime utcNow, CancellationToken cancellationToken)
		{
			if (UnitOfWork.Transaction == null)
				throw new InvalidOperationException("Renumbering jobs require a transaction.");

			var sql = IsPostgres
				? $"SELECT * FROM {Jobs} WHERE state IN (0, 1) AND nextattempton <= @Now ORDER BY nextattempton, createdon, jobid LIMIT 1 FOR UPDATE SKIP LOCKED"
				: $"SELECT TOP (1) * FROM {Jobs} WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK) WHERE [State] IN (0, 1) AND [NextAttemptOn] <= @Now ORDER BY [NextAttemptOn], [CreatedOn], [JobId]";
			return QueryFirstOrDefaultAsync<CallRenumberJob>(sql, new { Now = DatabaseTimestamp(utcNow) }, cancellationToken);
		}

		public async Task SaveProgressAsync(CallRenumberJob job, CancellationToken cancellationToken)
		{
			await ExecuteAsync($"UPDATE {Jobs} SET {Col("State")} = @State, {Col("FinishedOn")} = @FinishedOn, {Col("FromDate")} = @FromDate, " +
				$"{Col("Calls")} = @Calls, {Col("Changed")} = @Changed, {Col("LastProjectedCallId")} = @LastProjectedCallId, {Col("LastNotifiedCallId")} = @LastNotifiedCallId, {Col("Failures")} = 0, {Col("NextAttemptOn")} = @NextAttemptOn " +
				$"WHERE {Col("JobId")} = @JobId AND {Col("DepartmentId")} = @DepartmentId",
				new { job.DepartmentId, job.JobId, job.State, job.Calls, job.Changed, job.LastProjectedCallId, job.LastNotifiedCallId,
					FinishedOn = job.FinishedOn.HasValue ? DatabaseTimestamp(job.FinishedOn.Value) : (DateTime?)null,
					FromDate = job.FromDate.HasValue ? DatabaseTimestamp(job.FromDate.Value) : (DateTime?)null,
					NextAttemptOn = DatabaseTimestamp(job.NextAttemptOn) }, cancellationToken);
		}

		public async Task<bool> CancelAsync(int departmentId, Guid jobId, DateTime utcNow, CancellationToken cancellationToken)
			=> await ExecuteAsync($"UPDATE {Jobs} SET {Col("State")} = @Canceled, {Col("FinishedOn")} = @Now " +
				$"WHERE {Col("JobId")} = @JobId AND {Col("DepartmentId")} = @DepartmentId AND {Col("State")} = @Queued",
				new { JobId = jobId, DepartmentId = departmentId, Now = DatabaseTimestamp(utcNow),
					Canceled = CallRenumberJobState.Canceled, Queued = CallRenumberJobState.Queued }, cancellationToken) == 1;

		public async Task<bool> ResumeRefreshAsync(int departmentId, Guid jobId, DateTime utcNow, CancellationToken cancellationToken)
			=> await ExecuteAsync($"UPDATE {Jobs} SET {Col("State")} = @Refreshing, {Col("Failures")} = 0, " +
				$"{Col("NextAttemptOn")} = @Now, {Col("FinishedOn")} = NULL WHERE {Col("JobId")} = @JobId " +
				$"AND {Col("DepartmentId")} = @DepartmentId AND {Col("State")} = @RefreshFailed",
				new { JobId = jobId, DepartmentId = departmentId, Now = DatabaseTimestamp(utcNow),
					Refreshing = CallRenumberJobState.Refreshing, RefreshFailed = CallRenumberJobState.RefreshFailed }, cancellationToken) == 1;

		public async Task RecordFailureAsync(CallRenumberJob job, DateTime utcNow, CancellationToken cancellationToken)
		{
			var count = job.Failures + 1;
			var failed = count >= 5;
			var state = !failed ? job.State : job.State == CallRenumberJobState.Refreshing
				? CallRenumberJobState.RefreshFailed : CallRenumberJobState.Failed;
			var affected = await ExecuteAsync($"UPDATE {Jobs} SET {Col("Failures")} = @Count, {Col("NextAttemptOn")} = @RetryAt, " +
				$"{Col("State")} = @State, {Col("FinishedOn")} = @Finished WHERE {Col("JobId")} = @JobId AND {Col("DepartmentId")} = @DepartmentId " +
				$"AND {Col("State")} = @Previous AND {Col("Failures")} = @Expected AND {Col("LastProjectedCallId")} = @LastProjectedCallId AND COALESCE({Col("LastNotifiedCallId")}, {Col("LastProjectedCallId")}) = @LastNotifiedCallId",
				new { job.JobId, job.DepartmentId, Count = count, RetryAt = DatabaseTimestamp(utcNow.AddMinutes(Math.Min(30, count))),
					State = state, Finished = failed ? DatabaseTimestamp(utcNow) : (DateTime?)null,
					Previous = job.State, Expected = job.Failures, job.LastProjectedCallId, LastNotifiedCallId = job.LastNotifiedCallId ?? job.LastProjectedCallId }, cancellationToken);
			if (affected == 1)
				await AppendAuditAsync(job.DepartmentId, job.JobId, job.UserId, failed ? state.ToString() : "Retry", job.Reason, cancellationToken);
		}

		public async Task<List<CallNumberChange>> GetChangesAsync(int departmentId, Guid jobId, int afterCallId, int take, CancellationToken cancellationToken)
		{
			var page = Math.Clamp(take, 1, 100001);
			var sql = $"{(IsPostgres ? "SELECT" : "SELECT TOP (@Take)")} {Cols("CallId", "PreviousNumber", "Number")} FROM {Tbl("CallNumberHistory")} " +
				$"WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("OperationId")} = @JobId AND {Col("CallId")} > @AfterCallId " +
				$"ORDER BY {Col("CallId")}{(IsPostgres ? " LIMIT @Take" : "")}";
			return (await QueryAsync<CallNumberChange>(sql, new { DepartmentId = departmentId, JobId = jobId, AfterCallId = afterCallId, Take = page }, cancellationToken)).ToList();
		}
	}
}
