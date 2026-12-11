using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Providers;

/// <summary>
/// Defines operations for managing Novu notification subscribers and sending notifications.
/// </summary>
public interface INovuProvider
{
	/// <summary>
	/// Creates a Novu subscriber for a user.
	/// </summary>
	/// <param name="userId">The unique identifier of the user.</param>
	/// <param name="code">The Novu integration code or API key.</param>
	/// <param name="departmentId">The department the user belongs to.</param>
	/// <param name="email">The user's email address.</param>
	/// <param name="firstName">The user's first name.</param>
	/// <param name="lastName">The user's last name.</param>
	/// <returns>True if the subscriber was created successfully; otherwise, false.</returns>
	Task<bool> CreateUserSubscriber(string userId, string code, int departmentId, string email, string firstName, string lastName);

	/// <summary>
	/// Creates a Novu subscriber for an IC (Incident Command) app user. The IC app uses a distinct subscriber
	/// id ({code}_IC_User_{userId}) so its Novu inbox is separate from the Responder app's.
	/// </summary>
	/// <param name="userId">The unique identifier of the user.</param>
	/// <param name="code">The department code prefix.</param>
	/// <param name="departmentId">The department the user belongs to.</param>
	/// <param name="email">The user's email address.</param>
	/// <param name="firstName">The user's first name.</param>
	/// <param name="lastName">The user's last name.</param>
	/// <returns>True if the subscriber was created successfully; otherwise, false.</returns>
	Task<bool> CreateICUserSubscriber(string userId, string code, int departmentId, string email, string firstName, string lastName);

	/// <summary>
	/// Creates a Novu subscriber for a unit (device or group).
	/// </summary>
	/// <param name="unitId">The unique identifier of the unit.</param>
	/// <param name="code">The Novu integration code or API key.</param>
	/// <param name="departmentId">The department the unit belongs to.</param>
	/// <param name="unitName">The name of the unit.</param>
	/// <param name="deviceId">The device identifier associated with the unit.</param>
	/// <returns>True if the subscriber was created successfully; otherwise, false.</returns>
	Task<bool> CreateUnitSubscriber(int unitId, string code, int departmentId, string unitName, string deviceId);

	/// <summary>
	/// Updates the Firebase Cloud Messaging (FCM) token for a user subscriber.
	/// </summary>
	/// <param name="userId">The unique identifier of the user.</param>
	/// <param name="code">The Novu integration code or API key.</param>
	/// <param name="token">The FCM token to associate with the user.</param>
	/// <returns>True if the token was updated successfully; otherwise, false.</returns>
	Task<bool> UpdateUserSubscriberFcm(string userId, string code, string token);

	/// <summary>
	/// Updates the Firebase Cloud Messaging (FCM) token for a unit subscriber.
	/// </summary>
	/// <param name="unitId">The unique identifier of the unit.</param>
	/// <param name="code">The Novu integration code or API key.</param>
	/// <param name="token">The FCM token to associate with the unit.</param>
	/// <returns>True if the token was updated successfully; otherwise, false.</returns>
	Task<bool> UpdateUnitSubscriberFcm(int unitId, string code, string token);

	/// <summary>
	/// Updates the Apple Push Notification Service (APNS) token for a unit subscriber.
	/// </summary>
	/// <param name="unitId">The unique identifier of the unit.</param>
	/// <param name="code">The Novu integration code or API key.</param>
	/// <param name="token">The APNS token to associate with the unit.</param>
	/// <returns>True if the token was updated successfully; otherwise, false.</returns>
	Task<bool> UpdateUnitSubscriberApns(int unitId, string code, string token);

	/// <summary>
	/// Updates the Apple Push Notification Service (APNS) token for a user subscriber.
	/// </summary>
	/// <param name="userId">The unique identifier of the user.</param>
	/// <param name="code">The Novu integration code or API key.</param>
	/// <param name="token">The APNS token to associate with the user.</param>
	/// <returns>True if the token was updated successfully; otherwise, false.</returns>
	Task<bool> UpdateUserSubscriberApns(string userId, string code, string token);

	/// <summary>
	/// Updates the Firebase Cloud Messaging (FCM) token for an IC app user subscriber.
	/// </summary>
	/// <param name="userId">The unique identifier of the user.</param>
	/// <param name="code">The department code prefix.</param>
	/// <param name="token">The FCM token to associate with the user.</param>
	/// <returns>True if the token was updated successfully; otherwise, false.</returns>
	Task<bool> UpdateICUserSubscriberFcm(string userId, string code, string token);

