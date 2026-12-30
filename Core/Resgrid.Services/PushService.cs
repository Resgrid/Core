using Resgrid.Model;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;

namespace Resgrid.Services
{
	public class PushService : IPushService
	{
		private readonly IPushLogsService _pushLogsService;
		private readonly IUserProfileService _userProfileService;
		private readonly INovuProvider _novuProvider;
		private readonly IUnitsService _unitsService;
		private readonly ICacheProvider _cacheProvider;

		/// <summary>How long a Dispatch app registration counts as "this person has the Dispatch app"; every registration renews it.</summary>
		public static readonly TimeSpan DispatchAppMarkerLength = DispatchAppUserMarker.PresentLength;

		/// <summary>How long "no Dispatch app subscriber" is remembered before Novu is asked again.</summary>
		public static readonly TimeSpan NoDispatchAppMarkerLength = DispatchAppUserMarker.AbsentLength;

		public PushService(IPushLogsService pushLogsService, IUserProfileService userProfileService,
			INovuProvider novuProvider, IUnitsService unitsService, ICacheProvider cacheProvider)
		{
			_pushLogsService = pushLogsService;
			_userProfileService = userProfileService;
			_novuProvider = novuProvider;
			_unitsService = unitsService;
			_cacheProvider = cacheProvider;
		}

		/// <summary>The cache key marking that a user runs the Dispatch app in a department ("1") or has no Dispatch subscriber ("0").</summary>
		public static string DispatchAppCacheKey(string code, string userId) => DispatchAppUserMarker.CacheKey(code, userId);

		/// <summary>The app a user registration (or removal) comes from, read from <see cref="PushUri.Source"/>.</summary>
		public enum UserPushApp
		{
			/// <summary>
			/// The Responder app ({code}_User_{userId}). Also every client that sends no source, which includes the legacy
			/// Dispatch app (not Omni): it gets no client changes and keeps registering where it always did until it ages out.
			/// </summary>
			Responder,

			/// <summary>The IC app ({code}_IC_User_{userId}), source "IC".</summary>
			IncidentCommand,

			/// <summary>The Dispatch app ({code}_Dispatch_User_{userId}), source "Dispatch".</summary>
			Dispatch
		}

		/// <summary>Source the IC app sends with its registrations.</summary>
		public const string IncidentCommandSource = "IC";

		/// <summary>Source the Dispatch app sends with its registrations.</summary>
		public const string DispatchSource = "Dispatch";

		public static UserPushApp AppFor(string source)
		{
			if (string.Equals(source, IncidentCommandSource, StringComparison.OrdinalIgnoreCase))
				return UserPushApp.IncidentCommand;

			if (string.Equals(source, DispatchSource, StringComparison.OrdinalIgnoreCase))
				return UserPushApp.Dispatch;

			return UserPushApp.Responder;
		}

