using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Sends one call's pages side by side, each channel in a lane of its own with its own number of places. A provider that
	/// stops answering fills only its own lane: every other channel keeps going, and each send gives its place back at the limit.
	/// </summary>
	public sealed class DispatchLanes
	{
		private static readonly TimeSpan[] DefaultRetryDelays = { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10) };

		private readonly string _broadcast;
		private readonly TimeSpan _sendLimit;
		private readonly TimeSpan[] _retryDelays;
		private readonly Dictionary<DispatchRenotifyChannels, SemaphoreSlim> _lanes = new Dictionary<DispatchRenotifyChannels, SemaphoreSlim>();

		public DispatchLanes(string broadcast, Func<DispatchRenotifyChannels, int> places, TimeSpan sendLimit, TimeSpan[] retryDelays = null)
		{
			_broadcast = broadcast;
			_sendLimit = sendLimit;
			_retryDelays = retryDelays ?? DefaultRetryDelays;

			foreach (var channel in DispatchRenotifyConfig.AllChannels)
				_lanes[channel] = new SemaphoreSlim(Math.Max(1, places(channel)));
		}

		/// <summary>
		/// Runs one send in its channel's lane and never throws. A failed send is tried again after a pause, during which it
		/// holds no place. One that passes the limit is tried once more: it may still go out late, and a second page is
		/// better than none.
		/// </summary>
		public async Task<DispatchSendResult> SendAsync(DispatchRenotifyChannels channel, string recipient, Func<Task<DispatchSendOutcome>> send)
		{
			var lane = _lanes[channel];
			var timeouts = 0;
			var eligible = false;

			for (var attempt = 0; ; attempt++)
			{
				string failure;
				Exception error = null;

				await lane.WaitAsync().ConfigureAwait(false);
				try
				{
					// Task.Run: a send that blocks before its first await must not hold up the ones queued after it.
					var running = Task.Run(send);
					try
					{
						var outcome = await running.WaitAsync(_sendLimit).ConfigureAwait(false);
						if (outcome != DispatchSendOutcome.Failed)
							return new DispatchSendResult(outcome, outcome != DispatchSendOutcome.NotEligible);

						eligible = true;
						failure = "was not accepted";
					}
					catch (TimeoutException) when (!running.IsCompleted)
					{
						// Left to finish on its own; its error, if any, is observed here.
						_ = running.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
						timeouts++;
						failure = $"passed the {_sendLimit.TotalSeconds:0} second limit";
					}
				}
				catch (Exception ex)
				{
					error = ex;
					failure = "failed";
				}
				finally
				{
					lane.Release();
				}

				if (attempt >= _retryDelays.Length || timeouts > 1)
				{
					var message = $"{_broadcast}: {channel} to {recipient} {failure} after {attempt + 1} attempts; giving up on it.";
					if (error != null)
						Logging.LogException(error, message);
					else
						Logging.LogError(message);

					return new DispatchSendResult(DispatchSendOutcome.Failed, eligible || timeouts > 0);
				}

				Logging.LogWarning($"{_broadcast}: {channel} to {recipient} {failure} ({error?.GetType().Name ?? "no error"}); trying again.");
				await Task.Delay(_retryDelays[attempt]).ConfigureAwait(false);
			}
		}
	}

	/// <param name="Outcome">How the last attempt ended.</param>
	/// <param name="Eligible">The recipient is one this call pages, as far as is known.</param>
	public readonly record struct DispatchSendResult(DispatchSendOutcome Outcome, bool Eligible);
}
