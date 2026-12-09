using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using Resgrid.Workers.Framework.Workers.Notification;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac;

namespace Resgrid.Workers.Framework.Logic
{
	public class NotificationBroadcastLogic
	{
		public static async Task<bool> ProcessNotificationItem(NotificationItem ni, string messageId, string body,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			// Own scope per message: root-scope services would share the process-wide root unit of work.
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();

			if (ni?.Type == (int)EventTypes.ModerationRequestCompleted)
			{
				var moderationService = scope.Resolve<IModerationService>();
				await moderationService.NotifyReportersAsync(ni.Value, cancellationToken);
				return true;
			}

			if (ni?.Type == (int)EventTypes.RecordReturnedForCorrection)
			{
				// Records notification 31 is author-targeted (RMS plan section 4.7); it bypasses the department
				// notification settings pipeline below, which is why the type stays [NotMapped].
				var recordsNotificationService = scope.Resolve<IRecordsNotificationService>();
				await recordsNotificationService.NotifyReturnedForCorrectionAsync(ni.DepartmentId, ni.Value, cancellationToken);
				return true;
			}

			if (ni?.Type == (int)EventTypes.RecordReviewOverdue)
			{
				// Records notification 32 (RMS-3, worker 42): targeted at whoever the obligation rests with, so it
				// bypasses the department settings pipeline like 31 and 33. Value is "{recordId}|{obligation}" —
				// a record id never contains a pipe, so the split is unambiguous.
				var parts = (ni.Value ?? string.Empty).Split('|');
				var obligation = parts.Length > 1 && int.TryParse(parts[1], out var parsed) ? (RmsRecordObligation)parsed : RmsRecordObligation.Review;
				var recordsNotificationService = scope.Resolve<IRecordsNotificationService>();
				await recordsNotificationService.NotifyObligationOverdueAsync(ni.DepartmentId, parts[0], obligation, cancellationToken);
				return true;
			}

			if (ni?.Type == (int)EventTypes.DepartmentImportRunFinished)
			{
				// Department Import notice 50: targeted at the workspace owner (registry section 4A), so it bypasses the
				// department settings pipeline below like the Records notices.
				await scope.Resolve<IDepartmentImportNotificationService>().DeliverRunNoticeAsync(ni.DepartmentId, ni.Value, cancellationToken);
				return true;
			}

			if (ni?.Type == (int)EventTypes.DepartmentImportSupportMessage)
			{
				// Department Import notice 51: a support message, suggestion or request status change for the workspace owner.
				await scope.Resolve<IDepartmentImportNotificationService>().DeliverSupportNoticeAsync(ni.DepartmentId, ni.Value, cancellationToken);
				return true;
			}

			if (ni?.Type == (int)EventTypes.RecordSubmissionRejected)
			{
				// Records notification 33 (RMS-2): the destination rejected the author's incident report; author-targeted like 31.
				var recordsNotificationService = scope.Resolve<IRecordsNotificationService>();
				await recordsNotificationService.NotifySubmissionRejectedAsync(ni.DepartmentId, ni.Value, cancellationToken);
				return true;
			}

			if (ni != null)
			{
				var _notificationService = scope.Resolve<INotificationService>();
				var _communicationService = scope.Resolve<ICommunicationService>();
				var _departmentsService = scope.Resolve<IDepartmentsService>();
				var _userProfileService = scope.Resolve<IUserProfileService>();
				var _departmentSettingsService = scope.Resolve<IDepartmentSettingsService>();
				var _calendarService = scope.Resolve<ICalendarService>();
				var _textResponsePromptService = scope.Resolve<ITextResponsePromptService>();

				var item = new ProcessedNotification();

				if (ni.DepartmentId != 0)
					item.DepartmentId = ni.DepartmentId;
				else
					item.DepartmentId = await _notificationService.GetDepartmentIdForTypeAsync(ni);

				if (ConfigHelper.CanTransmit(item.DepartmentId))
				{
					item.Type = (EventTypes)ni.Type;
					item.Value = ni.Value;
					item.MessageId = messageId;

					if (!String.IsNullOrWhiteSpace(body))
						item.Data = body;
					else
						item.Data = ObjectSerialization.Serialize(ni);

					item.ItemId = ni.ItemId;

					var queueItem = new NotificationQueueItem();
					queueItem.Department = await _departmentsService.GetDepartmentByIdAsync(item.DepartmentId, false);
					queueItem.DepartmentTextNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(item.DepartmentId);
					queueItem.NotificationSettings = await _notificationService.GetNotificationsByDepartmentAsync(item.DepartmentId);
					queueItem.Profiles = await _userProfileService.GetAllProfilesForDepartmentAsync(item.DepartmentId);

					queueItem.Notifications = new List<ProcessedNotification>();
					queueItem.Notifications.Add(item);

					var notificaitons = await _notificationService.ProcessNotificationsAsync(queueItem.Notifications, queueItem.NotificationSettings);
					if (notificaitons != null)
					{
						foreach (var notification in notificaitons)
						{
							var text = await _notificationService.GetMessageForTypeAsync(notification);
							CalendarItem rsvpItem = null;
							if (notification.Type == EventTypes.CalendarEventAdded
								|| notification.Type == EventTypes.CalendarEventUpcoming
								|| notification.Type == EventTypes.CalendarEventUpdated)
							{
								try
								{
									var calendarItem = await _calendarService.GetCalendarItemByIdAsync(notification.ItemId);
									if (calendarItem?.SignupType == (int)CalendarItemSignupTypes.RSVP)
									{
										rsvpItem = calendarItem;
										text += Resgrid.Services.CalendarRsvpLinks.TextReplySuffix;
									}
								}
								catch (Exception ex)
								{
									Logging.LogException(ex);
								}
							}

							if (!String.IsNullOrWhiteSpace(text))
							{
								foreach (var user in notification.Users)
								{
									if (queueItem.Profiles.ContainsKey(user))
									{
										var profile = queueItem.Profiles[user];

										if (!_notificationService.AllowToSendViaSms(notification.Type))
											profile.SendNotificationSms = false;

										var sent = rsvpItem != null
											? await _communicationService.SendCalendarRsvpNotificationAsync(rsvpItem, user, text, queueItem.DepartmentTextNumber, queueItem.Department, "Notification", profile)
											: await _communicationService.SendNotificationAsync(user, notification.DepartmentId, text, queueItem.DepartmentTextNumber, queueItem.Department, "Notification", profile);
										if (sent && rsvpItem != null)
										{
											try
											{
												await _textResponsePromptService.RecordCalendarRsvpPromptAsync(rsvpItem, user);
											}
											catch (Exception ex)
											{
												Logging.LogException(ex);
											}
										}
									}
								}
							}
						}
					}
				}

				_notificationService = null;
				_communicationService = null;
				_departmentsService = null;
				_userProfileService = null;
				_departmentSettingsService = null;
				_calendarService = null;
				_textResponsePromptService = null;
			}

			return true;
		}
	}
}