		public async Task<bool> Register(PushUri pushUri)
		{
			// A device that never lands its token on the Novu subscriber gets zero pushes forever, and every
			// exit below used to be a bare `false` nobody inspected. Log each one: a missing registration
			// is indistinguishable from a delivered-but-unseen push without it.
			if (pushUri == null || string.IsNullOrWhiteSpace(pushUri.DeviceId) || string.IsNullOrWhiteSpace(pushUri.PushLocation))
			{
				Framework.Logging.LogWarning($"PushService.Register: incomplete registration (userId {pushUri?.UserId}, platform {pushUri?.PlatformType}, hasToken {!string.IsNullOrWhiteSpace(pushUri?.DeviceId)}, prefix '{pushUri?.PushLocation}'), skipped.");
				return false;
			}

			var code = pushUri.PushLocation;
			// Each app has its own Novu subscriber, so its inbox and pushes stay apart from the other apps the person runs,
			// and its own integrations, because a device token is only accepted for the app that issued it.
			var app = AppFor(pushUri.Source);

			// The credential write below lands on nothing unless the subscriber already exists. The
			// Responder path used to lean on the security-rights endpoint creating it on every app
			// launch; registration is the only place that actually needs it, so every app ensures here.
			await EnsureUserSubscriber(pushUri, code, app);

			// Messages and chat also go to the Dispatch subscriber, but only for people who run the Dispatch app: a trigger
			// creates the subscriber it names, so sending to everyone would give every member one.
			if (app == UserPushApp.Dispatch)
				await MarkDispatchAppUserAsync(code, pushUri.UserId);

			bool registered;

			// 1) iOS -> APNS
			if (pushUri.PlatformType == (int)Platforms.iOS)
			{
				registered = app switch
				{
					UserPushApp.IncidentCommand => await _novuProvider.UpdateICUserSubscriberApns(pushUri.UserId, code, pushUri.DeviceId),
					UserPushApp.Dispatch => await _novuProvider.UpdateDispatchUserSubscriberApns(pushUri.UserId, code, pushUri.DeviceId),
					_ => await _novuProvider.UpdateUserSubscriberApns(pushUri.UserId, code, pushUri.DeviceId)
				};
			}
			// 2) Android -> FCM
			else if (pushUri.PlatformType == (int)Platforms.Android)
			{
				registered = app switch
				{
					UserPushApp.IncidentCommand => await _novuProvider.UpdateICUserSubscriberFcm(pushUri.UserId, code, pushUri.DeviceId),
					UserPushApp.Dispatch => await _novuProvider.UpdateDispatchUserSubscriberFcm(pushUri.UserId, code, pushUri.DeviceId),
					_ => await _novuProvider.UpdateUserSubscriberFcm(pushUri.UserId, code, pushUri.DeviceId)
				};
			}
			// 3) Web -> FCM web token (browser or Electron), added beside the user's other browsers
			else if (pushUri.PlatformType == (int)Platforms.Web)
			{
				registered = app switch
				{
					UserPushApp.IncidentCommand => await _novuProvider.AddICUserSubscriberWebPushToken(pushUri.UserId, code, pushUri.DeviceId),
					UserPushApp.Dispatch => await _novuProvider.AddDispatchUserSubscriberWebPushToken(pushUri.UserId, code, pushUri.DeviceId),
					_ => await _novuProvider.AddUserSubscriberWebPushToken(pushUri.UserId, code, pushUri.DeviceId)
				};
			}
			else
			{
				Framework.Logging.LogWarning($"PushService.Register: unsupported platform {pushUri.PlatformType} for user {pushUri.UserId} (prefix '{code}', app {app}), no push channel registered.");
				return false;
			}

			// Until Core routed it here, the Dispatch app registered this same token on the Responder app's subscriber, where
			// it rang the Dispatch app for Responder pushes (or, on iOS, failed every send against the Responder APNs topic).
			// A token belongs to one app install, so it is never a Responder device's: take it off, whatever happened above.
			if (app == UserPushApp.Dispatch)
				await RemoveDispatchTokenFromResponderSubscriber(pushUri, code);

			if (!registered)
				Framework.Logging.LogError($"PushService.Register: Novu rejected the credential write for user {pushUri.UserId} (platform {pushUri.PlatformType}, prefix '{code}', app {app}); subscriber will have no configured push channel.");

			return registered;
		}

		/// <summary>Best-effort: a failure is logged and the Dispatch registration it follows stands; the next registration retries it.</summary>
		private async Task RemoveDispatchTokenFromResponderSubscriber(PushUri pushUri, string code)
		{
			try
			{
				var removed = pushUri.PlatformType == (int)Platforms.Web
					? await _novuProvider.RemoveUserSubscriberWebPushToken(pushUri.UserId, code, pushUri.DeviceId)
					: await _novuProvider.RemoveUserSubscriberNativeToken(pushUri.UserId, code, pushUri.DeviceId);

				if (!removed)
					Framework.Logging.LogWarning($"PushService.Register: a Dispatch app token could not be taken off the Responder subscriber of user {pushUri.UserId} (platform {pushUri.PlatformType}, prefix '{code}'); retried at the app's next registration.");
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}
		}

