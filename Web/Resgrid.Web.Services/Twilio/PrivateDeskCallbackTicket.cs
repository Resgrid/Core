using System;
using System.Security.Cryptography;
using System.Text.Json;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Web.Services.Twilio;

internal sealed record PrivateDeskCallbackTicket(int DepartmentId, string NumberId, string To, string From, string CallSid,
	string Fallback, string Language, DateTimeOffset ExpiresOnUtc, PrivateDispatchSiteRoute Site = null)
{
	private const string DialPrefix = "resgrid-private-alternate-dial-v1|";
	private const string ChoicePrefix = "resgrid-private-alternate-callback-v1|";

	internal static PrivateDeskCallbackTicket Create(DepartmentPhoneNumber number, string from, string callSid, string fallback,
		string language, DateTimeOffset now, PrivateDispatchSiteRoute site = null)
	{
		var sender = IntakeChannelAddresses.PhoneNumber(from);
		return sender == null || !HostedDispatchVoiceIntakeService.Sid(callSid, "CA")
			? null
			: new(number.DepartmentId, number.DepartmentPhoneNumberId, number.PhoneNumber, sender, callSid, fallback,
				DispatcherLanguageRules.Normalize(language), now.AddMinutes(3), site);
	}

	internal string Seal(IEncryptionService encryption, bool confirmedDialFailure)
	{
		var result = encryption?.Encrypt((confirmedDialFailure ? ChoicePrefix : DialPrefix) + JsonSerializer.Serialize(this));
		return result?.StartsWith("enc2:", StringComparison.Ordinal) == true ? result : null;
	}

	internal static PrivateDeskCallbackTicket Read(string value, IEncryptionService encryption, bool confirmedDialFailure,
		string account, string callSid, string from, string to, DateTimeOffset now)
	{
		if (value is not { Length: > 5 and <= 2048 } || !value.StartsWith("enc2:", StringComparison.Ordinal) ||
			!HostedDispatchVoiceIntakeService.Sid(account, "AC") || account != NumberProviderConfig.TwilioAccountSid || encryption == null)
			return null;

		try
		{
			var decoded = encryption.Decrypt(value);
			var prefix = confirmedDialFailure ? ChoicePrefix : DialPrefix;
			if (decoded?.StartsWith(prefix, StringComparison.Ordinal) != true)
				return null;
			var ticket = JsonSerializer.Deserialize<PrivateDeskCallbackTicket>(decoded[prefix.Length..]);
			return ticket?.ExpiresOnUtc > now && ticket.CallSid == callSid &&
				ticket.From == IntakeChannelAddresses.PhoneNumber(from) && ticket.To == IntakeChannelAddresses.PhoneNumber(to)
				? ticket : null;
		}
		catch (Exception error) when (error is FormatException or CryptographicException or JsonException)
		{
			return null;
		}
	}
}
