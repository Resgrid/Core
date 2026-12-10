using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;


namespace Resgrid.Repositories.DataRepository.Transactions
{
	public class UnitOfWork : IUnitOfWork
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SemaphoreSlim _semaphore;
		private Action _afterCommit;
		public UnitOfWork(IConnectionProvider connProvider)
		{
			_connectionProvider = connProvider;
			_semaphore = new SemaphoreSlim(1);
		}

		public DbTransaction Transaction { get; private set; }

		public DbConnection Connection { get; private set; }

		public void CommitChanges() => Complete(true);

		public async Task CommitChangesAsync(CancellationToken cancellationToken = default)
		{
			Action afterCommit;
			await _semaphore.WaitAsync(cancellationToken);
			try
			{
				try
				{
					if (Transaction != null)
						await Transaction.CommitAsync(cancellationToken);
					afterCommit = _afterCommit;
				}
				finally { Reset(); }
			}
			finally { _semaphore.Release(); }
			afterCommit?.Invoke();
		}

		public bool TryDeferUntilCommit(Action action)
		{
			ArgumentNullException.ThrowIfNull(action);
			_semaphore.Wait();
			try
			{
				if (Transaction == null)
					return false;
				_afterCommit += action;
				return true;
			}
			finally { _semaphore.Release(); }
		}

		public DbConnection CreateOrGetConnection()
		{
			_semaphore.Wait();

			try
			{
				if (Connection == null)
				{
					Connection = _connectionProvider.Create();
					Connection.Open();
					Transaction = Connection.BeginTransaction();
				}
				return Connection;
			}
			catch { Reset(); throw; }
			finally { _semaphore.Release(); }
		}

		public async Task<DbConnection> CreateOrGetConnectionAsync(CancellationToken cancellationToken = default(CancellationToken))
		{
			await _semaphore.WaitAsync(cancellationToken);

			try
			{
				if (Connection == null)
				{
					Connection = _connectionProvider.Create();
					await Connection.OpenAsync(cancellationToken);

					Transaction = Connection.BeginTransaction();
				}

				return Connection;
			}
			catch { Reset(); throw; }
			finally
			{
				_semaphore.Release();
			}
		}

		public void DiscardChanges() => Complete(false);

		private void Complete(bool commit)
		{
			Action afterCommit = null;
			_semaphore.Wait();
			try
			{
				try
				{
					if (commit)
					{
						Transaction?.Commit();
						afterCommit = _afterCommit;
					}
					else
						Transaction?.Rollback();
				}
				finally { Reset(); }
			}
			finally { _semaphore.Release(); }
			afterCommit?.Invoke();
		}

		private void Reset()
		{
			var transaction = Transaction;
			var connection = Connection;
			Transaction = null;
			Connection = null;
			_afterCommit = null;
			try { transaction?.Dispose(); }
			finally { connection?.Dispose(); }
		}

		public void Dispose()
		{
			_semaphore.Wait();
			try { Reset(); }
			finally { _semaphore.Release(); }
		}
	}
}
