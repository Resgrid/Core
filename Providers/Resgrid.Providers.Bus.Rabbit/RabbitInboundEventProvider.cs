using System;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;

namespace Resgrid.Providers.Bus.Rabbit
{
	public class RabbitInboundEventProvider : IRabbitInboundEventProvider, IAsyncDisposable
	{
		private readonly Func<string, Task<IConnection>> _connectionFactory;
		private IConnection _connection;
		private IChannel _channel;

		public RabbitInboundEventProvider()
			: this(RabbitConnection.CreateConnection)
		{
		}

		internal RabbitInboundEventProvider(Func<string, Task<IConnection>> connectionFactory)
		{
			_connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
		}

		public Func<int, string, Task> ProcessPersonnelStatusChanged;
		public Func<int, string, Task> ProcessUnitStatusChanged;
		public Func<int, string, Task> ProcessCallStatusChanged;
		public Func<int, string, Task> ProcessCallAdded;
		public Func<int, string, Task> ProcessCallClosed;
		public Func<int, string, Task> ProcessPersonnelStaffingChanged;
		public Func<int, PersonnelLocationUpdatedEvent, Task> PersonnelLocationUpdated;
		public Func<int, UnitLocationUpdatedEvent, Task> UnitLocationUpdated;
		public Func<int, string, Task> ProcessIncidentCommandUpdated;
		public Func<int, string, Task> ProcessChatEvent;
		public Func<int, string, Task> ProcessChecklistEvent;
		public Func<string, string, Task> ProcessSessionEvent;
		public Func<int, string, Task> ProcessUnitStatusAlertEvent;
		public Func<int, string, Task> ProcessUnitActiveRolesEvent;
		public Func<int, string, string, Task> ProcessOutstandingRequirementsEvent;
		public Func<int, string, string, Task> ProcessDispatcherDeskEvent;
		public Func<int, string, string, Task> ProcessDispatcherQueueEvent;
		public Func<int, string, string, Task> ProcessUnitNavigationEvent;
		public Func<int, string, string, Task> ProcessRecurringCallAlertsEvent;
		public Func<int, string, string, Task> ProcessAiDestinationAdviceEvent;
		public Func<int, string, string, Task> ProcessIntakeConversationEvent;
		public Func<int, string, string, Task> ProcessShiftRosterEvent;

		public async Task Start(string clientName, string queueName)
		{
			// Dispose any channel from a previous Start (the host watchdog re-calls Start after a
			// disconnect). Disposal also removes it from automatic-recovery tracking, so a late
			// connection recovery can't resurrect the old consumer alongside the new one and
			// double-deliver events.
			await DisposeChannelAsync();

			if (!await VerifyAndCreateClients(clientName))
				return;

			// _channel stays null when the connection couldn't be created; skip monitoring so the
			// caller sees IsConnected() == false and can retry instead of an NRE killing the task.
			if (Volatile.Read(ref _channel) == null)
				return;

			try
			{
				await StartMonitoring(queueName);
			}
			catch
			{
				// If consumer registration fails the channel is open but consumes nothing, so
				// IsConnected() would report healthy and the host watchdog would never rebuild.
				// Tear the channel down (nulled field makes IsConnected() false) and rethrow for
				// the caller's retry path.
				await DisposeChannelAsync();
				throw;
			}
		}

		public ValueTask DisposeAsync() => new(DisposeChannelAsync());

		private async Task DisposeChannelAsync()
		{
			var channel = Interlocked.Exchange(ref _channel, null);

			if (channel == null)
				return;

			try
			{
				await channel.DisposeAsync();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}
		}

		private async Task<bool> VerifyAndCreateClients(string clientName)
		{
			try
			{
				_connection = await _connectionFactory(clientName);

				if (_connection != null)
				{
					var channel = await _connection.CreateChannelAsync();
					Volatile.Write(ref _channel, channel);

					if (channel != null)
					{
						await channel.ExchangeDeclareAsync(RabbitConnection.SetQueueNameForEnv(Topics.EventingTopic), "fanout");
					}
				}
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);

				// Tear down any channel created before the failure (e.g. ExchangeDeclareAsync threw)
				// so a half-initialized channel doesn't leak or make IsConnected() report healthy.
				await DisposeChannelAsync();

				// Exhausted channel numbers leave the connection open but unusable, and the host
				// watchdog's retry would get the same connection back forever — reset it so the
				// next Start builds a fresh one.
				if (ex is RabbitMQ.Client.Exceptions.ChannelAllocationException)
					await RabbitConnection.ForceResetAsync();

				return false;
			}

			return true;
		}

