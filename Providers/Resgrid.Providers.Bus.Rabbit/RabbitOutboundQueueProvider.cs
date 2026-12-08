using System.Text;
using Resgrid.Config;
using Resgrid.Model.Queue;
using Resgrid.Framework;
using System;
using RabbitMQ.Client;
using Resgrid.Model;
using Resgrid.Model.Providers;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model.Events;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Providers.Bus.Rabbit
{
	public class RabbitOutboundQueueProvider : IRabbitOutboundQueueProvider
	{
		private readonly string _clientName = "Resgrid-Outbound";

		public async Task<bool> EnqueueCall(CallQueueItem callQueue)
		{
			string serializedObject = ObjectSerialization.Serialize(callQueue);

			// Last line of defense before the broker kills the channel on an oversized frame.
			// Profiles are the only unbounded piece of the payload and CallBroadcast refetches
			// them from the database when they're absent, so shedding them costs a query and
			// saves the dispatch. Losing the dispatch is not an acceptable alternative.
			if (serializedObject.Length > ServiceBusConfig.MaxMessageSizeInBytes && callQueue?.Profiles != null)
			{
				Logging.LogWarning(
					$"Call broadcast for call {callQueue.Call?.CallId} serialized to {serializedObject.Length} bytes, over the {ServiceBusConfig.MaxMessageSizeInBytes} byte limit. Dropping {callQueue.Profiles.Count} profiles; the broadcast worker will reload them.");

				callQueue.Profiles = null;
				serializedObject = ObjectSerialization.Serialize(callQueue);
			}

			// Shedding profiles is the only lever, so re-measure rather than assume it was enough.
			// An oversized publish doesn't fail on its own -- the broker answers PRECONDITION_FAILED
			// and closes the channel, taking the connection's other in-flight work down with it.
			// Refusing here keeps the damage to this one dispatch, and the caller already turns a
			// false into a surfaced "failed to enqueue call broadcast" error.
			if (serializedObject.Length > ServiceBusConfig.MaxMessageSizeInBytes)
			{
				Logging.LogError(
					$"RabbitOutboundQueueProvider->EnqueueCall: call {callQueue?.Call?.CallId} serialized to {serializedObject.Length} bytes, over the {ServiceBusConfig.MaxMessageSizeInBytes} byte limit, with nothing left to shed. Not publishing.");

				return false;
			}

			return await SendMessage(ServiceBusConfig.CallBroadcastQueueName, serializedObject,
				requirePublisherConfirmation: true);
		}

		public async Task<bool> EnqueueChatbotMessage(ChatbotMessageQueueItem chatbotMessageQueue)
		{
			string serializedObject = ObjectSerialization.Serialize(chatbotMessageQueue);

			return await SendMessage(ServiceBusConfig.ChatbotProcessingQueueName, serializedObject,
				requirePublisherConfirmation: chatbotMessageQueue != null && chatbotMessageQueue.Platform != 1
					&& chatbotMessageQueue.Platform != 2 && chatbotMessageQueue.Platform != 9);
		}

		public async Task<bool> EnqueueCommunicationTest(CommunicationTestQueueItem communicationTestQueue)
		{
			string serializedObject = ObjectSerialization.Serialize(communicationTestQueue);

			// Publisher confirmation: losing this message silently strands the run with no results
			// and no messages sent. The caller surfaces a failure so the run can be retried.
			return await SendMessage(ServiceBusConfig.CommunicationTestQueueName, serializedObject,
				requirePublisherConfirmation: true);
		}

		public async Task<bool> EnqueueAiDispatchTriage(AiDispatchQueueItem aiDispatchQueue)
		{
			string serializedObject = ObjectSerialization.Serialize(aiDispatchQueue);

			// No publisher confirmation: in Enrich mode the call has already been created and dispatched, so a lost
			// enrichment is never a lost dispatch, and the inbound webhook should not wait on the broker for it.
			return await SendMessage(ServiceBusConfig.AiDispatchTriageQueueName, serializedObject);
		}

		public async Task<bool> EnqueueDepartmentImport(DepartmentImportQueueItem departmentImportQueue)
		{
			string serializedObject = ObjectSerialization.Serialize(departmentImportQueue);

			return await SendMessage(ServiceBusConfig.DepartmentImportQueueName, serializedObject);
		}

		public async Task<bool> EnqueueMessage(MessageQueueItem messageQueue)
		{
			string serializedObject = ObjectSerialization.Serialize(messageQueue);

			if (messageQueue != null && messageQueue.Message != null && messageQueue.MessageId == 0 && messageQueue.Message.MessageId != 0)
				messageQueue.MessageId = messageQueue.Message.MessageId;

			return await SendMessage(ServiceBusConfig.MessageBroadcastQueueName, serializedObject);
		}

		public async Task<bool> EnqueueDistributionList(DistributionListQueueItem distributionListQueue)
		{
			string serializedObject = ObjectSerialization.Serialize(distributionListQueue);

			return await SendMessage(ServiceBusConfig.EmailBroadcastQueueName, serializedObject);
		}

		public async Task<bool> EnqueueNotification(NotificationItem notificationQueue)
		{
			string serializedObject = String.Empty;

			serializedObject = ObjectSerialization.Serialize(notificationQueue);

			return await SendMessage(ServiceBusConfig.NotificaitonBroadcastQueueName, serializedObject);
		}

		public async Task<bool> EnqueueShiftNotification(ShiftQueueItem shiftQueueItem)
		{
			string serializedObject = String.Empty;

			serializedObject = ObjectSerialization.Serialize(shiftQueueItem);

			return await SendMessage(ServiceBusConfig.ShiftNotificationsQueueName, serializedObject);
		}

		public async Task<bool> EnqueueCqrsEvent(CqrsEvent cqrsEvent)
		{
			var serializedObject = ObjectSerialization.Serialize(cqrsEvent);

			return await SendMessage(ServiceBusConfig.SystemQueueName, serializedObject);
		}

		public async Task<bool> EnqueuePaymentEvent(CqrsEvent cqrsEvent)
		{
			var serializedObject = ObjectSerialization.Serialize(cqrsEvent);

			return await SendMessage(ServiceBusConfig.PaymentQueueName, serializedObject);
		}

		public async Task<bool> EnqueueAuditEvent(AuditEvent auditEvent)
		{
			var serializedObject = ObjectSerialization.Serialize(auditEvent);

			return await SendMessage(ServiceBusConfig.AuditQueueName, serializedObject);
		}

		public async Task<bool> EnqueueUnitLocationEvent(UnitLocationEvent unitLocationEvent)
		{
			var serializedObject = ObjectSerialization.Serialize(unitLocationEvent);

			var expiration = ((long)Math.Max(1, UnitTrackingConfig.QueueMessageTtlSeconds) * 1000L).ToString();
			return await SendMessage(ServiceBusConfig.UnitLocationQueueV2Name, serializedObject, true, expiration, true);
		}

		public async Task<bool> EnqueueUnitLocationEvents(
			IReadOnlyCollection<UnitLocationEvent> unitLocationEvents,
			CancellationToken cancellationToken = default)
		{
			if (unitLocationEvents == null)
				throw new ArgumentNullException(nameof(unitLocationEvents));
			if (unitLocationEvents.Count == 0)
				return true;

			var serializedMessages = unitLocationEvents
				.Select(ObjectSerialization.Serialize)
				.ToList();
			var expiration =
				((long)Math.Max(1, UnitTrackingConfig.QueueMessageTtlSeconds) * 1000L).ToString();

			return await SendMessagesWithConfirmation(
				ServiceBusConfig.UnitLocationQueueV2Name,
				serializedMessages,
				expiration,
				cancellationToken);
		}

		public async Task<bool> EnqueuePersonnelLocationEvent(PersonnelLocationEvent personnelLocationEvent)
		{
			var serializedObject = ObjectSerialization.Serialize(personnelLocationEvent);

			return await SendMessage(ServiceBusConfig.PersonnelLoactionQueueName, serializedObject, false, "300000");
		}

		public async Task<bool> EnqueueSecurityRefreshEvent(SecurityRefreshEvent securityRefreshEvent)
		{
			var serializedObject = ObjectSerialization.Serialize(securityRefreshEvent);

			return await SendMessage(ServiceBusConfig.SecurityRefreshQueueName, serializedObject, false, "300000");
		}

		public async Task<bool> EnqueueWorkflowEvent(Resgrid.Model.Queue.WorkflowQueueItem item)
		{
			var serializedObject = ObjectSerialization.Serialize(item);

			return await SendMessage(ServiceBusConfig.WorkflowQueueName, serializedObject);
		}

		private async Task<bool> SendMessage(string queueName, string message, bool durable = true, string expiration = "36000000",
			bool requirePublisherConfirmation = false)
		{
			if (String.IsNullOrWhiteSpace(queueName))
				throw new ArgumentNullException("queueName");

			if (String.IsNullOrWhiteSpace(message))
				throw new ArgumentNullException("message");

			try
			{
				return await PublishAsync(queueName, message, durable, expiration, requirePublisherConfirmation);
			}
			catch (RabbitMQ.Client.Exceptions.ChannelAllocationException ex)
			{
				// The shared connection still reports IsOpen when its channel numbers are exhausted,
				// so the normal reconnect guards never fire and every send fails until the process
				// restarts. Hard-reset the connection and retry the publish once on a fresh one.
				Logging.LogException(ex);

				try
				{
					await RabbitConnection.ForceResetAsync();
					return await PublishAsync(queueName, message, durable, expiration, requirePublisherConfirmation);
				}
				catch (Exception retryEx)
				{
					Logging.LogException(retryEx);
					return false;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		private async Task<bool> PublishAsync(string queueName, string message, bool durable, string expiration,
			bool requirePublisherConfirmation)
		{
			// Null while the broker is unreachable: CreateConnection gives up at the connect limit, and during the
			// unavailable backoff at once. The caller gets false; a message with an outbox is retried from it.
			var connection = await RabbitConnection.CreateConnection(_clientName);
			if (connection == null)
			{
				Logging.LogError($"RabbitOutboundQueueProvider->SendMessage no broker connection; {queueName} message not published.");
				return false;
			}

			var attempt = new RabbitPublishAttempt();
			try
			{
				// Channel open, publish (and confirm) and channel close all sit inside one limit, so a broker that
				// stops answering on an open connection cannot hold the request either.
				return await RabbitTimeouts.RunAsync(async cancellationToken =>
				{
					// await using so the channel is closed via DisposeAsync(): the synchronous Dispose() on a
					// v7 IChannel skips the async Channel.Close/CloseOk handshake that releases the channel
					// number back to the SessionManager, leaking channels until the connection hits its limit
					// (ChannelAllocationException: "The connection cannot support any more channels").
					var channelOptions = requirePublisherConfirmation
						? new CreateChannelOptions(true, true)
						: null;

					await using (var channel = await connection.CreateChannelAsync(channelOptions, cancellationToken))
					{
						if (channel == null)
						{
							Logging.LogError("RabbitOutboundQueueProvider->SendMessage channel is null.");
							return false;
						}

						var props = new BasicProperties();
						props.Headers = new Dictionary<string, object>();

						if (durable)
						{
							props.DeliveryMode = DeliveryModes.Persistent;
							props.Headers.Add("x-redelivered-count", 0);
						}
						else
							props.DeliveryMode = DeliveryModes.Transient;

						props.Expiration = expiration;

						await channel.BasicPublishAsync(
							exchange: ServiceBusConfig.RabbbitExchange,
							routingKey: RabbitConnection.SetQueueNameForEnv(queueName),
							mandatory: true,
							basicProperties: props,
							body: Encoding.UTF8.GetBytes(message),
							cancellationToken: cancellationToken);

						attempt.MarkPublished();
					}

					return true;
				}, RabbitTimeouts.PublishFor(requirePublisherConfirmation), $"publish to {queueName}");
			}
			catch (TimeoutException) when (attempt.Published)
			{
				// The broker took the message (and confirmed it when asked); only the channel close ran long.
				return true;
			}
		}

		private async Task<bool> SendMessagesWithConfirmation(
			string queueName,
			IReadOnlyCollection<string> messages,
			string expiration,
			CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(queueName))
				throw new ArgumentNullException(nameof(queueName));
			if (messages == null || messages.Count == 0)
				return true;
			if (messages.Any(string.IsNullOrWhiteSpace))
				throw new ArgumentException("Queue messages cannot be empty.", nameof(messages));

			try
			{
				return await PublishBatchAsync(queueName, messages, expiration, cancellationToken);
			}
			catch (RabbitMQ.Client.Exceptions.ChannelAllocationException ex)
			{
				// Same recovery as SendMessage: exhausted channel numbers leave the connection open
				// but unusable, so reset it and retry the batch once.
				Logging.LogException(ex);

				try
				{
					await RabbitConnection.ForceResetAsync();
					return await PublishBatchAsync(queueName, messages, expiration, cancellationToken);
				}
				catch (Exception retryEx)
				{
					Logging.LogException(retryEx);
					return false;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		private async Task<bool> PublishBatchAsync(
			string queueName,
			IReadOnlyCollection<string> messages,
			string expiration,
			CancellationToken cancellationToken)
		{
			var connection = await RabbitConnection.CreateConnection(_clientName);
			if (connection == null)
			{
				Logging.LogError("RabbitOutboundQueueProvider->SendMessagesWithConfirmation connection is null.");
				return false;
			}

			var attempt = new RabbitPublishAttempt();
			try
			{
				// One limit for the whole batch, channel open and close included (the confirm wait as before).
				return await RabbitTimeouts.RunAsync(async publishToken =>
				{
					await using var channel =
						await connection.CreateChannelAsync(new CreateChannelOptions(true, true), publishToken);
					var props = new BasicProperties
					{
						DeliveryMode = DeliveryModes.Persistent,
						Expiration = expiration,
						Headers = new Dictionary<string, object>
						{
							["x-redelivered-count"] = 0
						}
					};

					foreach (var message in messages)
					{
						await channel.BasicPublishAsync(
							exchange: ServiceBusConfig.RabbbitExchange,
							routingKey: RabbitConnection.SetQueueNameForEnv(queueName),
							mandatory: true,
							basicProperties: props,
							body: Encoding.UTF8.GetBytes(message),
							cancellationToken: publishToken);
					}

					attempt.MarkPublished();
					return true;
				}, RabbitTimeouts.ConfirmedPublish, $"batch publish to {queueName}", cancellationToken: cancellationToken);
			}
			catch (TimeoutException) when (attempt.Published)
			{
				// Every message was confirmed; only the channel close ran long.
				return true;
			}
		}

		public async Task<bool> VerifyAndCreateClients()
		{
			return await RabbitConnection.VerifyAndCreateClients(_clientName);
		}
	}
}
