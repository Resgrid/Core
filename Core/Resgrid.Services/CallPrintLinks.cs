using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Resgrid.Services
{
	/// <summary>
	/// Signed, expiring links to the PDF of a call that a station prints when it is dispatched (a group with Dispatch to Printer on:
	/// CallBroadcast hands the link to the print service, which downloads the PDF without signing in). A token names one call and
	/// the station it was printed for and nothing else, so it can only ever produce that call's printout, and it stops working after
	/// <see cref="Lifetime"/>. It replaces the older encrypted query, which never expired, carried no integrity check and decrypted
	/// with a fixed IV.
	/// </summary>
	public static class CallPrintLinks
	{
		public const string Path = "User/Dispatch/CallExportPdf";
		public const string TokenParameter = "t";

		/// <summary>Long enough for a print job queued while the station's computer is off; a printout older than a day is stale.</summary>
		public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

		private const int MaximumTokenLength = 200;

		// Public fingerprint of the passphrase shipped in the Docker sample configuration (the same one CalendarRsvpLinks refuses):
		// a link signed with it could be forged by anyone who has read that file. It is never used for signing.
		private const string DockerSamplePassphraseSha256 = "C91A1EDAE9A9F7403BE393FA4DA9775CC5E55164D93BAAD25E492994B5E41E20";

		/// <summary>
		/// A token for the call's printout at the station (0 for none), or null when links cannot be signed (no private passphrase
		/// configured) or the call id is not one.
		/// </summary>
		public static string CreateToken(int callId, int stationId, DateTime? nowUtc = null)
		{
			if (callId <= 0 || stationId < 0)
				return null;

			var key = SigningKey();
			if (key == null)
				return null;

			var expires = new DateTimeOffset(DateTime.SpecifyKind(nowUtc ?? DateTime.UtcNow, DateTimeKind.Utc)).Add(Lifetime).ToUnixTimeSeconds();
			return string.Join(".",
				callId.ToString(CultureInfo.InvariantCulture),
				stationId.ToString(CultureInfo.InvariantCulture),
				expires.ToString(CultureInfo.InvariantCulture),
				Sign(callId, stationId, expires, key));
		}

		/// <summary>The link for a token, or an empty string when there is no token.</summary>
		public static string BuildUrl(string token)
		{
			if (string.IsNullOrWhiteSpace(token))
				return string.Empty;

			return $"{Config.SystemBehaviorConfig.ResgridBaseUrl?.TrimEnd('/')}/{Path}?{TokenParameter}={Uri.EscapeDataString(token)}";
		}

		/// <summary>True when the token is well formed, correctly signed and not yet expired; returns the call and station it names.</summary>
		public static bool TryRead(string token, out int callId, out int stationId, DateTime? nowUtc = null)
		{
			callId = 0;
			stationId = 0;

			if (string.IsNullOrWhiteSpace(token) || token.Length > MaximumTokenLength)
				return false;

			var key = SigningKey();
			if (key == null)
				return false;

			var parts = token.Trim().Split('.');
			if (parts.Length != 4
				|| !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var call) || call <= 0
				|| !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var station)
				|| !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
				return false;

			var now = new DateTimeOffset(DateTime.SpecifyKind(nowUtc ?? DateTime.UtcNow, DateTimeKind.Utc)).ToUnixTimeSeconds();
			if (now > expires)
				return false;

			var expected = Sign(call, station, expires, key);
			if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[3])))
				return false;

			callId = call;
			stationId = station;
			return true;
		}

		private static string Sign(int callId, int stationId, long expiresSeconds, byte[] key)
		{
			var payload = string.Join("|", "call-print", callId.ToString(CultureInfo.InvariantCulture), stationId.ToString(CultureInfo.InvariantCulture),
				expiresSeconds.ToString(CultureInfo.InvariantCulture));
			using var hmac = new HMACSHA256(key);
			var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));

			return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		}

		private static byte[] SigningKey()
		{
			var passphrase = Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase;
			if (string.IsNullOrWhiteSpace(passphrase) || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passphrase.Trim()))) == DockerSamplePassphraseSha256)
				return null;

			// Derived, so a print signature can never be replayed as any other value signed with the passphrase.
			return SHA256.HashData(Encoding.UTF8.GetBytes("resgrid-call-print|" + passphrase));
		}
	}
}