		private async Task StartMonitoring(string queueName)
		{
			// Capture the active channel locally so in-flight deliveries always ack/nack the channel
			// they came from (never null or a replacement channel created by a concurrent restart).
			var channel = Volatile.Read(ref _channel);
			if (channel == null)
				return;

			//var queueName = _channel.QueueDeclare().QueueName;

			var queue = await channel.QueueDeclareAsync(RabbitConnection.SetQueueNameForEnv(queueName), durable: true,
							autoDelete: false, exclusive: false);

			await channel.QueueBindAsync(queue: queue.QueueName,
				exchange: RabbitConnection.SetQueueNameForEnv(Topics.EventingTopic),
				routingKey: "");

			var consumer = new AsyncEventingBasicConsumer(channel);
			consumer.ReceivedAsync += async (model, ea) =>
			{
				var body = ea.Body.ToArray();
				var message = Encoding.UTF8.GetString(body);

				try
				{
					var eventingMessage = JsonConvert.DeserializeObject<EventingMessage>(message);

					if (eventingMessage != null)
					{
						switch ((EventingTypes)eventingMessage.Type)
						{
							case EventingTypes.PersonnelStatusUpdated:
								if (ProcessPersonnelStatusChanged != null)
									await ProcessPersonnelStatusChanged(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.UnitStatusUpdated:
								if (ProcessUnitStatusChanged != null)
									await ProcessUnitStatusChanged.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.CallsUpdated:
								if (ProcessCallStatusChanged != null)
									await ProcessCallStatusChanged.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.CallAdded:
								if (ProcessCallAdded != null)
									await ProcessCallAdded.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.CallClosed:
								if (ProcessCallClosed != null)
									await ProcessCallClosed.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.PersonnelStaffingUpdated:
								if (ProcessPersonnelStaffingChanged != null)
									await ProcessPersonnelStaffingChanged.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.PersonnelLocationUpdated:
								if (PersonnelLocationUpdated != null)
									await PersonnelLocationUpdated.Invoke(eventingMessage.DepartmentId, JsonConvert.DeserializeObject<PersonnelLocationUpdatedEvent>(eventingMessage.Payload));
								break;
							case EventingTypes.UnitLocationUpdated:
								if (UnitLocationUpdated != null)
									await UnitLocationUpdated.Invoke(eventingMessage.DepartmentId, JsonConvert.DeserializeObject<UnitLocationUpdatedEvent>(eventingMessage.Payload));
								break;
							case EventingTypes.IncidentCommandUpdated:
								if (ProcessIncidentCommandUpdated != null)
									await ProcessIncidentCommandUpdated.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.ChecklistUpdated:
								if (ProcessChecklistEvent != null) await ProcessChecklistEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.UnitStatusAlertUpdated:
								if (ProcessUnitStatusAlertEvent != null) await ProcessUnitStatusAlertEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.UnitActiveRolesUpdated:
								if (ProcessUnitActiveRolesEvent != null) await ProcessUnitActiveRolesEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId);
								break;
							case EventingTypes.OutstandingRequirementsUpdated:
								if (ProcessOutstandingRequirementsEvent != null) await ProcessOutstandingRequirementsEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.RecurringCallAlertsUpdated:
								if (ProcessRecurringCallAlertsEvent != null) await ProcessRecurringCallAlertsEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.AiDestinationAdviceUpdated:
								if (ProcessAiDestinationAdviceEvent != null) await ProcessAiDestinationAdviceEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.IntakeConversationUpdated:
								if (ProcessIntakeConversationEvent != null) await ProcessIntakeConversationEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.UnitNavigationUpdated:
								if (ProcessUnitNavigationEvent != null) await ProcessUnitNavigationEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.DispatcherDeskUpdated:
								if (ProcessDispatcherDeskEvent != null) await ProcessDispatcherDeskEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.DispatcherQueueUpdated:
								if (ProcessDispatcherQueueEvent != null) await ProcessDispatcherQueueEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.ShiftRosterUpdated:
								if (ProcessShiftRosterEvent != null) await ProcessShiftRosterEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.SessionEvent:
								if (ProcessSessionEvent != null) await ProcessSessionEvent.Invoke(eventingMessage.ItemId, eventingMessage.Payload);
								break;
							case EventingTypes.ChatEvent:
								if (ProcessChatEvent != null)
									await ProcessChatEvent.Invoke(eventingMessage.DepartmentId, eventingMessage.Payload);
								break;
							default:
								Logging.LogError($"RabbitInboundEventProvider received unknown eventing message type {eventingMessage.Type}; acking and dropping it.");
								break;
						}
					}
				}
				catch (Exception ex)
				{
					// One guard for every handler in the switch (chat included): a handler exception is
					// logged with the offending message and the delivery is nacked, so a bad message can
					// never propagate out and destabilize the consumer loop.
					var context = message != null && message.Length > 500 ? message.Substring(0, 500) : message;
					Logging.LogException(ex, $"RabbitInboundEventProvider failed processing an eventing message; nacking. Raw: {context}");

					if (channel.IsOpen)
					{
						try
						{
							await channel.BasicNackAsync(ea.DeliveryTag, false, false);
						}
						catch (Exception nackEx)
						{
							Logging.LogException(nackEx);
						}
					}

					return;
				}

				if (channel.IsOpen)
				{
					try
					{
						await channel.BasicAckAsync(ea.DeliveryTag, false);
					}
					catch (Exception ackEx)
					{
						Logging.LogException(ackEx);
					}
				}
			};
			await channel.BasicConsumeAsync(queue: queue.QueueName,
				autoAck: false,
				consumer: consumer);
		}

