using System;
using System.Linq;
using System.Net.Mail;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Framework;
using SystemMessagesResources = Resgrid.Localization.Areas.User.SystemMessages.SystemMessagesResources;

namespace Resgrid.Services
{
	public class SmsService : ISmsService
	{
		private readonly IUserProfileService _userProfileService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly ITextMessageProvider _textMessageProvider;
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly IEmailSender _emailSender;
		private readonly ISubscriptionsService _subscriptionsService;
		private readonly ICacheProvider _cacheProvider;
		private readonly IPhoneNumberProcesserProvider _phoneNumberProcesser;

		public SmsService(IUserProfileService userProfileService, IGeoLocationProvider geoLocationProvider,
			ITextMessageProvider textMessageProvider, IDepartmentSettingsService departmentSettingsService,
			IEmailSender emailSender, ISubscriptionsService subscriptionsService, ICacheProvider cacheProvider,
			IPhoneNumberProcesserProvider phoneNumberProcesser)
		{
			_userProfileService = userProfileService;
			_geoLocationProvider = geoLocationProvider;
			_textMessageProvider = textMessageProvider;
			_departmentSettingsService = departmentSettingsService;
			_emailSender = emailSender;
			_subscriptionsService = subscriptionsService;
			_cacheProvider = cacheProvider;
			_phoneNumberProcesser = phoneNumberProcesser;
		}


		/// <summary>
		/// The member text gate, checked here as well as by CommunicationService so a caller that comes straight to this service
		/// cannot skip it: a member's mobile number (and the carrier gateway address made from it) gets a text only once its owner
		/// has verified it. A missing profile has nothing verified.
		/// </summary>
		private static bool IsMemberMobileVerified(UserProfile profile) => profile != null && profile.MobileNumberVerified.IsPhoneNumberAllowedForSending();

		/// <summary>
		/// Whether the sending department's plan pays for texts. The member's own flags cannot answer it: they belong to the person,
		/// who may also be in a paid department, and stay on after a downgrade. Billing that cannot be reached never holds back a text.
		/// </summary>
		private async Task<bool> DoesPlanIncludeTextsAsync(int departmentId, Payment payment = null, Func<int, bool> canPlanSend = null)
		{
			if (payment != null && canPlanSend != null)
				return canPlanSend(payment.PlanId);

			return await _subscriptionsService.GetTextAndVoiceAccessAsync(departmentId) != TextAndVoiceAccess.NotIncluded;
		}

		/// <summary>
		/// The number to hand a direct provider send (Twilio/SignalWire), in E.164.
		/// <para>
		/// Not <see cref="UserProfile.GetPhoneNumber"/>: that returns the display form, which strips the
		/// leading "+" while keeping the country code. Twilio receives the value verbatim, so the result
		/// is not a valid 'To' - fatal for any non-US number, which has no meaning at all without its
		/// "+". CommunicationTestService already normalizes off the raw profile number for the same
		/// reason; this is the same treatment for the dispatch path.
		/// </para>
		/// </summary>
		private string ResolveDirectSendNumber(UserProfile profile)
		{
			var processed = _phoneNumberProcesser?.Process(profile?.MobileNumber);

			if (processed != null && processed.IsValid && !string.IsNullOrWhiteSpace(processed.InternationalNumber))
				return processed.InternationalNumber;

			// Unparseable: fall back to the previous behaviour rather than dropping the message. The
			// provider logs and swallows an invalid 'To', which is what happened before this too.
			return profile?.GetPhoneNumber();
		}

		/// <summary>
		/// The number to embed in a carrier SMS-gateway address, in national form.
		/// <para>
		/// The CarriersMap templates ("{0}@vtext.com", "{0}@txt.att.net") are US carrier gateways and
		/// expect the bare 10-digit number. A stored E.164 value run through
		/// <see cref="UserProfile.GetPhoneNumber"/> yields 11 digits with the leading country code, which
		/// addresses a mailbox that does not exist. Every non-US carrier in the map is a direct-send
		/// carrier, so the national form is the right one here.
		/// </para>
		/// </summary>
		private string ResolveGatewayNumber(UserProfile profile)
		{
			var processed = _phoneNumberProcesser?.Process(profile?.MobileNumber);

			if (processed != null && processed.IsValid && !string.IsNullOrWhiteSpace(processed.LocalNumber))
				return processed.LocalNumber;

			return profile?.GetPhoneNumber();
		}

