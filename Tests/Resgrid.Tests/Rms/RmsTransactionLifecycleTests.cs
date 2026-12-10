using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Moq.Protected;
using NUnit.Framework;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Rms
{
	[TestFixture]
	public class RmsTransactionLifecycleTests
	{
		[Test]
		public async Task Sequential_journal_phases_use_fresh_connections_and_transactions()
		{
			var provider = new Mock<IConnectionProvider>();
			var connections = new List<Mock<DbConnection>>();
			var transactions = new List<Mock<DbTransaction>>();
			provider.Setup(p => p.Create()).Returns(() =>
			{
				var connection = new Mock<DbConnection>();
				var transaction = new Mock<DbTransaction>();
				connection.Protected().Setup<DbTransaction>("BeginDbTransaction", ItExpr.IsAny<IsolationLevel>()).Returns(transaction.Object);
				connections.Add(connection); transactions.Add(transaction);
				return connection.Object;
			});
			using var work = new UnitOfWork(provider.Object);
			for (var phase = 0; phase < 3; phase++)
			{
				var connection = await work.CreateOrGetConnectionAsync();
				work.CreateOrGetConnection().Should().BeSameAs(connection);
				work.CommitChanges();
				work.Transaction.Should().BeNull();
				work.Connection.Should().BeNull();
			}
			connections.Should().HaveCount(3);
			foreach (var transaction in transactions)
			{
				transaction.Verify(t => t.Commit(), Times.Once);
				transaction.Protected().Verify("Dispose", Times.Once(), new object[] { true });
			}
		}

		[TestCase(false)]
		[TestCase(true)]
		public async Task Invalidation_runs_after_successful_commit_only(bool asyncCommit)
		{
			var transaction = new Mock<DbTransaction>();
			var committed = false;
			transaction.Setup(t => t.Commit()).Callback(() => committed = true);
			transaction.Setup(t => t.CommitAsync(default)).Callback(() => committed = true).Returns(Task.CompletedTask);
			var connection = new Mock<DbConnection>();
			connection.Protected().Setup<DbTransaction>("BeginDbTransaction", ItExpr.IsAny<IsolationLevel>()).Returns(transaction.Object);
			var provider = new Mock<IConnectionProvider>();
			provider.Setup(p => p.Create()).Returns(connection.Object);
			using var work = new UnitOfWork(provider.Object);
			work.CreateOrGetConnection();
			var invalidatedAfterRollback = false;
			(await work.TryDeferUntilCommitAsync(() => invalidatedAfterRollback = true)).Should().BeTrue();
			work.DiscardChanges();

			work.CreateOrGetConnection();
			(await work.TryDeferUntilCommitAsync(() => throw new InvalidOperationException("Cache unavailable."))).Should().BeTrue();
			var invalidated = false;
			(await work.TryDeferUntilCommitAsync(() =>
			{
				committed.Should().BeTrue();
				work.Transaction.Should().BeNull();
				invalidated = true;
			})).Should().BeTrue();
			invalidated.Should().BeFalse();
			if (asyncCommit)
				await work.CommitChangesAsync();
			else
				work.CommitChanges();

			invalidated.Should().BeTrue();
			invalidatedAfterRollback.Should().BeFalse();
		}

		[Test]
		public async Task Failed_async_commit_preserves_the_original_error_when_rollback_also_fails()
		{
			var failure = new InvalidOperationException("Commit rejected.");
			var transaction = new Mock<DbTransaction>();
			transaction.Setup(t => t.CommitAsync(default)).ThrowsAsync(failure);
			transaction.Setup(t => t.RollbackAsync(default)).ThrowsAsync(new InvalidOperationException("Connection lost."));
			var connection = new Mock<DbConnection>();
			connection.Protected().Setup<DbTransaction>("BeginDbTransaction", ItExpr.IsAny<IsolationLevel>()).Returns(transaction.Object);
			var provider = new Mock<IConnectionProvider>();
			provider.Setup(p => p.Create()).Returns(connection.Object);
			using var work = new UnitOfWork(provider.Object);
			work.CreateOrGetConnection();
			var invalidated = false;
			await work.TryDeferUntilCommitAsync(() => invalidated = true);

			await work.Awaiting(x => x.CommitChangesAsync()).Should().ThrowAsync<InvalidOperationException>().Where(ex => ex == failure);

			transaction.Verify(t => t.RollbackAsync(default), Times.Once);
			work.Transaction.Should().BeNull();
			work.Connection.Should().BeNull();
			invalidated.Should().BeFalse();
		}

		[TestCase(false)]
		[TestCase(true)]
		public void Failed_commit_or_rollback_cannot_poison_the_next_transaction(bool commit)
		{
			var transaction = new Mock<DbTransaction>();
			if (commit) transaction.Setup(t => t.Commit()).Throws<InvalidOperationException>();
			else transaction.Setup(t => t.Rollback()).Throws<InvalidOperationException>();
			var connection = new Mock<DbConnection>();
			connection.Protected().Setup<DbTransaction>("BeginDbTransaction", ItExpr.IsAny<IsolationLevel>()).Returns(transaction.Object);
			var provider = new Mock<IConnectionProvider>();
			provider.Setup(p => p.Create()).Returns(connection.Object);
			using var work = new UnitOfWork(provider.Object);
			work.CreateOrGetConnection();
			Action finish = () => { if (commit) work.CommitChanges(); else work.DiscardChanges(); };
			finish.Should().Throw<InvalidOperationException>();
			work.Transaction.Should().BeNull();
			work.Connection.Should().BeNull();
			work.DiscardChanges(); // exception handling after a failed commit must not reuse its completed transaction
			work.CreateOrGetConnection();
			provider.Verify(p => p.Create(), Times.Exactly(2));
		}
	}
}