		public async Task<bool> UnRegisterWebPush(PushUri pushUri)
		{
			if (pushUri == null || string.IsNullOrWhiteSpace(pushUri.UserId) || string.IsNullOrWhiteSpace(pushUri.DeviceId) || string.IsNullOrWhiteSpace(pushUri.PushLocation))
				return false;

			var app = AppFor(pushUri.Source);
			var code = pushUri.PushLocation;

			bool removed;
			switch (app)
			{
				case UserPushApp.IncidentCommand:
					removed = await _novuProvider.RemoveICUserSubscriberWebPushToken(pushUri.UserId, code, pushUri.DeviceId);
					break;
				case UserPushApp.Dispatch:
					// The Responder subscriber too: a Dispatch browser registered before the "Dispatch" source may still be on it.
					removed = await _novuProvider.RemoveDispatchUserSubscriberWebPushToken(pushUri.UserId, code, pushUri.DeviceId);
					removed &= await _novuProvider.RemoveUserSubscriberWebPushToken(pushUri.UserId, code, pushUri.DeviceId);
					break;
				default:
					removed = await _novuProvider.RemoveUserSubscriberWebPushToken(pushUri.UserId, code, pushUri.DeviceId);
					break;
			}

			// A browser that stays on the channel keeps showing this person's calls after they signed out of it,
			// which on a shared workstation is the next person's screen.
			if (!removed)
				Framework.Logging.LogError($"PushService.UnRegisterWebPush: the web push token could not be removed for user {pushUri.UserId} (prefix '{code}', app {app}); that browser may keep receiving their pushes.");

			return removed;
		}

		public async Task<bool> UnRegisterNativePush(PushUri pushUri)
		{
			if (pushUri == null || string.IsNullOrWhiteSpace(pushUri.UserId) || string.IsNullOrWhiteSpace(pushUri.DeviceId) || string.IsNullOrWhiteSpace(pushUri.PushLocation))
				return false;

			var app = AppFor(pushUri.Source);
			var code = pushUri.PushLocation;

			bool removed;
			switch (app)
			{
				case UserPushApp.IncidentCommand:
					removed = await _novuProvider.RemoveICUserSubscriberNativeToken(pushUri.UserId, code, pushUri.DeviceId);
					break;
				case UserPushApp.Dispatch:
					// The Responder subscriber too: a Dispatch phone registered before the "Dispatch" source may still be on it.
					removed = await _novuProvider.RemoveDispatchUserSubscriberNativeToken(pushUri.UserId, code, pushUri.DeviceId);
					removed &= await _novuProvider.RemoveUserSubscriberNativeToken(pushUri.UserId, code, pushUri.DeviceId);
					break;
				default:
					removed = await _novuProvider.RemoveUserSubscriberNativeToken(pushUri.UserId, code, pushUri.DeviceId);
					break;
			}

			// A phone that stays on the channel keeps receiving this person's calls after they signed out of it,
			// which on a shared or handed-over device is the next person's lock screen.
			if (!removed)
				Framework.Logging.LogError($"PushService.UnRegisterNativePush: the native push token could not be removed for user {pushUri.UserId} (prefix '{code}', app {app}); that device may keep receiving their pushes.");

			return removed;
		}

		/// <summary>
		/// Best-effort by design, unlike the unit path's hard stop: an already-present subscriber is the
		/// common case (Novu answers it with a conflict the provider reports as success), and a failed
		/// create surfaces immediately after as a logged credential-write rejection.
		/// </summary>
		private async Task EnsureUserSubscriber(PushUri pushUri, string code, UserPushApp app)
		{
			try
			{
				var profile = await _userProfileService.GetProfileByUserIdAsync(pushUri.UserId);

				switch (app)
				{
					case UserPushApp.IncidentCommand:
						await _novuProvider.CreateICUserSubscriber(pushUri.UserId, code, pushUri.DepartmentId,
							profile?.MembershipEmail, profile?.FirstName, profile?.LastName);
						break;
					case UserPushApp.Dispatch:
						await _novuProvider.CreateDispatchUserSubscriber(pushUri.UserId, code, pushUri.DepartmentId,
							profile?.MembershipEmail, profile?.FirstName, profile?.LastName);
						break;
					default:
						await _novuProvider.CreateUserSubscriber(pushUri.UserId, code, pushUri.DepartmentId,
							profile?.MembershipEmail, profile?.FirstName, profile?.LastName);
						break;
				}
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
			}
		}

