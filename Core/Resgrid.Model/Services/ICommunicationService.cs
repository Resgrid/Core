using Resgrid.Model.Events;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Interface ICommunicationService
	/// </summary>
	public interface ICommunicationService
	{
		/// <summary>
		/// Sends the message asynchronous.
		/// </summary>
		/// <param name="message">The message.</param>
		/// <param name="sendersName">Name of the senders.</param>
		/// <param name="departmentNumber">The department number.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="profile">The profile.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> SendMessageAsync(Message message, string sendersName, string departmentNumber, int departmentId,
			UserProfile profile = null, Department department = null);

		/// <summary>
		/// Sends the call asynchronous.
		/// </summary>
		/// <param name="call">The call.</param>
		/// <param name="dispatch">The dispatch.</param>
		/// <param name="departmentNumber">The department number.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="profile">The profile.</param>
		/// <param name="address">The address.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> SendCallAsync(Call call, CallDispatch dispatch, string departmentNumber, int departmentId,
			UserProfile profile = null, string address = null);

		/// <summary>
		/// <see cref="SendCallAsync"/> on <paramref name="channels"/> only, telling what came of it, so that a broadcast can send
		/// each channel on its own and try a failed one again. Failed when any of the channels failed. An exception means
		/// nothing was sent.
		/// </summary>
		Task<DispatchSendOutcome> SendCallChannelsAsync(Call call, CallDispatch dispatch, string departmentNumber, int departmentId,
			DispatchRenotifyChannels channels, UserProfile profile = null, string address = null);

		/// <summary><see cref="SendUnitCallAsync"/>, telling whether the push was accepted.</summary>
		Task<DispatchSendOutcome> SendUnitCallPushAsync(Call call, CallDispatchUnit dispatch, string address = null);

		/// <summary>
		/// Sends the unit call asynchronous.
		/// </summary>
		/// <param name="call">The call.</param>
		/// <param name="dispatch">The dispatch.</param>
		/// <param name="departmentNumber">The department number.</param>
		/// <param name="address">The address.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> SendUnitCallAsync(Call call, CallDispatchUnit dispatch, string departmentNumber,
			string address = null);

		/// <summary>
		/// Re-sends a dispatch a member has not acknowledged, titled as reminder <paramref name="attempt"/> of
		/// <paramref name="maxAttempts"/>, on each of <paramref name="channels"/> (push, text message, email, voice call, chat
		/// platform). The member's eligibility, channel preferences and verified contacts, and the ADP egress view, apply as for
		/// the dispatch. <paramref name="call"/> should carry its Department and CallPriority; <paramref name="departmentNumber"/>
		/// is the department's text number, used by text message and voice. Which channels a department may use is decided by the
		/// caller (<see cref="DispatchRenotifyConfig.GetEffectiveChannels"/>). True when any channel sent.
		/// </summary>
		Task<bool> SendCallRenotificationAsync(Call call, string userId, int attempt, int maxAttempts, DispatchRenotifyChannels channels,
			UserProfile profile = null, string address = null, string departmentNumber = null);

		/// <summary>
		/// Re-sends a dispatch a unit has not acknowledged to the unit apps, titled as reminder <paramref name="attempt"/> of
		/// <paramref name="maxAttempts"/>. Push is the only unit channel. True when the push was sent.
		/// </summary>
		Task<bool> SendUnitCallRenotificationAsync(Call call, CallDispatchUnit dispatch, int attempt, int maxAttempts, DispatchRenotifyChannels channels,
			string address = null);

		/// <summary>
		/// Sends a cancellation notification for a call dispatch to a user.
		/// </summary>
		Task<bool> SendCancelCallAsync(Call call, CallDispatch dispatch, string departmentNumber, int departmentId,
			UserProfile profile = null, string address = null);

		/// <summary>
		/// Sends a cancellation notification for a call dispatch to a unit.
		/// </summary>
		Task<bool> SendCancelUnitCallAsync(Call call, CallDispatchUnit dispatch, string departmentNumber,
			string address = null);

		/// <summary>
		/// Tells a person a call they were on has been closed: SMS and email per their preferences, push to the
		/// Responder app and/or the Incident Command app (event code "C{callId}"), and chat. The text names the call
		/// through its notification-safe view and the close state only; the closing notes are never sent.
		/// </summary>
		Task<bool> SendCallClosedAsync(Call call, string userId, int departmentId, string departmentNumber, Department department,
			UserProfile profile = null, bool sendToResponderApp = true, bool sendToICApp = false);

		/// <summary>
		/// Tells a unit's device that a call it was on has been closed.
		/// </summary>
		Task<bool> SendCallClosedUnitAsync(Call call, int unitId, Department department);

		/// <summary>
		/// Sends the notification asynchronous.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="message">The message.</param>
		/// <param name="departmentNumber">The department number.</param>
		/// <param name="title">The title.</param>
		/// <param name="profile">The profile.</param>
		/// <param name="sendToICApp">When true, the push goes to the user's IC app subscriber (separate Novu inbox) instead of the Responder one.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> SendNotificationAsync(string userId, int departmentId, string message, string departmentNumber, Department department,
			string title = "Notification", UserProfile profile = null, bool sendToICApp = false);

		/// <summary>
		/// Sends the notification with a push event code the app routes on when the push is tapped
		/// (for example "NWO:{workOrderId}"). The code travels only in the push payload; SMS and email
		/// carry the same text as the overload without it. A null or blank code keeps the default "N{id}".
		/// </summary>
		Task<bool> SendNotificationAsync(string userId, int departmentId, string message, string departmentNumber, Department department,
			string title, UserProfile profile, bool sendToICApp, string eventCode);

		/// <summary>
		/// <see cref="SendNotificationAsync(string, int, string, string, Department, string, UserProfile, bool, string)"/>, but true only
		/// when at least one channel accepted the message for the member (SMS, email, push or a linked chat platform reported it sent),
		/// not merely when the member could be sent to. For a caller that must try again when nothing went out.
		/// </summary>
		Task<bool> SendNotificationDeliveredAsync(string userId, int departmentId, string message, string departmentNumber, Department department,
			string title, UserProfile profile, bool sendToICApp, string eventCode);

		/// <summary>
		/// A shift notice (shifts plan SM1, SF-19; only IShiftNotificationService calls this): <see cref="SendNotificationDeliveredAsync"/> to the
		/// Responder app, except that with <paramref name="exemptFromStaffingSuppression"/> the member's staffing level does not hold it back
		/// (the department's ShiftNotificationPolicy.ExemptFromStaffingSuppression). Disabled and deleted members are never sent to.
		/// </summary>
		Task<bool> SendShiftNotificationAsync(string userId, int departmentId, string message, string departmentNumber, Department department,
			string title, UserProfile profile, string eventCode, bool exemptFromStaffingSuppression);

		/// <summary>
		/// Sends the trouble alert asynchronous.
		/// </summary>
		/// <param name="troubleAlertEvent">The trouble alert event.</param>
		/// <param name="unit">The unit.</param>
		/// <param name="call">The call.</param>
		/// <param name="departmentNumber">The department number.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="callAddress">The call address.</param>
		/// <param name="unitAddress">The unit address.</param>
		/// <param name="recipients">The recipients.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> SendTroubleAlertAsync(TroubleAlertEvent troubleAlertEvent, Unit unit, Call call,
			string departmentNumber, int departmentId, string callAddress, string unitAddress,
			List<UserProfile> recipients);

		/// <summary>
		/// Sends the text message asynchronous.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="title">The title.</param>
		/// <param name="message">The message.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="departmentNumber">The department number.</param>
		/// <param name="profile">The profile.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> SendTextMessageAsync(string userId, string title, string message, int departmentId,
			string departmentNumber, UserProfile profile = null);

		/// <summary>
		/// Sends the calendar notification asynchronous.
		/// </summary>
		/// <param name="userId">The user identifier.</param>
		/// <param name="departmentId">The department identifier.</param>
		/// <param name="message">The message.</param>
		/// <param name="departmentNumber">The department number.</param>
		/// <param name="title">The title.</param>
		/// <param name="profile">The profile.</param>
		/// <returns>Task&lt;System.Boolean&gt;.</returns>
		Task<bool> SendCalendarAsync(string userId, int departmentId, string message, string departmentNumber,
			string title = "Notification", UserProfile profile = null, Department department = null);

		/// <summary>
		/// <see cref="SendCalendarAsync"/> (a new-event notice) for an RSVP event: text, push and chat as before, and an
		/// email with Yes / No / Maybe buttons in place of the "Reply YES or NO" line.
		/// </summary>
		Task<bool> SendCalendarRsvpAsync(CalendarItem calendarItem, string userId, string message, string departmentNumber, string title,
			UserProfile profile = null, Department department = null);

		/// <summary>
		/// SendNotificationAsync (a reminder or notification broadcast) for an RSVP event: text, push and chat as before,
		/// and an email with Yes / No / Maybe buttons in place of the "Reply YES or NO" line.
		/// </summary>
		Task<bool> SendCalendarRsvpNotificationAsync(CalendarItem calendarItem, string userId, string message, string departmentNumber,
			Department department, string title, UserProfile profile = null);
	}
}