	/// <summary>
	/// Updates the Apple Push Notification Service (APNS) token for an IC app user subscriber.
	/// </summary>
	/// <param name="userId">The unique identifier of the user.</param>
	/// <param name="code">The department code prefix.</param>
	/// <param name="token">The APNS token to associate with the user.</param>
	/// <returns>True if the token was updated successfully; otherwise, false.</returns>
	Task<bool> UpdateICUserSubscriberApns(string userId, string code, string token);

	/// <summary>
	/// Adds a browser or desktop (Electron) FCM token to a user subscriber's web channel. Unlike the native
	/// credential writes this appends: the channel keeps every signed-in browser, newest last, up to
	/// WebPushConfig.MaxTokensPerSubscriber.
	/// </summary>
	/// <returns>True when the token is on the channel afterwards; otherwise, false.</returns>
	Task<bool> AddUserSubscriberWebPushToken(string userId, string code, string token);

	/// <summary>Removes a browser or desktop token from a user subscriber's web channel (sign-out, notifications turned off).</summary>
	/// <returns>True when the token is no longer on the channel; otherwise, false.</returns>
	Task<bool> RemoveUserSubscriberWebPushToken(string userId, string code, string token);

	/// <summary>Adds a browser or desktop token to an IC app user subscriber's ({code}_IC_User_{userId}) web channel.</summary>
	Task<bool> AddICUserSubscriberWebPushToken(string userId, string code, string token);

	/// <summary>Removes a browser or desktop token from an IC app user subscriber's web channel.</summary>
	Task<bool> RemoveICUserSubscriberWebPushToken(string userId, string code, string token);

	/// <summary>Adds a browser or desktop token to a unit subscriber's ({code}_Unit_{unitId}) web channel.</summary>
	Task<bool> AddUnitSubscriberWebPushToken(int unitId, string code, string token);

	/// <summary>Removes a browser or desktop token from a unit subscriber's web channel.</summary>
	Task<bool> RemoveUnitSubscriberWebPushToken(int unitId, string code, string token);

	/// <summary>
	/// Removes an iOS or Android token from a user subscriber's native FCM and APNs channels (native app sign-out).
	/// Only this token is taken off: a channel holding another device's token is left alone.
	/// </summary>
	/// <returns>True when the token is on neither channel afterwards; otherwise, false.</returns>
	Task<bool> RemoveUserSubscriberNativeToken(string userId, string code, string token);

	/// <summary>Removes an iOS or Android token from an IC app user subscriber's ({code}_IC_User_{userId}) native channels.</summary>
	Task<bool> RemoveICUserSubscriberNativeToken(string userId, string code, string token);

	/// <summary>Removes an iOS or Android token from a unit subscriber's ({code}_Unit_{unitId}) native channels.</summary>
	Task<bool> RemoveUnitSubscriberNativeToken(int unitId, string code, string token);

	/// <summary>
	/// Deletes a unit's subscriber ({code}_Unit_{unitId}) and with it every device token on its native and web
	/// channels (the unit was deleted). A subscriber that does not exist counts as deleted.
	/// </summary>
	/// <returns>True when the subscriber is gone afterwards; otherwise, false.</returns>
	Task<bool> DeleteUnitSubscriber(int unitId, string code);

	/// <summary>Deletes a user's subscriber ({code}_User_{userId}) and every device token on it (the department was deleted).</summary>
	Task<bool> DeleteUserSubscriber(string userId, string code);

	/// <summary>Deletes a user's IC app subscriber ({code}_IC_User_{userId}) and every device token on it (the department was deleted).</summary>
	Task<bool> DeleteICUserSubscriber(string userId, string code);

	/// <summary>
	/// Every subscriber id in the Novu environment, read page by page before anything is changed (deleting while
	/// paging would shift the pages and skip ids).
	/// </summary>
	/// <returns>The ids; null when any page could not be read, so a partial list is never acted on.</returns>
	Task<List<string>> ListAllSubscriberIdsAsync(CancellationToken cancellationToken = default);

