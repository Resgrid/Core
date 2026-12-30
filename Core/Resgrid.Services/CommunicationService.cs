using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Events;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Text.RegularExpressions;

namespace Resgrid.Services
{
	public class CommunicationService : ICommunicationService
	{
		private readonly ISmsService _smsService;
		private readonly IEmailService _emailService;
		private readonly IPushService _pushService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IOutboundVoiceProvider _outboundVoiceProvider;
		private readonly IUserProfileService _userProfileService;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly ISubscriptionsService _subscriptionsService;
		private readonly IUserStateService _userStateService;
		private readonly IChatbotOutboundService _chatbotOutboundService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IProtectedProjectionService _protectedProjectionService;
		private readonly Lazy<IAdpReleaseService> _adpRelease;
		private readonly ICustomStateService _customStateService;
		private readonly IExternalResourcePagingService _externalPaging;

		public CommunicationService(ISmsService smsService, IEmailService emailService, IPushService pushService, IGeoLocationProvider geoLocationProvider,
			IOutboundVoiceProvider outboundVoiceProvider, IUserProfileService userProfileService, IDepartmentSettingsService departmentSettingsService,
			ISubscriptionsService subscriptionsService, IUserStateService userStateService, IChatbotOutboundService chatbotOutboundService,
			IDepartmentsService departmentsService, IProtectedProjectionService protectedProjectionService, Lazy<IAdpReleaseService> adpRelease,
			ICustomStateService customStateService = null, IExternalResourcePagingService externalPaging = null)
		{
			_externalPaging = externalPaging;
			_protectedProjectionService = protectedProjectionService;
			_adpRelease = adpRelease;
			_smsService = smsService;
			_emailService = emailService;
			_pushService = pushService;
			_geoLocationProvider = geoLocationProvider;
			_outboundVoiceProvider = outboundVoiceProvider;
			_userProfileService = userProfileService;
			_departmentSettingsService = departmentSettingsService;
			_subscriptionsService = subscriptionsService;
			_userStateService = userStateService;
			_departmentsService = departmentsService;
			_chatbotOutboundService = chatbotOutboundService;
			_customStateService = customStateService;
		}