		public async Task<bool> SendMessageAsync(Message message, string departmentNumber, int departmentId, UserProfile profile = null, Payment payment = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (profile == null && !String.IsNullOrWhiteSpace(message.ReceivingUserId))
				profile = await _userProfileService.GetProfileByUserIdAsync(message.ReceivingUserId);

			MailMessage email = new MailMessage();

			/* Costs for sending SMS are getting a bit insane and due to the 'spammy' nature of these
			 * i.e. sending the same message to n recipients, it's a pain in the ass to explain that
			 * to the sms providers out there. Beacuse of that I have to turn off SMS functionality
			 * for the free departments and limit message functionality for some paid departments. -SJ 6-20-2023
			 */
			if (!await DoesPlanIncludeTextsAsync(departmentId, payment, _subscriptionsService.CanPlanSendMessageSms))
				return true;

			if (profile != null && profile.SendMessageSms && IsMemberMobileVerified(profile))
			{
				if (Config.SystemBehaviorConfig.DepartmentsToForceSmsGateway.Contains(departmentId))
				{
					await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatTextForMessage(message.Subject, message.Body, ShouldDiscloseOptOut(profile.UserId)),
						departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, true, false);
				}
				else if (Carriers.DirectSendCarriers.Contains((MobileCarriers)profile.MobileCarrier))
				{
					await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatTextForMessage(message.Subject, message.Body, ShouldDiscloseOptOut(profile.UserId)),
						departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, false, false);
				}
				else
				{
					email.To.Add(string.Format(Carriers.CarriersMap[(MobileCarriers)profile.MobileCarrier], ResolveGatewayNumber(profile)));

					email.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "RGMsg");
					email.Subject = message.Subject;

					if (!string.IsNullOrEmpty(message.Body))
					{
						email.Body = HtmlToTextHelper.ConvertHtml(message.Body);
						email.Body = StringHelpers.StripHtmlTagsCharArray(email.Body);
					}
					email.IsBodyHtml = false;