	/// <summary>
	/// Sends a dispatch notification to a unit.
	/// </summary>
	/// <param name="title">The notification title.</param>
	/// <param name="body">The notification body content.</param>
	/// <param name="unitId">The unique identifier of the unit to notify.</param>
	/// <param name="depCode">The department code.</param>
	/// <param name="eventCode">The event code associated with the dispatch.</param>
	/// <param name="type">The type of notification.</param>
	/// <param name="enableCustomSounds">Whether to enable custom notification sounds.</param>
	/// <param name="count">The badge or notification count.</param>
	/// <param name="color">The color code for the notification.</param>
	/// <returns>True if the notification was sent successfully; otherwise, false.</returns>
	Task<bool> SendUnitDispatch(string title, string body, int unitId, string depCode, string eventCode, string type,
		bool enableCustomSounds, int count, string color);

	/// <summary>
	/// Deletes a message from the user's own inbox: the Responder app's user subscriber, then the IC app's, then
	/// the Dispatch app's. A message in anyone else's inbox is reported as not found and left alone.
	/// </summary>
	/// <param name="userId">The user whose inbox the message must be in.</param>
	/// <param name="code">The user's department code.</param>
	/// <param name="messageId">The Novu message (inbox notification) id.</param>
	Task<NovuInboxDeleteResult> DeleteUserInboxMessage(string userId, string code, string messageId);

	/// <summary>
	/// Deletes a message from a unit's inbox (the Unit app's subscriber). The caller is responsible for
	/// checking the unit belongs to the requesting user's department.
	/// </summary>
	/// <param name="unitId">The unit whose inbox the message must be in.</param>
	/// <param name="code">The unit's department code.</param>
	/// <param name="messageId">The Novu message (inbox notification) id.</param>
	Task<NovuInboxDeleteResult> DeleteUnitInboxMessage(int unitId, string code, string messageId);

	/// <summary>
	/// The HMAC a client passes as <c>subscriberHash</c> when it opens an inbox session as the user's
	/// subscriber (Responder app). Once HMAC is enabled on the Novu environment a session without
	/// it is refused, so only hand it to that user. Null when Novu is not configured.
	/// </summary>
	string GetUserSubscriberHash(string userId, string code);

	/// <summary>
	/// As <see cref="GetUserSubscriberHash"/>, for the user's Dispatch app subscriber ({code}_Dispatch_User_{userId}).
	/// </summary>
	string GetDispatchUserSubscriberHash(string userId, string code);

	/// <summary>
	/// As <see cref="GetUserSubscriberHash"/>, for the user's IC app subscriber.
	/// </summary>
	string GetICUserSubscriberHash(string userId, string code);

	/// <summary>
	/// As <see cref="GetUserSubscriberHash"/>, for a unit's subscriber (Unit app). The caller is responsible
	/// for checking the unit belongs to the requesting user's department.
	/// </summary>
	string GetUnitSubscriberHash(int unitId, string code);

	Task<bool> SendUserDispatch(string title, string body, string userId, string depCode, string eventCode, string type, bool enableCustomSounds, int count, string color);

	Task<bool> SendUserMessage(string title, string body, string userId, string depCode, string eventCode, string type);

	Task<bool> SendUserNotification(string title, string body, string userId, string depCode, string eventCode, string type);

	/// <summary>
	/// A critical notification to a user subscriber ({depCode}_User_{userId}): the dispatch workflow on the "calls" channel (high priority,
	/// sticky, iOS critical sound) whatever the event code. Shifts SM5 emergency recalls ("RC:{token}").
	/// </summary>
	Task<bool> SendUserCriticalNotification(string title, string body, string userId, string depCode, string eventCode, string type);

	/// <summary>
	/// Sends a notification to an IC app user subscriber ({depCode}_IC_User_{userId}) via the user-notification workflow.
	/// </summary>
	/// <param name="title">The notification title.</param>
	/// <param name="body">The notification body content.</param>
	/// <param name="userId">The unique identifier of the user to notify.</param>
	/// <param name="depCode">The department code.</param>
	/// <param name="eventCode">The event code associated with the notification.</param>
	/// <param name="type">The type of notification.</param>
	/// <returns>True if the notification was sent successfully; otherwise, false.</returns>
	Task<bool> SendICUserNotification(string title, string body, string userId, string depCode, string eventCode, string type);

	/// <summary>
	/// Sends a realtime-chat push to a user subscriber ({depCode}_User_{userId}) via the chat workflow.
	/// EventCode carries the channel deep-link (t:{channelId} for DMs, g:{channelId} for group-ish channels);
	/// count is the recipient's total unread badge.
	/// </summary>
	Task<bool> SendUserChatMessage(string title, string body, string userId, string depCode, string eventCode, string type, int count);

