using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Resgrid.Services
{
	/// <summary>
	/// Signed, expiring tokens for links that open without signing in (call and contact files) or that name one item
	/// (a call image). A token is <c>payload.expires.signature</c>, signed with a key derived for its purpose, so a token
	/// for one kind of link never opens another and no text a member can have encrypted elsewhere is ever a valid token.
	/// They replace SymmetricEncryption queries, which had no integrity check, one key for every use and a fixed IV.
	/// </summary>
	public static class SignedLinkTokens
	{
		public const string CallFile = "call-file";
		public const string ContactFile = "contact-file";
		public const string CallImage = "call-image";

		private const int MaximumTokenLength = 400;

		// Public fingerprint of the passphrase shipped in the Docker sample configuration (CallPrintLinks and CalendarRsvpLinks refuse
		// the same one): anyone who has read that file could sign with it.
		private const string DockerSamplePassphraseSha256 = "C91A1EDAE9A9F7403BE393FA4DA9775CC5E55164D93BAAD25E492994B5E41E20";

		private static int _loggedUnsigned;

		/// <summary>A token for the payload, or null when no private ExternalLinkUrlParamPassphrase is configured.</summary>
		public static string Create(string purpose, string payload, DateTime expiresUtc)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
			ArgumentException.ThrowIfNullOrWhiteSpace(payload);

			var key = SigningKey(purpose);
			if (key == null)
			{
				// Once per process: links are built for every row of a file list.
				if (System.Threading.Interlocked.Exchange(ref _loggedUnsigned, 1) == 0)
					Framework.Logging.LogError("File links are off: SystemBehaviorConfig.ExternalLinkUrlParamPassphrase is blank or still the published sample value, so links cannot be signed. Set it to a private value.");

				return null;
			}

			var body = Encode(Encoding.UTF8.GetBytes(payload));
			var expires = new DateTimeOffset(DateTime.SpecifyKind(expiresUtc, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
			return $"{body}.{expires}.{Sign(key, body, expires)}";
		}

		/// <summary>True when the token was signed for this purpose and has not expired.</summary>
		public static bool TryRead(string purpose, string token, out string payload, DateTime? nowUtc = null)
		{
			payload = null;
			if (string.IsNullOrWhiteSpace(token) || token.Length > MaximumTokenLength)
				return false;

			var key = SigningKey(purpose);
			var parts = token.Trim().Split('.');
			if (key == null || parts.Length != 3 || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
				return false;

			if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(key, parts[0], parts[1])), Encoding.ASCII.GetBytes(parts[2])))
				return false;

			if (new DateTimeOffset(DateTime.SpecifyKind(nowUtc ?? DateTime.UtcNow, DateTimeKind.Utc)).ToUnixTimeSeconds() > expires)
				return false;

			try
			{
				payload = Encoding.UTF8.GetString(Convert.FromBase64String(Pad(parts[0].Replace('-', '+').Replace('_', '/'))));
				return true;
			}
			catch (FormatException)
			{
				return false;
			}
		}

		/// <summary>Two positive ids, the shape every current payload has.</summary>
		public static bool TryReadIds(string purpose, string token, out int first, out int second)
		{
			first = 0;
			second = 0;

			if (!TryRead(purpose, token, out var payload))
				return false;

			var parts = payload.Split('|');
			return parts.Length == 2
				&& int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out first) && first > 0
				&& int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out second) && second > 0;
		}

		public static string CreateForIds(string purpose, int first, int second, DateTime expiresUtc) =>
			Create(purpose, string.Create(CultureInfo.InvariantCulture, $"{first}|{second}"), expiresUtc);

		private static string Sign(byte[] key, string body, string expires) => Encode(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{body}.{expires}")));

		private static string Encode(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

		private static string Pad(string value) => value.PadRight(value.Length + (4 - value.Length % 4) % 4, '=');

		/// <summary>True when ExternalLinkUrlParamPassphrase is set to something other than the published sample value.</summary>
		public static bool HasPrivatePassphrase()
		{
			var passphrase = Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase;
			return !string.IsNullOrWhiteSpace(passphrase) && Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passphrase.Trim()))) != DockerSamplePassphraseSha256;
		}

		private static byte[] SigningKey(string purpose)
		{
			if (!HasPrivatePassphrase())
				return null;

			return SHA256.HashData(Encoding.UTF8.GetBytes($"resgrid-link|{purpose}|{Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase}"));
		}
	}
}