		public async Task<bool> RegisterUnit(PushUri pushUri)
		{
			// Same reasoning as Register: a unit whose token never lands on its Novu subscriber gets no
			// dispatch pushes at all, and every bare `false` below used to leave nothing behind to find.
			if (pushUri == null || !pushUri.UnitId.HasValue || string.IsNullOrWhiteSpace(pushUri.DeviceId) || string.IsNullOrWhiteSpace(pushUri.PushLocation))
			{
				Framework.Logging.LogWarning($"PushService.RegisterUnit: incomplete registration (unitId {pushUri?.UnitId}, platform {pushUri?.PlatformType}, hasToken {!string.IsNullOrWhiteSpace(pushUri?.DeviceId)}, prefix '{pushUri?.PushLocation}'), skipped.");
				return false;
			}

			var unitId = pushUri.UnitId.Value;
			var code = pushUri.PushLocation;

			// The user path creates its subscriber before writing credentials; the unit path never did, so a
			// unit that had not been through some other Novu call had its credential write rejected against
			// a subscriber that did not exist.
			if (!await EnsureUnitSubscriber(unitId, code, pushUri.DeviceId))
				return false;

			bool registered;

			// 1) iOS -> APNS
			if (pushUri.PlatformType == (int)Platforms.iOS)
			{
				registered = await _novuProvider.UpdateUnitSubscriberApns(unitId, code, pushUri.DeviceId);
			}
			// 2) Android -> FCM
			else if (pushUri.PlatformType == (int)Platforms.Android)
			{
				registered = await _novuProvider.UpdateUnitSubscriberFcm(unitId, code, pushUri.DeviceId);
			}
			// 3) Web -> FCM web token (browser or Electron), added beside the unit's other browsers
			else if (pushUri.PlatformType == (int)Platforms.Web)
			{
				registered = await _novuProvider.AddUnitSubscriberWebPushToken(unitId, code, pushUri.DeviceId);
			}
			else
			{
				Framework.Logging.LogWarning($"PushService.RegisterUnit: unsupported platform {pushUri.PlatformType} for unit {unitId} (prefix '{code}'), no push channel registered.");
				return false;
			}

			if (!registered)
				Framework.Logging.LogError($"PushService.RegisterUnit: Novu rejected the credential write for unit {unitId} (platform {pushUri.PlatformType}, prefix '{code}'); subscriber will have no configured push channel.");

			return registered;
		}

