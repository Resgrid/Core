using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using Resgrid.Localization;
using Resgrid.Localization.Areas.User.Department;
using Resgrid.Model;

namespace Resgrid.Services;

/// <summary>Canonical disclosure shared by the web and API approval flows. Bump the version when existing wording changes.</summary>
public static class HostedDispatchLanguageDisclosure
{
	public const string Version = "private-dispatch-language-v1";
	private static readonly ResourceManager Resources = new(typeof(DedicatedNumber));

	internal static string Locale(string requested)
	{
		var language = requested?.Split('-', 2)[0].ToLowerInvariant();
		return SupportedLocales.IsComplete(language) ? language : "en"; // the recorded locale must be the one the text is in
	}

	private static string Text(string locale, string key) =>
		Resources.GetString("LanguageDisclosure." + key, CultureInfo.GetCultureInfo(Locale(locale))) ??
		throw new InvalidOperationException("A hosted language disclosure resource is missing.");

	internal static IReadOnlyList<HostedDispatchLanguageChoice> Choices(HostedDispatchLanguagePurposes purposes, string locale) =>
		new[]
		{
			HostedDispatchLanguagePurposes.WrittenTranslation,
			HostedDispatchLanguagePurposes.GuidedVoice,
			HostedDispatchLanguagePurposes.LiveCaptions,
			HostedDispatchLanguagePurposes.RecognitionKeywords,
			HostedDispatchLanguagePurposes.SpokenReplies
		}.Where(purpose => purposes.HasFlag(purpose))
			.Select(purpose => new HostedDispatchLanguageChoice(purpose, Text(locale, purpose.ToString()))).ToArray();

	internal static HostedDispatchLanguageApprovalNotice Build(string locale, string department, string number,
		HostedDispatchLanguagePurposes purposes, HostedDispatchLanguageQualification qualification)
	{
		locale = Locale(locale);
		var labels = string.Join(", ", Choices(purposes, locale).Select(choice => choice.Label));
		var fallback = qualification.StaffedFallbackNumber is { Length: > 0 } destination
			? $"{qualification.FallbackDrillReference} ({destination})" : qualification.FallbackDrillReference;
		var processors = new List<string> { $"Twilio ({qualification.TwilioRegion})", $"Microsoft Azure Translator ({qualification.AzureTranslatorRegion})" };
		if ((purposes & (HostedDispatchLanguagePurposes.GuidedVoice | HostedDispatchLanguagePurposes.LiveCaptions)) != 0)
			processors.Add($"Deepgram ({qualification.DeepgramRegion})");
		if (purposes.HasFlag(HostedDispatchLanguagePurposes.SpokenReplies))
			processors.Add($"Microsoft Azure Speech ({qualification.AzureSpeechRegion})");

		var expiry = qualification.ExpiresOnUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
		var text = string.Format(CultureInfo.InvariantCulture, Text(locale, "Body"), department, qualification.SiteName, number, labels,
			string.Join(", ", processors), qualification.RetentionPolicyReference, fallback, qualification.PublishedProfileReference, expiry);

		var acknowledgments = new List<HostedDispatchLanguageAcknowledgment>
		{
			new("immediate_threat", Text(locale, "ImmediateThreat")),
			new("provider_availability", Text(locale, "ProviderAvailability")),
			new("processor_authority", Text(locale, "ProcessorAuthority"))
		};
		if (qualification.CarrierRecordingAllowed && (purposes & HostedDispatchLanguageScope.Voice) != 0)
			acknowledgments.Add(new("carrier_recording", Text(locale, "CarrierRecording")));
		return new(Version, locale, text, acknowledgments);
	}

	internal static HostedDispatchLanguageApprovalNotice SmsOperatorNotice(string locale)
	{
		locale = Locale(locale);
		return new("private-dispatch-sms-operator-v1", locale, Text(locale, "SmsNotice"), [
			new("safe_use", Text(locale, "SmsSafeUse")),
			new("cloud_use", Text(locale, "SmsCloudUse"))
		]);
	}
}