					await _emailSender.SendEmail(email);
				}
			}

			return true;
		}

		public async Task<bool> SendCallAsync(Call call, CallDispatch dispatch, string departmentNumber, int departmentId, UserProfile profile = null, string address = null, Payment payment = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(dispatch.UserId);

			/* Costs for sending SMS are getting a bit insane and due to the 'spammy' nature of these
			 * i.e. sending the same message to n recipients, it's a pain in the ass to explain that
			 * to the sms providers out there. Beacuse of that I have to turn off SMS functionality
			 * for the free departments and limit message functionality for some paid departments. -SJ 6-20-2023
			 */
			if (!await DoesPlanIncludeTextsAsync(departmentId, payment, _subscriptionsService.CanPlanSendCallSms))
				return false;

			if (profile != null && profile.SendSms && IsMemberMobileVerified(profile))
			{
				if (String.IsNullOrWhiteSpace(address))
				{
					if (!String.IsNullOrWhiteSpace(call.Address))
					{
						address = call.Address;
					}
					else if (!string.IsNullOrEmpty(call.GeoLocationData))
					{
						try
						{
							string[] points = call.GeoLocationData.Split(char.Parse(","));

							if (points != null && points.Length == 2)
							{
								address = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(points[0]), double.Parse(points[1]));
							}
						}
						catch
						{
						}
					}
				}

				//if (Config.SystemBehaviorConfig.DepartmentsToForceSmsGateway.Contains(departmentId))
				//{
				//	string text = HtmlToTextHelper.ConvertHtml(call.NatureOfCall);
				//	text = StringHelpers.StripHtmlTagsCharArray(text);
				//	text = text + " " + address;

				//	if (call.Protocols != null && call.Protocols.Any())
				//	{
				//		string protocols = String.Empty;
				//		foreach (var protocol in call.Protocols)
				//		{
				//			if (!String.IsNullOrWhiteSpace(protocol.Data))
				//			{
				//				if (String.IsNullOrWhiteSpace(protocols))
				//					protocols = protocol.Data;
				//				else
				//					protocols = protocol + "," + protocol.Data;
				//			}
				//		}

				//		if (!String.IsNullOrWhiteSpace(protocols))
				//			text = text + " (" + protocols + ")";
				//	}

				//	if (!String.IsNullOrWhiteSpace(call.ShortenedAudioUrl))
				//	{
				//		text = text + " " + call.ShortenedAudioUrl;
				//	}
				//	//else if (!String.IsNullOrWhiteSpace(call.ShortenedCallUrl))
				//	//{
				//	//	text = text + " " + call.ShortenedCallUrl;
				//	//}

				//	await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatTextForMessage(call.Name, text, ShouldDiscloseOptOut(profile.UserId)), departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, true, true);

				//	if (Config.SystemBehaviorConfig.SendCallsToSmsEmailGatewayAdditionally)
				//		SendCallViaEmailSmsGateway(call, address, profile);
				//}

				if (Carriers.DirectSendCarriers.Contains((MobileCarriers)profile.MobileCarrier))
				{
					string text = HtmlToTextHelper.ConvertHtml(call.NatureOfCall);
					text = StringHelpers.StripHtmlTagsCharArray(text);
					text = text + " " + address;

					if (call.Protocols != null && call.Protocols.Any())
					{
						// The codes as before; Protocols P4 adds the lead determinant and protocol name when the department turned it on.
						var showDeterminant = call.Protocols.Any(p => p != null && !p.IsRemoved && !string.IsNullOrWhiteSpace(p.Determinant))
							&& (await _departmentSettingsService.GetProtocolLibrarySettingsAsync(departmentId))?.ShowDeterminantInDispatch == true;
						string protocols = ProtocolDispatchText.SmsProtocols(call.Protocols, showDeterminant);

						if (!String.IsNullOrWhiteSpace(protocols))
							text = text + " (" + protocols + ")";
					}

					if (!String.IsNullOrWhiteSpace(call.ShortenedAudioUrl))
					{
						text = text + " " + call.ShortenedAudioUrl;
					}
					//else if (!String.IsNullOrWhiteSpace(call.ShortenedCallUrl))
					//{
					//	text = text + " " + call.ShortenedCallUrl;
					//}

					return await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatTextForMessage(call.Name, text, ShouldDiscloseOptOut(profile.UserId)), departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, false, true);
				}
				else
				{
					await SendCallViaEmailSmsGatewayAsync(call, address, profile);
					return true;
				}
			}

			return false;
		}

		public async Task<bool> SendCancelCallAsync(Call call, CallDispatch dispatch, string departmentNumber, int departmentId, UserProfile profile = null, string address = null, Payment payment = null)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(dispatch.UserId);

			if (!await DoesPlanIncludeTextsAsync(departmentId, payment, _subscriptionsService.CanPlanSendCallSms))
				return true;

			if (profile != null && profile.SendSms && IsMemberMobileVerified(profile))
			{
				if (String.IsNullOrWhiteSpace(address))
				{
					if (!String.IsNullOrWhiteSpace(call.Address))
					{
						address = call.Address;
					}
					else if (!string.IsNullOrEmpty(call.GeoLocationData))
					{
						try
						{
							string[] points = call.GeoLocationData.Split(char.Parse(","));

							if (points != null && points.Length == 2)
							{
								address = await _geoLocationProvider.GetAproxAddressFromLatLong(double.Parse(points[0]), double.Parse(points[1]));
							}
						}
						catch
						{
						}
					}
				}

				if (Carriers.DirectSendCarriers.Contains((MobileCarriers)profile.MobileCarrier))
				{
					string text = "CANCELLED: " + HtmlToTextHelper.ConvertHtml(call.NatureOfCall);
					text = StringHelpers.StripHtmlTagsCharArray(text);
					text = text + " " + address;

					if (call.Protocols != null && call.Protocols.Any())
					{
						string protocols = String.Empty;
						foreach (var protocol in call.Protocols.Where(x => !x.IsRemoved))
						{
							if (!String.IsNullOrWhiteSpace(protocol.Data))
							{
								if (String.IsNullOrWhiteSpace(protocols))
									protocols = protocol.Data;
								else
									protocols = protocols + "," + protocol.Data;
							}
						}

						if (!String.IsNullOrWhiteSpace(protocols))
							text = text + " (" + protocols + ")";
					}

					await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatTextForMessage(call.Name, text, ShouldDiscloseOptOut(profile.UserId)), departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, false, true);
				}
				else
				{
					await SendCancelCallViaEmailSmsGatewayAsync(call, address, profile);
				}
			}

			return true;
		}

		private async Task SendCancelCallViaEmailSmsGatewayAsync(Call call, string address, UserProfile profile)
		{
			MailMessage email = new MailMessage();
			email.To.Add(string.Format(Carriers.CarriersMap[(MobileCarriers)profile.MobileCarrier], ResolveGatewayNumber(profile)));

			email.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "RGCall");
			email.Subject = "CANCELLED: " + call.Name;

			if (!string.IsNullOrEmpty(call.NatureOfCall))
			{
				string text = "CANCELLED: " + HtmlToTextHelper.ConvertHtml(call.NatureOfCall);
				text = StringHelpers.StripHtmlTagsCharArray(text);
				email.Body = text + " " + address;
			}

			try
			{
				await _emailSender.SendEmail(email);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}
		}

		private async Task SendCallViaEmailSmsGatewayAsync(Call call, string address, UserProfile profile)
		{
			MailMessage email = new MailMessage();
			email.To.Add(string.Format(Carriers.CarriersMap[(MobileCarriers)profile.MobileCarrier], ResolveGatewayNumber(profile)));

			email.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "RGCall");
			email.Subject = call.Name;

			if (!string.IsNullOrEmpty(call.NatureOfCall))
			{
				email.Body = HtmlToTextHelper.ConvertHtml(call.NatureOfCall);
				email.Body = StringHelpers.StripHtmlTagsCharArray(email.Body);
			}

			email.Body = email.Body + " " + address;

			if (!String.IsNullOrWhiteSpace(call.ShortenedAudioUrl))
			{
				email.Body = email.Body + " " + call.ShortenedAudioUrl;
			}
			//else if (!String.IsNullOrWhiteSpace(call.ShortenedCallUrl))
			//{
			//	email.Body = email.Body + " " + call.ShortenedCallUrl;
			//}

			email.IsBodyHtml = false;

			try
			{
				await _emailSender.SendEmail(email);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}
		}

		public async Task SendTroubleAlertAsync(Unit unit, Call call, string unitAddress, string departmentNumber, int departmentId, UserProfile profile)
		{
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(unit.DepartmentId))
				return;

			if (profile != null && profile.SendSms && IsMemberMobileVerified(profile) && await DoesPlanIncludeTextsAsync(departmentId))
			{
				string text = $"for {unit.Name} at {unitAddress}";

				if (Config.SystemBehaviorConfig.DepartmentsToForceSmsGateway.Contains(departmentId))
				{
					await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatTextForMessage("Trouble Alert", text, ShouldDiscloseOptOut(profile.UserId)), departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, true, false);
				}
				else if (Carriers.DirectSendCarriers.Contains((MobileCarriers)profile.MobileCarrier))
				{
					await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatTextForMessage("Trouble Alert", text, ShouldDiscloseOptOut(profile.UserId)), departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, false, false);
				}
				else
				{
					MailMessage email = new MailMessage();
					email.To.Add(string.Format(Carriers.CarriersMap[(MobileCarriers)profile.MobileCarrier], ResolveGatewayNumber(profile)));

					email.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "RGCall");
					email.Subject = text;

					email.Body = text;
					email.IsBodyHtml = false;

					await _emailSender.SendEmail(email);
				}
			}
		}

		public async Task<bool> SendTextAsync(string userId, string title, string message, int departmentId, string departmentNumber, UserProfile profile = null)
		{
			// TODO: This method should only be working with Twilio for inbound text message support

			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			var email = new MailMessage();

			if (profile != null && profile.SendMessageSms && IsMemberMobileVerified(profile))
			{
				if (!await DoesPlanIncludeTextsAsync(departmentId))
					return false;

				if (Carriers.DirectSendCarriers.Contains((MobileCarriers)profile.MobileCarrier))
				{
					//string departmentNumber = _departmentSettingsService.GetTextToCallNumberForDepartment(departmentId);
					await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatTextForMessage(title, message, ShouldDiscloseOptOut(profile.UserId)), departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, false, false);
				}
				else
				{
					email.To.Add(string.Format(Carriers.CarriersMap[(MobileCarriers)profile.MobileCarrier], ResolveGatewayNumber(profile)));

					email.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "RGNot");

					if (!string.IsNullOrEmpty(title))
						email.Subject = title;

					if (!string.IsNullOrEmpty(message))
					{
						email.Body = HtmlToTextHelper.ConvertHtml(message);
						email.Body = StringHelpers.StripHtmlTagsCharArray(email.Body);
					}
					email.IsBodyHtml = false;

					await _emailSender.SendEmail(email);
				}
			}

			return true;
		}

		public async Task<bool> SendNotificationAsync(string userId, int departmentId, string message, string departmentNumber, UserProfile profile = null)
		{
			if (profile == null)
				profile = await _userProfileService.GetProfileByUserIdAsync(userId);

			var email = new MailMessage();

			if (profile != null && profile.SendNotificationSms && IsMemberMobileVerified(profile))
			{
				if (!await DoesPlanIncludeTextsAsync(departmentId))
					return false;

				if (Config.SystemBehaviorConfig.DepartmentsToForceSmsGateway.Contains(departmentId))
				{
					await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatNotificationForMessage(message, ShouldDiscloseOptOut(profile.UserId)),
						departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, true, false);
				}
				else if (Carriers.DirectSendCarriers.Contains((MobileCarriers)profile.MobileCarrier))
				{
					//string departmentNumber = _departmentSettingsService.GetTextToCallNumberForDepartment(departmentId);
					await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile), FormatNotificationForMessage(message, ShouldDiscloseOptOut(profile.UserId)),
						departmentNumber, (MobileCarriers)profile.MobileCarrier, departmentId, false, false);
				}
				else
				{
					email.To.Add(string.Format(Carriers.CarriersMap[(MobileCarriers)profile.MobileCarrier], ResolveGatewayNumber(profile)));

					email.From = new MailAddress(Config.OutboundEmailServerConfig.FromMail, "Resgrid");
					email.Subject = "Notification";
					email.Body = HtmlToTextHelper.ConvertHtml(message);
					email.IsBodyHtml = false;

					await _emailSender.SendEmail(email);
				}
			}

			return true;
		}

		public async Task<bool> SendProtectedDispatchChallengeAsync(UserProfile profile, int departmentId, string departmentNumber, string challengeText, Payment payment = null)
		{
			// Same kill switch and plan gate as SendCallAsync. A false here falls back to SendCallAsync,
			// which applies both gates again, so nothing is sent either way.
			if (Config.SystemBehaviorConfig.DoNotBroadcast && !Config.SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(departmentId))
				return false;

			if (!await DoesPlanIncludeTextsAsync(departmentId, payment, _subscriptionsService.CanPlanSendCallSms))
				return false;

			if (profile == null || !profile.SendSms || profile.MobileNumberVerified != true || string.IsNullOrWhiteSpace(challengeText))
				return false;
			// Dispatch preferences apply, and the sender must accept replies. Never use an email-to-SMS gateway.
			return await _textMessageProvider.SendTextMessage(ResolveDirectSendNumber(profile),
				FormatNotificationForMessage(challengeText, ShouldDiscloseOptOut(profile.UserId)), departmentNumber,
				(MobileCarriers)profile.MobileCarrier, departmentId, false, false);
		}

		public async Task<bool> SendSmsVerificationCodeAsync(string toPhoneNumber, string verificationCode, string departmentNumber, string culture = null)
		{
			if (string.IsNullOrWhiteSpace(toPhoneNumber))
				return false;

			try
			{
				string messageBody = SystemMessagesResources.Get("VerificationCodeSmsBody", culture, verificationCode, Config.VerificationConfig.VerificationCodeExpiryMinutes);

				// Always use direct provider send for verification — never email-to-SMS gateway,
				// since we need deterministic delivery for security-critical codes.
				await _textMessageProvider.SendTextMessage(
					toPhoneNumber,
					messageBody,
					departmentNumber,
					MobileCarriers.None,
					0,
					false,
					false);

				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		public async Task<bool> SendCommunicationTestAsync(string toPhoneNumber, string message, string departmentNumber, MobileCarriers carrier, int departmentId)
		{
			if (string.IsNullOrWhiteSpace(toPhoneNumber) || string.IsNullOrWhiteSpace(message))
				return false;

			try
			{
				// Direct provider send only. The recipient confirms the test by replying with the run
				// code, and a reply is only routed back to us when the message came from our number --
				// the email-to-SMS gateway path would deliver but leave the recipient unable to answer.
				return await _textMessageProvider.SendTextMessage(
					toPhoneNumber,
					message,
					departmentNumber,
					carrier,
					departmentId,
					false,
					false);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return false;
			}
		}

		private string FormatCallSubject(Call call)
		{
			if (call.IsCritical)
				return string.Format("New CRITICAL Call: {0} {1}", call.GetPriorityTag(), call.Name);

			return string.Format("New Call: {0} {1}", call.GetPriorityTag(), call.Name);
		}

		// A2P/TCPA opt-out disclosure. Per CTIA/10DLC guidance this only needs to appear on the first
		// message to a recipient and then periodically -- STOP/HELP keywords are enforced at the
		// Twilio/SignalWire account level regardless -- so it is appended on a rolling cadence rather
		// than on every message (see ShouldDiscloseOptOut) to keep messages short.
		private const string SmsOptOutFooter = "STOP to opt out, HELP for help.";

		// Brand identifier inserted near the start of every non-OTP outbound text message so
		// recipients know the message was sent through Resgrid on behalf of their department.
		private const string SmsViaResgrid = "(Resgrid)";

		// Cadence at which the opt-out footer is re-shown to a given recipient, and the cache key
		// (auto environment-prefixed) that tracks the last disclosure via a rolling TTL.
		private static readonly TimeSpan SmsOptOutDisclosureInterval = TimeSpan.FromDays(30);
		private const string SmsOptOutDisclosureCacheKey = "SmsOptOutDisclosure_{0}";
		private const string SmsDisclosedCacheMarker = "1";

		private string FormatTextForMessage(string title, string body, bool includeOptOut)
		{
			string text = HtmlToTextHelper.ConvertHtml(body);
			text = StringHelpers.StripHtmlTagsCharArray(text);

			return AppendOptOutFooter(String.Format("{0} {1} : {2}", title, SmsViaResgrid, text), includeOptOut);
		}

		// Notifications are sent without a title/subject prefix, so put the brand marker near the
		// start of the body.
		private string FormatNotificationForMessage(string message, bool includeOptOut)
		{
			return AppendOptOutFooter(String.Format("{0} {1}", SmsViaResgrid, message), includeOptOut);
		}

		private static string AppendOptOutFooter(string message, bool includeOptOut)
		{
			if (!includeOptOut)
				return message;

			return message + "\n" + SmsOptOutFooter;
		}

		// Returns true the first time we text a recipient and again once the disclosure interval
		// lapses; the rolling cache TTL drives the cadence (the fallback only runs on a cache miss).
		// Defaults to true (disclose) whenever we cannot reliably track the recipient, so we never
		// under-disclose for compliance.
		private bool ShouldDiscloseOptOut(string userId)
		{
			if (string.IsNullOrWhiteSpace(userId) || !Config.SystemBehaviorConfig.CacheEnabled)
				return true;

			try
			{
				bool firstDisclosure = false;

				_cacheProvider.Retrieve<string>(
					string.Format(SmsOptOutDisclosureCacheKey, userId),
					() =>
					{
						firstDisclosure = true;
						return SmsDisclosedCacheMarker;
					},
					SmsOptOutDisclosureInterval);

				return firstDisclosure;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return true;
			}
		}
	}
}