		private async Task<bool> EnsureUnitSubscriber(int unitId, string code, string deviceId)
		{
			try
			{
				// The unit's own record is the authority on its name and department; the PushUri carries a
				// DepartmentId that is unmapped and set by whoever built the message.
				var unit = await _unitsService.GetUnitByIdAsync(unitId);

				if (unit == null)
				{
					Framework.Logging.LogWarning($"PushService.RegisterUnit: unit {unitId} (prefix '{code}') was not found, its Novu subscriber could not be created.");
					return false;
				}

				return await _novuProvider.CreateUnitSubscriber(unitId, code, unit.DepartmentId, unit.Name, deviceId);
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> UnRegisterUnitWebPush(PushUri pushUri)
		{
			if (pushUri == null || !pushUri.UnitId.HasValue || string.IsNullOrWhiteSpace(pushUri.DeviceId) || string.IsNullOrWhiteSpace(pushUri.PushLocation))
				return false;

			var removed = await _novuProvider.RemoveUnitSubscriberWebPushToken(pushUri.UnitId.Value, pushUri.PushLocation, pushUri.DeviceId);

			if (!removed)
				Framework.Logging.LogError($"PushService.UnRegisterUnitWebPush: the web push token could not be removed for unit {pushUri.UnitId} (prefix '{pushUri.PushLocation}'); that browser may keep receiving the unit's pushes.");

			return removed;
		}

		public async Task<bool> UnRegisterUnitNativePush(PushUri pushUri)
		{
			if (pushUri == null || !pushUri.UnitId.HasValue || string.IsNullOrWhiteSpace(pushUri.DeviceId) || string.IsNullOrWhiteSpace(pushUri.PushLocation))
				return false;

			var removed = await _novuProvider.RemoveUnitSubscriberNativeToken(pushUri.UnitId.Value, pushUri.PushLocation, pushUri.DeviceId);

			if (!removed)
				Framework.Logging.LogError($"PushService.UnRegisterUnitNativePush: the native push token could not be removed for unit {pushUri.UnitId} (prefix '{pushUri.PushLocation}'); that device may keep receiving the unit's pushes.");

			return removed;
		}

		public async Task<bool> PushMessage(StandardPushMessage message, string userId, UserProfile profile = null)
		{
			if (message == null)
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			if (profile != null && profile.SendMessagePush)
			{
				string soundType = SoundCode(PushSoundTypes.ModernMessage);

				// A notice with no saved message (a weather alert) carries its own code; "M0" would open nothing.
				var eventCode = !string.IsNullOrWhiteSpace(message.Id)
					? message.Id
					: string.Format("M{0}", message.MessageId);

				try
				{
					if (!string.IsNullOrWhiteSpace(message.DepartmentCode))
						await _novuProvider.SendUserMessage(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType);
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex);
				}

				// Dispatchers get messages in the Dispatch app too (not call dispatches: the Dispatch app is where calls are made).
				await SendToDispatchAppAsync(userId, message.DepartmentCode,
					() => _novuProvider.SendDispatchUserMessage(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType));
			}

			return true;
		}

		/// <summary>
		/// Sends to the user's Dispatch app subscriber when they run the Dispatch app. Best-effort: never throws, and a failure
		/// here never affects the Responder send it accompanies.
		/// </summary>
		/// <returns>True when Novu accepted the Dispatch send; false when it was skipped (no Dispatch app), refused or failed.</returns>
		private async Task<bool> SendToDispatchAppAsync(string userId, string code, Func<Task<bool>> send)
		{
			if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(code))
				return false;

			try
			{
				if (await HasDispatchAppAsync(code, userId))
					return await send();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}

			return false;
		}

		/// <summary>
		/// Whether the user runs the Dispatch app in this department: marked at every Dispatch app registration, and otherwise
		/// read from Novu (does the Dispatch subscriber exist) and remembered. False when neither can be read, so a cache or
		/// Novu outage never creates a Dispatch subscriber for someone who has no Dispatch app.
		/// </summary>
		private async Task<bool> HasDispatchAppAsync(string code, string userId)
		{
			var key = DispatchAppCacheKey(code, userId);
			var cached = await _cacheProvider.TryGetStringAsync(key);
			if (cached.Succeeded && cached.Value != null)
				return cached.Value == DispatchAppUserMarker.Present;

			var exists = await _novuProvider.DispatchUserSubscriberExists(userId, code);
			if (exists == null)
				return false;

			if (!cached.Succeeded)
				return exists.Value;

			if (exists.Value)
			{
				await _cacheProvider.SetStringAsync(key, DispatchAppUserMarker.Present, DispatchAppMarkerLength);
				return true;
			}

			// A registration can mark the user while Novu is being asked, and that marker must win: "no Dispatch app" is only stored
			// where nothing is stored yet (set-if-absent), never written over the registration's "1". Null means the cache could not
			// answer, and Novu's answer stands.
			var stored = await _cacheProvider.GetOrAddStringAsync(key, DispatchAppUserMarker.Absent, NoDispatchAppMarkerLength);
			if (stored != DispatchAppUserMarker.Present)
				return false;

			// GetOrAdd slides a key it finds to the length it was given, so the registration's marker was just cut to the hour a
			// "no Dispatch app" answer lasts. Give it its own length back. Nothing ever turns a "1" into anything else (only
			// registrations write it, and "0" goes only where nothing is stored), so writing it again cannot undo a later change.
			await MarkDispatchAppUserAsync(code, userId);
			return true;
		}

		private async Task MarkDispatchAppUserAsync(string code, string userId)
		{
			try
			{
				await _cacheProvider.SetStringAsync(DispatchAppCacheKey(code, userId), DispatchAppUserMarker.Present, DispatchAppMarkerLength);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}
		}

