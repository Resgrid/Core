using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Framework;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Runs the parts of a broadcast one by one, so a fault in one group, unit or role neither keeps the next from being paged nor sends
	/// the whole message back to the queue, which would page everyone already reached again. A failed step is tried again at once and, if
	/// it still fails, once more after every other step had its turn.
	/// </summary>
	public class BroadcastSteps
	{
		private const int Attempts = 3;

		private readonly string _broadcast;
		private readonly TimeSpan _retryDelay;
		private readonly List<(string Name, Func<Task> Action)> _failed = new List<(string Name, Func<Task> Action)>();

		public BroadcastSteps(string broadcast, TimeSpan? retryDelay = null)
		{
			_broadcast = broadcast;
			_retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(500);
		}

		/// <summary>How many steps ran to their end.</summary>
		public int Completed { get; private set; }

		/// <summary>True while the steps that failed are getting their last turn.</summary>
		public bool IsLastPass { get; private set; }

		/// <summary>
		/// Runs one step and never throws. The step must be safe to run again after it threw: whatever it already sent has to be skipped.
		/// </summary>
		public async Task RunAsync(string name, Func<Task> action)
		{
			if (!await TryAsync(name, action))
				_failed.Add((name, action));
		}

		/// <summary>Gives the failed steps their last turn. Returns how many still failed; each is logged.</summary>
		public async Task<int> RetryFailedAsync()
		{
			if (_failed.Count == 0)
				return 0;

			IsLastPass = true;
			await Task.Delay(_retryDelay * 4);

			// A copy: a step may run steps of its own (a group pages its members), and those add to the list when they fail.
			var pending = _failed.ToArray();
			_failed.Clear();

			foreach (var step in pending)
				await RunAsync(step.Name, step.Action);

			var stillFailing = _failed.Count;
			_failed.Clear();
			return stillFailing;
		}

		private async Task<bool> TryAsync(string name, Func<Task> action)
		{
			for (var attempt = 1; ; attempt++)
			{
				try
				{
					await action();
					Completed++;
					return true;
				}
				catch (Exception ex)
				{
					if (attempt < Attempts)
					{
						await Task.Delay(_retryDelay * attempt);
						continue;
					}

					Logging.LogException(ex, $"{_broadcast}: {name} failed {Attempts} times{(IsLastPass ? "; giving up on it" : "; it gets another turn after the rest")}.");
					return false;
				}
			}
		}
	}
}