	/// <summary>Chat push to an IC app subscriber ({depCode}_IC_User_{userId}).</summary>
	Task<bool> SendICUserChatMessage(string title, string body, string userId, string depCode, string eventCode, string type, int count);

	/// <summary>Chat push to a unit-device subscriber ({depCode}_Unit_{unitId}), e.g. the Unit app on the rig.</summary>
	Task<bool> SendUnitChatMessage(string title, string body, int unitId, string depCode, string eventCode, string type, int count);

	// The Dispatch app's own subscriber, {code}_Dispatch_User_{userId}: the Dispatch app registers its devices and reads
	// its inbox here, never on {code}_User_{userId} (the Responder app's), with its own Novu integrations
	// (ChatConfig.NovuDispatch*ProviderId). Desk pushes (M0324) go here, so they never reach the Responder app.

	/// <summary>Creates the user's Dispatch app subscriber ({code}_Dispatch_User_{userId}); an existing one counts as created.</summary>
	Task<bool> CreateDispatchUserSubscriber(string userId, string code, int departmentId, string email, string firstName, string lastName);

	/// <summary>Sets the FCM token of the Dispatch app subscriber (the Dispatch app on Android), on the Dispatch FCM integration.</summary>
	Task<bool> UpdateDispatchUserSubscriberFcm(string userId, string code, string token);

	/// <summary>Sets the APNs token of the Dispatch app subscriber (the Dispatch app on iOS), on the Dispatch APNs integration.</summary>
	Task<bool> UpdateDispatchUserSubscriberApns(string userId, string code, string token);

	/// <summary>Adds a browser or desktop token to the Dispatch app subscriber's web channel.</summary>
	Task<bool> AddDispatchUserSubscriberWebPushToken(string userId, string code, string token);

	/// <summary>Removes a browser or desktop token from the Dispatch app subscriber's web channel.</summary>
	Task<bool> RemoveDispatchUserSubscriberWebPushToken(string userId, string code, string token);

	/// <summary>Removes an iOS or Android token from the Dispatch app subscriber's native channels (only this token).</summary>
	Task<bool> RemoveDispatchUserSubscriberNativeToken(string userId, string code, string token);

	/// <summary>Deletes the user's Dispatch app subscriber and every device token on it (member removed, department deleted).</summary>
	Task<bool> DeleteDispatchUserSubscriber(string userId, string code);

	/// <summary>
	/// Sends one dispatcher desk push to the Dispatch desk subscriber ({depCode}_Dispatch_User_{userId}) on the desk workflow
	/// (ChatConfig.NovuDispatcherDeskWorkflowId, else the user dispatch workflow).
	/// </summary>
	/// <param name="eventCode">What the app opens: DQ:{itemId} or DB:{breakId}.</param>
	/// <param name="type">The desk sound type as its integer string (PushSoundTypes 28-32).</param>
	Task<bool> SendDispatchUserDeskPush(string title, string body, string userId, string depCode, string eventCode, string type);
	Task<bool> SendDispatchUserDeskPush(string title, string body, string userId, string depCode, string eventCode, string type, string deliveryId);

	/// <summary>As <see cref="SendUserMessage"/>, to the user's Dispatch app subscriber ({depCode}_Dispatch_User_{userId}).</summary>
	Task<bool> SendDispatchUserMessage(string title, string body, string userId, string depCode, string eventCode, string type);

	/// <summary>As <see cref="SendUserNotification"/>, to the user's Dispatch app subscriber ({depCode}_Dispatch_User_{userId}).</summary>
	Task<bool> SendDispatchUserNotification(string title, string body, string userId, string depCode, string eventCode, string type);

	/// <summary>As <see cref="SendUserChatMessage"/>, to the user's Dispatch app subscriber ({depCode}_Dispatch_User_{userId}).</summary>
	Task<bool> SendDispatchUserChatMessage(string title, string body, string userId, string depCode, string eventCode, string type, int count);

	/// <summary>
	/// Whether the user's Dispatch app subscriber exists in Novu, without creating it (a trigger would). Null when Novu could
	/// not be read.
	/// </summary>
	Task<bool?> DispatchUserSubscriberExists(string userId, string code);
}