		public async Task<bool> PushNotification(StandardPushMessage message, string userId, UserProfile profile = null)
		{
			if (message == null)
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			// Nothing is sent when the user has push off, so say so rather than reporting success —
			// a caller that reports delivery (the communication test) would otherwise claim a send
			// that never left this method.
			// A critical message (an emergency recall) also goes when only the call push opt-in is on.
			if (profile == null || !(profile.SendNotificationPush || (message.Critical && profile.SendPush)))
				return false;

			string soundType = SoundCode(message.Critical ? PushSoundTypes.ModernCallEmergency : PushSoundTypes.ModernNotification);

			// An event code supplied on the message wins, so a caller can round-trip its own
			// identifier to the device (the communication test sends "CT:{responseToken}" and the
			// Responder app posts that token back to confirm receipt). MessageId stays the default
			// for ordinary notifications, preserving the existing "N{id}" codes.
			var eventCode = !string.IsNullOrWhiteSpace(message.Id)
				? message.Id
				: string.Format("N{0}", message.MessageId);

			bool delivered = false;

			try
			{
				// Delivered means Novu, the only transport, accepted the message.
				if (!string.IsNullOrWhiteSpace(message.DepartmentCode))
					delivered = message.Critical
						? await _novuProvider.SendUserCriticalNotification(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType)
						: await _novuProvider.SendUserNotification(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}

			// Dispatcher notices also reach the Dispatch app; every other notification stays with the Responder app, and its result
			// is the Responder send's (the one the communication test reports on). A dispatcher notice counts as delivered when
			// either app's send was accepted: a caller that gives its claim back on false (a recurring-call alert) would otherwise
			// send the Dispatch app the same notice again on its next pass.
			if (IsDispatcherNotice(message, eventCode))
			{
				var dispatchAccepted = await SendToDispatchAppAsync(userId, message.DepartmentCode,
					() => _novuProvider.SendDispatchUserNotification(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType));

				delivered = delivered || dispatchAccepted;
			}

			return delivered;
		}

		/// <summary>
		/// Notifications meant for dispatchers: recurring-call alerts ("RCA:"), dispatch case reviews ("PQ:"), and any message
		/// its sender marked <see cref="StandardPushMessage.ToDispatchApp"/> (Enhanced AI destination advice).
		/// </summary>
		public static bool IsDispatcherNotice(StandardPushMessage message, string eventCode)
		{
			if (message?.ToDispatchApp == true)
				return true;

			return !string.IsNullOrEmpty(eventCode)
				&& (eventCode.StartsWith(RecurringCallsService.AlertEventCodePrefix, StringComparison.Ordinal)
					|| eventCode.StartsWith(DispatchCaseReviewNotifier.EventCodePrefix, StringComparison.Ordinal));
		}

		/// <summary>
		/// Pushes a notification to the user's IC app (distinct Novu subscriber) only, so devices running just the
		/// Responder app aren't alerted for IC-only events.
		/// </summary>
		public async Task<bool> PushICNotification(StandardPushMessage message, string userId, UserProfile profile = null)
		{
			if (message == null)
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			if (profile != null && profile.SendNotificationPush)
			{
				string soundType = SoundCode(PushSoundTypes.ModernNotification);

				// As in PushNotification: a caller's event code (e.g. "C{callId}" so a tap opens the call) wins over
				// the default "N{id}".
				var eventCode = !string.IsNullOrWhiteSpace(message.Id)
					? message.Id
					: string.Format("N{0}", message.MessageId);

				try
				{
					if (!string.IsNullOrWhiteSpace(message.DepartmentCode))
						await _novuProvider.SendICUserNotification(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType);
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex);
				}
			}
			return true;
		}

