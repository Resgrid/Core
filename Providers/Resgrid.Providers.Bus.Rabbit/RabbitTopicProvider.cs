using Newtonsoft.Json;
using RabbitMQ.Client;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Providers.Bus.Rabbit
{
	public class RabbitTopicProvider
	{
		private readonly string _clientName = "Resgrid-Topic";
		private static volatile bool _exchangeDeclared;

		static RabbitTopicProvider()
		{
			RabbitConnection.ConnectionReset += () => _exchangeDeclared = false;
		}

		public async Task<bool> PersonnelStatusChanged(UserStatusEvent message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.PersonnelStatusUpdated,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.Status.DepartmentId,
				ItemId = message.Status.ActionLogId.ToString()
			}.SerializeJson());
		}

		public async Task<bool> PersonnelStaffingChanged(UserStaffingEvent message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.PersonnelStaffingUpdated,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.DepartmentId,
				ItemId = message.Staffing.UserStateId.ToString()
			}.SerializeJson());
		}

		public async Task<bool> UnitStatusChanged(UnitStatusEvent message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.UnitStatusUpdated,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.DepartmentId,
				ItemId = message.Status.UnitStateId.ToString()
			}.SerializeJson());
		}

		public async Task<bool> CallAdded(CallAddedEvent message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.CallAdded,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.DepartmentId,
				ItemId = message.Call.CallId.ToString()
			}.SerializeJson());
		}

		public Task<bool> CallUpdated(CallUpdatedEvent message)
			=> message?.DepartmentId > 0 && message.Call?.CallId > 0
				? CallUpdated(message.DepartmentId, message.Call.CallId)
				: Task.FromResult(false);

		public async Task<bool> CallUpdated(int departmentId, int callId, Guid? eventId = null)
		{
			using var departmentContext = Serilog.Context.LogContext.PushProperty("DepartmentId", departmentId);
			using var callContext = Serilog.Context.LogContext.PushProperty("CallId", callId);
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = eventId ?? Guid.NewGuid(),
				Type = (int)EventingTypes.CallsUpdated,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = departmentId,
				ItemId = callId.ToString()
			}.SerializeJson(), requirePublisherConfirmation: eventId.HasValue);
		}

		public Task<bool> ChecklistUpdated(int departmentId, string completionId) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.ChecklistUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = completionId
		}.SerializeJson());

		public Task<bool> UnitStatusAlertUpdated(int departmentId, int unitId) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.UnitStatusAlertUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = unitId.ToString()
		}.SerializeJson());

		public Task<bool> UnitActiveRolesUpdated(int departmentId, int unitId) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.UnitActiveRolesUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = unitId.ToString()
		}.SerializeJson());

		public Task<bool> UnitNavigationUpdated(int departmentId, int unitId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.UnitNavigationUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = unitId.ToString(), Payload = payload
		}.SerializeJson());

		/// <summary>A call's Enhanced AI destination advice changed (EventingTypes 18); item id is the call id, payload { adviceId, state, isChange }.</summary>
		public Task<bool> AiDestinationAdviceUpdated(int departmentId, int callId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.AiDestinationAdviceUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = callId.ToString(), Payload = payload
		}.SerializeJson());

		/// <summary>An intake SMS conversation changed (EventingTypes 21); item id is the call id, payload { conversationId, state, handler } (no text).</summary>
		public Task<bool> IntakeConversationUpdated(int departmentId, int callId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.IntakeConversationUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = callId.ToString(), Payload = payload
		}.SerializeJson());

		/// <summary>A department's recurring call alerts changed; item id is the schedule id, payload { alertId, kind, raised }.</summary>
		public Task<bool> RecurringCallAlertsUpdated(int departmentId, int recurringCallId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.RecurringCallAlertsUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = recurringCallId.ToString(), Payload = payload
		}.SerializeJson());

		/// <summary>A department's dispatcher desk changed (M0324); item id is the dispatcher's user id (empty when not about one), payload { userId, state }.</summary>
		public Task<bool> DispatcherDeskUpdated(int departmentId, string userId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.DispatcherDeskUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = userId ?? string.Empty, Payload = payload
		}.SerializeJson());

		/// <summary>A department's dispatcher queue changed (M0324); item id is the queue item id, payload { itemId, state, assignedUserId, kind }.</summary>
		public Task<bool> DispatcherQueueUpdated(int departmentId, string dispatcherQueueItemId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.DispatcherQueueUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = dispatcherQueueItemId ?? string.Empty, Payload = payload
		}.SerializeJson());

		/// <summary>A shift roster changed (EventingTypes 22, shifts plan SM1); item id is the shift day id (empty when shift-wide), payload { shiftId, shiftDayId, day, change }.</summary>
		public Task<bool> ShiftRosterUpdated(int departmentId, string shiftDayId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.ShiftRosterUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = shiftDayId ?? string.Empty, Payload = payload
		}.SerializeJson());

		public Task<bool> OutstandingRequirementsUpdated(int departmentId, int callId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.OutstandingRequirementsUpdated, TimeStamp = DateTime.UtcNow, DepartmentId = departmentId, ItemId = callId.ToString(), Payload = payload
		}.SerializeJson());

		/// <summary>An event for one session's realtime connections (passkey workbook section 7.4).</summary>
		public Task<bool> SessionEvent(string sessionId, string payload) => SendMessage(Topics.EventingTopic, new EventingMessage
		{
			Id = Guid.NewGuid(), Type = (int)EventingTypes.SessionEvent, TimeStamp = DateTime.UtcNow, ItemId = sessionId, Payload = payload
		}.SerializeJson());

		public async Task<bool> IncidentCommandUpdated(IncidentCommandUpdatedEvent message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.IncidentCommandUpdated,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.DepartmentId,
				ItemId = message.CallId.ToString()
			}.SerializeJson());
		}

		public async Task<bool> CallClosed(CallClosedEvent message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.CallClosed,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.DepartmentId,
				ItemId = message.Call.CallId.ToString()
			}.SerializeJson());
		}

		public async Task<bool> PersonnelLocationUnidatedChanged(PersonnelLocationUpdatedEvent message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.PersonnelLocationUpdated,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.DepartmentId,
				ItemId = message.RecordId,
				Payload = JsonConvert.SerializeObject(message)
			}.SerializeJson());
		}

		public async Task<bool> ChatEventOccurred(ChatEventRaised message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.ChatEvent,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.DepartmentId,
				ItemId = message.ChatChannelId,
				Payload = JsonConvert.SerializeObject(message)
			}.SerializeJson());
		}

		public async Task<bool> UnitLocationUpdatedChanged(UnitLocationUpdatedEvent message)
		{
			return await SendMessage(Topics.EventingTopic, new EventingMessage
			{
				Id = Guid.NewGuid(),
				Type = (int)EventingTypes.UnitLocationUpdated,
				TimeStamp = DateTime.UtcNow,
				DepartmentId = message.DepartmentId,
				ItemId = message.RecordId,
				Payload = JsonConvert.SerializeObject(message)
			}.SerializeJson(), true);
		}

		private static async Task<bool> VerifyAndCreateClients(string clientName)
		{
			try
			{
				// Validate/create connection first so a reconnect clears _exchangeDeclared. Null while the broker is
				// unreachable (bounded by the connect limit, at once during the unavailable backoff).
				var connection = await RabbitConnection.CreateConnection(clientName);

				if (connection == null)
				{
					Framework.Logging.LogError("RabbitTopicProvider->SendMessage no broker connection; eventing message not published.");
					return false;
				}

				if (_exchangeDeclared)
					return true;

				await RabbitTimeouts.RunAsync(async cancellationToken =>
				{
					// await using to close the channel via DisposeAsync and release its channel number (see SendMessage).
					await using (var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken))
					{
						await channel.ExchangeDeclareAsync(RabbitConnection.SetQueueNameForEnv(Topics.EventingTopic), "fanout",
							cancellationToken: cancellationToken);
					}

					return true;
				}, RabbitTimeouts.Publish, "eventing exchange declaration");

				_exchangeDeclared = true;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}

			return true;
		}

		private async Task<bool> SendMessage(string topicName, string message, bool requirePublisherConfirmation = false)
		{
			if (!await VerifyAndCreateClients(_clientName))
				return false;

			try
			{
				return await PublishAsync(topicName, message, requirePublisherConfirmation);
			}
			catch (RabbitMQ.Client.Exceptions.ChannelAllocationException ex)
			{
				// The shared connection still reports IsOpen when its channel numbers are exhausted,
				// so the normal reconnect guards never fire and every send fails until the process
				// restarts. Hard-reset the connection and retry the publish once on a fresh one.
				Framework.Logging.LogException(ex);

				try
				{
					await RabbitConnection.ForceResetAsync();

					if (!await VerifyAndCreateClients(_clientName))
						return false;

					return await PublishAsync(topicName, message, requirePublisherConfirmation);
				}
				catch (Exception retryEx)
				{
					Framework.Logging.LogException(retryEx);
				}
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}

			return false;
		}

		private async Task<bool> PublishAsync(string topicName, string message, bool requirePublisherConfirmation)
		{
			var connection = await RabbitConnection.CreateConnection(_clientName);
			if (connection == null)
			{
				Framework.Logging.LogError($"RabbitTopicProvider->SendMessage no broker connection; {topicName} message not published.");
				return false;
			}

			var attempt = new RabbitPublishAttempt();
			try
			{
				// Channel open, publish and channel close sit inside one limit (see RabbitTimeouts).
				return await RabbitTimeouts.RunAsync(async cancellationToken =>
				{
					var channelOptions = requirePublisherConfirmation
						? new CreateChannelOptions(true, true)
						: null;
					await using (var channel = await connection.CreateChannelAsync(channelOptions, cancellationToken))
					{
						await channel.BasicPublishAsync(
							exchange: RabbitConnection.SetQueueNameForEnv(topicName),
							routingKey: "",
							mandatory: false,
							basicProperties: new BasicProperties
							{
								DeliveryMode = requirePublisherConfirmation
									? DeliveryModes.Persistent
									: DeliveryModes.Transient
							},
							// UTF8: chat payloads carry emoji/unicode; superset of the ASCII previously used and
							// the inbound consumer already decodes UTF8.
							body: Encoding.UTF8.GetBytes(message),
							cancellationToken: cancellationToken);

						attempt.MarkPublished();
					}

					return true;
				}, RabbitTimeouts.PublishFor(requirePublisherConfirmation), $"publish to {topicName}");
			}
			catch (TimeoutException) when (attempt.Published)
			{
				// The broker took the message; only the channel close ran long.
				return true;
			}
		}
	}
}
