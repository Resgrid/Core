using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Autofac;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Lifetime scopes for sends that run side by side: services and their unit of work are not safe to share between two at
	/// once. A scope is reused by the next send, so what it has cached is read once per scope and not once per recipient.
	/// </summary>
	public sealed class DispatchScopePool : IDisposable
	{
		private readonly Func<ILifetimeScope> _create;
		private readonly ConcurrentBag<ILifetimeScope> _idle = new ConcurrentBag<ILifetimeScope>();
		private volatile bool _disposed;

		public DispatchScopePool(Func<ILifetimeScope> create)
		{
			_create = create;
		}

		/// <summary>
		/// Runs <paramref name="work"/> with a scope nobody else is using. The scope is kept only when the work succeeded; it is
		/// never disposed under work still running, even when the caller has stopped waiting for it.
		/// </summary>
		public async Task<T> UseAsync<T>(Func<ILifetimeScope, Task<T>> work)
		{
			if (!_idle.TryTake(out var scope))
				scope = _create();

			var reusable = false;
			try
			{
				var result = await work(scope).ConfigureAwait(false);
				reusable = true;
				return result;
			}
			finally
			{
				if (reusable && !_disposed)
				{
					_idle.Add(scope);
					// Disposed between the check and the add: nobody else will come for it.
					if (_disposed)
						Clear();
				}
				else
					scope.Dispose();
			}
		}

		public void Dispose()
		{
			_disposed = true;
			Clear();
		}

		private void Clear()
		{
			while (_idle.TryTake(out var scope))
				scope.Dispose();
		}
	}
}
