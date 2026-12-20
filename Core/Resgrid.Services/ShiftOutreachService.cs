using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM5 outreach (shifts plan §4.10 "SMS and voice cost"; free, SMS and voice metered by count): the one place vacancy offers,
	/// emergency recalls and deployment polls reach members (push, SMS, voice, email) and where the month's SMS and voice use and the quiet
	/// hours are read. The callers (VacancyService, RecallService) decide the channels against the policy, caps and quiet hours; this sends
	/// over the ones asked for that the member can be reached on and has not turned off. Answers come back elsewhere: SMS through the chatbot
	/// (TextResponseResolver), voice through the Twilio ShiftOfferCall / RecallCall endpoints, push and web through the vacancy and recall
	/// services. A delivery failure is logged and left out of the result, never thrown.
	/// </summary>
	public class ShiftOutreachService : IShiftOutreachService
	{
		private readonly IDepartmentSettingsService _settings;
		private readonly IDepartmentsService _departments;
		private readonly IUserProfileService _profiles;
		private readonly IUsersService _users;
		private readonly IVacancyCampaignsRepository _campaignRows;
		private readonly IVacancyOffersRepository _offerRows;
		private readonly IStaffingVacanciesRepository _vacancyRows;
		private readonly IRecallsRepository _recallRows;
		private readonly IRecallResponsesRepository _responseRows;
		private readonly IShiftsRepository _shiftRows;
		private readonly IShiftPositionsRepository _positionRows;
		private readonly IPersonnelRolesRepository _roleRows;
		private readonly IPushService _push;
		private readonly ISmsService _sms;
		private readonly IOutboundVoiceProvider _voice;
		private readonly IEmailSender _email;
		private readonly IPhoneNumberProcesserProvider _phoneNumbers;

		public ShiftOutreachService(IDepartmentSettingsService settings, IDepartmentsService departments, IUserProfileService profiles, IUsersService users,
			IVacancyCampaignsRepository campaignRows, IVacancyOffersRepository offerRows, IStaffingVacanciesRepository vacancyRows, IRecallsRepository recallRows,
			IRecallResponsesRepository responseRows, IShiftsRepository shiftRows, IShiftPositionsRepository positionRows, IPersonnelRolesRepository roleRows,
			IPushService push, ISmsService sms, IOutboundVoiceProvider voice, IEmailSender email, IPhoneNumberProcesserProvider phoneNumbers)
		{
			_settings = settings;
			_departments = departments;
			_profiles = profiles;
			_users = users;
			_campaignRows = campaignRows;
			_offerRows = offerRows;
			_vacancyRows = vacancyRows;
			_recallRows = recallRows;
			_responseRows = responseRows;
			_shiftRows = shiftRows;
			_positionRows = positionRows;
			_roleRows = roleRows;
			_push = push;
			_sms = sms;
			_voice = voice;
			_email = email;
			_phoneNumbers = phoneNumbers;
		}

		// ---- budget ----

		public async Task<OutreachBudget> GetBudgetAsync(int departmentId, DateTime nowUtc)
		{
			var policy = (await _settings.GetVacancyDeliveryPolicyAsync(departmentId) ?? new VacancyDeliveryPolicy()).Normalized();
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var since = MonthStartUtc(nowUtc, department);
			var campaigns = await _campaignRows.GetUsageSinceAsync(departmentId, since);
			var recalls = await _recallRows.GetUsageSinceAsync(departmentId, since);

			return new OutreachBudget
			{
				Policy = policy,
				MonthlySmsUsed = campaigns.Sms + recalls.Sms,
				MonthlyVoiceUsed = campaigns.Voice + recalls.Voice,
				QuietNow = policy.IsQuietAt(LocalMinute(nowUtc, department))
			};
		}

		/// <summary>The first instant of the department-local month that <paramref name="nowUtc"/> falls in, as UTC (UTC when no department).</summary>
		public static DateTime MonthStartUtc(DateTime nowUtc, Department department)
		{
			if (department == null)
				return new DateTime(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
			var local = ShiftOutreachText.Local(nowUtc, department);
			return new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
		}

		/// <summary>The department-local minute of the day (0-1439) for the quiet hours.</summary>
		public static int LocalMinute(DateTime nowUtc, Department department)
		{
			var local = ShiftOutreachText.Local(nowUtc, department);
			return local.Hour * 60 + local.Minute;
		}

		// ---- reachability ----

		public Task<int> GetReachableChannelsAsync(int departmentId, string userId) =>
			GetReachableChannelsAsync(departmentId, userId, OutreachKinds.VacancyOffer);

		public async Task<int> GetReachableChannelsAsync(int departmentId, string userId, OutreachKinds kind)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return 0;
			var profile = await _profiles.GetProfileByUserIdAsync(userId);
			if (profile == null)
				return 0;
			return ReachableChannels(profile, EmailAddress(profile, userId), kind);
		}

		/// <summary>
		/// The channels a member can be reached on for <paramref name="kind"/>: push when its opt-in is on; SMS on a VERIFIED mobile whose
		/// SMS opt-in is on (a STOP reply turns every SMS opt-in off); voice when calls by voice are on and the number the member is called on
		/// is verified; email when there is an address that is not pending verification. An emergency recall also counts the call (dispatch)
		/// opt-ins; the other kinds count the notification opt-ins.
		/// </summary>
		public static int ReachableChannels(UserProfile profile, string emailAddress, OutreachKinds kind)
		{
			if (profile == null)
				return 0;

			var critical = kind == OutreachKinds.EmergencyRecall;
			var channels = OutreachChannels.None;
			if (profile.SendNotificationPush || (critical && profile.SendPush))
				channels |= OutreachChannels.Push;
			if (profile.MobileNumberVerified == true && !string.IsNullOrWhiteSpace(profile.MobileNumber)
				&& (profile.SendNotificationSms || (critical && profile.SendSms)))
				channels |= OutreachChannels.Sms;
			if (profile.VoiceForCall && VoiceNumber(profile) != null)
				channels |= OutreachChannels.Voice;
			if (!string.IsNullOrWhiteSpace(emailAddress) && emailAddress.Contains('@') && profile.EmailVerified.IsContactMethodAllowedForSending()
				&& (profile.SendNotificationEmail || (critical && profile.SendEmail)))
				channels |= OutreachChannels.Email;
			return (int)channels;
		}

		/// <summary>The number a voice call goes to (home when the member chose home only, else mobile); null unless it is verified.</summary>
		public static string VoiceNumber(UserProfile profile)
		{
			if (profile == null)
				return null;
			if (!profile.VoiceCallMobile && profile.VoiceCallHome)
				return profile.HomeNumberVerified == true && !string.IsNullOrWhiteSpace(profile.HomeNumber) ? profile.HomeNumber : null;
			return profile.MobileNumberVerified == true && !string.IsNullOrWhiteSpace(profile.MobileNumber) ? profile.MobileNumber : null;
		}

		private string EmailAddress(UserProfile profile, string userId)
		{
			if (!string.IsNullOrWhiteSpace(profile?.MembershipEmail))
				return profile.MembershipEmail;
			if (!string.IsNullOrWhiteSpace(profile?.User?.Email))
				return profile.User.Email;
			try
			{
				return _users.GetMembershipByUserId(userId)?.Email;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts outreach: the member's email address could not be read.");
				return null;
			}
		}

		// ---- send ----

		public async Task<OutreachResult> SendAsync(OutreachRequest request, CancellationToken cancellationToken = default)
		{
			var result = new OutreachResult();
			if (request == null || request.DepartmentId <= 0 || string.IsNullOrWhiteSpace(request.UserId) || request.Channels == 0)
				return result;
			if (!ConfigHelper.CanTransmit(request.DepartmentId))
				return result;

			UserProfile profile;
			Department department;
			try
			{
				profile = await _profiles.GetProfileByUserIdAsync(request.UserId);
				department = await _departments.GetDepartmentByIdAsync(request.DepartmentId, false);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts outreach: the member or department could not be read for department {request.DepartmentId}.");
				return result;
			}
			if (profile == null || department == null)
				return result;

			var culture = ShiftOutreachText.Language(profile.Language);
			var emailAddress = (request.Channels & (int)OutreachChannels.Email) != 0 ? EmailAddress(profile, request.UserId) : null;
			var channels = (OutreachChannels)(request.Channels & ReachableChannels(profile, emailAddress, request.Kind));

			if (channels.HasFlag(OutreachChannels.Push) && await TryAsync(() => SendPushAsync(request, profile, department, culture), "push", request))
			{
				result.Pushes = 1;
				result.ChannelsDelivered |= (int)OutreachChannels.Push;
			}

			if (channels.HasFlag(OutreachChannels.Sms) && await TryAsync(() => SendSmsAsync(request, profile, department, culture), "text message", request))
			{
				result.Sms = 1;
				result.ChannelsDelivered |= (int)OutreachChannels.Sms;
			}

			// An offer outcome is not worth a phone call: push, text and email only.
			if (channels.HasFlag(OutreachChannels.Voice) && request.Kind != OutreachKinds.OfferOutcome
				&& await TryAsync(() => SendVoiceAsync(request, profile), "voice call", request))
			{
				result.VoiceCalls = 1;
				result.ChannelsDelivered |= (int)OutreachChannels.Voice;
			}

			if (channels.HasFlag(OutreachChannels.Email) && await TryAsync(() => SendEmailAsync(request, profile, department, culture, emailAddress), "email", request))
			{
				result.Emails = 1;
				result.ChannelsDelivered |= (int)OutreachChannels.Email;
			}

			return result;
		}

		/// <summary>The push event code the apps answer with: "VO:{token}" for an offer (and its outcome), "RC:{token}" for a recall or poll.</summary>
		public static string PushEventCode(OutreachKinds kind, string token)
		{
			if (string.IsNullOrWhiteSpace(token))
				return null;
			return (kind == OutreachKinds.EmergencyRecall || kind == OutreachKinds.DeploymentPoll ? RecallResponse.PushCodePrefix : VacancyOffer.PushCodePrefix)
				+ token.Trim();
		}

		private async Task<bool> SendPushAsync(OutreachRequest request, UserProfile profile, Department department, string culture)
		{
			var message = new StandardPushMessage
			{
				Title = ShiftOutreachText.PushTitle(request, culture),
				SubTitle = ShiftOutreachText.PushBody(request, department, culture),
				Id = PushEventCode(request.Kind, request.Token),
				DepartmentCode = department.Code,
				DepartmentId = request.DepartmentId,
				// An emergency recall goes on the critical (call) channel with the emergency sound, like a dispatch.
				Critical = request.Kind == OutreachKinds.EmergencyRecall || (request.Critical && request.Kind != OutreachKinds.OfferOutcome)
			};
			return await _push.PushNotification(message, request.UserId, profile);
		}

		private async Task<bool> SendSmsAsync(OutreachRequest request, UserProfile profile, Department department, string culture)
		{
			var processed = _phoneNumbers.Process(profile.MobileNumber);
			if (processed == null || !processed.IsValid || string.IsNullOrWhiteSpace(processed.InternationalNumber))
				return false;

			var departmentNumber = await _settings.GetTextToCallNumberForDepartmentAsync(request.DepartmentId);
			var carrier = profile.MobileCarrier > 0 ? (MobileCarriers)profile.MobileCarrier : MobileCarriers.None;
			// The direct provider path (never the email-to-SMS gateway): the member answers YES/NO on the same number, and only a message
			// sent from our number routes the reply back to the chatbot.
			return await _sms.SendCommunicationTestAsync(processed.InternationalNumber, ShiftOutreachText.Sms(request, department, culture), departmentNumber,
				carrier, request.DepartmentId);
		}

		private async Task<bool> SendVoiceAsync(OutreachRequest request, UserProfile profile)
		{
			if (string.IsNullOrWhiteSpace(request.Token))
				return false;
			var number = VoiceNumber(profile);
			var processed = number == null ? null : _phoneNumbers.Process(number);
			if (processed == null || !processed.IsValid || string.IsNullOrWhiteSpace(processed.InternationalNumber))
				return false;

			return request.Kind == OutreachKinds.VacancyOffer
				? await _voice.SendShiftOfferCallAsync(processed.InternationalNumber, request.Token.Trim())
				: await _voice.SendRecallCallAsync(processed.InternationalNumber, request.Token.Trim());
		}

		private async Task<bool> SendEmailAsync(OutreachRequest request, UserProfile profile, Department department, string culture, string emailAddress)
		{
			var link = await AnswerLinkAsync(request);
			using var mail = new MailMessage();
			mail.To.Add(emailAddress);
			mail.From = new MailAddress(OutboundEmailServerConfig.FromMail, "Resgrid");
			mail.Subject = ShiftOutreachText.EmailSubject(request, department, culture);
			mail.Body = ShiftOutreachText.EmailBody(request, department, culture, profile.FirstName, link);
			mail.IsBodyHtml = false;
			return await _email.SendEmail(mail);
		}

		/// <summary>The page that answers the message after signing in: My offers, or the recall's answer page. Never a sign-in token.</summary>
		private async Task<string> AnswerLinkAsync(OutreachRequest request)
		{
			var site = SystemBehaviorConfig.ResgridBaseUrl?.TrimEnd('/');
			if (request.Kind == OutreachKinds.VacancyOffer)
				return $"{site}/User/ShiftCallbacks/MyOffers";
			if (request.Kind == OutreachKinds.OfferOutcome)
				return null;

			var response = string.IsNullOrWhiteSpace(request.Token) ? null : await _responseRows.GetByTokenAsync(NormalizeToken(request.Token, RecallResponse.PushCodePrefix));
			return response != null && response.DepartmentId == request.DepartmentId
				? $"{site}/User/ShiftRecall/Respond/{response.RecallId}"
				: $"{site}/User/ShiftRecall";
		}

		private static async Task<bool> TryAsync(Func<Task<bool>> send, string channel, OutreachRequest request)
		{
			try
			{
				return await send();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts outreach: a {channel} ({request.Kind}) to a member of department {request.DepartmentId} could not be sent.");
				return false;
			}
		}

		// ---- SMS reply targets ----

		public async Task<List<OutreachReplyTarget>> GetReplyTargetsAsync(int departmentId, string userId, DateTime nowUtc)
		{
			var targets = new List<OutreachReplyTarget>();
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return targets;

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var profile = await _profiles.GetProfileByUserIdAsync(userId);
			var culture = ShiftOutreachText.Language(profile?.Language);

			foreach (var offer in await _offerRows.GetOpenForUserAsync(departmentId, userId, nowUtc) ?? new List<VacancyOffer>())
			{
				if (offer == null || string.IsNullOrWhiteSpace(offer.Token) || offer.Status != (int)VacancyOfferStatuses.Sent)
					continue;
				var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(departmentId, offer.StaffingVacancyId);
				if (vacancy == null || !IsOpenVacancy(vacancy))
					continue;
				var shift = await ShiftNameAsync(vacancy);
				var when = ShiftOutreachText.When(vacancy.StartsOnUtc, department, culture);
				targets.Add(new OutreachReplyTarget
				{
					Kind = OutreachReplyTargetKinds.VacancyOffer,
					Id = offer.VacancyOfferId,
					Token = offer.Token,
					Label = ShiftOutreachText.Text("TargetOffer", culture, string.IsNullOrWhiteSpace(shift) ? when : shift + " " + when),
					SentOnUtc = offer.SentOn ?? nowUtc
				});
			}

			// A member may change a recall answer while the recall is open, so every sent response on an open recall can be answered.
			foreach (var response in await _responseRows.GetOpenForUserAsync(departmentId, userId) ?? new List<RecallResponse>())
			{
				if (response == null || string.IsNullOrWhiteSpace(response.Token) || !response.SentOn.HasValue)
					continue;
				var recall = await _recallRows.GetByIdForDepartmentAsync(departmentId, response.RecallId);
				if (recall == null || !IsOpenRecall(recall, nowUtc))
					continue;
				var poll = recall.Kind == (int)RecallKinds.DeploymentPoll;
				targets.Add(new OutreachReplyTarget
				{
					Kind = OutreachReplyTargetKinds.Recall,
					Id = response.RecallResponseId,
					RecallKind = recall.Kind,
					Token = response.Token,
					Label = ShiftOutreachText.Text(poll ? "TargetPoll" : "TargetRecall", culture, ShiftOutreachText.When(recall.StartedOn, department, culture)),
					SentOnUtc = response.SentOn.Value
				});
			}

			return targets.OrderByDescending(t => t.SentOnUtc).ToList();
		}

		// ---- voice script ----

		public async Task<OutreachVoiceScript> GetVoiceScriptAsync(OutreachKinds kind, string token, DateTime nowUtc)
		{
			var script = new OutreachVoiceScript { Kind = kind, Culture = "en" };
			if (string.IsNullOrWhiteSpace(token))
				return script;

			if (kind == OutreachKinds.VacancyOffer || kind == OutreachKinds.OfferOutcome)
			{
				script.Kind = OutreachKinds.VacancyOffer;
				var offer = await _offerRows.GetByTokenAsync(NormalizeToken(token, VacancyOffer.PushCodePrefix));
				if (offer == null)
					return script;
				var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(offer.DepartmentId, offer.StaffingVacancyId);
				if (vacancy == null)
					return script;

				var department = await FillMemberAsync(script, offer.DepartmentId, offer.UserId);
				script.Open = offer.Status == (int)VacancyOfferStatuses.Sent && (!offer.ExpiresOn.HasValue || offer.ExpiresOn.Value > nowUtc) && IsOpenVacancy(vacancy);
				var what = ShiftOutreachText.OfferWhat(await ShiftNameAsync(vacancy), await SeatNameAsync(vacancy), vacancy.StartsOnUtc, vacancy.EndsOnUtc,
					department, script.Culture);
				var until = ShiftOutreachText.When(offer.ExpiresOn ?? vacancy.StartsOnUtc, department, script.Culture);
				script.Prompt = ShiftOutreachText.VoiceOfferPrompt(what, until, script.Culture);
				script.Menu = ShiftOutreachText.VoiceMenu(OutreachKinds.VacancyOffer, script.Culture);
				return script;
			}

			var response = await _responseRows.GetByTokenAsync(NormalizeToken(token, RecallResponse.PushCodePrefix));
			if (response == null)
				return script;
			var recall = await _recallRows.GetByIdForDepartmentAsync(response.DepartmentId, response.RecallId);
			if (recall == null)
				return script;

			var recallDepartment = await FillMemberAsync(script, response.DepartmentId, response.UserId);
			script.Kind = recall.Kind == (int)RecallKinds.DeploymentPoll ? OutreachKinds.DeploymentPoll : OutreachKinds.EmergencyRecall;
			script.Open = IsOpenRecall(recall, nowUtc);
			var recallWhat = script.Kind == OutreachKinds.DeploymentPoll
				? ShiftOutreachText.PollWhat(null, null, null, recall.Message, recallDepartment, script.Culture)
				: ShiftOutreachText.RecallWhat(recall.Message, recall.ReportTo, script.Culture);
			script.Prompt = ShiftOutreachText.VoiceRecallPrompt(script.Kind, recallWhat, script.Culture);
			script.Menu = ShiftOutreachText.VoiceMenu(script.Kind, script.Culture);
			return script;
		}

		private async Task<Department> FillMemberAsync(OutreachVoiceScript script, int departmentId, string userId)
		{
			script.Found = true;
			script.DepartmentId = departmentId;
			script.UserId = userId;
			var profile = string.IsNullOrWhiteSpace(userId) ? null : await _profiles.GetProfileByUserIdAsync(userId);
			script.Culture = ShiftOutreachText.Language(profile?.Language);
			string departmentVoice = null;
			try
			{
				departmentVoice = await _settings.GetTtsLanguageForDepartmentAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts outreach: the department's TTS voice could not be read.");
			}
			script.Voice = ShiftOutreachText.ChooseVoice(departmentVoice, script.Culture);
			return await _departments.GetDepartmentByIdAsync(departmentId, false);
		}

		// ---- names and states ----

		private async Task<string> ShiftNameAsync(StaffingVacancy vacancy)
		{
			if (vacancy?.ShiftId == null)
				return null;
			try
			{
				var shift = await _shiftRows.GetByIdAsync(vacancy.ShiftId.Value);
				return shift != null && shift.DepartmentId == vacancy.DepartmentId ? shift.Name : null;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts outreach: the shift name could not be read.");
				return null;
			}
		}

		private async Task<string> SeatNameAsync(StaffingVacancy vacancy)
		{
			try
			{
				if (vacancy?.ShiftPositionId != null)
				{
					var position = await _positionRows.GetByIdAsync(vacancy.ShiftPositionId.Value);
					if (position != null && position.DepartmentId == vacancy.DepartmentId && !string.IsNullOrWhiteSpace(position.Name))
						return position.Name;
				}
				if (vacancy?.RoleId != null)
				{
					var role = await _roleRows.GetByIdAsync(vacancy.RoleId.Value);
					if (role != null && role.DepartmentId == vacancy.DepartmentId)
						return role.Name;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts outreach: the seat name could not be read.");
			}
			return null;
		}

		private static bool IsOpenVacancy(StaffingVacancy vacancy) =>
			vacancy.Status == (int)VacancyStatuses.Open || vacancy.Status == (int)VacancyStatuses.Offering;

		private static bool IsOpenRecall(Recall recall, DateTime nowUtc) =>
			recall.IsOpen && (!recall.ClosesOn.HasValue || recall.ClosesOn.Value > nowUtc);

		/// <summary>A token as stored: trimmed, without its push prefix, lower case.</summary>
		public static string NormalizeToken(string token, string prefix)
		{
			var value = (token ?? string.Empty).Trim();
			if (!string.IsNullOrEmpty(prefix) && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				value = value.Substring(prefix.Length);
			return value.ToLowerInvariant();
		}
	}
}
