using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Queue;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Providers.Bus.Rabbit
{
	public class RabbitInboundQueueProvider
	{
		private string _clientName;
		private IChannel _channel;
		private IChannel _callChannel;
		private IChannel _unitLocationChannel;
		private IChannel _personnelLocationChannel;
		private IChannel _aiDispatchChannel;
		private IChannel _departmentImportChannel;
		public Func<CallQueueItem, Task> CallQueueReceived;
		public Func<MessageQueueItem, Task> MessageQueueReceived;
		public Func<DistributionListQueueItem, Task> DistributionListQueueReceived;
		public Func<NotificationItem, Task> NotificationQueueReceived;
		public Func<ShiftQueueItem, Task> ShiftNotificationQueueReceived;
		public Func<CqrsEvent, Task> CqrsEventQueueReceived;
		public Func<CqrsEvent, Task> PaymentEventQueueReceived;
		public Func<AuditEvent, Task> AuditEventQueueReceived;
		public Func<UnitLocationEvent, Task> UnitLocationEventQueueReceived;
		public Func<PersonnelLocationEvent, Task> PersonnelLocationEventQueueReceived;
		public Func<SecurityRefreshEvent, Task> SecurityRefreshEventQueueReceived;
		public Func<Resgrid.Model.Queue.WorkflowQueueItem, Task> WorkflowQueueReceived;
		public Func<ChatbotMessageQueueItem, Task> ChatbotMessageQueueReceived;
		public Func<CommunicationTestQueueItem, Task> CommunicationTestQueueReceived;
		public Func<AiDispatchQueueItem, Task> AiDispatchTriageQueueReceived;
		public Func<DepartmentImportQueueItem, Task> DepartmentImportQueueReceived;

		public RabbitInboundQueueProvider()
		{
			RabbitOutboundQueueProvider provider = new RabbitOutboundQueueProvider();
		}

		public async Task Start(string clientName)
		{
			_clientName = clientName;

			// Dispose any channels from a previous Start (the watchdog re-calls Start after a
			// disconnect). Disposal also removes them from automatic-recovery tracking, so a late
			// connection recovery can't resurrect the old consumers alongside the new ones and
			// double-process dispatches.
			await DisposeChannelsAsync();

			var connection = await RabbitConnection.CreateConnection(clientName);

			if (connection != null)
			{
				try
				{
					_channel = await connection.CreateChannelAsync();

					if (CallQueueReceived != null)
					{
						// Call dispatch has its own channel so no unrelated queue callback can delay an
						// emergency notification, regardless of which backing store that callback uses.
						// Several calls at a time: a call paging a large department must not hold up the next one.
						// CallPlaces limits the paging; the extra deliveries are those waiting out a pause before a retry, which must
						// not take a place either.
						var callsInParallel = (ushort)(CallPlaceCount + 20);
						_callChannel = await connection.CreateChannelAsync(new CreateChannelOptions(false, false, consumerDispatchConcurrency: callsInParallel));
						await _callChannel.BasicQosAsync(0, callsInParallel, false);
					}

					if (UnitLocationEventQueueReceived != null)
					{
						_unitLocationChannel = await connection.CreateChannelAsync();
						var prefetchCount = (ushort)Math.Min(
							ushort.MaxValue,
							Math.Max(1, UnitTrackingConfig.UnitLocationQueuePrefetchCount));
						await _unitLocationChannel.BasicQosAsync(0, prefetchCount, false);
					}

					if (PersonnelLocationEventQueueReceived != null)
					{
						// Personnel location storage must never serialize dispatch callbacks behind a slow
						// Mongo/DocumentDB operation. Rabbit dispatches callbacks sequentially per channel.
						_personnelLocationChannel = await connection.CreateChannelAsync();
						await _personnelLocationChannel.BasicQosAsync(0, 1, false);
					}

					if (AiDispatchTriageQueueReceived != null)
					{
						// AI enrichment can wait minutes for a free inference slot; it gets its own one-at-a-time
						// channel so it never holds up message, chatbot or communication-test callbacks.
						_aiDispatchChannel = await connection.CreateChannelAsync();
						await _aiDispatchChannel.BasicQosAsync(0, 1, false);
					}

					if (DepartmentImportQueueReceived != null)
					{
						// An import run works for up to its claim budget (about 50 seconds); its own one-at-a-time channel
						// keeps it from delaying any other queue callback.
						_departmentImportChannel = await connection.CreateChannelAsync();
						await _departmentImportChannel.BasicQosAsync(0, 1, false);
					}

					await StartMonitoring();
				}
				catch (RabbitMQ.Client.Exceptions.ChannelAllocationException)
				{
					// The shared connection is open but out of channel numbers, so the watchdog's
					// retry would get the same exhausted connection back from CreateConnection forever
					// (the IsOpen guards can't see exhaustion). Dispose our channels first (clean close
					// releases their numbers while the connection is still alive), then force-reset the
					// connection so the retry builds a fresh one.
					await DisposeChannelsAsync();
					await RabbitConnection.ForceResetAsync();
					throw;
				}
				catch
				{
					// A partial startup must not linger: if StartMonitoring fails after the channels
					// were created, every channel is open but consumers are incomplete, so IsConnected()
					// would report healthy while nothing (or only some queues) is being consumed and the
					// host watchdog would never rebuild. Tear everything down — nulled fields make
					// IsConnected() false — and let the caller's retry path handle the failure.
					await DisposeChannelsAsync();
					throw;
				}
			}
		}

		private async Task StartMonitoring()
		{
			if (SystemBehaviorConfig.ServiceBusType == ServiceBusTypes.Rabbit)
			{
				if (CallQueueReceived != null)
				{
					// The channel this consumer reads from: a delivery is settled there, also after a restart has replaced the field.
					var callChannel = _callChannel;
					var callQueueReceivedConsumer = new AsyncEventingBasicConsumer(callChannel);
					callQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							CallQueueItem cqi = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								cqi = ObjectSerialization.Deserialize<CallQueueItem>(message);
							}
							catch (Exception ex)
							{
								await callChannel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							if (cqi == null || CallQueueReceived == null)
								return;

							Exception failure = null;
							try
							{
								await CallPlaces.WaitAsync();
								try { await CallDeliveries.RunAsync(cqi, item => CallQueueReceived.Invoke(item)); }
								finally { CallPlaces.Release(); }
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								failure = ex;
							}

							// Apart from the paging: an ack that fails after everyone was paged must not queue the call again.
							try
							{
								if (failure == null)
									await callChannel.BasicAckAsync(ea.DeliveryTag, false);
								else
									await callChannel.BasicNackAsync(ea.DeliveryTag, false, requeue: !await RetryCallAsync(ea, cqi, failure));
							}
							catch (Exception ex)
							{
								Logging.LogException(ex, $"Call {cqi.Call?.CallId} broadcast could not be settled; the broker delivers it again.");
							}
						}
					};

					String callQueueReceivedConsumerTag = await callChannel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.CallBroadcastQueueName),
							autoAck: false,
							consumer: callQueueReceivedConsumer);
				}

				if (MessageQueueReceived != null)
				{
					var messageQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					messageQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							MessageQueueItem mqi = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								mqi = ObjectSerialization.Deserialize<MessageQueueItem>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (mqi != null)
								{
									if (MessageQueueReceived != null)
									{
										await MessageQueueReceived.Invoke(mqi);
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								if (await RetryQueueItem(ea, ex))
									await _channel.BasicAckAsync(ea.DeliveryTag, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					String messageQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
						queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.MessageBroadcastQueueName),
						autoAck: false,
						consumer: messageQueueReceivedConsumer);
				}

				if (DistributionListQueueReceived != null)
				{
					var distributionListQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					distributionListQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							DistributionListQueueItem dlqi = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								dlqi = ObjectSerialization.Deserialize<DistributionListQueueItem>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (dlqi != null)
								{
									if (DistributionListQueueReceived != null)
									{
										await DistributionListQueueReceived.Invoke(dlqi);
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								if (await RetryQueueItem(ea, ex))
									await _channel.BasicAckAsync(ea.DeliveryTag, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					String distributionListQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.EmailBroadcastQueueName),
							autoAck: false,
							consumer: distributionListQueueReceivedConsumer);
				}

				if (NotificationQueueReceived != null)
				{
					var notificationQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					notificationQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							NotificationItem ni = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								ni = ObjectSerialization.Deserialize<NotificationItem>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (ni != null)
								{
									if (NotificationQueueReceived != null)
									{
										await NotificationQueueReceived.Invoke(ni);
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								if (await RetryQueueItem(ea, ex))
									await _channel.BasicAckAsync(ea.DeliveryTag, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					String notificationQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.NotificaitonBroadcastQueueName),
							autoAck: false,
							consumer: notificationQueueReceivedConsumer);
				}

				if (ShiftNotificationQueueReceived != null)
				{
					var shiftNotificationQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					shiftNotificationQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							ShiftQueueItem sqi = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								sqi = ObjectSerialization.Deserialize<ShiftQueueItem>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{

								if (sqi != null)
								{
									if (ShiftNotificationQueueReceived != null)
									{
										await ShiftNotificationQueueReceived.Invoke(sqi);
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								if (await RetryQueueItem(ea, ex))
									await _channel.BasicAckAsync(ea.DeliveryTag, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					String shiftNotificationQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
						queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.ShiftNotificationsQueueName),
						autoAck: false,
						consumer: shiftNotificationQueueReceivedConsumer);
				}

				if (CqrsEventQueueReceived != null)
				{
					var cqrsEventQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					cqrsEventQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							CqrsEvent cqrs = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								cqrs = ObjectSerialization.Deserialize<CqrsEvent>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (cqrs != null)
								{
									if (CqrsEventQueueReceived != null)
									{
										await CqrsEventQueueReceived.Invoke(cqrs);
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								if (await RetryQueueItem(ea, ex))
									await _channel.BasicAckAsync(ea.DeliveryTag, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					String cqrsEventQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.SystemQueueName),
							autoAck: false,
							consumer: cqrsEventQueueReceivedConsumer);
				}

				if (PaymentEventQueueReceived != null)
				{
					var paymentEventQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					paymentEventQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							CqrsEvent cqrs = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								cqrs = ObjectSerialization.Deserialize<CqrsEvent>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (cqrs != null)
								{
									if (PaymentEventQueueReceived != null)
									{
										await PaymentEventQueueReceived.Invoke(cqrs);
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								if (await RetryQueueItem(ea, ex))
									await _channel.BasicAckAsync(ea.DeliveryTag, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					String paymentEventQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.PaymentQueueName),
							autoAck: false,
							consumer: paymentEventQueueReceivedConsumer);
				}

				if (AuditEventQueueReceived != null)
				{
					var auditEventQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					auditEventQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							AuditEvent audit = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								audit = ObjectSerialization.Deserialize<AuditEvent>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (audit != null)
								{
									if (AuditEventQueueReceived != null)
									{
										await AuditEventQueueReceived.Invoke(audit);
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								if (await RetryQueueItem(ea, ex))
									await _channel.BasicAckAsync(ea.DeliveryTag, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					String auditEventQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.AuditQueueName),
							autoAck: false,
							consumer: auditEventQueueReceivedConsumer);
				}

				if (UnitLocationEventQueueReceived != null)
				{
					await StartUnitLocationConsumer(ServiceBusConfig.UnitLoactionQueueName);
					await StartUnitLocationConsumer(ServiceBusConfig.UnitLocationQueueV2Name);
				}

				if (PersonnelLocationEventQueueReceived != null)
				{
					var personnelLocationQueueReceivedConsumer = new AsyncEventingBasicConsumer(_personnelLocationChannel);
					personnelLocationQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea == null)
							return;

						try
						{
							if (ea.Body.Length == 0)
								throw new InvalidOperationException("Personnel location queue message body is empty.");

							var message = Encoding.UTF8.GetString(ea.Body.ToArray());
							var personnelLocation = ObjectSerialization.Deserialize<PersonnelLocationEvent>(message)
								?? throw new InvalidOperationException("Personnel location queue message could not be deserialized.");

							await PersonnelLocationEventQueueReceived.Invoke(personnelLocation);
							await _personnelLocationChannel.BasicAckAsync(ea.DeliveryTag, false);
						}
						catch (Exception ex)
						{
							Logging.LogException(ex);
							await _personnelLocationChannel.BasicNackAsync(ea.DeliveryTag, false, false);
						}
					};

					String personnelLocationEventQueueReceivedConsumerTag = await _personnelLocationChannel.BasicConsumeAsync(
						queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.PersonnelLoactionQueueName),
						autoAck: false,
						consumer: personnelLocationQueueReceivedConsumer);
				}

				if (SecurityRefreshEventQueueReceived != null)
				{
					var securityRefreshEventQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					securityRefreshEventQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							SecurityRefreshEvent securityRefresh = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								securityRefresh = ObjectSerialization.Deserialize<SecurityRefreshEvent>(message);
							}
							catch (Exception ex)
							{
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (securityRefresh != null)
								{
									if (SecurityRefreshEventQueueReceived != null)
									{
										await SecurityRefreshEventQueueReceived.Invoke(securityRefresh);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
							}
						}
					};

					String securityRefreshEventQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
						queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.SecurityRefreshQueueName),
						autoAck: true,
						consumer: securityRefreshEventQueueReceivedConsumer);
				}

				if (WorkflowQueueReceived != null)
				{
					var workflowQueueConsumer = new AsyncEventingBasicConsumer(_channel);
					workflowQueueConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							Resgrid.Model.Queue.WorkflowQueueItem workflowItem = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								workflowItem = ObjectSerialization.Deserialize<Resgrid.Model.Queue.WorkflowQueueItem>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (workflowItem != null && WorkflowQueueReceived != null)
								{
									await WorkflowQueueReceived.Invoke(workflowItem);
									await _channel.BasicAckAsync(ea.DeliveryTag, false);
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								if (await RetryQueueItem(ea, ex))
									await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					await _channel.BasicConsumeAsync(
						queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.WorkflowQueueName),
						autoAck: false,
						consumer: workflowQueueConsumer);
				}

				if (ChatbotMessageQueueReceived != null)
				{
					var chatbotMessageQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					chatbotMessageQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea != null && ea.Body.Length > 0)
						{
							ChatbotMessageQueueItem cmqi = null;
							try
							{
								var body = ea.Body;
								var message = Encoding.UTF8.GetString(body.ToArray());
								cmqi = ObjectSerialization.Deserialize<ChatbotMessageQueueItem>(message);
							}
							catch (Exception ex)
							{
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							}

							try
							{
								if (cmqi != null)
								{
									if (ChatbotMessageQueueReceived != null)
									{
										await ChatbotMessageQueueReceived.Invoke(cmqi);
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									}
								}
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
								// External platforms need delayed delivery retries and an inspectable final queue.
								// Keep legacy SMS/WebChat behavior; this project intentionally has no Chatbot dependency.
								if (cmqi != null && cmqi.Platform != ChatbotIdentity.PlatformSmsTwilio
									&& cmqi.Platform != ChatbotIdentity.PlatformSmsSignalWire && cmqi.Platform != 9 /* WebChat */)
								{
									if (await RetryOrDeadLetterExternalChatbotAsync(ea, ex))
										await _channel.BasicAckAsync(ea.DeliveryTag, false);
									else
										await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
								}
								else if (await RetryQueueItem(ea, ex))
									await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
								else
									await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
							}
						}
					};

					String chatbotMessageQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.ChatbotProcessingQueueName),
							autoAck: false,
							consumer: chatbotMessageQueueReceivedConsumer);
				}

				if (CommunicationTestQueueReceived != null)
				{
					var communicationTestQueueReceivedConsumer = new AsyncEventingBasicConsumer(_channel);
					communicationTestQueueReceivedConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea == null)
							return;

						// An unprocessable delivery has to be settled, not ignored. Leaving it neither
						// acked nor nacked holds a prefetch slot until the connection drops, and enough
						// of them stall the consumer outright.
						if (ea.Body.Length <= 0)
						{
							await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
							Logging.LogInfo("CommunicationTest: dropping a queue delivery with an empty body.");
							return;
						}

						CommunicationTestQueueItem ctqi = null;
						try
						{
							var body = ea.Body;
							var message = Encoding.UTF8.GetString(body.ToArray());
							ctqi = ObjectSerialization.Deserialize<CommunicationTestQueueItem>(message);
						}
						catch (Exception ex)
						{
							await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
							Logging.LogException(ex, Encoding.UTF8.GetString(ea.Body.ToArray()));
							return;
						}

						// Deserialization can hand back null without throwing -- a body of the literal
						// "null" does exactly that. Same outcome as a parse failure: never processable,
						// so drop it rather than leak it.
						if (ctqi == null)
						{
							await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
							Logging.LogInfo($"CommunicationTest: dropping a queue delivery that deserialized to null: {Encoding.UTF8.GetString(ea.Body.ToArray())}");
							return;
						}

						try
						{
							if (CommunicationTestQueueReceived != null)
							{
								await CommunicationTestQueueReceived.Invoke(ctqi);
								await _channel.BasicAckAsync(ea.DeliveryTag, false);
							}
						}
						catch (Exception ex)
						{
							Logging.LogException(ex);
							if (await RetryQueueItem(ea, ex))
								await _channel.BasicNackAsync(ea.DeliveryTag, false, false);
							else
								await _channel.BasicNackAsync(ea.DeliveryTag, false, true);
						}
					};

					String communicationTestQueueReceivedConsumerTag = await _channel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.CommunicationTestQueueName),
							autoAck: false,
							consumer: communicationTestQueueReceivedConsumer);
				}

				if (AiDispatchTriageQueueReceived != null)
				{
					var aiDispatchConsumer = new AsyncEventingBasicConsumer(_aiDispatchChannel);
					aiDispatchConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea == null)
							return;

						AiDispatchQueueItem item = null;
						try
						{
							if (ea.Body.Length > 0)
								item = ObjectSerialization.Deserialize<AiDispatchQueueItem>(Encoding.UTF8.GetString(ea.Body.ToArray()));
						}
						catch (Exception ex)
						{
							Logging.LogException(ex);
						}

						// An unprocessable delivery is settled, not left holding the only prefetch slot.
						if (item == null)
						{
							await _aiDispatchChannel.BasicNackAsync(ea.DeliveryTag, false, false);
							Logging.LogInfo("AiDispatch: dropping an empty or unreadable queue delivery.");
							return;
						}

						try
						{
							await AiDispatchTriageQueueReceived.Invoke(item);
							await _aiDispatchChannel.BasicAckAsync(ea.DeliveryTag, false);
						}
						catch (Exception ex)
						{
							// Enrichment is best effort on a call that already exists: drop rather than retry.
							Logging.LogException(ex);
							await _aiDispatchChannel.BasicNackAsync(ea.DeliveryTag, false, false);
						}
					};

					await _aiDispatchChannel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.AiDispatchTriageQueueName),
							autoAck: false,
							consumer: aiDispatchConsumer);
				}

				if (DepartmentImportQueueReceived != null)
				{
					var departmentImportConsumer = new AsyncEventingBasicConsumer(_departmentImportChannel);
					departmentImportConsumer.ReceivedAsync += async (model, ea) =>
					{
						if (ea == null)
							return;

						DepartmentImportQueueItem item = null;
						try
						{
							if (ea.Body.Length > 0)
								item = ObjectSerialization.Deserialize<DepartmentImportQueueItem>(Encoding.UTF8.GetString(ea.Body.ToArray()));
						}
						catch (Exception ex)
						{
							Logging.LogException(ex);
						}

						if (item == null || string.IsNullOrWhiteSpace(item.RunId))
						{
							await _departmentImportChannel.BasicNackAsync(ea.DeliveryTag, false, false);
							Logging.LogInfo("DepartmentImport: dropping an empty or unreadable queue delivery.");
							return;
						}

						try
						{
							await DepartmentImportQueueReceived.Invoke(item);
							await _departmentImportChannel.BasicAckAsync(ea.DeliveryTag, false);
						}
						catch (Exception ex)
						{
							// The nudge is only a start-latency optimisation: worker 47's sweep claims the run anyway.
							Logging.LogException(ex);
							await _departmentImportChannel.BasicNackAsync(ea.DeliveryTag, false, false);
						}
					};

					await _departmentImportChannel.BasicConsumeAsync(
							queue: RabbitConnection.SetQueueNameForEnv(ServiceBusConfig.DepartmentImportQueueName),
							autoAck: false,
							consumer: departmentImportConsumer);
				}
			}
		}

		private async Task DisposeChannelsAsync()
		{
			var channels = new[] { _channel, _callChannel, _unitLocationChannel, _personnelLocationChannel, _aiDispatchChannel, _departmentImportChannel };
			_channel = null;
			_callChannel = null;
			_unitLocationChannel = null;
			_personnelLocationChannel = null;
			_aiDispatchChannel = null;
			_departmentImportChannel = null;

			foreach (var channel in channels)
			{
				if (channel == null)
					continue;

				try
				{
					await channel.DisposeAsync();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}
		}

		public bool IsConnected()
		{
			if (_channel == null ||
				(CallQueueReceived != null && _callChannel == null) ||
				(UnitLocationEventQueueReceived != null && _unitLocationChannel == null) ||
				(PersonnelLocationEventQueueReceived != null && _personnelLocationChannel == null) ||
				(AiDispatchTriageQueueReceived != null && _aiDispatchChannel == null) ||
				(DepartmentImportQueueReceived != null && _departmentImportChannel == null))
				return false;

			return _channel.IsOpen &&
				(_callChannel?.IsOpen ?? true) &&
				(_unitLocationChannel?.IsOpen ?? true) &&
				(_personnelLocationChannel?.IsOpen ?? true) &&
				(_aiDispatchChannel?.IsOpen ?? true) &&
				(_departmentImportChannel?.IsOpen ?? true);
		}

		private async Task StartUnitLocationConsumer(string queueName)
		{
			var consumer = new AsyncEventingBasicConsumer(_unitLocationChannel);
			consumer.ReceivedAsync += async (model, ea) =>
			{
				if (ea == null)
					return;

				try
				{
					if (ea.Body.Length == 0)
						throw new InvalidOperationException("Unit location queue message body is empty.");

					var message = Encoding.UTF8.GetString(ea.Body.ToArray());
					var unitLocation = ObjectSerialization.Deserialize<UnitLocationEvent>(message)
						?? throw new InvalidOperationException("Unit location queue message could not be deserialized.");

					await UnitLocationEventQueueReceived.Invoke(unitLocation);
					await _unitLocationChannel.BasicAckAsync(ea.DeliveryTag, false);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);

					if (await RetryOrDeadLetterUnitLocationAsync(ea, ex))
						await _unitLocationChannel.BasicAckAsync(ea.DeliveryTag, false);
					else
						await _unitLocationChannel.BasicNackAsync(ea.DeliveryTag, false, true);
				}
			};

			await _unitLocationChannel.BasicConsumeAsync(
				queue: RabbitConnection.SetQueueNameForEnv(queueName),
				autoAck: false,
				consumer: consumer);
		}

		private async Task<bool> RetryOrDeadLetterUnitLocationAsync(BasicDeliverEventArgs ea, Exception exception)
		{
			var retryCount = GetRetryCount(ea.BasicProperties?.Headers);
			var maxRetryAttempts = Math.Max(0, UnitTrackingConfig.UnitLocationMaxRetryAttempts);
			var targetQueue = retryCount >= maxRetryAttempts
				? ServiceBusConfig.UnitLocationDeadQueueV2Name
				: ServiceBusConfig.UnitLocationRetryQueueV2Name;

			try
			{
				var connection = await RabbitConnection.CreateConnection(_clientName);
				if (connection == null)
					return false;

				var channelOptions = new CreateChannelOptions(true, true);
				await using var channel = await connection.CreateChannelAsync(channelOptions);
				var properties = new BasicProperties
				{
					DeliveryMode = DeliveryModes.Persistent,
					MessageId = ea.BasicProperties?.MessageId,
					Headers = new Dictionary<string, object>
					{
						["x-unitlocation-retry-count"] = retryCount + 1,
						["x-previous-error"] = exception.GetType().Name
					}
				};

				using var publishTimeout = new System.Threading.CancellationTokenSource(
					TimeSpan.FromSeconds(Math.Max(1, UnitTrackingConfig.QueuePublishTimeoutSeconds)));

				await channel.BasicPublishAsync(
					exchange: ServiceBusConfig.RabbbitExchange,
					routingKey: RabbitConnection.SetQueueNameForEnv(targetQueue),
					mandatory: true,
					basicProperties: properties,
					body: ea.Body,
					cancellationToken: publishTimeout.Token);

				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		private static int GetRetryCount(IDictionary<string, object> headers)
		{
			if (headers == null || !headers.TryGetValue("x-unitlocation-retry-count", out var value))
				return 0;

			switch (value)
			{
				case byte byteValue:
					return byteValue;
				case sbyte signedByteValue:
					return Math.Max(0, (int)signedByteValue);
				case short shortValue:
					return Math.Max(0, (int)shortValue);
				case int intValue:
					return Math.Max(0, intValue);
				case long longValue:
					return (int)Math.Max(0, Math.Min(int.MaxValue, longValue));
				case byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var parsed):
					return Math.Max(0, parsed);
				default:
					return int.TryParse(value.ToString(), out var converted) ? Math.Max(0, converted) : 0;
			}
		}

		private const string ExternalChatbotRetryHeader = "x-chatbot-native-retry-count";
		private const int ExternalChatbotMaxRetries = 5;

		private async Task<bool> RetryOrDeadLetterExternalChatbotAsync(BasicDeliverEventArgs delivery, Exception exception)
		{
			try
			{
				var retryCount = ExternalChatbotRetryCount(delivery.BasicProperties?.Headers);
				var targetQueue = retryCount >= ExternalChatbotMaxRetries
					? RabbitConnection.ExternalChatbotDeadQueueName : RabbitConnection.ExternalChatbotRetryQueueName;
				var connection = await RabbitConnection.CreateConnection(_clientName);
				if (connection == null || !connection.IsOpen) return false;

				using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
				// Confirmation tracking makes an unroutable mandatory publish or broker NACK throw.
				// Returning success means the broker confirmed the copy before the caller ACKs the original.
				await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), timeout.Token);
				await RabbitConnection.DeclareExternalChatbotRetryQueuesAsync(channel, timeout.Token);
				var properties = delivery.BasicProperties == null ? new BasicProperties() : new BasicProperties(delivery.BasicProperties);
				properties.DeliveryMode = DeliveryModes.Persistent;
				// The retry queue supplies its own delay; a dead-letter must not expire before inspection.
				properties.Expiration = null;
				properties.Headers = delivery.BasicProperties?.Headers == null
					? new Dictionary<string, object>() : new Dictionary<string, object>(delivery.BasicProperties.Headers);
				properties.Headers.Remove(Constants.PublishSequenceNumberHeader);
				properties.Headers[ExternalChatbotRetryHeader] = Math.Min(retryCount + 1, ExternalChatbotMaxRetries);
				properties.Headers["x-chatbot-native-error"] = exception.GetType().Name;

				await channel.BasicPublishAsync(exchange: string.Empty, routingKey: targetQueue, mandatory: true,
					basicProperties: properties, body: delivery.Body, cancellationToken: timeout.Token);
				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		private static int ExternalChatbotRetryCount(IDictionary<string, object> headers)
		{
			if (headers == null || !headers.TryGetValue(ExternalChatbotRetryHeader, out var value)) return 0;
			var text = value is byte[] bytes ? Encoding.UTF8.GetString(bytes)
				: Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
			if (!long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count)
				|| count < 0) return ExternalChatbotMaxRetries;
			return (int)Math.Min(count, ExternalChatbotMaxRetries);
		}

		/// <summary>Shared by every consumer in the process: a restart of the consumers must not forget what is being paged.</summary>
		private static readonly CallDeliveryGuard CallDeliveries = new CallDeliveryGuard();

		private static readonly int CallPlaceCount = Math.Clamp(DispatchDeliveryConfig.CallsInParallel, 1, 50);

		private static readonly SemaphoreSlim CallPlaces = new SemaphoreSlim(CallPlaceCount);

		/// <summary>
		/// Queues a call broadcast that reached nobody again, after a pause that grows with each try so a provider or database
		/// that is down for a few minutes does not use the tries up. The original stays unacknowledged meanwhile, so nothing is
		/// lost if the worker stops. False when it could not be queued: the original then goes back to the queue instead.
		/// </summary>
		private async Task<bool> RetryCallAsync(BasicDeliverEventArgs ea, CallQueueItem cqi, Exception failure)
		{
			var retries = GetRedeliveredCount(ea);
			if (retries >= DispatchDeliveryConfig.MaxBroadcastRetries)
			{
				Logging.LogError($"Call {cqi.Call?.CallId} broadcast failed {retries + 1} times and is dropped: nobody was paged.");
				return true;
			}

			await Task.Delay(CallRetryDelay(retries));

			try
			{
				var connection = await RabbitConnection.CreateConnection(_clientName);
				if (connection == null)
					return false;

				return await RabbitTimeouts.RunAsync(async cancellationToken =>
				{
					// Confirmed: the original is dropped on the strength of this copy.
					await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), cancellationToken);
					var props = new BasicProperties
					{
						DeliveryMode = DeliveryModes.Persistent,
						Expiration = "36000000",
						Headers = new Dictionary<string, object>
						{
							["x-redelivered-count"] = retries + 1,
							["x-previous-error"] = failure.GetType().Name
						}
					};

					await channel.BasicPublishAsync(exchange: ea.Exchange, routingKey: ea.RoutingKey, mandatory: true,
						basicProperties: props, body: ea.Body, cancellationToken: cancellationToken);
					return true;
				}, RabbitTimeouts.ConfirmedPublish, "call broadcast retry");
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		/// <summary>5, 10, 20, 40 seconds, then a minute.</summary>
		internal static TimeSpan CallRetryDelay(int retries) => TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Clamp(retries, 0, 10))));

		private static int GetRedeliveredCount(BasicDeliverEventArgs ea)
		{
			if (ea.BasicProperties?.Headers == null || !ea.BasicProperties.Headers.TryGetValue("x-redelivered-count", out var hdrVal))
				return 0;

			var text = hdrVal is byte[] bytes ? Encoding.UTF8.GetString(bytes) : hdrVal?.ToString();
			return int.TryParse(text, out var count) ? count : 0;
		}

		private async Task<bool> RetryQueueItem(BasicDeliverEventArgs ea, Exception mex)
		{
			try
			{
				int currentDeliveryCount = GetRedeliveredCount(ea);

				if (currentDeliveryCount >= 3)
					return true;

				var connection = await RabbitConnection.CreateConnection(_clientName);
				if (connection != null)
				{
					// await using to close the channel via DisposeAsync and release its channel number; the
					// synchronous Dispose() on a v7 IChannel skips the async close handshake and leaks channels.
					await using (var channel = await connection.CreateChannelAsync())
					{
						var props = new BasicProperties();
						props.DeliveryMode = DeliveryModes.Persistent;
						props.Expiration = "36000000";

						props.Headers = new Dictionary<string, object>();
						props.Headers.Add("x-redelivered-count", currentDeliveryCount + 1);
						props.Headers.Add("x-previous-error", string.IsNullOrWhiteSpace(mex.Message) ? "UnhandledError" : mex.Message.Substring(0, Math.Min(256, mex.Message.Length)));

						await channel.BasicPublishAsync(exchange: ea.Exchange,
									 routingKey: ea.RoutingKey,
									 mandatory: true,
									 basicProperties: props,
									 body: ea.Body);
					}

					return true;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return true; // Somethings really wrong, just don't retry.
			}

			return false;
		}
	}
}
