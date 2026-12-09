using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Resgrid.Localization.Areas.User.ShiftOutreach;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// The words a Shifts SM5 vacancy offer, emergency recall, deployment poll or offer outcome says to one member (shifts plan §4.10): push,
	/// text message, voice and email, in the member's language (UserProfile.Language), with every time in the department's time zone and
	/// formatted for the member's culture. Pure: no I/O, so the service, the Twilio voice endpoints and the tests share one wording.
	/// </summary>
	public static class ShiftOutreachText
	{
		/// <summary>One SMS segment of GSM text. The English texts stay within it; a longer name or message is shortened to fit.</summary>
		public const int SmsLength = 160;

		private const int ShiftNameLength = 32;
		private const int SeatNameLength = 24;
		private const int MessageLength = 160;
		private const int ReportToLength = 60;
		private const int MinimumRoom = 20;

		public static string Text(string key, string culture, params object[] arguments) => ShiftOutreachResources.Get(key, culture, arguments);

		/// <summary>The supported language for a profile language ("de-AT" is "de"; none or unsupported is "en").</summary>
		public static string Language(string language) => ShiftOutreachResources.GetSupportedCulture(language).Name;

		// ---- times (department time zone, member culture) ----

		public static DateTime Local(DateTime utc, Department department) =>
			department == null ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);

		/// <summary>"Mon Dec 8 7:00 AM" (en), "Mo. 8. Dez. 07:00" (de): the department-local time in the member's culture.</summary>
		public static string When(DateTime utc, Department department, string culture)
		{
			var info = ShiftOutreachResources.GetSupportedCulture(culture);
			var local = Local(utc, department);
			return Day(local, info) + " " + Time(local, info, department);
		}

		/// <summary>"Mon Dec 8 7:00 AM-7:00 PM", or both ends in full when the end falls on another local day.</summary>
		public static string Span(DateTime? startsOnUtc, DateTime? endsOnUtc, Department department, string culture)
		{
			if (!startsOnUtc.HasValue)
				return null;
			if (!endsOnUtc.HasValue)
				return When(startsOnUtc.Value, department, culture);

			var info = ShiftOutreachResources.GetSupportedCulture(culture);
			var start = Local(startsOnUtc.Value, department);
			var end = Local(endsOnUtc.Value, department);
			return start.Date == end.Date
				? Day(start, info) + " " + Time(start, info, department) + "-" + Time(end, info, department)
				: When(startsOnUtc.Value, department, culture) + " - " + When(endsOnUtc.Value, department, culture);
		}

		private static string Day(DateTime local, CultureInfo info) =>
			Plain(local.ToString("ddd", info) + " " + local.ToString(info.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), info));

		private static string Time(DateTime local, CultureInfo info, Department department) =>
			Plain(local.ToString(department?.Use24HourTime == true ? "HH:mm" : info.DateTimeFormat.ShortTimePattern, info));

		// ICU's narrow and non-breaking spaces ("7:00\u202FAM") would turn a text message into UCS-2 (70 characters a segment).
		private static string Plain(string value) => value.Replace('\u202F', ' ').Replace('\u00A0', ' ');

		// ---- what the message is about ----

		/// <summary>"A Shift, Engineer, Mon Dec 8 7:00 AM-7:00 PM": the shift, the seat and when (each part only when known).</summary>
		public static string OfferWhat(string shiftName, string seatName, DateTime? startsOnUtc, DateTime? endsOnUtc, Department department, string culture)
		{
			var parts = new List<string>();
			AddPart(parts, Clip(Flatten(shiftName), ShiftNameLength));
			AddPart(parts, Clip(Flatten(seatName), SeatNameLength));
			AddPart(parts, Span(startsOnUtc, endsOnUtc, department, culture));
			return parts.Count == 0 ? Text("ShiftDefault", culture) : string.Join(", ", parts);
		}

		/// <summary>The recall's message (or the default line) and where to report, as sentences.</summary>
		public static string RecallWhat(string message, string reportTo, string culture)
		{
			var text = Sentence(Clip(Flatten(message), MessageLength)) ?? Text("RecallDefault", culture);
			var report = Clip(Flatten(reportTo), ReportToLength);
			return string.IsNullOrEmpty(report) ? text : text + " " + Text("ReportTo", culture, report);
		}

		/// <summary>The deployment (name and dates) and the poll's message, as sentences.</summary>
		public static string PollWhat(string deploymentName, DateTime? startsOnUtc, DateTime? endsOnUtc, string message, Department department, string culture)
		{
			var parts = new List<string>();
			AddPart(parts, Clip(Flatten(deploymentName), ShiftNameLength));
			AddPart(parts, Span(startsOnUtc, endsOnUtc, department, culture));
			var lead = parts.Count == 0 ? null : Sentence(string.Join(", ", parts));
			var body = Sentence(Clip(Flatten(message), MessageLength));
			if (lead == null && body == null)
				return Text("PollDefault", culture);
			return lead == null ? body : body == null ? lead : lead + " " + body;
		}

		private static string What(OutreachRequest request, Department department, string culture)
		{
			switch (request.Kind)
			{
				case OutreachKinds.EmergencyRecall:
					return RecallWhat(request.Message, request.ReportTo, culture);
				case OutreachKinds.DeploymentPoll:
					return PollWhat(request.ShiftName, request.StartsOnUtc, request.EndsOnUtc, request.Message, department, culture);
				default:
					return OfferWhat(request.ShiftName, request.SeatName, request.StartsOnUtc, request.EndsOnUtc, department, culture);
			}
		}

		/// <summary>When the offer stops being open: its expiry, else the seat's start.</summary>
		private static string Until(OutreachRequest request, Department department, string culture)
		{
			var until = request.ExpiresOnUtc ?? request.StartsOnUtc;
			return until.HasValue ? When(until.Value, department, culture) : string.Empty;
		}

		// ---- channels ----

		public static string PushTitle(OutreachRequest request, string culture)
		{
			switch (request.Kind)
			{
				case OutreachKinds.EmergencyRecall: return Text("PushRecallTitle", culture);
				case OutreachKinds.DeploymentPoll: return Text("PushPollTitle", culture);
				case OutreachKinds.OfferOutcome: return Text(request.Won == true ? "PushWonTitle" : "PushTakenTitle", culture);
				default: return Text("PushOfferTitle", culture);
			}
		}

		public static string PushBody(OutreachRequest request, Department department, string culture)
		{
			var what = What(request, department, culture);
			switch (request.Kind)
			{
				case OutreachKinds.EmergencyRecall: return Text("PushRecallBody", culture, what);
				case OutreachKinds.DeploymentPoll: return Text("PushPollBody", culture, what);
				case OutreachKinds.OfferOutcome: return Text(request.Won == true ? "PushWonBody" : "PushTakenBody", culture, what);
				default: return Text("PushOfferBody", culture, what, Until(request, department, culture));
			}
		}

		/// <summary>The text message: one segment in English ("Reply YES to take it, NO to pass"), the name or message shortened to fit.</summary>
		public static string Sms(OutreachRequest request, Department department, string culture)
		{
			var what = What(request, department, culture);
			switch (request.Kind)
			{
				case OutreachKinds.EmergencyRecall: return Fit("SmsRecall", culture, what);
				case OutreachKinds.DeploymentPoll: return Fit("SmsPoll", culture, what);
				case OutreachKinds.OfferOutcome: return Fit(request.Won == true ? "SmsWon" : "SmsTaken", culture, what);
				default: return Fit("SmsOffer", culture, what, Until(request, department, culture));
			}
		}

		/// <summary>The email subject.</summary>
		public static string EmailSubject(OutreachRequest request, Department department, string culture)
		{
			switch (request.Kind)
			{
				case OutreachKinds.EmergencyRecall: return Text("PushRecallTitle", culture);
				case OutreachKinds.DeploymentPoll: return Text("PushPollTitle", culture);
				case OutreachKinds.OfferOutcome:
					return Text(request.Won == true ? "EmailWonSubject" : "EmailTakenSubject", culture, What(request, department, culture));
				default: return Text("EmailOfferSubject", culture, What(request, department, culture));
			}
		}

		/// <summary>
		/// The plain-text email body. <paramref name="link"/> is the page that answers it (My offers, or the recall's answer page): a sign-in
		/// page, never a token that acts on the member's behalf. Outcome emails carry no link.
		/// </summary>
		public static string EmailBody(OutreachRequest request, Department department, string culture, string firstName, string link)
		{
			var lines = new List<string>();
			if (!string.IsNullOrWhiteSpace(firstName))
			{
				lines.Add(Text("EmailGreeting", culture, firstName.Trim()));
				lines.Add(string.Empty);
			}

			var what = What(request, department, culture);
			switch (request.Kind)
			{
				case OutreachKinds.EmergencyRecall:
				case OutreachKinds.DeploymentPoll:
					lines.Add(Text(request.Kind == OutreachKinds.EmergencyRecall ? "EmailRecallIntro" : "EmailPollIntro", culture));
					lines.Add(what);
					lines.Add(string.Empty);
					lines.Add(Text("EmailRecallAction", culture));
					break;
				case OutreachKinds.OfferOutcome:
					lines.Add(Text(request.Won == true ? "PushWonBody" : "PushTakenBody", culture, what));
					link = null;
					break;
				default:
					lines.Add(Text("EmailOfferIntro", culture, what));
					lines.Add(Text("EmailOfferUntil", culture, Until(request, department, culture)));
					lines.Add(string.Empty);
					lines.Add(Text("EmailOfferAction", culture));
					break;
			}

			if (!string.IsNullOrWhiteSpace(link))
				lines.Add(link);
			lines.Add(string.Empty);
			lines.Add(Text("EmailSignoff", culture));
			lines.Add(Text("EmailAutomated", culture));
			return string.Join(Environment.NewLine, lines);
		}

		// ---- voice ----

		public static string VoiceOfferPrompt(string what, string until, string culture) => Text("VoiceOfferIntro", culture, what, until);

		public static string VoiceRecallPrompt(OutreachKinds kind, string what, string culture) =>
			Text(kind == OutreachKinds.DeploymentPoll ? "VoicePollIntro" : "VoiceRecallIntro", culture, what);

		public static string VoiceMenu(OutreachKinds kind, string culture)
		{
			switch (kind)
			{
				case OutreachKinds.EmergencyRecall: return Text("VoiceRecallMenu", culture);
				case OutreachKinds.DeploymentPoll: return Text("VoicePollMenu", culture);
				default: return Text("VoiceOfferMenu", culture);
			}
		}

		/// <summary>What the member hears (voice) after answering an offer.</summary>
		public static string OfferOutcomeSpoken(OfferResponseOutcomes outcome, string culture)
		{
			switch (outcome)
			{
				case OfferResponseOutcomes.Filled: return Text("OfferFilled", culture);
				case OfferResponseOutcomes.Declined: return Text("OfferDeclined", culture);
				case OfferResponseOutcomes.TooLate: return Text("OfferTooLate", culture);
				case OfferResponseOutcomes.Expired: return Text("OfferExpired", culture);
				case OfferResponseOutcomes.AlreadyAnswered: return Text("OfferAlreadyAnswered", culture);
				case OfferResponseOutcomes.Blocked: return Text("OfferBlocked", culture);
				case OfferResponseOutcomes.Conflict: return Text("OfferConflict", culture);
				case OfferResponseOutcomes.BidRecorded: return Text("OfferBidRecorded", culture);
				default: return Text("VoiceNotOpen", culture);
			}
		}

		/// <summary>What the member hears (voice) after answering a recall or a deployment poll.</summary>
		public static string RecallOutcomeSpoken(RecallResponseResult result, bool coming, int? etaMinutes, string culture)
		{
			if (result == null || result.Outcome == RecallResponseOutcomes.NotFound)
				return Text("VoiceNotOpen", culture);
			if (result.Outcome == RecallResponseOutcomes.Closed)
				return Text("RecallClosed", culture);
			if (result.Kind == (int)RecallKinds.DeploymentPoll)
				return Text(coming ? "PollAvailable" : "PollUnavailable", culture);
			if (!coming)
				return Text("RecallCant", culture);
			return etaMinutes.HasValue
				? Text("RecallComingEta", culture, etaMinutes.Value.ToString(CultureInfo.InvariantCulture))
				: Text("RecallComing", culture);
		}

		/// <summary>
		/// The TTS voice for a member: the department's voice when it already speaks the member's language, else the member's language when
		/// the TTS has it, else the department's voice.
		/// </summary>
		public static string ChooseVoice(string departmentVoice, string culture)
		{
			var language = Language(culture);
			if (!string.IsNullOrWhiteSpace(departmentVoice)
				&& (departmentVoice.Equals(language, StringComparison.OrdinalIgnoreCase)
					|| departmentVoice.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase)))
				return departmentVoice;
			return EspeakVoiceCatalog.TryNormalizeIdentifier(language, out var voice) ? voice : departmentVoice;
		}

		// ---- helpers ----

		private static string Fit(string key, string culture, string content, params object[] rest)
		{
			var arguments = new object[] { content ?? string.Empty }.Concat(rest ?? Array.Empty<object>()).ToArray();
			var text = Text(key, culture, arguments);
			if (text.Length <= SmsLength || string.IsNullOrEmpty(content))
				return text;

			var room = SmsLength - (text.Length - content.Length);
			if (room < MinimumRoom)
				return text; // the language's own words are long: send it whole (more than one segment)
			arguments[0] = Clip(content, room);
			return Text(key, culture, arguments);
		}

		private static void AddPart(List<string> parts, string part)
		{
			if (!string.IsNullOrWhiteSpace(part))
				parts.Add(part);
		}

		/// <summary>One line, single spaces.</summary>
		public static string Flatten(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return null;
			var builder = new StringBuilder(value.Length);
			var space = false;
			foreach (var c in value.Trim())
			{
				if (char.IsWhiteSpace(c) || char.IsControl(c))
				{
					space = true;
					continue;
				}
				if (space && builder.Length > 0)
					builder.Append(' ');
				space = false;
				builder.Append(c);
			}
			return builder.ToString();
		}

		/// <summary>Shortened to <paramref name="length"/> with "..." (plain ASCII, so a text message stays GSM).</summary>
		public static string Clip(string value, int length)
		{
			if (string.IsNullOrEmpty(value) || value.Length <= length)
				return value;
			return value.Substring(0, Math.Max(1, length - 3)).TrimEnd() + "...";
		}

		private static string Sentence(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return null;
			var text = value.Trim();
			var last = text[text.Length - 1];
			return last == '.' || last == '!' || last == '?' || last == '؟' || last == ';' ? text : text + ".";
		}
	}
}