		public async Task<bool> PushChatMessage(StandardPushMessage message, string userId, string eventCode, int unreadCount,
			bool includeIncidentCommandApp, UserProfile profile = null)
		{
			if (message == null || string.IsNullOrWhiteSpace(userId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			// Both of these silently drop the push, and both are user/profile state rather than a fault —
			// log them so "chat pushes aren't arriving" can be told apart from "the user turned them off".
			if (profile == null)
			{
				Framework.Logging.LogWarning($"PushChatMessage: no user profile for {userId}, chat push dropped ({eventCode}).");
				return false;
			}

			if (!profile.SendMessagePush)
			{
				Framework.Logging.LogInfo($"PushChatMessage: SendMessagePush disabled for {userId}, chat push dropped ({eventCode}).");
				return false;
			}

			string soundType = SoundCode(PushSoundTypes.ModernChat);

			if (string.IsNullOrWhiteSpace(message.DepartmentCode))
				Framework.Logging.LogWarning($"PushChatMessage: department {message.DepartmentId} has no Code, Novu chat push skipped for {userId} ({eventCode}).");

			try
			{
				if (!string.IsNullOrWhiteSpace(message.DepartmentCode))
				{
					await _novuProvider.SendUserChatMessage(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType, unreadCount);

					// The IC app is an incident device: waking it for department, station, ad-hoc or peer
					// traffic both buries incident chatter and errors out for every user who never installed
					// it (that subscriber only exists after an IC-sourced registration). The caller gates it
					// on the channel, so this only fires for incident conversations.
					if (includeIncidentCommandApp)
						await _novuProvider.SendICUserChatMessage(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType, unreadCount);
				}
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}

			// Dispatchers chat from the Dispatch app, so every conversation reaches it (when they run it).
			await SendToDispatchAppAsync(userId, message.DepartmentCode,
				() => _novuProvider.SendDispatchUserChatMessage(message.Title, message.SubTitle, userId, message.DepartmentCode, eventCode, soundType, unreadCount));

			return true;
		}

		public async Task<bool> PushChatMessageUnit(StandardPushMessage message, int unitId, string eventCode, int unreadCount)
		{
			if (message == null || unitId <= 0 || string.IsNullOrWhiteSpace(message.DepartmentCode))
				return false;

			try
			{
				await _novuProvider.SendUnitChatMessage(message.Title, message.SubTitle, unitId, message.DepartmentCode, eventCode, SoundCode(PushSoundTypes.ModernChat), unreadCount);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}

			return true;
		}

		public async Task<bool> PushCall(StandardPushCall call, string userId, UserProfile profile = null, DepartmentCallPriority priority = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(call.DepartmentId.GetValueOrDefault()))
				return false;

			if (call == null)
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			if (profile != null && profile.SendPush)
			{
				string color = null;
				if (priority != null)
					color = priority.Color;

				string soundType = GetCallSoundType(call, priority);

				try
				{
					// False is a push Novu refused; PushUnavailableException, one worth another try, goes to the caller.
					return await _novuProvider.SendUserDispatch(call.Title, call.SubTitle, userId, call.DepartmentCode, string.Format("C{0}", call.CallId), soundType, true, call.ActiveCallCount, color);
				}
				catch (Exception ex) when (ex is not PushUnavailableException)
				{
					Framework.Logging.LogException(ex);
					return false;
				}
			}

			return true;
		}

		public async Task<bool> PushCallUnit(StandardPushCall call, int unitId, DepartmentCallPriority priority = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(call.DepartmentId.GetValueOrDefault()))
				return false;

			if (call == null)
				return false;

			string color = null;
			if (priority != null)
				color = priority.Color;

			string soundType = GetCallSoundType(call, priority);

			try
			{
				return await _novuProvider.SendUnitDispatch(call.Title, call.SubTitle, unitId, call.DepartmentCode, string.Format("C{0}", call.CallId), soundType, true, call.ActiveCallCount, color);
			}
			catch (Exception ex) when (ex is not PushUnavailableException)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> PushNotificationUnit(StandardPushMessage message, int unitId)
		{
			if (message == null || string.IsNullOrWhiteSpace(message.DepartmentCode))
				return false;

			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(message.DepartmentId.GetValueOrDefault()))
				return false;

			string soundType = SoundCode(PushSoundTypes.ModernNotification);
			var eventCode = !string.IsNullOrWhiteSpace(message.Id) ? message.Id : string.Format("N{0}", message.MessageId);

			try
			{
				return await _novuProvider.SendUnitDispatch(message.Title, message.SubTitle, unitId, message.DepartmentCode, eventCode, soundType, true, 0, "#000000");
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return false;
			}
		}

