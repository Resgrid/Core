using Resgrid.Config;
using Resgrid.Framework;
using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Providers.Bus.Rabbit
{
	/// <summary>
	/// Time limits for broker calls a request can await. RabbitMQ.Client 7 does not bound the AMQP handshake by itself:
	/// against a peer that accepts the TCP connection but never answers (a relay or load balancer whose broker is down)
	/// CreateConnectionAsync stays pending indefinitely whatever HandshakeContinuationTimeout says, and a cancelled token
	/// is only honoured about five seconds late. <see cref="RunAsync{T}"/> returns at the limit however slow the client
	/// is to stop, cancels the work, and cleans up a result that arrives after the caller gave up.
	/// </summary>
	internal static class RabbitTimeouts
	{
		internal static TimeSpan Connect => Seconds(ServiceBusConfig.RabbitConnectTimeoutSeconds);

		internal static TimeSpan Publish => Seconds(ServiceBusConfig.RabbitPublishTimeoutSeconds);

		/// <summary>Confirmed publishes keep the existing confirm wait when it is the longer of the two.</summary>
		internal static TimeSpan ConfirmedPublish
		{
			get
			{
				var confirmWait = Seconds(UnitTrackingConfig.QueuePublishTimeoutSeconds);
				return confirmWait > Publish ? confirmWait : Publish;
			}
		}

		internal static TimeSpan UnavailableBackoff => TimeSpan.FromSeconds(Math.Max(0, ServiceBusConfig.RabbitUnavailableBackoffSeconds));

		internal static TimeSpan PublishFor(bool requirePublisherConfirmation) =>
			requirePublisherConfirmation ? ConfirmedPublish : Publish;

		private static TimeSpan Seconds(int seconds) => TimeSpan.FromSeconds(Math.Max(1, seconds));

		/// <summary>
		/// Runs <paramref name="operation"/> with a token that cancels at <paramref name="timeout"/> and returns no later
		/// than that. When the limit passes first a <see cref="TimeoutException"/> is thrown and the still-running
		/// operation is cancelled and observed in the background; a result it produces after that goes to
		/// <paramref name="abandonedResult"/> (for example to dispose a connection nobody will use).
		/// </summary>
		internal static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, TimeSpan timeout, string description,
			Func<T, Task> abandonedResult = null, CancellationToken cancellationToken = default)
		{
			if (operation == null)
				throw new ArgumentNullException(nameof(operation));

			var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			limit.CancelAfter(timeout);

			Task<T> task;
			try
			{
				task = operation(limit.Token);
			}
			catch
			{
				limit.Dispose();
				throw;
			}

			try
			{
				var result = await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
				limit.Dispose();
				return result;
			}
			catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException)
			{
				if (task.IsCompletedSuccessfully)
				{
					// Finished just as the limit fired.
					limit.Dispose();
					return task.Result;
				}

				if (task.IsFaulted)
				{
					// The operation's own failure, not the limit: surface it unchanged.
					limit.Dispose();
					ExceptionDispatchInfo.Capture(task.Exception.InnerException ?? task.Exception).Throw();
				}

				if (!task.IsCompleted)
				{
					limit.Cancel();
					_ = ObserveAbandonedAsync(task, limit, abandonedResult, description);
				}
				else
				{
					limit.Dispose();
				}

				if (cancellationToken.IsCancellationRequested)
					throw;

				throw new TimeoutException(
					$"RabbitMQ {description} did not finish within {timeout.TotalSeconds:0.#} seconds.", ex);
			}
		}

		private static async Task ObserveAbandonedAsync<T>(Task<T> task, CancellationTokenSource limit, Func<T, Task> abandonedResult,
			string description)
		{
			try
			{
				var late = await task.ConfigureAwait(false);

				if (abandonedResult != null)
					await abandonedResult(late).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// Expected: the limit cancelled it.
			}
			catch (Exception ex)
			{
				// The caller already logged the timeout; this is the same failure arriving late.
				Logging.LogDebug($"RabbitMQ {description} failed after its time limit: {ex.GetType().Name}: {ex.Message}");
			}
			finally
			{
				limit.Dispose();
			}
		}
	}

	/// <summary>
	/// Marks the point where the broker has taken a message, so a publish whose channel close runs past the limit still
	/// reports success. Reporting failure there would make an outbox send the message a second time.
	/// </summary>
	internal sealed class RabbitPublishAttempt
	{
		private int _published;

		internal bool Published => Volatile.Read(ref _published) == 1;

		internal void MarkPublished() => Volatile.Write(ref _published, 1);
	}
}
