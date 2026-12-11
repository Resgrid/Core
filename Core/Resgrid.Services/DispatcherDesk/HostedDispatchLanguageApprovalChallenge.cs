using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Resgrid.Config;
using Resgrid.Model;

namespace Resgrid.Services;

internal sealed record HostedDispatchLanguageApprovalChallenge(
	HostedDispatchLanguageApprovalActor Actor, int Revision, string DecisionId, HostedDispatchLanguagePurposes Purposes,
	string NumberId, string Locale, string NoticeDigest, string QualificationDigest, DateTimeOffset ExpiresOnUtc, string SubjectKey = null,
	int? DelegationRevision = null)
{
	private const int MaximumTokenLength = 4096;

	internal static bool Available => ReadSigningKey() != null;

	internal string Sign(string purpose = "Approval")
	{
		var key = ReadSigningKey() ?? throw new InvalidOperationException("The language approval signing key is unavailable.");
		var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this));
		return payload + "." + Convert.ToBase64String(Sign(payload, key, purpose));
	}

	internal static HostedDispatchLanguageApprovalChallenge Verify(string token, string purpose = "Approval")
	{
		if (token is not { Length: > 0 and <= MaximumTokenLength } || ReadSigningKey() is not { } key)
			return null;

		var parts = token.Split('.');
		if (parts.Length != 2)
			return null;

		try
		{
			var signature = Convert.FromBase64String(parts[1]);
			if (!CryptographicOperations.FixedTimeEquals(Sign(parts[0], key, purpose), signature))
				return null;

			return JsonSerializer.Deserialize<HostedDispatchLanguageApprovalChallenge>(Convert.FromBase64String(parts[0]));
		}
		catch (Exception ex) when (ex is FormatException or JsonException)
		{
			return null;
		}
	}

	internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

	private static byte[] Sign(string payload, byte[] key, string purpose) =>
		HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("Resgrid.HostedDispatchLanguage." + purpose + ".v1|" + payload));

	private static byte[] ReadSigningKey()
	{
		var encoded = HostedDispatchLanguageConfig.ChallengeSigningKey;
		Span<byte> key = stackalloc byte[32];
		return encoded is { Length: 44 } && Convert.TryFromBase64String(encoded, key, out var written) && written == key.Length
			? key.ToArray() : null;
	}
}