		// Modern application sounds are on for every department and user: the department "Enable Modern
		// Notifications" setting and the per-user profile opt-in were retired once the store apps that
		// ship the modern sound files were out, so no lookup decides between modern and legacy any more.
		private static string SoundCode(PushSoundTypes soundType)
		{
			return ((int)soundType).ToString();
		}

		private static string GetCallSoundType(StandardPushCall call, DepartmentCallPriority priority)
		{
			// A push that names its own sound (a dispatch re-notification) keeps it, whatever the priority.
			if (call.SoundType.HasValue)
				return SoundCode(call.SoundType.Value);

			return ConvertCallPriorityToSound((int)call.Priority, priority);
		}

		private static string ConvertCallPriorityToSound(int priority, DepartmentCallPriority callPriority)
		{
			if (priority > 3 && callPriority != null)
			{
				if (callPriority.Tone > 0)
					return $"c{callPriority.Tone}";
				else
					return SoundCode(PushSoundTypes.ModernCallHigh);
			}

			switch (priority)
			{
				case (int)CallPriority.Low:
					return SoundCode(PushSoundTypes.ModernCallLow);
				case (int)CallPriority.Medium:
					return SoundCode(PushSoundTypes.ModernCallMedium);
				case (int)CallPriority.High:
					return SoundCode(PushSoundTypes.ModernCallHigh);
				case (int)CallPriority.Emergency:
					return SoundCode(PushSoundTypes.ModernCallEmergency);
				default:
					return SoundCode(PushSoundTypes.ModernCallHigh);
			}
		}

		private byte[] ReadResource(string fileName)
		{
			using (Stream resFilestream = Assembly.GetAssembly(this.GetType()).GetManifestResourceStream(fileName))
			{
				if (resFilestream == null) return null;
				byte[] ba = new byte[resFilestream.Length];
				resFilestream.Read(ba, 0, ba.Length);
				return ba;
			}
		}

		#region Private Events
		//private void Events_OnDeviceSubscriptionIdChanged(PushSharp.Common.PlatformType platform, string oldDeviceInfo, string newDeviceInfo)
		//{
		//	//Currently this event will only ever happen for Android GCM
		//	Console.WriteLine("Device Registration Changed:  Old-> " + oldDeviceInfo + "  New-> " + newDeviceInfo);
		//}

		//private void Events_OnNotificationSent(PushSharp.Common.Notification notification)
		//{

		//	Console.WriteLine("Sent: " + notification.Platform.ToString() + " -> " + notification.ToString());
		//}

		//private void Events_OnNotificationSendFailure(PushSharp.Common.Notification notification, Exception notificationFailureException)
		//{
		//	var exception = (PushSharp.WindowsPhone.WindowsPhoneNotificationSendFailureException) notificationFailureException;
		//	_pushLogsService.LogPushResult(exception.MessageStatus.DeviceConnectionStatus.ToString(),
		//																 exception.MessageStatus.HttpStatus.ToString(), exception.MessageStatus.MessageID.ToString(),
		//																 exception.MessageStatus.NotificationStatus.ToString(), exception.MessageStatus.SubscriptionStatus.ToString(),
		//																 exception.MessageStatus.Notification.EndPointUrl, exception);

		//	//Console.WriteLine("Failure: " + notification.Platform.ToString() + " -> " + notificationFailureException.Message + " -> " + notification.ToString());
		//}

		//private void Events_OnChannelException(Exception exception)
		//{
		//	Console.WriteLine("Channel Exception: " + exception.ToString());
		//}

		//private void Events_OnDeviceSubscriptionExpired(PushSharp.Common.PlatformType platform, string deviceInfo)
		//{
		//	Console.WriteLine("Device Subscription Expired: " + platform.ToString() + " -> " + deviceInfo);
		//}
		#endregion Private Events
	}
}
