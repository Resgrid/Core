using RabbitMQ.Client;
using Resgrid.Config;
using Resgrid.Framework;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Providers.Bus.Rabbit
{
	internal class RabbitConnection
	{
		private static IConnection _connection;
		private static ConnectionFactory _factory { get; set; }
		private static readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1, 1);

		/// <summary>UTC ticks until which a failed connect is not retried (0 = try now). See ServiceBusConfig.RabbitUnavailableBackoffSeconds.</summary>
		private static long _unavailableUntilTicks;

		/// <summary>AMQP port for every host. The client default (5672) in service; tests point it at a local listener.</summary>
		internal static int Port = AmqpTcpEndpoint.UseDefaultPort;

		/// <summary>
		/// Raised when the connection is reset so callers can clear cached declaration state.
		/// </summary>
		public static event Action ConnectionReset;

		/// <summary>
		/// Opens the shared connection when there is none and declares the queues on it. Returns true only when this call
		/// opened the connection and declared the queues. Never waits on the broker longer than the connect limit per
		/// configured host (ServiceBusConfig.RabbitConnectTimeoutSeconds): writes publish after their database commit,
		/// and a broker that is down must not hold their requests open.
		/// </summary>
		public static async Task<bool> VerifyAndCreateClients(string clientName)
		{
			var existing = Volatile.Read(ref _connection);
			if (existing != null && !existing.IsOpen && Interlocked.CompareExchange(ref _connection, null, existing) == existing)
			{
				// Only the caller that took the dead connection out disposes it, so a slower caller can never null out a
				// connection another caller has just opened.
				_factory = null;
				RaiseConnectionReset();
				await DisposeConnectionQuietlyAsync(existing);
			}

			if (Volatile.Read(ref _connection) != null)
				return false;

			// The broker was unreachable moments ago: report failure at once rather than each publisher trying again.
			if (IsInUnavailableBackoff())
				return false;

			// Another caller may be connecting. Wait for it at most the connect limit instead of queueing behind every
			// attempt in turn; the caller sees no connection and reports the message as not published.
			if (!await _semaphore.WaitAsync(RabbitTimeouts.Connect))
				return false;

			IConnection created;
			try
			{
				// Re-check inside the lock: concurrent callers (e.g. several publishers recovering
				// through ForceResetAsync at once) all pass the unsynchronized null check above and
				// queue on the semaphore. Without this re-check each waiter would create its own
				// IConnection in turn — orphaning the previous one undisposed and inflating the
				// broker's connection count. Only the first acquirer may create the connection, and a
				// waiter behind an attempt that just failed must not repeat it.
				if (_connection != null || IsInUnavailableBackoff())
					return false;

				created = await ConnectToFirstAvailableHostAsync(clientName);

				if (created == null)
				{
					MarkUnavailable();
					return false;
				}

				Volatile.Write(ref _connection, created);
				MarkAvailable();
			}
			finally
			{
				// Single release: the semaphore is acquired once above, so release it exactly once here.
				_semaphore.Release();
			}

			try
			{
				await RabbitTimeouts.RunAsync(async cancellationToken =>
				{
					await DeclareQueuesAsync(created, cancellationToken);
					return true;
				}, RabbitTimeouts.Connect, "queue declaration");

				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		/// <summary>
		/// Tries the configured hosts in order, each for at most the connect limit. RabbitMQ.Client ignores its own
		/// handshake timeout against a peer that accepts TCP but never speaks AMQP, so the limit is enforced here.
		/// </summary>
		private static async Task<IConnection> ConnectToFirstAvailableHostAsync(string clientName)
		{
			foreach (var hostName in new[] { ServiceBusConfig.RabbitHostname, ServiceBusConfig.RabbitHostname2, ServiceBusConfig.RabbitHostname3 })
			{
				if (String.IsNullOrWhiteSpace(hostName))
					continue;

				var factory = CreateFactory(hostName);

				try
				{
					var connection = await RabbitTimeouts.RunAsync(
						cancellationToken => factory.CreateConnectionAsync(clientName, cancellationToken),
						RabbitTimeouts.Connect,
						$"connection to {hostName}",
						DisposeConnectionQuietlyAsync);

					_factory = factory;
					return connection;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"RabbitMQ host {hostName} is unreachable; publishes report failure for {RabbitTimeouts.UnavailableBackoff.TotalSeconds:0} seconds unless another host answers.");
				}
			}

			return null;
		}

		private static ConnectionFactory CreateFactory(string hostName)
		{
			return new ConnectionFactory()
			{
				HostName = hostName,
				Port = Port,
				UserName = ServiceBusConfig.RabbitUsername,
				Password = ServiceBusConfig.RabbbitPassword,
				RequestedConnectionTimeout = RabbitTimeouts.Connect,
				HandshakeContinuationTimeout = RabbitTimeouts.Connect
			};
		}

		private static async Task DeclareQueuesAsync(IConnection connection, CancellationToken cancellationToken)
		{
			// await using to close the channel via DisposeAsync and release its channel number; a
			// synchronous Dispose() on a v7 IChannel skips the async close handshake and leaks channels.
			await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);

			await DeclareQueueAsync(channel, ServiceBusConfig.SystemQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.CallBroadcastQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.MessageBroadcastQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.EmailBroadcastQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.NotificaitonBroadcastQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.ShiftNotificationsQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.PaymentQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.AuditQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.UnitLoactionQueueName, false, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.PersonnelLoactionQueueName, false, cancellationToken);
			await DeclareQueueAsync(channel, Topics.EventingTopic, false, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.SecurityRefreshQueueName, false, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.WorkflowQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.ChatbotProcessingQueueName, true, cancellationToken);

			await DeclareExternalChatbotRetryQueuesAsync(channel, cancellationToken);

			await DeclareQueueAsync(channel, ServiceBusConfig.CommunicationTestQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.AiDispatchTriageQueueName, true, cancellationToken);
			await DeclareQueueAsync(channel, ServiceBusConfig.DepartmentImportQueueName, true, cancellationToken);

			await DeclareUnitLocationV2QueuesAsync(channel, cancellationToken);
		}

		private static Task DeclareQueueAsync(IChannel channel, string queueName, bool durable, CancellationToken cancellationToken)
		{
			return channel.QueueDeclareAsync(queue: SetQueueNameForEnv(queueName),
				durable: durable,
				exclusive: false,
				autoDelete: false,
				arguments: null,
				cancellationToken: cancellationToken);
		}

		internal static string ExternalChatbotRetryQueueName => SetQueueNameForEnv(ServiceBusConfig.ChatbotProcessingQueueName + ".native.retry");
		internal static string ExternalChatbotDeadQueueName => SetQueueNameForEnv(ServiceBusConfig.ChatbotProcessingQueueName + ".native.dead");

		internal static async Task DeclareExternalChatbotRetryQueuesAsync(IChannel channel, CancellationToken cancellationToken = default)
		{
			// Sibling queues preserve the deployed primary queue's immutable declaration arguments.
			await channel.QueueDeclareAsync(ExternalChatbotDeadQueueName, durable: true, exclusive: false,
				autoDelete: false, arguments: null, cancellationToken: cancellationToken);
			await channel.QueueDeclareAsync(ExternalChatbotRetryQueueName, durable: true, exclusive: false,
				autoDelete: false, arguments: new System.Collections.Generic.Dictionary<string, object>
				{
					["x-message-ttl"] = 60000,
					["x-dead-letter-exchange"] = string.Empty,
					["x-dead-letter-routing-key"] = SetQueueNameForEnv(ServiceBusConfig.ChatbotProcessingQueueName)
				}, cancellationToken: cancellationToken);
		}

		private static async Task DeclareUnitLocationV2QueuesAsync(IChannel channel, CancellationToken cancellationToken)
		{
			try
			{
				var unitLocationQueueV2Name = SetQueueNameForEnv(ServiceBusConfig.UnitLocationQueueV2Name);
				var unitLocationRetryQueueV2Name = SetQueueNameForEnv(ServiceBusConfig.UnitLocationRetryQueueV2Name);
				var unitLocationDeadQueueV2Name = SetQueueNameForEnv(ServiceBusConfig.UnitLocationDeadQueueV2Name);
				var queueExchange = ServiceBusConfig.RabbbitExchange ?? string.Empty;
				var queueTtlMilliseconds = (long)Math.Max(1, UnitTrackingConfig.QueueMessageTtlSeconds) * 1000L;
				var retryTtlMilliseconds = (long)Math.Max(1, UnitTrackingConfig.UnitLocationRetryDelaySeconds) * 1000L;

				await channel.QueueDeclareAsync(
					queue: unitLocationDeadQueueV2Name,
					durable: true,
					exclusive: false,
					autoDelete: false,
					arguments: null,
					cancellationToken: cancellationToken);

				await channel.QueueDeclareAsync(
					queue: unitLocationRetryQueueV2Name,
					durable: true,
					exclusive: false,
					autoDelete: false,
					arguments: new System.Collections.Generic.Dictionary<string, object>
					{
						["x-message-ttl"] = retryTtlMilliseconds,
						["x-dead-letter-exchange"] = queueExchange,
						["x-dead-letter-routing-key"] = unitLocationQueueV2Name
					},
					cancellationToken: cancellationToken);

				await channel.QueueDeclareAsync(
					queue: unitLocationQueueV2Name,
					durable: true,
					exclusive: false,
					autoDelete: false,
					arguments: new System.Collections.Generic.Dictionary<string, object>
					{
						["x-message-ttl"] = queueTtlMilliseconds,
						["x-dead-letter-exchange"] = queueExchange,
						["x-dead-letter-routing-key"] = unitLocationDeadQueueV2Name
					},
					cancellationToken: cancellationToken);

				if (!string.IsNullOrWhiteSpace(queueExchange))
				{
					await channel.QueueBindAsync(unitLocationQueueV2Name, queueExchange, unitLocationQueueV2Name, cancellationToken: cancellationToken);
					await channel.QueueBindAsync(unitLocationRetryQueueV2Name, queueExchange, unitLocationRetryQueueV2Name, cancellationToken: cancellationToken);
					await channel.QueueBindAsync(unitLocationDeadQueueV2Name, queueExchange, unitLocationDeadQueueV2Name, cancellationToken: cancellationToken);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}
		}

		/// <summary>
		/// Disposes the shared connection and clears cached state so the next CreateConnection call
		/// builds a fresh one. Needed when the connection is open but unusable — e.g. its channel
		/// numbers are exhausted (ChannelAllocationException) — which the IsOpen guards can never
		/// detect. Raises ConnectionReset so cached declaration state is cleared.
		/// </summary>
		public static async Task ForceResetAsync()
		{
			// An atomic swap rather than the connect lock: a reset must not queue behind a connect attempt in progress.
			var connection = Interlocked.Exchange(ref _connection, null);
			_factory = null;

			RaiseConnectionReset();

			await DisposeConnectionQuietlyAsync(connection);
		}

		public static async Task<IConnection> CreateConnection(string clientName)
		{
			var connection = Volatile.Read(ref _connection);
			if (connection != null && connection.IsOpen)
				return connection;

			// Replaces a closed connection, or opens the first one, within the connect limit. During the unavailable
			// backoff it returns at once and callers get null.
			await VerifyAndCreateClients(clientName);

			connection = Volatile.Read(ref _connection);
			return connection != null && connection.IsOpen ? connection : null;
		}

		/// <summary>True while a failed connect is not retried (ServiceBusConfig.RabbitUnavailableBackoffSeconds).</summary>
		internal static bool IsInUnavailableBackoff()
		{
			return DateTime.UtcNow.Ticks < Interlocked.Read(ref _unavailableUntilTicks);
		}

		private static void MarkUnavailable()
		{
			var backoff = RabbitTimeouts.UnavailableBackoff;
			Interlocked.Exchange(ref _unavailableUntilTicks, backoff > TimeSpan.Zero ? DateTime.UtcNow.Add(backoff).Ticks : 0);
		}

		/// <summary>Ends the unavailable backoff so the next publisher tries to connect.</summary>
		internal static void MarkAvailable()
		{
			Interlocked.Exchange(ref _unavailableUntilTicks, 0);
		}

		private static async Task DisposeConnectionQuietlyAsync(IConnection connection)
		{
			if (connection == null)
				return;

			try
			{
				await RabbitTimeouts.RunAsync(async _ =>
				{
					await connection.DisposeAsync();
					return true;
				}, RabbitTimeouts.Connect, "connection close");
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}
		}

		private static void RaiseConnectionReset()
		{
			var handler = ConnectionReset;
			if (handler == null)
				return;

			foreach (var subscriber in handler.GetInvocationList())
			{
				try
				{
					((Action)subscriber).Invoke();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}
		}

		public static string SetQueueNameForEnv(string cacheKey)
		{
			if (Config.SystemBehaviorConfig.Environment == SystemEnvironment.Dev)
				return $"DEV{cacheKey}";
			else if (Config.SystemBehaviorConfig.Environment == SystemEnvironment.QA)
				return $"QA{cacheKey}";
			else if (Config.SystemBehaviorConfig.Environment == SystemEnvironment.Staging)
				return $"ST{cacheKey}";

			return cacheKey;
		}
	}
}