		public async Task<bool> SendMessageAsync(Message message, string sendersName, string departmentNumber, int departmentId, UserProfile profile = null, Department department = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (!await CanSendToUser(message.ReceivingUserId, departmentId))
				return false;

			if (profile == null && !String.IsNullOrWhiteSpace(message.ReceivingUserId))
				profile = await _userProfileService.GetProfileByUserIdAsync(message.ReceivingUserId);

			// ADP (catalog v7): messages.subject/body are encrypted at rest for a protected
			// department, and this host has neither a grant nor the broker - so per channel it
			// either sends the real message (unprotected, or a channel the department has opted
			// into with plaintext still in the row) or a content-free notice telling the member to
			// sign in. Resolved per channel because the department can allow content on one and
			// not another.
			var smsMessage = await _protectedProjectionService.BuildNotificationSafeMessageAsync(
				departmentId, message, ProtectedDataEgressChannel.Sms, profile?.Language);
			var emailMessage = await _protectedProjectionService.BuildNotificationSafeMessageAsync(
				departmentId, message, ProtectedDataEgressChannel.Email, profile?.Language);
			var pushMessage = await _protectedProjectionService.BuildNotificationSafeMessageAsync(
				departmentId, message, ProtectedDataEgressChannel.Push, profile?.Language);

			// Weather Alert Notifications are intentionally email/push-only.
			if (message.Type != (int)MessageTypes.WeatherAlert &&
				(profile == null || (message.SystemGenerated ? profile.SendNotificationSms : profile.SendMessageSms)))
			{
				if (profile != null && profile.MobileNumberVerified.IsPhoneNumberAllowedForSending())
				{
					try
					{
						await _smsService.SendMessageAsync(smsMessage, departmentNumber, departmentId, profile);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			if (profile == null || (message.SystemGenerated ? profile.SendNotificationEmail : profile.SendMessageEmail))
			{
				if (profile != null && profile.EmailVerified.IsContactMethodAllowedForSending())
				{
					try
					{
						await _emailService.SendMessageAsync(emailMessage, sendersName, departmentId, profile, message.ReceivingUser);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			if (profile == null || (message.SystemGenerated ? profile.SendNotificationPush : profile.SendMessagePush))
			{
				var spm = new StandardPushMessage();
				spm.MessageId = message.MessageId;
				// From the original message, not the projected one: a routing id only, no protected content.
				spm.Id = message.PushEventCode;
				spm.DepartmentCode = department?.Code;
				spm.DepartmentId = departmentId;

				if (message.Type == (int)MessageTypes.WeatherAlert)
				{
					// Weather alerts carry their own descriptive subject (e.g. "[Severe] Weather Alert: Tornado Warning")
					// and headline, so skip the generic "Msg:" prefix and "Msg from System" subtitle.
					spm.Title = pushMessage.Subject.Truncate(200);

					// Read from the PROJECTED message, not the original: the sanitized clone a protected
					// department gets does not carry a subtitle, so it falls through to the generic
					// label instead of putting the alert headline on a lock screen.
					if (!String.IsNullOrWhiteSpace(pushMessage.PushSubTitle))
						spm.SubTitle = pushMessage.PushSubTitle.Truncate(200);
					else
						spm.SubTitle = "Weather Alert";
				}
				else
				{
					if (message.SystemGenerated)
						spm.SubTitle = "Msg from System";
					else
						spm.SubTitle = string.Format("Msg from {0}", sendersName);

					// The push title is the notification a phone shows on the lock screen - the one
					// place a protected subject would be readable without signing in.
					spm.Title = "Msg:" + pushMessage.Subject.Truncate(200);
				}


				try
				{
					if (!String.IsNullOrWhiteSpace(message.ReceivingUserId))
					{
						await _pushService.PushMessage(spm, message.ReceivingUserId, profile);
					}
					else
					{
						await _pushService.PushMessage(spm, String.Empty, profile);
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}

			}

			// Weather alerts already use the user's notification channels; mirroring them here also
			// persists them as unsolicited messages in the Resgrid Assistant conversation.
			if (message.Type != (int)MessageTypes.WeatherAlert)
			{
				// Outbound chat platforms (Discord/Slack/etc.) as a sibling channel; failures are isolated.
				try
				{
					// ChatPlatform is always sanitized for a protected department (plan 9.1): the
					// content would land in a third-party workspace outside the department's control.
					var chatMessage = await _protectedProjectionService.BuildNotificationSafeMessageAsync(
						departmentId, message, ProtectedDataEgressChannel.ChatPlatform, profile?.Language);

					await _chatbotOutboundService.SendToUserAsync(message.ReceivingUserId, departmentId,
						new ChatbotOutboundMessage
						{
							Type = ChatbotOutboundType.Message,
							Title = chatMessage.Subject,
							Body = chatMessage.Body,
							ReferenceId = message.MessageId.ToString()
						});
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			return true;
		}

		public async Task<bool> SendCallAsync(Call call, CallDispatch dispatch, string departmentNumber, int departmentId, UserProfile profile = null, string address = null)
		{
			return await SendCallChannelsAsync(call, dispatch, departmentNumber, departmentId, AllCallChannels, profile, address) != DispatchSendOutcome.NotEligible;
		}

		private const DispatchRenotifyChannels AllCallChannels = DispatchRenotifyChannels.Push | DispatchRenotifyChannels.Sms | DispatchRenotifyChannels.Voice
			| DispatchRenotifyChannels.Email | DispatchRenotifyChannels.ChatPlatform;

		public async Task<DispatchSendOutcome> SendCallChannelsAsync(Call call, CallDispatch dispatch, string departmentNumber, int departmentId,
			DispatchRenotifyChannels channels, UserProfile profile = null, string address = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
			{ DispatchTraceTelemetry.Observe(DispatchTraceStage.Skipped, reason: DispatchTraceReason.BroadcastDisabled, recipientId: dispatch.UserId); return DispatchSendOutcome.NotEligible; }

			if (!await CanSendToUser(dispatch.UserId, departmentId) || await IsMemberHeldBackAsync(departmentId, dispatch.UserId))
			{ DispatchTraceTelemetry.Observe(DispatchTraceStage.Skipped, reason: DispatchTraceReason.MemberIneligible, recipientId: dispatch.UserId); return DispatchSendOutcome.NotEligible; }

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(dispatch.UserId);

			bool Wants(DispatchRenotifyChannels channel) => (channels & channel) == channel;

			var smsVerified = profile != null && profile.MobileNumberVerified.IsPhoneNumberAllowedForSending();
			var emailVerified = profile != null && profile.EmailVerified.IsContactMethodAllowedForSending();
			var voiceVerified = profile != null && (profile.VoiceCallMobile ? profile.MobileNumberVerified : profile.HomeNumberVerified).IsPhoneNumberAllowedForSending();

			if (profile != null)
			{
				void Skipped(DispatchRenotifyChannels wanted, DispatchTraceChannel channel, bool enabled, bool verified = true)
				{
					if (Wants(wanted) && (!enabled || !verified)) DispatchTraceTelemetry.Observe(DispatchTraceStage.Skipped, channel,
						!enabled ? DispatchTraceReason.ChannelDisabled : DispatchTraceReason.ContactUnverified, dispatch.UserId);
				}
				Skipped(DispatchRenotifyChannels.Push, DispatchTraceChannel.Push, profile.SendPush);
				Skipped(DispatchRenotifyChannels.Sms, DispatchTraceChannel.Sms, profile.SendSms, smsVerified);
				Skipped(DispatchRenotifyChannels.Email, DispatchTraceChannel.Email, profile.SendEmail, emailVerified);
				Skipped(DispatchRenotifyChannels.Voice, DispatchTraceChannel.Voice, profile.VoiceForCall, voiceVerified);
			}

			// ADP egress (plan section 9): each channel resolves its notification-safe view BEFORE any template, provider DTO, or
			// TTS prompt is built. For unprotected departments every one of these is the original call; for protected departments
			// each channel gets the sanitized clone unless its egress mode explicitly allows protected content.
			Task<Call> SafeCallAsync(ProtectedDataEgressChannel channel) =>
				_protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, channel, profile?.Language);

			var sent = false;
			var failed = false;

			// Each channel stands alone: one that fails must not cost the member the others. The slowest goes last. False is a
			// page that was refused, which another try would not change; an exception is one worth trying again.
			async Task AttemptAsync(Func<Task<bool>> send)
			{
				try
				{
					if (await send())
						sent = true;
				}
				catch (Exception ex)
				{
					failed = true;
					Logging.LogException(ex);
				}
			}

			if (Wants(DispatchRenotifyChannels.Push) && (profile == null || profile.SendPush))
				await AttemptAsync(async () =>
				{
					var pushCall = await SafeCallAsync(ProtectedDataEgressChannel.Push);
					// The pre-resolved address parameter is protected location data; it only survives for a
					// channel whose safe view is the original call.
					var spc = await BuildUserPushCallAsync(pushCall, ReferenceEquals(pushCall, call) ? address : null, departmentId);

					return await DispatchTraceTelemetry.AttemptAsync(DispatchTraceChannel.Push, dispatch.UserId, () => _pushService.PushCall(spc, dispatch.UserId, profile, pushCall.CallPriority));
				});

			if (Wants(DispatchRenotifyChannels.Sms) && smsVerified && profile.SendSms)
				await AttemptAsync(async () =>
				{
					var smsCall = await SafeCallAsync(ProtectedDataEgressChannel.Sms);

					// The plan is checked by SmsService, which remembers it: asking the Billing API here again for every recipient held up
					// everyone paged after them.
					try
					{
						var challenge = await _adpRelease.Value.CreateChallengeAsync(departmentId, call.CallId, dispatch.UserId,
							profile.MobileNumber, ProtectedDataEgressChannel.Sms);
						if (challenge != null && await DispatchTraceTelemetry.AttemptAsync(DispatchTraceChannel.Sms, dispatch.UserId, () => _smsService.SendProtectedDispatchChallengeAsync(profile, departmentId, departmentNumber,
								Resgrid.Localization.Areas.User.SystemMessages.SystemMessagesResources.Get("AdpPinSmsChallenge", profile.Language, challenge))))
							return true;
					}
					catch (Exception ex) { Logging.LogException(ex, $"ADP PIN challenge unavailable for department {departmentId}, call {call.CallId}; sending the safe dispatch notice."); }

					// Caller-resolved address wins for an unsanitized channel (same precedence as the
					// cancellation path); a sanitized channel gets no address at all.
					return await DispatchTraceTelemetry.AttemptAsync(DispatchTraceChannel.Sms, dispatch.UserId, () => _smsService.SendCallAsync(smsCall, dispatch, departmentNumber, departmentId, profile,
						ReferenceEquals(smsCall, call) ? (address ?? smsCall.Address) : null));
				});

			if (Wants(DispatchRenotifyChannels.Voice) && voiceVerified && profile.VoiceForCall)
				await AttemptAsync(async () =>
				{
					if (!await DoesPlanIncludeCallsAsync(departmentId))
						return false;

					var voiceCall = await SafeCallAsync(ProtectedDataEgressChannel.Voice);
					return await DispatchTraceTelemetry.AttemptAsync(DispatchTraceChannel.Voice, dispatch.UserId, () => _outboundVoiceProvider.CommunicateCallAsync(departmentNumber, profile, voiceCall));
				});

			if (Wants(DispatchRenotifyChannels.Email) && emailVerified && profile.SendEmail)
				await AttemptAsync(async () =>
				{
					var emailCall = await SafeCallAsync(ProtectedDataEgressChannel.Email);
					return await DispatchTraceTelemetry.AttemptAsync(DispatchTraceChannel.Email, dispatch.UserId, () => _emailService.SendCallAsync(emailCall, dispatch, profile));
				});

			if (Wants(DispatchRenotifyChannels.ChatPlatform))
				await AttemptAsync(async () =>
				{
					var chatCall = await SafeCallAsync(ProtectedDataEgressChannel.ChatPlatform);
					var delivered = await _chatbotOutboundService.SendToUserAsync(dispatch.UserId, departmentId,
						new ChatbotOutboundMessage
						{
							Type = ChatbotOutboundType.Dispatch,
							Title = string.Format("Call {0}", chatCall.Name),
							Body = string.IsNullOrWhiteSpace(chatCall.Address) ? chatCall.NatureOfCall : chatCall.Address,
							ReferenceId = chatCall.CallId.ToString()
						});
					return delivered?.DeliveredPlatforms?.Count > 0;
				});

			return failed ? DispatchSendOutcome.Failed : sent ? DispatchSendOutcome.Sent : DispatchSendOutcome.NothingToSend;
		}

		public async Task<bool> SendUnitCallAsync(Call call, CallDispatchUnit dispatch, string departmentNumber, string address = null)
		{
			return await SendUnitCallPushAsync(call, dispatch, address) != DispatchSendOutcome.NotEligible;
		}

		public async Task<DispatchSendOutcome> SendUnitCallPushAsync(Call call, CallDispatchUnit dispatch, string address = null)
		{
			if (await IsUnitHeldBackAsync(call.DepartmentId, dispatch.UnitId))
				return DispatchSendOutcome.NotEligible;

			var (spc, safeUnitCall) = await BuildUnitPushCallAsync(call, dispatch, address);

			try
			{
				return await DispatchTraceTelemetry.AttemptAsync(DispatchTraceChannel.UnitPush, dispatch.UnitId.ToString(), () => _pushService.PushCallUnit(spc, dispatch.UnitId, safeUnitCall.CallPriority))
					? DispatchSendOutcome.Sent : DispatchSendOutcome.NothingToSend;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return DispatchSendOutcome.Failed;
			}
		}

		public async Task<bool> SendCallRenotificationAsync(Call call, string userId, int attempt, int maxAttempts, DispatchRenotifyChannels channels,
			UserProfile profile = null, string address = null, string departmentNumber = null)
		{
			if (call == null || string.IsNullOrWhiteSpace(userId))
				return false;

			var departmentId = call.DepartmentId;

			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			// The same eligibility as the dispatch itself: a member disabled, removed or now suppressed by staffing is not chased.
			if (!await CanSendToUser(userId, departmentId) || await IsMemberHeldBackAsync(departmentId, userId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			var sent = false;
			foreach (var channel in DispatchRenotifyConfig.AllChannels)
			{
				if ((channels & channel) != channel)
					continue;

				try
				{
					switch (channel)
					{
						// Each channel honours the member's preference and verified contact, and the ADP egress view, exactly as
						// SendCallAsync does for the dispatch.
						case DispatchRenotifyChannels.Push:
							sent |= await SendUserPushRenotificationAsync(call, userId, attempt, maxAttempts, profile, address);
							break;
						case DispatchRenotifyChannels.Sms:
							sent |= await SendUserSmsRenotificationAsync(call, userId, attempt, maxAttempts, profile, address, departmentNumber);
							break;
						case DispatchRenotifyChannels.Email:
							sent |= await SendUserEmailRenotificationAsync(call, userId, attempt, maxAttempts, profile);
							break;
						case DispatchRenotifyChannels.Voice:
							sent |= await SendUserVoiceRenotificationAsync(call, profile, departmentNumber);
							break;
						case DispatchRenotifyChannels.ChatPlatform:
							sent |= await SendUserChatRenotificationAsync(call, userId, attempt, maxAttempts, profile);
							break;
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Dispatch re-notification {attempt}/{maxAttempts} on {channel} failed for call {call.CallId}, user {userId}.");
				}
			}

			return sent;
		}

		public async Task<bool> SendUnitCallRenotificationAsync(Call call, CallDispatchUnit dispatch, int attempt, int maxAttempts, DispatchRenotifyChannels channels,
			string address = null)
		{
			if (call == null || dispatch == null)
				return false;

			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(call.DepartmentId))
				return false;

			if (await IsUnitHeldBackAsync(call.DepartmentId, dispatch.UnitId))
				return false;

			var sent = false;
			foreach (var channel in DispatchRenotifyConfig.AllChannels)
			{
				if ((channels & DispatchRenotifyConfig.UnitChannels & channel) != channel)
					continue;

				try
				{
					switch (channel)
					{
						case DispatchRenotifyChannels.Push:
							var (spc, safeUnitCall) = await BuildUnitPushCallAsync(call, dispatch, address);
							spc.Title = BuildRenotifyTitle(spc.Title, attempt, maxAttempts, null);
							spc.SoundType = PushSoundTypes.ModernCallRenotify;
							sent |= await _pushService.PushCallUnit(spc, dispatch.UnitId, safeUnitCall.CallPriority);
							break;

						// A unit has no phone number, email address or chat identity of its own: the unit apps' push is its only
						// channel (DispatchRenotifyConfig.UnitChannels). Its crew are re-notified as members on every channel.
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Dispatch re-notification {attempt}/{maxAttempts} on {channel} failed for call {call.CallId}, unit {dispatch.UnitId}.");
				}
			}

			return sent;
		}

		private async Task<bool> SendUserPushRenotificationAsync(Call call, string userId, int attempt, int maxAttempts, UserProfile profile, string address)
		{
			if (profile != null && !profile.SendPush)
				return false;

			// ADP egress as for the dispatch: the push view, and the pre-resolved address only when that view is the original call.
			var pushCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(call.DepartmentId, call, ProtectedDataEgressChannel.Push, profile?.Language);
			var pushAddress = ReferenceEquals(pushCall, call) ? address : null;

			var spc = await BuildUserPushCallAsync(pushCall, pushAddress, call.DepartmentId);
			spc.Title = BuildRenotifyTitle(spc.Title, attempt, maxAttempts, profile?.Language);
			spc.SoundType = PushSoundTypes.ModernCallRenotify;

			return await _pushService.PushCall(spc, userId, profile, pushCall.CallPriority);
		}

		/// <summary>
		/// The dispatch's text message again, named as a reminder. Like the dispatch: the member's SMS preference and a verified
		/// mobile number, the plan's SMS allowance (SmsService), the SMS egress view, and for a protected department the PIN
		/// challenge in place of the call when one can be issued.
		/// </summary>
		private async Task<bool> SendUserSmsRenotificationAsync(Call call, string userId, int attempt, int maxAttempts, UserProfile profile, string address,
			string departmentNumber)
		{
			if (profile != null && (!profile.SendSms || !profile.MobileNumberVerified.IsPhoneNumberAllowedForSending()))
				return false;

			var departmentId = call.DepartmentId;
			var smsCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, ProtectedDataEgressChannel.Sms, profile?.Language);

			try
			{
				var challenge = await _adpRelease.Value.CreateChallengeAsync(departmentId, call.CallId, userId, profile?.MobileNumber, ProtectedDataEgressChannel.Sms);
				if (challenge != null && await _smsService.SendProtectedDispatchChallengeAsync(profile, departmentId, departmentNumber,
						Resgrid.Localization.Areas.User.SystemMessages.SystemMessagesResources.Get("AdpPinSmsChallenge", profile?.Language, challenge)))
					return true;
			}
			catch (Exception ex) { Logging.LogException(ex, $"ADP PIN challenge unavailable for department {departmentId}, call {call.CallId}; sending the safe re-notification."); }

			return await _smsService.SendCallAsync(RenotifyCopy(smsCall, attempt, maxAttempts, profile?.Language), new CallDispatch { CallId = call.CallId, UserId = userId },
				departmentNumber, departmentId, profile, ReferenceEquals(smsCall, call) ? (address ?? smsCall.Address) : null);
		}

		/// <summary>The dispatch's email again, its subject naming the reminder. The member's email preference and a verified address apply.</summary>
		private async Task<bool> SendUserEmailRenotificationAsync(Call call, string userId, int attempt, int maxAttempts, UserProfile profile)
		{
			if (profile != null && (!profile.SendEmail || !profile.EmailVerified.IsContactMethodAllowedForSending()))
				return false;

			var emailCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(call.DepartmentId, call, ProtectedDataEgressChannel.Email, profile?.Language);

			return await _emailService.SendCallAsync(RenotifyCopy(emailCall, attempt, maxAttempts, profile?.Language), new CallDispatch { CallId = call.CallId, UserId = userId }, profile);
		}

		/// <summary>
		/// The dispatch's phone call again, to the number the member takes dispatch calls on (verified). The voice webhook reads
		/// the call's dispatch prompt from the stored call, so the reminder is spoken exactly as the dispatch was.
		/// </summary>
		private async Task<bool> SendUserVoiceRenotificationAsync(Call call, UserProfile profile, string departmentNumber)
		{
			if (profile != null && !profile.VoiceForCall)
				return false;

			var voiceAllowed = profile != null &&
				(profile.VoiceCallMobile ? profile.MobileNumberVerified.IsPhoneNumberAllowedForSending() : profile.HomeNumberVerified.IsPhoneNumberAllowedForSending());
			if (!voiceAllowed || !await DoesPlanIncludeCallsAsync(call.DepartmentId))
				return false;

			var voiceCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(call.DepartmentId, call, ProtectedDataEgressChannel.Voice, profile?.Language);

			return await _outboundVoiceProvider.CommunicateCallAsync(departmentNumber, profile, voiceCall);
		}

		/// <summary>The dispatch's chat platform message (Discord, Slack, Teams) again, titled as a reminder. Always the chat egress view.</summary>
		private async Task<bool> SendUserChatRenotificationAsync(Call call, string userId, int attempt, int maxAttempts, UserProfile profile)
		{
			var chatCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(call.DepartmentId, call, ProtectedDataEgressChannel.ChatPlatform, profile?.Language);

			var result = await _chatbotOutboundService.SendToUserAsync(userId, call.DepartmentId, new ChatbotOutboundMessage
			{
				Type = ChatbotOutboundType.Dispatch,
				Title = BuildRenotifyTitle(string.Format("Call {0}", chatCall.Name), attempt, maxAttempts, profile?.Language),
				Body = string.IsNullOrWhiteSpace(chatCall.Address) ? chatCall.NatureOfCall : chatCall.Address,
				ReferenceId = chatCall.CallId.ToString()
			});

			return result?.AnyDelivered == true;
		}

		private static readonly System.Reflection.MethodInfo MemberwiseCloneMethod =
			typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

		/// <summary>
		/// A shallow copy of the (channel's view of the) call named as reminder <paramref name="attempt"/> of
		/// <paramref name="maxAttempts"/>, so the text message title and email subject built from it say so. The call is never changed.
		/// </summary>
		private static Call RenotifyCopy(Call call, int attempt, int maxAttempts, string language)
		{
			var copy = (Call)MemberwiseCloneMethod.Invoke(call, null);
			copy.Name = BuildRenotifyTitle(call.Name, attempt, maxAttempts, language);
			return copy;
		}

		/// <summary>The dispatch's own push title behind a localized "Reminder 2/3:" so the recipient can tell it is a repeat.</summary>
		public static string BuildRenotifyTitle(string title, int attempt, int maxAttempts, string language)
		{
			var prefix = Resgrid.Localization.Areas.User.SystemMessages.SystemMessagesResources.Get("DispatchRenotifyPushPrefix", language, attempt, maxAttempts);
			return string.IsNullOrWhiteSpace(title) ? prefix : prefix + " " + title;
		}

		/// <summary>
		/// Protocols P4: the title with the lead protocol's determinant and name ("Call 1234 · 10-D-1 Chest pain") when setting 134's
		/// ShowDeterminantInDispatch is on and the call carries a determinant; the title unchanged otherwise (or when the setting cannot be read).
		/// </summary>
		private async Task<string> WithDeterminantAsync(string title, Call call, int departmentId)
		{
			if (call?.Protocols == null || !call.Protocols.Any(p => p != null && !p.IsRemoved && !string.IsNullOrWhiteSpace(p.Determinant)))
				return title;

			try
			{
				var settings = await _departmentSettingsService.GetProtocolLibrarySettingsAsync(departmentId);
				return ProtocolDispatchText.PushTitle(title, call.Protocols, settings?.ShowDeterminantInDispatch == true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return title;
			}
		}

		/// <summary>The push a member gets for a dispatch: title, priority colour, and the address (or nature) as the subtitle, scrubbed of markup and links.</summary>
		private async Task<StandardPushCall> BuildUserPushCallAsync(Call pushCall, string pushAddress, int departmentId)
		{
			var spc = new StandardPushCall();
			spc.CallId = pushCall.CallId;
			spc.Title = string.Format("Call {0}", pushCall.Name);
			// Protocols P4: the case's determinant and protocol name after the title, when the department turned it on (off by default).
			spc.Title = await WithDeterminantAsync(spc.Title, pushCall, departmentId);
			spc.Priority = pushCall.Priority;
			spc.ActiveCallCount = 1;
			spc.DepartmentId = departmentId;
			spc.DepartmentCode = pushCall.Department?.Code;

			if (pushCall.CallPriority != null && !String.IsNullOrWhiteSpace(pushCall.CallPriority.Color))
			{
				spc.Color = pushCall.CallPriority.Color;
			}
			else
			{
				spc.Color = "#000000";
			}

			string subTitle = String.Empty;

			if (String.IsNullOrWhiteSpace(pushAddress) && !String.IsNullOrWhiteSpace(pushCall.Address))
			{
				subTitle = pushCall.Address;
			}
			else if (!String.IsNullOrWhiteSpace(pushAddress))
			{
				subTitle = pushAddress;
			}
			else if (!string.IsNullOrEmpty(pushCall.GeoLocationData) && pushCall.GeoLocationData.Length > 1)
			{
				try
				{
					string[] points = pushCall.GeoLocationData.Split(char.Parse(","));

					if (points != null && points.Length == 2)
					{
						subTitle = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(points[0]), double.Parse(points[1]));
					}
				}
				catch
				{ }
			}

			if (!string.IsNullOrEmpty(subTitle))
			{
				spc.SubTitle = subTitle.Truncate(200);
			}
			else
			{
				if (!string.IsNullOrEmpty(pushCall.NatureOfCall))
					spc.SubTitle = pushCall.NatureOfCall.Truncate(200);
			}

			if (String.IsNullOrWhiteSpace(spc.SubTitle))
				spc.SubTitle = String.Empty;
			else
				spc.SubTitle = StringHelpers.StripHtmlTagsCharArray(spc.SubTitle);

			spc.SubTitle = Regex.Replace(spc.SubTitle, @"((http|https):\/\/[\w\-_]+(\.[\w\-_]+)+([\w\-\.,@?^=%&amp;:/~\+#]*[\w\-\@?^=%&amp;/~\+#])?)", "");

			spc.Title = StringHelpers.StripHtmlTagsCharArray(spc.Title);
			spc.Title = Regex.Replace(spc.Title, @"((http|https):\/\/[\w\-_]+(\.[\w\-_]+)+([\w\-\.,@?^=%&amp;:/~\+#]*[\w\-\@?^=%&amp;/~\+#])?)", "");

			spc.Title = spc.Title.Replace(char.Parse("/"), char.Parse(" "));
			spc.SubTitle = spc.SubTitle.Replace(char.Parse("/"), char.Parse(" "));

			return spc;
		}

		/// <summary>
		/// The push a unit gets for a dispatch, built from the notification-safe view of the call (returned with it, for the
		/// priority): the pre-resolved address is protected location data and is dropped whenever that view is sanitized.
		/// </summary>
		private async Task<(StandardPushCall Push, Call SafeCall)> BuildUnitPushCallAsync(Call call, CallDispatchUnit dispatch, string address)
		{
			// ADP egress: unit push uses the notification-safe view; the pre-resolved address is
			// protected location data and is dropped whenever the view is sanitized.
			var safeUnitCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(call.DepartmentId, call, ProtectedDataEgressChannel.Push);
			if (!ReferenceEquals(safeUnitCall, call))
				address = null;
			call = safeUnitCall;

			var spc = new StandardPushCall();
			spc.CallId = call.CallId;
			spc.Title = string.Format("Call {0}", call.Name);
			spc.Priority = call.Priority;
			spc.ActiveCallCount = 1;
			spc.DepartmentId = call.DepartmentId;
			spc.DepartmentCode = call.Department?.Code;

			// Conditional run cards: the unit's response code leads the title when the department shows codes to crews.
			if (!string.IsNullOrWhiteSpace(dispatch?.ResponseCode)
				&& (await _departmentSettingsService.GetDispatchResponseCodesAsync(call.DepartmentId))?.ShowToCrews == true)
			{
				spc.ResponseCode = dispatch.ResponseCode;
				spc.Title = string.Format("{0} Call {1}", dispatch.ResponseCode, call.Name);
			}

			// Protocols P4: the case's determinant and protocol name after the title, when the department turned it on (off by default).
			spc.Title = await WithDeterminantAsync(spc.Title, call, call.DepartmentId);

			if (call.CallPriority != null && !String.IsNullOrWhiteSpace(call.CallPriority.Color))
			{
				spc.Color = call.CallPriority.Color;
			}
			else
			{
				spc.Color = "#000000";
			}

			string subTitle = String.Empty;

			if (String.IsNullOrWhiteSpace(address) && !String.IsNullOrWhiteSpace(call.Address))
			{
				subTitle = call.Address;
			}
			else if (!String.IsNullOrWhiteSpace(address))
			{
				subTitle = address;
			}
			else if (!string.IsNullOrEmpty(call.GeoLocationData) && call.GeoLocationData.Length > 1)
			{
				try
				{
					string[] points = call.GeoLocationData.Split(char.Parse(","));

					if (points != null && points.Length == 2)
					{
						subTitle = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(points[0]), double.Parse(points[1]));
					}
				}
				catch
				{ }
			}

			if (!string.IsNullOrEmpty(subTitle))
			{
				spc.SubTitle = subTitle.Truncate(200);
			}
			else
			{
				if (!string.IsNullOrEmpty(call.NatureOfCall))
					spc.SubTitle = call.NatureOfCall.Truncate(200);
			}

			if (!String.IsNullOrWhiteSpace(spc.SubTitle))
				spc.SubTitle = StringHelpers.StripHtmlTagsCharArray(spc.SubTitle);

			spc.Title = StringHelpers.StripHtmlTagsCharArray(spc.Title);

			return (spc, call);
		}

		public async Task<bool> SendCancelCallAsync(Call call, CallDispatch dispatch, string departmentNumber, int departmentId, UserProfile profile = null, string address = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (!await CanSendToUser(dispatch.UserId, departmentId) || await IsMemberHeldBackAsync(departmentId, dispatch.UserId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(dispatch.UserId);

			// ADP egress: per-channel notification-safe views for the cancellation, resolved before
			// any template or provider DTO — same contract as the original dispatch.
			var pushCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, ProtectedDataEgressChannel.Push, profile?.Language);
			var smsCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, ProtectedDataEgressChannel.Sms, profile?.Language);
			var emailCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, ProtectedDataEgressChannel.Email, profile?.Language);
			var pushAddress = ReferenceEquals(pushCall, call) ? address : null;

			// Send a Push Notification
			if (profile == null || profile.SendPush)
			{
				try
				{
					var spc = new StandardPushCall();
					spc.CallId = pushCall.CallId;
					spc.Title = string.Format("Dispatch Cancelled - {0}", pushCall.Name);
					spc.Priority = pushCall.Priority;
					spc.ActiveCallCount = 1;
					spc.DepartmentId = departmentId;
					spc.DepartmentCode = pushCall.Department?.Code;

					if (pushCall.CallPriority != null && !String.IsNullOrWhiteSpace(pushCall.CallPriority.Color))
					{
						spc.Color = pushCall.CallPriority.Color;
					}
					else
					{
						spc.Color = "#000000";
					}

					string subTitle = String.Empty;

					if (String.IsNullOrWhiteSpace(pushAddress) && !String.IsNullOrWhiteSpace(pushCall.Address))
					{
						subTitle = pushCall.Address;
					}
					else if (!String.IsNullOrWhiteSpace(pushAddress))
					{
						subTitle = pushAddress;
					}
					else if (!string.IsNullOrEmpty(pushCall.GeoLocationData) && pushCall.GeoLocationData.Length > 1)
					{
						try
						{
							string[] points = pushCall.GeoLocationData.Split(char.Parse(","));

							if (points != null && points.Length == 2)
							{
								subTitle = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(points[0]), double.Parse(points[1]));
							}
						}
						catch
						{ }
					}

					if (!string.IsNullOrEmpty(subTitle))
					{
						spc.SubTitle = subTitle.Truncate(200);
					}
					else
					{
						if (!string.IsNullOrEmpty(pushCall.NatureOfCall))
							spc.SubTitle = pushCall.NatureOfCall.Truncate(200);
					}

					if (String.IsNullOrWhiteSpace(spc.SubTitle))
						spc.SubTitle = String.Empty;
					else
						spc.SubTitle = StringHelpers.StripHtmlTagsCharArray(spc.SubTitle);

					spc.SubTitle = Regex.Replace(spc.SubTitle, @"((http|https):\/\/[\w\-_]+(\.[\w\-_]+)+([\w\-\.,@?^=%&amp;:/~\+#]*[\w\-\@?^=%&amp;/~\+#])?)", "");

					spc.Title = StringHelpers.StripHtmlTagsCharArray(spc.Title);
					spc.Title = Regex.Replace(spc.Title, @"((http|https):\/\/[\w\-_]+(\.[\w\-_]+)+([\w\-\.,@?^=%&amp;:/~\+#]*[\w\-\@?^=%&amp;/~\+#])?)", "");

					spc.Title = spc.Title.Replace(char.Parse("/"), char.Parse(" "));
					spc.SubTitle = spc.SubTitle.Replace(char.Parse("/"), char.Parse(" "));

					await _pushService.PushCall(spc, dispatch.UserId, profile, pushCall.CallPriority);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			// Send an SMS Message
			if (profile == null || profile.SendSms)
			{
				if (profile != null && profile.MobileNumberVerified.IsPhoneNumberAllowedForSending())
				{
					try
					{
						await _smsService.SendCancelCallAsync(smsCall, dispatch, departmentNumber, departmentId, profile,
							ReferenceEquals(smsCall, call) ? (address ?? smsCall.Address) : null);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			// Send an Email
			if (profile == null || profile.SendEmail)
			{
				if (profile != null && profile.EmailVerified.IsContactMethodAllowedForSending())
				{
					try
					{
						await _emailService.SendCancelCallAsync(emailCall, dispatch, profile);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			// No voice call for cancellation
			try
			{
				var chatCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(
					departmentId, call, ProtectedDataEgressChannel.ChatPlatform, profile?.Language);
				await _chatbotOutboundService.SendToUserAsync(dispatch.UserId, departmentId,
					new ChatbotOutboundMessage
					{
						Type = ChatbotOutboundType.Dispatch,
						Title = $"Dispatch Cancelled - {chatCall.Name}",
						Body = string.IsNullOrWhiteSpace(chatCall.Address) ? chatCall.NatureOfCall : chatCall.Address,
						ReferenceId = chatCall.CallId.ToString()
					});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return true;
		}

		public async Task<bool> SendCancelUnitCallAsync(Call call, CallDispatchUnit dispatch, string departmentNumber, string address = null)
		{
			if (await IsUnitHeldBackAsync(call.DepartmentId, dispatch.UnitId))
				return false;

			// ADP egress: cancellation pushes are sanitized the same way as the original dispatch.
			var safeCancelCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(call.DepartmentId, call, ProtectedDataEgressChannel.Push);
			if (!ReferenceEquals(safeCancelCall, call))
				address = null;
			call = safeCancelCall;

			var spc = new StandardPushCall();
			spc.CallId = call.CallId;
			spc.Title = string.Format("Dispatch Cancelled - {0}", call.Name);
			spc.Priority = call.Priority;
			spc.ActiveCallCount = 1;
			spc.DepartmentId = call.DepartmentId;
			spc.DepartmentCode = call.Department?.Code;

			if (call.CallPriority != null && !String.IsNullOrWhiteSpace(call.CallPriority.Color))
			{
				spc.Color = call.CallPriority.Color;
			}
			else
			{
				spc.Color = "#000000";
			}

			string subTitle = String.Empty;

			if (String.IsNullOrWhiteSpace(address) && !String.IsNullOrWhiteSpace(call.Address))
			{
				subTitle = call.Address;
			}
			else if (!String.IsNullOrWhiteSpace(address))
			{
				subTitle = address;
			}
			else if (!string.IsNullOrEmpty(call.GeoLocationData) && call.GeoLocationData.Length > 1)
			{
				try
				{
					string[] points = call.GeoLocationData.Split(char.Parse(","));

					if (points != null && points.Length == 2)
					{
						subTitle = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(points[0]), double.Parse(points[1]));
					}
				}
				catch
				{ }
			}

			if (!string.IsNullOrEmpty(subTitle))
			{
				spc.SubTitle = subTitle.Truncate(200);
			}
			else
			{
				if (!string.IsNullOrEmpty(call.NatureOfCall))
					spc.SubTitle = call.NatureOfCall.Truncate(200);
			}

			if (!String.IsNullOrWhiteSpace(spc.SubTitle))
				spc.SubTitle = StringHelpers.StripHtmlTagsCharArray(spc.SubTitle);

			spc.Title = StringHelpers.StripHtmlTagsCharArray(spc.Title);

			try
			{
				await _pushService.PushCallUnit(spc, dispatch.UnitId, call.CallPriority);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return true;
		}

		public async Task<bool> SendCallClosedAsync(Call call, string userId, int departmentId, string departmentNumber, Department department,
			UserProfile profile = null, bool sendToResponderApp = true, bool sendToICApp = false)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (!await CanSendToUser(userId, departmentId) || await IsMemberHeldBackAsync(departmentId, userId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId, false);

			// ADP egress: the notice names the call only through its notification-safe view, and never carries the
			// closing notes, which can hold the outcome of a sensitive visit.
			var safeCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, ProtectedDataEgressChannel.Push, profile?.Language);
			var title = StringHelpers.StripHtmlTagsCharArray($"Call Closed - {safeCall.Name}");
			var message = string.IsNullOrWhiteSpace(safeCall.Number)
				? $"Closed as {DescribeCloseState(call.State)}."
				: $"Call {safeCall.Number} closed as {DescribeCloseState(call.State)}.";

			var channels = NotificationChannelSelection.From(profile);

			if (channels.Sms)
			{
				try
				{
					await _smsService.SendNotificationAsync(userId, departmentId, $"{title} {message}", departmentNumber, profile);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			if (channels.Email && profile != null && profile.EmailVerified.IsContactMethodAllowedForSending())
			{
				try
				{
					await _emailService.SendNotificationAsync(userId, $"{title} {message}", departmentId, profile);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			if (channels.Push)
			{
				// "NC:{callId}": the apps open the call on a tap, and the leading "N" keeps it an ordinary notification.
				// A "C" code is sent as a call alert (critical on iOS, max priority on Android), which a closing notice is not.
				var spm = new StandardPushMessage
				{
					Title = title,
					SubTitle = message,
					DepartmentCode = department?.Code,
					DepartmentId = departmentId,
					Id = CallClosedEventCode(call.CallId)
				};

				if (sendToResponderApp)
				{
					try
					{
						await _pushService.PushNotification(spm, userId, profile);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}

				if (sendToICApp)
				{
					try
					{
						await _pushService.PushICNotification(spm, userId, profile);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			await SendChatNotificationAsync(userId, departmentId, title, message, ChatbotOutboundType.Notification, profile);

			return true;
		}

		public async Task<bool> SendCallClosedUnitAsync(Call call, int unitId, Department department)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(call.DepartmentId))
				return false;

			if (await IsUnitHeldBackAsync(call.DepartmentId, unitId))
				return false;

			var safeCall = await _protectedProjectionService.BuildNotificationSafeCallAsync(call.DepartmentId, call, ProtectedDataEgressChannel.Push);

			// A notice, not a dispatch: the notification sound and priority, never the call's dispatch tone.
			var spm = new StandardPushMessage
			{
				Title = StringHelpers.StripHtmlTagsCharArray($"Call Closed - {safeCall.Name}"),
				SubTitle = string.IsNullOrWhiteSpace(safeCall.Number)
					? $"Closed as {DescribeCloseState(call.State)}."
					: $"Call {safeCall.Number} closed as {DescribeCloseState(call.State)}.",
				DepartmentId = call.DepartmentId,
				DepartmentCode = department?.Code ?? call.Department?.Code,
				Id = CallClosedEventCode(call.CallId)
			};

			try
			{
				return await _pushService.PushNotificationUnit(spm, unitId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		/// <summary>Push event code for a call-closed notice: "NC:{callId}".</summary>
		public static string CallClosedEventCode(int callId) => $"NC:{callId}";

		private static string DescribeCloseState(int state)
		{
			switch ((CallStates)state)
			{
				case CallStates.Closed: return "Closed";
				case CallStates.Cancelled: return "Cancelled";
				case CallStates.Unfounded: return "Unfounded";
				case CallStates.Founded: return "Founded";
				case CallStates.Minor: return "Minor";
				case CallStates.Transferred: return "Transferred";
				case CallStates.FalseAlarm: return "False Alarm";
				default: return "Closed";
			}
		}

		public Task<bool> SendNotificationAsync(string userId, int departmentId, string message, string departmentNumber, Department department, string title = "Notification", UserProfile profile = null, bool sendToICApp = false)
		{
			return SendNotificationAsync(userId, departmentId, message, departmentNumber, department, title, profile, sendToICApp, null);
		}

		public async Task<bool> SendNotificationAsync(string userId, int departmentId, string message, string departmentNumber, Department department, string title, UserProfile profile, bool sendToICApp, string eventCode)
		{
			return (await SendNotificationCoreAsync(userId, departmentId, message, departmentNumber, department, title, profile, sendToICApp, eventCode)).Eligible;
		}

		public async Task<bool> SendNotificationDeliveredAsync(string userId, int departmentId, string message, string departmentNumber, Department department, string title, UserProfile profile, bool sendToICApp, string eventCode)
		{
			return (await SendNotificationCoreAsync(userId, departmentId, message, departmentNumber, department, title, profile, sendToICApp, eventCode)).Delivered;
		}

		public async Task<bool> SendShiftNotificationAsync(string userId, int departmentId, string message, string departmentNumber, Department department, string title, UserProfile profile, string eventCode, bool exemptFromStaffingSuppression)
		{
			return (await SendNotificationCoreAsync(userId, departmentId, message, departmentNumber, department, title, profile, false, eventCode,
				honourStaffingSuppression: !exemptFromStaffingSuppression)).Delivered;
		}

		/// <summary>Eligible: the member could be sent to (the long-standing result). Delivered: at least one channel reported it sent.</summary>
		/// <param name="honourStaffingSuppression">False only for shift notices whose department exempts them (SendShiftNotificationAsync).</param>
		/// <param name="rsvpItem">An RSVP event: the email carries Yes / No / Maybe buttons instead of the reply line.</param>
		private async Task<(bool Eligible, bool Delivered)> SendNotificationCoreAsync(string userId, int departmentId, string message, string departmentNumber, Department department, string title, UserProfile profile, bool sendToICApp, string eventCode,
			bool honourStaffingSuppression = true, CalendarItem rsvpItem = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return (false, false);

			if (!await CanSendToUser(userId, departmentId, honourStaffingSuppression))
				return (false, false);

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId, false);

			var channels = NotificationChannelSelection.From(profile);
			var delivered = false;

			if (channels.Sms)
			{
				try
				{
					delivered |= await _smsService.SendNotificationAsync(userId, departmentId, $"{title} {message}", departmentNumber, profile);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			if (channels.Email)
			{
				if (profile != null && profile.EmailVerified.IsContactMethodAllowedForSending())
				{
					try
					{
						if (rsvpItem != null)
							delivered |= await _emailService.SendCalendarRsvpEmailAsync(userId, rsvpItem, title, message, false, profile);
						else
							delivered |= await _emailService.SendNotificationAsync(userId, $"{title} {message}", departmentId, profile);

					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			if (channels.Push)
			{
				var spm = new StandardPushMessage();
				spm.Title = title;
				spm.SubTitle = $"{title} {message}";
				spm.DepartmentCode = department?.Code;
				spm.DepartmentId = departmentId;
				if (!string.IsNullOrWhiteSpace(eventCode))
					spm.Id = eventCode;

				try
				{
					if (sendToICApp)
						delivered |= await _pushService.PushICNotification(spm, userId, profile);
					else
						delivered |= await _pushService.PushNotification(spm, userId, profile);

				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			delivered |= await SendChatNotificationAsync(userId, departmentId, title, message, ChatbotOutboundType.Notification, profile);

			return (true, delivered);
		}

		public Task<bool> SendCalendarAsync(string userId, int departmentId, string message, string departmentNumber, string title = "Notification", UserProfile profile = null, Department department = null)
		{
			return SendCalendarCoreAsync(userId, departmentId, message, departmentNumber, title, profile, null);
		}

		public Task<bool> SendCalendarRsvpAsync(CalendarItem calendarItem, string userId, string message, string departmentNumber, string title, UserProfile profile = null,
			Department department = null)
		{
			if (calendarItem == null)
				return Task.FromResult(false);

			return SendCalendarCoreAsync(userId, calendarItem.DepartmentId, message, departmentNumber, title, profile, calendarItem);
		}

		public async Task<bool> SendCalendarRsvpNotificationAsync(CalendarItem calendarItem, string userId, string message, string departmentNumber, Department department,
			string title, UserProfile profile = null)
		{
			if (calendarItem == null)
				return false;

			return (await SendNotificationCoreAsync(userId, calendarItem.DepartmentId, message, departmentNumber, department, title, profile, false, null,
				rsvpItem: calendarItem)).Eligible;
		}

		/// <param name="rsvpItem">An RSVP event: the email carries Yes / No / Maybe buttons instead of the reply line.</param>
		private async Task<bool> SendCalendarCoreAsync(string userId, int departmentId, string message, string departmentNumber, string title, UserProfile profile,
			CalendarItem rsvpItem)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (!await CanSendToUser(userId, departmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId, false);

			if (profile != null && profile.SendNotificationSms && profile.MobileNumberVerified.IsPhoneNumberAllowedForSending())
			{
				try
				{
					await _smsService.SendNotificationAsync(userId, departmentId, $"{title} {message}", departmentNumber, profile);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			if (profile == null || profile.SendNotificationEmail)
			{
				if (profile != null && profile.EmailVerified.IsContactMethodAllowedForSending())
				{
					try
					{
						if (rsvpItem != null)
							await _emailService.SendCalendarRsvpEmailAsync(userId, rsvpItem, title, message, true, profile);
						else
							await _emailService.SendCalendarAsync(userId, $"{title} {message}", departmentId, profile);

					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}
			}

			if (profile == null || profile.SendNotificationPush)
			{
				var spm = new StandardPushMessage();
				spm.Title = "Calendar";
				spm.SubTitle = $"{title} {message}";
				spm.DepartmentCode = null;
				spm.DepartmentId = departmentId;

				try
				{
					await _pushService.PushNotification(spm, userId, profile);

				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}

			await SendChatNotificationAsync(userId, departmentId, title, message, ChatbotOutboundType.Reminder, profile);

			return true;
		}

		public async Task<bool> SendTroubleAlertAsync(TroubleAlertEvent troubleAlertEvent, Unit unit, Call call, string departmentNumber, int departmentId, string callAddress, string unitAddress, List<UserProfile> recipients)
		{
			string personnelNames = "No Unit Roles (Accountability) Set";
			if (troubleAlertEvent.Roles != null && troubleAlertEvent.Roles.Count() > 0)
			{
				personnelNames = "";
				foreach (var role in troubleAlertEvent.Roles)
				{
					if (String.IsNullOrWhiteSpace(personnelNames))
						personnelNames = role.UserFullName;
					else
						personnelNames = personnelNames + $",{role.UserFullName}";
				}
			}

			// ADP egress (plan section 9): trouble alerts carry call fields, member names and
			// locations. Per-channel safe views; a sanitized channel keeps the unit name (asset
			// identifier, plaintext in catalog v1) so the alert stays actionable, but loses call
			// content, addresses, coordinates and the personnel roster. The channel decision is
			// made even when there is NO call — a call-less trouble alert still carries the unit
			// location and the personnel roster.
			//
			// No recipient language here, unlike the per-member dispatch paths: a trouble alert fans
			// out to a whole roster in one call, so the safe view is built once for readers who may
			// not share a language. It falls back to English rather than picking one member's.
			var pushCall = call != null ? await _protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, ProtectedDataEgressChannel.Push) : null;
			var smsCall = call != null ? await _protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, ProtectedDataEgressChannel.Sms) : null;
			var emailCall = call != null ? await _protectedProjectionService.BuildNotificationSafeCallAsync(departmentId, call, ProtectedDataEgressChannel.Email) : null;
			var pushSanitized = call != null
				? !ReferenceEquals(pushCall, call)
				: await _protectedProjectionService.IsChannelSanitizedAsync(departmentId, ProtectedDataEgressChannel.Push);
			var smsSanitized = call != null
				? !ReferenceEquals(smsCall, call)
				: await _protectedProjectionService.IsChannelSanitizedAsync(departmentId, ProtectedDataEgressChannel.Sms);
			var emailSanitized = call != null
				? !ReferenceEquals(emailCall, call)
				: await _protectedProjectionService.IsChannelSanitizedAsync(departmentId, ProtectedDataEgressChannel.Email);
			// A trouble alert can carry personnel and locations even without a call, so the chat
			// channel decision is made unconditionally; like the three above it is resolved once for
			// the whole fan-out rather than per recipient.
			var chatSanitized = await _protectedProjectionService.IsChannelSanitizedAsync(departmentId, ProtectedDataEgressChannel.ChatPlatform);

			var emailEvent = troubleAlertEvent;
			if (emailSanitized)
			{
				emailEvent = new TroubleAlertEvent
				{
					UnitId = troubleAlertEvent.UnitId,
					CallId = troubleAlertEvent.CallId,
					UserId = troubleAlertEvent.UserId,
					DepartmentId = troubleAlertEvent.DepartmentId,
					TimeStamp = troubleAlertEvent.TimeStamp
				};
			}

			foreach (var recipient in recipients)
			{
				if (!await CanSendToUser(recipient.UserId, departmentId))
					continue;

				if (!Config.SystemBehaviorConfig.DoNotBroadcast || Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				{
					try
					{
						await _chatbotOutboundService.SendToUserAsync(recipient.UserId, departmentId,
							new ChatbotOutboundMessage
							{
								Type = ChatbotOutboundType.Notification,
								Title = $"TROUBLE ALERT for {unit.Name}",
								Body = chatSanitized ? "Protected — sign in to Resgrid" : string.Join("\n",
									new[] { unitAddress, call?.Name, callAddress, personnelNames }.Where(value => !string.IsNullOrWhiteSpace(value))),
								ReferenceId = call?.CallId.ToString()
							});
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}

				// Send a Push Notification
				if (recipient.SendPush)
				{
					var spc = new StandardPushCall();

					if (pushCall != null)
						spc.CallId = pushCall.CallId;

					spc.Title = string.Format("TROUBLE ALERT for {0}", unit.Name);
					spc.Priority = (int)CallPriority.Emergency;
					spc.ActiveCallCount = 1;
					spc.DepartmentId = departmentId;
					spc.DepartmentCode = pushCall?.Department?.Code;

					string subTitle = String.Empty;
					if (!pushSanitized && !String.IsNullOrWhiteSpace(unitAddress))
					{
						spc.Title = string.Format("TROUBLE ALERT for {0} at {1}", unit.Name, unitAddress);
					}

					spc.Title = StringHelpers.StripHtmlTagsCharArray(spc.Title);

					try
					{
						await _pushService.PushCall(spc, recipient.UserId, recipient);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				}

				// Send an SMS Message
				if (recipient.SendSms)
				{
					if (recipient.MobileNumberVerified.IsPhoneNumberAllowedForSending())
					{
						try
						{
							await _smsService.SendTroubleAlertAsync(unit, smsCall, smsSanitized ? null : unitAddress, departmentNumber, departmentId, recipient);
						}
						catch (Exception ex)
						{
							Logging.LogException(ex);
						}
					}
				}

				// Send an Email
				if (recipient.SendEmail)
				{
					if (recipient.EmailVerified.IsContactMethodAllowedForSending())
					{
						try
						{
							await _emailService.SendTroubleAlert(emailEvent, unit, emailCall,
								emailSanitized ? null : callAddress, emailSanitized ? null : unitAddress,
								emailSanitized ? "Protected — sign in to Resgrid" : personnelNames, recipient);
						}
						catch (Exception ex)
						{
							Logging.LogException(ex);
						}
					}
				}
			}

			return true;
		}


		public async Task<bool> SendTextMessageAsync(string userId, string title, string message, int departmentId, string departmentNumber, UserProfile profile = null)
		{
			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			if (profile == null || !profile.MobileNumberVerified.IsPhoneNumberAllowedForSending())
				return false;

			return await _smsService.SendTextAsync(userId, title, message, departmentId, departmentNumber, profile);
		}

		/// <summary>True when a linked chat platform reported the message delivered.</summary>
		private async Task<bool> SendChatNotificationAsync(string userId, int departmentId, string title, string body,
			ChatbotOutboundType type, UserProfile profile)
		{
			try
			{
				// Notification and calendar text can contain protected names and locations, so use
				// the same per-recipient safe projection as ordinary messages before chat delivery.
				var chatMessage = await _protectedProjectionService.BuildNotificationSafeMessageAsync(
					departmentId, new Message { Subject = title, Body = body, DepartmentId = departmentId,
						ReceivingUserId = userId, SystemGenerated = true },
					ProtectedDataEgressChannel.ChatPlatform, profile?.Language);
				var result = await _chatbotOutboundService.SendToUserAsync(userId, departmentId,
					new ChatbotOutboundMessage { Type = type, Title = chatMessage.Subject, Body = chatMessage.Body });
				return result?.AnyDelivered == true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		/// <summary>
		/// Whether the dispatching department's plan pays for phone calls. The member's own voice flag cannot answer it (SmsService has
		/// the same rule for texts). Billing that cannot be reached never holds back a page.
		/// </summary>
		private async Task<bool> DoesPlanIncludeCallsAsync(int departmentId) =>
			await _subscriptionsService.GetTextAndVoiceAccessAsync(departmentId) != TextAndVoiceAccess.NotIncluded;

		/// <summary>
		/// Another organization's unit (Dispatch Settings, Page external resources off): it is on the call for the record, and
		/// nothing about the call is sent to it. Every send about a call checks this or <see cref="IsMemberHeldBackAsync"/>.
		/// </summary>
		private async Task<bool> IsUnitHeldBackAsync(int departmentId, int unitId)
		{
			return _externalPaging != null && await _externalPaging.IsUnitHeldBackAsync(departmentId, unitId);
		}

		/// <summary>As <see cref="IsUnitHeldBackAsync"/>, for a member of an external group.</summary>
		private async Task<bool> IsMemberHeldBackAsync(int departmentId, string userId)
		{
			return _externalPaging != null && await _externalPaging.IsMemberHeldBackAsync(departmentId, userId);
		}

		private async Task<bool> CanSendToUser(string userId, int departmentId, bool honourStaffingSuppression = true)
		{
			// Filter out disabled or deleted users
			if (!string.IsNullOrWhiteSpace(userId))
			{
				var member = await _departmentsService.GetDepartmentMemberAsync(userId, departmentId, false);
				if (member == null || member.IsDisabled.GetValueOrDefault() || member.IsDeleted)
					return false;
			}

			// Shift notices a department exempts from staffing suppression (shifts plan SM1): disabled and deleted members were dropped above.
			if (!honourStaffingSuppression)
				return true;

			var supressStaffingInfo = await _departmentSettingsService.GetDepartmentStaffingSuppressInfoAsync(departmentId);
			var lastUserStaffing = await _userStateService.GetLastUserStateByUserIdAsync(userId);

			// Looks like this was a bug, lastUserStaffing was going through here == null. -SJ
			if (lastUserStaffing != null && supressStaffingInfo != null && supressStaffingInfo.EnableSupressStaffing)
			{
				// The shared rule (StaffingSuppression): an exact level, or a meaning entry for every level with that staffing base
				// type, built-in or the department's own; the department's levels are only read when such an entry exists.
				var staffingBaseTypes = StaffingSuppression.HasMeanings(supressStaffingInfo)
					? StatusMatch.StaffingBaseTypes(_customStateService != null ? await _customStateService.GetAllCustomStatesForDepartmentAsync(departmentId) : null)
					: null;

				if (StaffingSuppression.IsSuppressed(supressStaffingInfo, lastUserStaffing.State, staffingBaseTypes))
					return false;
			}

			return true;
		}
	}
}