		public bool IsConnected()
		{
			var channel = Volatile.Read(ref _channel);
			return channel != null && channel.IsOpen;
		}

		public void RegisterForEvents(Func<int, string, Task> personnelStatusChanged,
									  Func<int, string, Task> unitStatusChanged,
									  Func<int, string, Task> callStatusChanged,
									  Func<int, string, Task> personnelStaffingChanged,
									  Func<int, string, Task> callAdded,
									  Func<int, string, Task> callClosed,
									  Func<int, PersonnelLocationUpdatedEvent, Task> personnelLocationUpdated,
									  Func<int, UnitLocationUpdatedEvent, Task> unitLocationUpdated,
									  Func<int, string, Task> incidentCommandUpdated)
		{
			ProcessPersonnelStatusChanged = personnelStatusChanged;
			ProcessUnitStatusChanged = unitStatusChanged;
			ProcessCallStatusChanged = callStatusChanged;
			ProcessPersonnelStaffingChanged = personnelStaffingChanged;
			ProcessCallAdded = callAdded;
			ProcessCallClosed = callClosed;
			PersonnelLocationUpdated = personnelLocationUpdated;
			UnitLocationUpdated = unitLocationUpdated;
			ProcessIncidentCommandUpdated = incidentCommandUpdated;
		}

		public void RegisterForChecklistEvents(Func<int, string, Task> checklistEvent) => ProcessChecklistEvent = checklistEvent;

		public void RegisterForSessionEvents(Func<string, string, Task> sessionEvent) => ProcessSessionEvent = sessionEvent;

		public void RegisterForUnitStatusAlertEvents(Func<int, string, Task> unitStatusAlertEvent) => ProcessUnitStatusAlertEvent = unitStatusAlertEvent;

		public void RegisterForUnitActiveRolesEvents(Func<int, string, Task> unitActiveRolesEvent) => ProcessUnitActiveRolesEvent = unitActiveRolesEvent;

		public void RegisterForOutstandingRequirementsEvents(Func<int, string, string, Task> outstandingRequirementsEvent) => ProcessOutstandingRequirementsEvent = outstandingRequirementsEvent;

		public void RegisterForUnitNavigationEvents(Func<int, string, string, Task> unitNavigationEvent) => ProcessUnitNavigationEvent = unitNavigationEvent;

		public void RegisterForDispatcherDeskEvents(Func<int, string, string, Task> dispatcherDeskEvent) => ProcessDispatcherDeskEvent = dispatcherDeskEvent;

		public void RegisterForDispatcherQueueEvents(Func<int, string, string, Task> dispatcherQueueEvent) => ProcessDispatcherQueueEvent = dispatcherQueueEvent;

		public void RegisterForRecurringCallAlertsEvents(Func<int, string, string, Task> recurringCallAlertsEvent) => ProcessRecurringCallAlertsEvent = recurringCallAlertsEvent;

		public void RegisterForAiDestinationAdviceEvents(Func<int, string, string, Task> aiDestinationAdviceEvent) => ProcessAiDestinationAdviceEvent = aiDestinationAdviceEvent;

		public void RegisterForIntakeConversationEvents(Func<int, string, string, Task> intakeConversationEvent) => ProcessIntakeConversationEvent = intakeConversationEvent;

		public void RegisterForShiftRosterEvents(Func<int, string, string, Task> shiftRosterEvent) => ProcessShiftRosterEvent = shiftRosterEvent;

		public void RegisterForChatEvents(Func<int, string, Task> chatEvent)
		{
			ProcessChatEvent = chatEvent;
		}
	}
}
