using Resgrid.Config;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Providers.Bus.Rabbit;
using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Resgrid.Providers.Bus
{
	public class OutboundEventProvider : IOutboundEventProvider
	{
		private readonly IEventAggregator _eventAggregator;
		private static ISignalrProvider _signalrProvider;
		private static IOutboundQueueProvider _outboundQueueProvider;
		private static RabbitTopicProvider _rabbitTopicProvider;

		public OutboundEventProvider(IEventAggregator eventAggregator, IOutboundQueueProvider outboundQueueProvider, ISignalrProvider signalrProvider)
		{
			_eventAggregator = eventAggregator;
			_outboundQueueProvider = outboundQueueProvider;
			_signalrProvider = signalrProvider;

			_eventAggregator.AddListener(unitStatusHandler);
			_eventAggregator.AddListener(unitTypeGroupAvailabilityHandler);
			_eventAggregator.AddListener(unitTypeDepartmentAvailabilityHandler);
			_eventAggregator.AddListener(userStaffingHandler);
			_eventAggregator.AddListener(userRoleGroupAvailabilityHandler);
			_eventAggregator.AddListener(userRoleDepartmentAvailabilityHandler);
			_eventAggregator.AddListener(personnelStatusChangedHandler);
			_eventAggregator.AddListener(userCreatedHandler);
			_eventAggregator.AddListener(userAssignedToGroupHandler);
			_eventAggregator.AddListener(calendarEventUpcomingHandler);
			_eventAggregator.AddListener(calendarEventAddedHandler);
			_eventAggregator.AddListener(calendarEventUpdatedHandler);
			_eventAggregator.AddListener(documentAddedHandler);
			_eventAggregator.AddListener(noteAddedHandler);
			_eventAggregator.AddListener(unitAddedHandler);
			_eventAggregator.AddListener(logAddedHandler);
			_eventAggregator.AddListener(resourceOrderAddedHandler);
			_eventAggregator.AddListener(workerHeartbeatHandler);
			_eventAggregator.AddListener(dListCheckHandler);
			_eventAggregator.AddListener(shiftTradeRequestedHandler);
			_eventAggregator.AddListener(shiftTradeRejectedEventHandler);
			_eventAggregator.AddListener(shiftTradeProposedEventHandler);
			_eventAggregator.AddListener(shiftTradeFilledEventHandler);
			_eventAggregator.AddListener(shiftRosterChangedEventHandler);
			_eventAggregator.AddListener(shiftCreatedEventHandler);
			_eventAggregator.AddListener(shiftUpdatedEventHandler);
			_eventAggregator.AddListener(shiftDaysAddedEventHandler);
			_eventAggregator.AddListener(auditEventHandler);
			_eventAggregator.AddListener(securityRefreshEventHandler);
			// Workforce & Business Operations plan Phase D (notification EventTypes 25-29).
			_eventAggregator.AddListener(certificationExpiringHandler);
			_eventAggregator.AddListener(certificationExpiredHandler);
			_eventAggregator.AddListener(certificationRoleRemovedHandler);
			_eventAggregator.AddListener(unitCertificationExpiringHandler);
			_eventAggregator.AddListener(unitCertificationExpiredHandler);

			// Topics (SignalR Integration)
			_eventAggregator.AddListener(personnelStatusChangedTopicHandler);
			_eventAggregator.AddListener(personnelStaffingChangedTopicHandler);
			_eventAggregator.AddListener(unitStatusTopicHandler);
			_eventAggregator.AddListener(callAddedTopicHandler);
			_eventAggregator.AddListener(callUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener<CallNumberChangedEvent>(CallNumberChangedHandlerAsync);
			_eventAggregator.AddListener(callClosedTopicHandler);
			_eventAggregator.AddListener(incidentCommandUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(personnelLocationUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(unitLocationUpdatedTopicHandler);
			_eventAggregator.AddListener(chatEventTopicHandler);
			_eventAggregator.AddAsyncListener(unitStatusAlertUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(unitActiveRolesUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(outstandingRequirementsUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(dispatcherDeskUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(dispatcherQueueUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(unitNavigationUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(recurringCallAlertsUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(aiDestinationAdviceUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(intakeConversationUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener(shiftRosterUpdatedTopicHandler);
			_eventAggregator.AddAsyncListener<DomainEventDispatchedEvent>(async message =>
			{
				if (message.ProducerSubsystem != "Checklists") return;
				if (_rabbitTopicProvider == null) _rabbitTopicProvider = new RabbitTopicProvider();
				if (!await _rabbitTopicProvider.ChecklistUpdated(message.DepartmentId, message.AggregateId))
					throw new InvalidOperationException("Checklist event delivery failed; the outbox will retry.");
			});
		}

		public Action<UnitStatusEvent> unitStatusHandler = async delegate (UnitStatusEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			int previousState = 0;
			if (message.PreviousStatus != null)
				previousState = message.PreviousStatus.UnitStateId;

			nqi.Type = (int)EventTypes.UnitStatusChanged;
			nqi.DepartmentId = message.DepartmentId;
			nqi.StateId = message.Status.UnitStateId;
			nqi.PreviousStateId = previousState;
			nqi.Value = message.Status.State.ToString();

			// Automated status changes (i.e. call dispatch auto-status) shouldn't generate user notifications,
			// only user-initiated changes do. SignalR still fires so connected clients stay current.
			if (!message.AutoGenerated)
				await _outboundQueueProvider.EnqueueNotification(nqi);

			try
			{
				await _signalrProvider.UnitStatusUpdated(message.DepartmentId, message.Status);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}
		};

		public Action<UnitStatusEvent> unitTypeGroupAvailabilityHandler = async delegate (UnitStatusEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			int previousState = 0;
			if (message.PreviousStatus != null)
				previousState = message.PreviousStatus.UnitStateId;

			nqi.Type = (int)EventTypes.UnitTypesInGroupAvailabilityAlert;
			nqi.DepartmentId = message.DepartmentId;
			nqi.StateId = message.Status.UnitStateId;
			nqi.PreviousStateId = previousState;
			nqi.Value = message.Status.State.ToString();
			nqi.UnitId = message.Status.UnitId;

			// Automated status changes don't generate availability alerts, only user-initiated changes do.
			if (!message.AutoGenerated)
				await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<UnitStatusEvent> unitTypeDepartmentAvailabilityHandler = async delegate (UnitStatusEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			int previousState = 0;
			if (message.PreviousStatus != null)
				previousState = message.PreviousStatus.UnitStateId;

			nqi.Type = (int)EventTypes.UnitTypesInDepartmentAvailabilityAlert;
			nqi.DepartmentId = message.DepartmentId;
			nqi.StateId = message.Status.UnitStateId;
			nqi.PreviousStateId = previousState;
			nqi.Value = message.Status.State.ToString();
			nqi.UnitId = message.Status.UnitId;

			// Automated status changes don't generate availability alerts, only user-initiated changes do.
			if (!message.AutoGenerated)
				await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<UserStaffingEvent> userStaffingHandler = async delegate (UserStaffingEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			int previousStaffing = 0;
			if (message.PreviousStaffing != null)
				previousStaffing = message.PreviousStaffing.UserStateId;

			nqi.Type = (int)EventTypes.PersonnelStaffingChanged;
			nqi.DepartmentId = message.DepartmentId;
			nqi.StateId = message.Staffing.UserStateId;
			nqi.PreviousStateId = previousStaffing;
			nqi.Value = message.Staffing.State.ToString();
			nqi.UserId = message.Staffing.UserId;

			// Automated staffing changes (i.e. scheduled department staffing reset) shouldn't generate
			// user notifications, only user-initiated changes do.
			if (!message.AutoGenerated)
				await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<UserStaffingEvent> userRoleGroupAvailabilityHandler = async delegate (UserStaffingEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			int previousStaffing = 0;
			if (message.PreviousStaffing != null)
				previousStaffing = message.PreviousStaffing.UserStateId;

			nqi.Type = (int)EventTypes.RolesInGroupAvailabilityAlert;
			nqi.DepartmentId = message.DepartmentId;
			nqi.StateId = message.Staffing.UserStateId;
			nqi.PreviousStateId = previousStaffing;
			//nqi.Value = message.Staffing.State.ToString();
			nqi.Value = message.Staffing.UserStateId.ToString();
			nqi.UserId = message.Staffing.UserId;

			// Automated staffing changes don't generate availability alerts, only user-initiated changes do.
			if (!message.AutoGenerated)
				await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<UserStaffingEvent> userRoleDepartmentAvailabilityHandler = async delegate (UserStaffingEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			int previousStaffing = 0;
			if (message.PreviousStaffing != null)
				previousStaffing = message.PreviousStaffing.UserStateId;

			nqi.Type = (int)EventTypes.RolesInDepartmentAvailabilityAlert;
			nqi.DepartmentId = message.DepartmentId;
			nqi.StateId = message.Staffing.UserStateId;
			nqi.PreviousStateId = previousStaffing;
			//nqi.Value = message.Staffing.State.ToString();
			nqi.Value = message.Staffing.UserStateId.ToString();
			nqi.UserId = message.Staffing.UserId;

			// Automated staffing changes don't generate availability alerts, only user-initiated changes do.
			// SignalR still fires so connected clients stay current.
			if (!message.AutoGenerated)
				await _outboundQueueProvider.EnqueueNotification(nqi);

			await _signalrProvider.PersonnelStaffingUpdated(message.Staffing.DepartmentId, message.Staffing);
		};

		public Action<UserStatusEvent> personnelStatusChangedHandler = async delegate (UserStatusEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			int previousStatus = 0;
			if (message.PreviousStatus != null)
				previousStatus = message.PreviousStatus.ActionLogId;

			nqi.Type = (int)EventTypes.PersonnelStatusChanged;
			nqi.DepartmentId = message.DepartmentId;
			nqi.StateId = message.Status.ActionLogId;
			nqi.PreviousStateId = previousStatus;
			nqi.Value = message.Status.ActionTypeId.ToString();

			// Automated status changes (i.e. scheduled department status reset) shouldn't generate
			// user notifications, only user-initiated changes do. SignalR still fires so connected clients stay current.
			if (!message.AutoGenerated)
				await _outboundQueueProvider.EnqueueNotification(nqi);

			await _signalrProvider.PersonnelStatusUpdated(message.Status.DepartmentId, message.Status);
		};

		public Action<UserCreatedEvent> userCreatedHandler = async delegate (UserCreatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.UserCreated;
			nqi.DepartmentId = message.DepartmentId;
			nqi.UserId = message.User.UserId;
			nqi.Value = message.User.UserId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<UserAssignedToGroupEvent> userAssignedToGroupHandler = async delegate (UserAssignedToGroupEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			int previousGroup = 0;
			if (message.PreviousGroup != null)
				previousGroup = message.PreviousGroup.DepartmentGroupId;

			nqi.Type = (int)EventTypes.UserAssignedToGroup;
			nqi.DepartmentId = message.DepartmentId;
			nqi.UserId = message.UserId;
			nqi.GroupId = message.Group.DepartmentGroupId;
			nqi.PreviousGroupId = previousGroup;
			nqi.Value = message.UserId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<CalendarEventUpcomingEvent> calendarEventUpcomingHandler = async delegate (CalendarEventUpcomingEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.CalendarEventUpcoming;
			nqi.DepartmentId = message.DepartmentId;
			nqi.ItemId = message.Item.CalendarItemId;
			nqi.Value = message.Item.CalendarItemId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		// Phase D certification notifications. Value carries the rendering facts (type name, expiry, days, subject) so
		// the notification message never has to re-read a protected record; the holder / unit ride UserId / UnitId for
		// group resolution (EventOptions.GroupEvents).
		public static string CertValue(string typeName, DateTime? expiresOn, int days, string subject)
			=> string.Join("|", (typeName ?? string.Empty).Replace("|", "/"), expiresOn?.ToString("yyyy-MM-dd") ?? string.Empty, days.ToString(System.Globalization.CultureInfo.InvariantCulture), (subject ?? string.Empty).Replace("|", "/"));

		public Action<CertificationExpiringEvent> certificationExpiringHandler = async delegate (CertificationExpiringEvent message)
		{
			if (message?.Certification == null) return;
			await _outboundQueueProvider.EnqueueNotification(new NotificationItem
			{
				Type = (int)EventTypes.CertificationExpiring, DepartmentId = message.DepartmentId, ItemId = message.Certification.PersonnelCertificationId,
				UserId = message.Certification.UserId, Value = CertValue(message.TypeName, message.Certification.ExpiresOn, message.DaysUntilExpiry, null)
			});
		};

		public Action<CertificationExpiredEvent> certificationExpiredHandler = async delegate (CertificationExpiredEvent message)
		{
			if (message?.Certification == null) return;
			await _outboundQueueProvider.EnqueueNotification(new NotificationItem
			{
				Type = (int)EventTypes.CertificationExpired, DepartmentId = message.DepartmentId, ItemId = message.Certification.PersonnelCertificationId,
				UserId = message.Certification.UserId, Value = CertValue(message.TypeName, message.Certification.ExpiresOn, 0, null)
			});
		};

		public Action<CertificationRoleRemovedEvent> certificationRoleRemovedHandler = async delegate (CertificationRoleRemovedEvent message)
		{
			if (message == null) return;
			await _outboundQueueProvider.EnqueueNotification(new NotificationItem
			{
				Type = (int)EventTypes.CertificationRoleRemoved, DepartmentId = message.DepartmentId, ItemId = message.PersonnelRoleId,
				UserId = message.UserId, Value = CertValue(message.TypeName, message.ExpiresOn, 0, message.RoleName)
			});
		};

		public Action<UnitCertificationExpiringEvent> unitCertificationExpiringHandler = async delegate (UnitCertificationExpiringEvent message)
		{
			if (message?.Certification == null) return;
			await _outboundQueueProvider.EnqueueNotification(new NotificationItem
			{
				Type = (int)EventTypes.UnitCertificationExpiring, DepartmentId = message.DepartmentId, ItemId = message.Certification.UnitCertificationId,
				UnitId = message.Certification.UnitId, Value = CertValue(message.TypeName, message.Certification.ExpiresOn, message.DaysUntilExpiry, message.UnitName)
			});
		};

		public Action<UnitCertificationExpiredEvent> unitCertificationExpiredHandler = async delegate (UnitCertificationExpiredEvent message)
		{
			if (message?.Certification == null) return;
			await _outboundQueueProvider.EnqueueNotification(new NotificationItem
			{
				Type = (int)EventTypes.UnitCertificationExpired, DepartmentId = message.DepartmentId, ItemId = message.Certification.UnitCertificationId,
				UnitId = message.Certification.UnitId, Value = CertValue(message.TypeName, message.Certification.ExpiresOn, 0, message.UnitName)
			});
		};

		public Action<CalendarEventAddedEvent> calendarEventAddedHandler = async delegate (CalendarEventAddedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.CalendarEventAdded;
			nqi.DepartmentId = message.DepartmentId;
			nqi.ItemId = message.Item.CalendarItemId;
			nqi.Value = message.Item.CalendarItemId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<CalendarEventUpdatedEvent> calendarEventUpdatedHandler = async delegate (CalendarEventUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.CalendarEventUpdated;
			nqi.DepartmentId = message.DepartmentId;
			nqi.ItemId = message.Item.CalendarItemId;
			nqi.Value = message.Item.CalendarItemId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<DocumentAddedEvent> documentAddedHandler = async delegate (DocumentAddedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.DocumentAdded;
			nqi.DepartmentId = message.DepartmentId;
			nqi.ItemId = message.Document.DocumentId;
			nqi.Value = message.Document.DocumentId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<NoteAddedEvent> noteAddedHandler = async delegate (NoteAddedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.NoteAdded;
			nqi.DepartmentId = message.DepartmentId;
			nqi.ItemId = message.Note.NoteId;
			nqi.Value = message.Note.NoteId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<UnitAddedEvent> unitAddedHandler = async delegate (UnitAddedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.UnitAdded;
			nqi.DepartmentId = message.DepartmentId;
			nqi.UnitId = message.Unit.UnitId;
			nqi.Value = message.Unit.UnitId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<LogAddedEvent> logAddedHandler = async delegate (LogAddedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.LogAdded;
			nqi.DepartmentId = message.DepartmentId;
			nqi.ItemId = message.Log.LogId;
			nqi.Value = message.Log.LogId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<ResourceOrderAddedEvent> resourceOrderAddedHandler = async delegate (ResourceOrderAddedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.ResourceOrderAdded;
			nqi.DepartmentId = message.Order.DepartmentId;
			nqi.ItemId = message.Order.ResourceOrderId;
			nqi.Value = message.Order.ResourceOrderId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<ShiftTradeRequestedEvent> shiftTradeRequestedHandler = async delegate (ShiftTradeRequestedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			var item = new ShiftQueueItem();
			item.DepartmentId = message.DepartmentId;
			item.ShiftSignupTradeId = message.ShiftSignupTradeId;
			item.DepartmentNumber = message.DepartmentNumber;
			item.Type = (int)ShiftQueueTypes.TradeRequested;

			await _outboundQueueProvider.EnqueueShiftNotification(item);
		};

		public Action<ShiftTradeRejectedEvent> shiftTradeRejectedEventHandler = async delegate (ShiftTradeRejectedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			var item = new ShiftQueueItem();
			item.DepartmentId = message.DepartmentId;
			item.ShiftSignupTradeId = message.ShiftSignupTradeId;
			item.DepartmentNumber = message.DepartmentNumber;
			item.Type = (int)ShiftQueueTypes.TradeRejected;
			item.SourceUserId = message.UserId;

			await _outboundQueueProvider.EnqueueShiftNotification(item);
		};

		public Action<ShiftTradeProposedEvent> shiftTradeProposedEventHandler = async delegate (ShiftTradeProposedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			var item = new ShiftQueueItem();
			item.DepartmentId = message.DepartmentId;
			item.ShiftSignupTradeId = message.ShiftSignupTradeId;
			item.DepartmentNumber = message.DepartmentNumber;
			item.Type = (int)ShiftQueueTypes.TradeProposed;
			item.SourceUserId = message.UserId;

			await _outboundQueueProvider.EnqueueShiftNotification(item);
		};

		public Action<ShiftTradeFilledEvent> shiftTradeFilledEventHandler = async delegate (ShiftTradeFilledEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			var item = new ShiftQueueItem();
			item.DepartmentId = message.DepartmentId;
			item.ShiftSignupTradeId = message.ShiftSignupTradeId;
			item.DepartmentNumber = message.DepartmentNumber;
			item.Type = (int)ShiftQueueTypes.TradeFilled;
			item.SourceUserId = message.UserId;

			await _outboundQueueProvider.EnqueueShiftNotification(item);
		};

		public Action<ShiftRosterChangedEvent> shiftRosterChangedEventHandler = async delegate (ShiftRosterChangedEvent message)
		{
			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			var item = new ShiftQueueItem();
			item.DepartmentId = message.DepartmentId;
			item.DepartmentNumber = message.DepartmentNumber;
			item.Type = (int)message.ChangeType;
			item.ShiftId = message.ShiftId;
			item.ShiftSignupId = message.ShiftSignupId;
			item.ShiftSignupTradeId = message.ShiftSignupTradeId;
			item.SourceUserId = message.UserId;
			item.WorkshiftDayId = message.WorkshiftDayId;
			item.UserIds = message.UserIds;

			// A cancelled trade is deleted before the worker runs: it needs the requester apart from who cancelled it.
			if (message.ChangeType == ShiftQueueTypes.TradeCancelled)
			{
				item.SourceUserId = message.SourceUserId;
				item.ActingUserId = message.UserId;
			}

			await _outboundQueueProvider.EnqueueShiftNotification(item);
		};

		public Action<ShiftCreatedEvent> shiftCreatedEventHandler = async delegate (ShiftCreatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			var item = new ShiftQueueItem();
			item.DepartmentId = message.DepartmentId;
			item.DepartmentNumber = message.DepartmentNumber;
			item.ShiftId = message.Item.ShiftId;
			item.Type = (int)ShiftQueueTypes.ShiftCreated;

			await _outboundQueueProvider.EnqueueShiftNotification(item);
		};

		public Action<ShiftUpdatedEvent> shiftUpdatedEventHandler = async delegate (ShiftUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			var item = new ShiftQueueItem();
			item.DepartmentId = message.DepartmentId;
			item.DepartmentNumber = message.DepartmentNumber;
			item.ShiftId = message.Item.ShiftId;
			item.Type = (int)ShiftQueueTypes.ShiftUpdated;

			await _outboundQueueProvider.EnqueueShiftNotification(item);
		};

		public Action<ShiftDaysAddedEvent> shiftDaysAddedEventHandler = async delegate (ShiftDaysAddedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			var item = new ShiftQueueItem();
			item.DepartmentId = message.DepartmentId;
			item.DepartmentNumber = message.DepartmentNumber;
			item.ShiftId = message.Item.ShiftId;
			item.Type = (int)ShiftQueueTypes.ShiftDaysAdded;

			await _outboundQueueProvider.EnqueueShiftNotification(item);
		};

		private static async Task CallNumberChangedHandlerAsync(CallNumberChangedEvent message)
		{
			_rabbitTopicProvider ??= new RabbitTopicProvider();
			var identity = FormattableString.Invariant($"{message.JobId:N}:{message.CallId}");
			var eventId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
			if (!await _rabbitTopicProvider.CallUpdated(message.DepartmentId, message.CallId, eventId))
				throw new InvalidOperationException($"Call number update delivery failed for department {message.DepartmentId}, call {message.CallId}.");
		}

		private Action<AuditEvent> auditEventHandler = async delegate (AuditEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			await _outboundQueueProvider.EnqueueAuditEvent(message);
		};

		private Action<SecurityRefreshEvent> securityRefreshEventHandler = async delegate (SecurityRefreshEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (_outboundQueueProvider == null)
				_outboundQueueProvider = new OutboundQueueProvider();

			await _outboundQueueProvider.EnqueueSecurityRefreshEvent(message);
		};

		#region Topic Based Events
		public Action<DepartmentSettingsChangedEvent> departmentSettingsChangedHandler = async delegate (DepartmentSettingsChangedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			var nqi = new NotificationItem();

			nqi.Type = (int)EventTypes.DepartmentSettingsChanged;
			nqi.DepartmentId = message.DepartmentId;
			nqi.ItemId = message.DepartmentId;
			nqi.Value = message.DepartmentId.ToString();

			await _outboundQueueProvider.EnqueueNotification(nqi);
		};

		public Action<WorkerHeartbeatEvent> workerHeartbeatHandler = async delegate (WorkerHeartbeatEvent message)
		{

		};

		public Action<DistributionListCheckEvent> dListCheckHandler = async delegate (DistributionListCheckEvent message)
		{

		};

		public Action<UserStatusEvent> personnelStatusChangedTopicHandler = async delegate (UserStatusEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			_rabbitTopicProvider.PersonnelStatusChanged(message);
		};


		public Action<UserStaffingEvent> personnelStaffingChangedTopicHandler = async delegate (UserStaffingEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			_rabbitTopicProvider.PersonnelStaffingChanged(message);
		};

		public Action<UnitStatusEvent> unitStatusTopicHandler = async delegate (UnitStatusEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			_rabbitTopicProvider.UnitStatusChanged(message);
		};

		public Action<CallAddedEvent> callAddedTopicHandler = async delegate (CallAddedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			_rabbitTopicProvider.CallAdded(message);
		};

		public Action<CallUpdatedEvent> callUpdatedTopicHandler = async delegate (CallUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			_rabbitTopicProvider.CallUpdated(message);
		};

		public Action<IncidentCommandUpdatedEvent> incidentCommandUpdatedTopicHandler = async delegate (IncidentCommandUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			_rabbitTopicProvider.IncidentCommandUpdated(message);
		};

		public Func<UnitStatusAlertUpdatedEvent, Task> unitStatusAlertUpdatedTopicHandler = async delegate (UnitStatusAlertUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			await _rabbitTopicProvider.UnitStatusAlertUpdated(message.DepartmentId, message.UnitId);
		};

		public Func<UnitActiveRolesUpdatedEvent, Task> unitActiveRolesUpdatedTopicHandler = async delegate (UnitActiveRolesUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.UnitActiveRolesUpdated(message.DepartmentId, message.UnitId))
				Framework.Logging.LogError($"Unable to publish the unit active roles realtime update for department {message.DepartmentId}.");
		};

		public Func<UnitNavigationUpdatedEvent, Task> unitNavigationUpdatedTopicHandler = async delegate (UnitNavigationUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.UnitNavigationUpdated(message.DepartmentId, message.UnitId, message.Payload))
				Framework.Logging.LogError($"Unable to publish the unit navigation realtime update for department {message.DepartmentId}.");
		};

		/// <summary>EventingTypes 18: a call's Enhanced AI destination advice changed (ids and state only).</summary>
		public Func<AiDestinationAdviceUpdatedEvent, Task> aiDestinationAdviceUpdatedTopicHandler = async delegate (AiDestinationAdviceUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.AiDestinationAdviceUpdated(message.DepartmentId, message.CallId, message.Payload))
				Framework.Logging.LogError($"Unable to publish the AI destination advice realtime update for department {message.DepartmentId}.");
		};

		/// <summary>EventingTypes 21: an intake SMS conversation changed (ids, state and handler only; never the text or the texter's number).</summary>
		public Func<IntakeConversationUpdatedEvent, Task> intakeConversationUpdatedTopicHandler = async delegate (IntakeConversationUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.IntakeConversationUpdated(message.DepartmentId, message.CallId, message.Payload))
				Framework.Logging.LogError($"Unable to publish the intake conversation realtime update for department {message.DepartmentId}.");
		};

		/// <summary>EventingTypes 22: a shift roster changed (ids, local day and a change code only; never names). Clients refetch the day.</summary>
		public Func<ShiftRosterUpdatedEvent, Task> shiftRosterUpdatedTopicHandler = async delegate (ShiftRosterUpdatedEvent message)
		{
			if (message == null || message.DepartmentId <= 0)
				return;

			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.ShiftRosterUpdated(message.DepartmentId, message.ItemId, message.ToPayload()))
				Framework.Logging.LogError($"Unable to publish the shift roster realtime update for department {message.DepartmentId}.");
		};

		public Func<RecurringCallAlertsUpdatedEvent, Task> recurringCallAlertsUpdatedTopicHandler = async delegate (RecurringCallAlertsUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.RecurringCallAlertsUpdated(message.DepartmentId, message.RecurringCallId, message.Payload))
				Framework.Logging.LogError($"Unable to publish the recurring call alerts realtime update for department {message.DepartmentId}.");
		};

		// Dispatcher desk (M0324): ids and states only, never message content; clients refetch through v4 DispatcherDesk.
		public Func<DispatcherDeskUpdatedEvent, Task> dispatcherDeskUpdatedTopicHandler = async delegate (DispatcherDeskUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.DispatcherDeskUpdated(message.DepartmentId, message.UserId, message.Payload))
				Framework.Logging.LogError($"Unable to publish the dispatcher desk realtime update for department {message.DepartmentId}.");
		};

		public Func<DispatcherQueueUpdatedEvent, Task> dispatcherQueueUpdatedTopicHandler = async delegate (DispatcherQueueUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.DispatcherQueueUpdated(message.DepartmentId, message.DispatcherQueueItemId, message.Payload))
				Framework.Logging.LogError($"Unable to publish the dispatcher queue realtime update for department {message.DepartmentId}.");
		};

		public Func<OutstandingRequirementsUpdatedEvent, Task> outstandingRequirementsUpdatedTopicHandler = async delegate (OutstandingRequirementsUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			await _rabbitTopicProvider.OutstandingRequirementsUpdated(message.DepartmentId, message.CallId, message.Payload);
		};

		public Action<ChatEventRaised> chatEventTopicHandler = async delegate (ChatEventRaised message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			await _rabbitTopicProvider.ChatEventOccurred(message);
		};

		public Action<CallClosedEvent> callClosedTopicHandler = async delegate (CallClosedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			_rabbitTopicProvider.CallClosed(message);
		};

		public Func<PersonnelLocationUpdatedEvent, Task> personnelLocationUpdatedTopicHandler = async delegate (PersonnelLocationUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.PersonnelLocationUnidatedChanged(message))
				Framework.Logging.LogError($"Unable to publish the Personnel location realtime update for department {message.DepartmentId}.");
		};

		public Func<UnitLocationUpdatedEvent, Task> unitLocationUpdatedTopicHandler = async delegate (UnitLocationUpdatedEvent message)
		{
			if (_rabbitTopicProvider == null)
				_rabbitTopicProvider = new RabbitTopicProvider();

			if (!await _rabbitTopicProvider.UnitLocationUpdatedChanged(message))
				Framework.Logging.LogError($"Unable to publish the Unit location realtime update for department {message.DepartmentId}.");
		};
		#endregion Topic Based Events
	}
}
