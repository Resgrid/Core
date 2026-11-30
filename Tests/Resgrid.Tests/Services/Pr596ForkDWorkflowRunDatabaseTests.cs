using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review round 2 (fork D), IN4735337008, against a real database (SQL Server and PostgreSQL, through the checklist fixture's
	/// isolated database; ignored without its connection): an unqueued run is closed only while it is still Pending, and the queued message of
	/// a run closed that way can still claim it, exactly once. A run failed for any other reason stays unclaimable.
	/// </summary>
	public partial class ChecklistDatabaseTests
	{
		[Test]
		public async Task Pr596ForkD_an_unqueued_run_is_closed_only_while_pending_and_its_message_can_still_claim_it_once()
		{
			await using var db = Connect(_connection);
			// The fixture's WorkflowRuns table is minimal; the close also writes CompletedOn.
			await db.ExecuteAsync(_type == DatabaseTypes.Postgres
				? "ALTER TABLE workflowruns ADD COLUMN IF NOT EXISTS completedon timestamp NULL"
				: "IF COL_LENGTH('WorkflowRuns', 'CompletedOn') IS NULL ALTER TABLE [WorkflowRuns] ADD [CompletedOn] datetime2 NULL");
			var id = Guid.NewGuid().ToString(); var workflow = Guid.NewGuid().ToString(); var other = Guid.NewGuid().ToString();
			var insert = $"INSERT INTO {Q("WorkflowRuns")} ({Q("WorkflowRunId")},{Q("WorkflowId")},{Q("DepartmentId")},{Q("TriggerEventType")},{Q("Status")},{Q("AttemptNumber")},{Q("InputPayload")},{Q("ErrorMessage")}) VALUES(@id,@workflow,77,67,@state,1,'{{}}',@error)";
			await db.ExecuteAsync(insert, new { id, workflow, state = (int)WorkflowRunStatus.Pending, error = (string)null });
			await db.ExecuteAsync(insert, new { id = other, workflow, state = (int)WorkflowRunStatus.Failed, error = "Maximum retry attempts exceeded." });
			var connections = Connections(); using var first = new UnitOfWork(connections); using var second = new UnitOfWork(connections);
			WorkflowRunRepository Repository(IUnitOfWork uow) => new WorkflowRunRepository(connections, Configuration(), uow, new Mock<IQueryFactory>().Object);
			async Task<(int Status, string Error, DateTime? CompletedOn)> Row(string runId) =>
				await db.QuerySingleAsync<(int, string, DateTime?)>($"SELECT {Q("Status")}, {Q("ErrorMessage")}, {Q("CompletedOn")} FROM {Q("WorkflowRuns")} WHERE {Q("WorkflowRunId")}=@runId", new { runId });

			(await Repository(first).TryFailUnqueuedRunAsync(id, 88, DateTime.UtcNow)).Should().BeFalse("another department's run is never touched");
			(await Repository(first).TryFailUnqueuedRunAsync(id, 77, DateTime.UtcNow)).Should().BeTrue();
			var closed = await Row(id);
			closed.Status.Should().Be((int)WorkflowRunStatus.Failed);
			closed.Error.Should().Be(WorkflowRunErrors.Unqueued);
			closed.CompletedOn.Should().NotBeNull();
			(await Repository(first).TryFailUnqueuedRunAsync(id, 77, DateTime.UtcNow)).Should().BeFalse("only a Pending run is closed");

			// The message did reach the queue: two deliveries race, exactly one claims the run.
			var claims = await Task.WhenAll(Repository(first).TryStartChecklistRunAsync(id, workflow, 77, 1, "{}"), Repository(second).TryStartChecklistRunAsync(id, workflow, 77, 1, "{}"));
			claims.Count(c => c).Should().Be(1);
			(await Row(id)).Status.Should().Be((int)WorkflowRunStatus.Running);
			(await Repository(first).TryFailUnqueuedRunAsync(id, 77, DateTime.UtcNow)).Should().BeFalse("a claimed run keeps the worker's progress");

			(await Repository(first).TryStartChecklistRunAsync(other, workflow, 77, 1, "{}")).Should().BeFalse("a run that failed for another reason is final");
			(await Row(other)).Status.Should().Be((int)WorkflowRunStatus.Failed);
		}
	}
}
