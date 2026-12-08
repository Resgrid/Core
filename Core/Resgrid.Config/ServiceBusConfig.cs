﻿namespace Resgrid.Config
{
	/// <summary>
	/// Service Bus specific values for both Azure and NATS
	/// </summary>
	public static class ServiceBusConfig
	{
#if DEBUG
		public static string CallBroadcastQueueName = "callbroadcasttest";
		public static string MessageBroadcastQueueName = "messagebroadcasttest";
		public static string NotificaitonBroadcastQueueName = "notificationbroadcasttest";
		public static string ShiftNotificationsQueueName = "shiftsnotificationstest";
		public static string EmailBroadcastQueueName = "emailbroadcasttest";
		public static string SystemQueueName = "systemtest";
		public static string PaymentQueueName = "paymenttest";
		public static string AuditQueueName = "audittest";
		public static string UnitLoactionQueueName = "unitlocationtest";
		public static string UnitLocationQueueV2Name = "unitlocation-v2test";
		public static string UnitLocationRetryQueueV2Name = "unitlocation-v2test.retry";
		public static string UnitLocationDeadQueueV2Name = "unitlocation-v2test.dead";
		public static string PersonnelLoactionQueueName = "personnellocationtest";
		public static string SecurityRefreshQueueName = "securityrefreshtest";
		public static string WorkflowQueueName = "workflowqueuetest";
		public static string ChatbotProcessingQueueName = "chatbotprocessingtest";
		public static string CommunicationTestQueueName = "communicationtesttest";
		public static string AiDispatchTriageQueueName = "aidispatchtriagetest";
		public static string DepartmentImportQueueName = "departmentimporttest";
#else
		public static string CallBroadcastQueueName = "callbroadcast";
		public static string MessageBroadcastQueueName = "messagebroadcast";
		public static string NotificaitonBroadcastQueueName = "notificationbroadcast";
		public static string ShiftNotificationsQueueName = "shiftsnotifications";
		public static string EmailBroadcastQueueName = "emailbroadcast";
		public static string SystemQueueName = "system";
		public static string PaymentQueueName = "payment";
		public static string AuditQueueName = "audit";
		public static string UnitLoactionQueueName = "unitlocation";
		public static string UnitLocationQueueV2Name = "unitlocation-v2";
		public static string UnitLocationRetryQueueV2Name = "unitlocation-v2.retry";
		public static string UnitLocationDeadQueueV2Name = "unitlocation-v2.dead";
		public static string PersonnelLoactionQueueName = "personnellocation";
		public static string SecurityRefreshQueueName = "securityrefresh";
		public static string WorkflowQueueName = "workflowqueue";
		public static string ChatbotProcessingQueueName = "chatbotprocessing";
		public static string CommunicationTestQueueName = "communicationtest";
		public static string AiDispatchTriageQueueName = "aidispatchtriage";
		public static string DepartmentImportQueueName = "departmentimport";
#endif

		#region RabbitMQ Bus Values
		public static string RabbitHostname = "rgdevinfaserver";
		public static string RabbitHostname2 = ""; // For 3 host cluster, node 2
		public static string RabbitHostname3 = ""; // For 3 host cluster, node 3
		public static string RabbitUsername = "";
		public static string RabbbitPassword = "";
		public static string RabbbitExchange = "";

		/// <summary>
		/// Ceiling for a single serialized message body, in bytes. Sits under the broker's
		/// max_message_size, which production reports as 16777216 (16MiB), leaving room to
		/// shed payload before the broker refuses it. A body over max_message_size isn't
		/// rejected cleanly, it closes the channel with a PRECONDITION_FAILED and takes the
		/// connection's in-flight work with it. Keep this below whatever the brokers are
		/// configured with; their config lives outside this repository.
		/// </summary>
		public static int MaxMessageSizeInBytes = 15 * 1024 * 1024;

		/// <summary>
		/// Longest one attempt to open the shared RabbitMQ connection to one host may take (TCP connect plus the AMQP
		/// handshake), and longest a publisher waits for another caller's attempt to finish. Writes publish after their
		/// database commit, so this caps how long a request can wait on a broker that is down. With fallback hosts the
		/// caller that does the connecting can wait this long once per configured host.
		/// </summary>
		public static int RabbitConnectTimeoutSeconds = 5;

		/// <summary>
		/// Longest one publish on an open connection may take (channel open, publish and channel close). Publishes that
		/// require a broker confirmation use the longer of this and UnitTrackingConfig.QueuePublishTimeoutSeconds.
		/// </summary>
		public static int RabbitPublishTimeoutSeconds = 5;

		/// <summary>
		/// After an attempt to connect to every host fails, publishers report failure at once for this many seconds
		/// instead of each trying to connect again. Messages with a durable path (an outbox) are retried from it;
		/// other messages are logged as not published. 0 turns the pause off.
		/// </summary>
		public static int RabbitUnavailableBackoffSeconds = 15;
		#endregion RabbitMQ Bus Values
	}

	public enum ServiceBusTypes
	{
		Azure,
		Rabbit
	}
}
