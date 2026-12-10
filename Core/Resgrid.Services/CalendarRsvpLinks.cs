using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Resgrid.Model;

namespace Resgrid.Services
{
	/// <summary>
	/// Signed, expiring links for the Yes / No / Maybe buttons in a calendar RSVP email. A token names one calendar item
	/// and one member and nothing else, so it can only ever answer that member's RSVP to that event; it is checked again
	/// (membership, the event still taking RSVPs) when it is used. It expires when the event ends. The link opens a
	/// confirmation page and only the page's POST records the answer: mail scanners (Safe Links and the like) open every
	/// link in a message, and a GET that recorded the answer would have them answer Yes, No and Maybe in turn.
	/// </summary>
	public static class CalendarRsvpLinks
	{
		public const string Path = "public/calendar/rsvp";
		public const string TokenParameter = "t";
		public const string ChoiceParameter = "r";
		// Public fingerprint used only to reject the shipped sample. It is never used for signing.
		private const string DockerSamplePassphraseSha256 = "C91A1EDAE9A9F7403BE393FA4DA9775CC5E55164D93BAAD25E492994B5E41E20";

		/// <summary>
		/// The suffix the reminder and notice texts carry for an RSVP event. Only a text message can be answered by
		/// reply, so the RSVP email drops it in favour of its buttons.
		/// </summary>
		public const string TextReplySuffix = " Reply YES or NO.";

		/// <summary>
		/// A token for the member's RSVP to the item, or null when links cannot be signed (no private passphrase configured) or
		/// the event has already ended.
		/// </summary>
		public static string CreateToken(CalendarItem calendarItem, string userId, DateTime? nowUtc = null)
		{
			if (calendarItem == null || calendarItem.CalendarItemId <= 0 || string.IsNullOrWhiteSpace(userId) || userId.Contains('.'))
				return null;

			var key = SigningKey();
			if (key == null)
				return null;

			var now = nowUtc ?? DateTime.UtcNow;
			var expires = ExpiresOn(calendarItem);
			if (expires <= now)
				return null;

			var expiresSeconds = new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc)).ToUnixTimeSeconds();
			return CreateToken(calendarItem.CalendarItemId, userId, expiresSeconds, key);
		}

		/// <summary>The link for one of the three buttons.</summary>
		public static string BuildUrl(string token, CalendarRsvpChoices choice)
		{
			return $"{Config.SystemBehaviorConfig.ResgridBaseUrl?.TrimEnd('/')}/{Path}?{TokenParameter}={Uri.EscapeDataString(token ?? string.Empty)}&{ChoiceParameter}={choice.ToString().ToLowerInvariant()}";
		}

		/// <summary>True when the token is well formed, correctly signed and not yet expired; returns the item and member it names.</summary>
		public static bool TryRead(string token, out int calendarItemId, out string userId, DateTime? nowUtc = null)
		{
			calendarItemId = 0;
			userId = null;

			var key = SigningKey();
			if (key == null || string.IsNullOrWhiteSpace(token))
				return false;

			var parts = token.Trim().Split('.');
			if (parts.Length != 4)
				return false;

			if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0
				|| string.IsNullOrWhiteSpace(parts[1])
				|| !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var expiresSeconds))
				return false;

			var now = new DateTimeOffset(DateTime.SpecifyKind(nowUtc ?? DateTime.UtcNow, DateTimeKind.Utc)).ToUnixTimeSeconds();
			if (now > expiresSeconds)
				return false;

			var expected = Sign(itemId, parts[1], expiresSeconds, key);
			if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[3])))
				return false;

			calendarItemId = itemId;
			userId = parts[1];
			return true;
		}

		/// <summary>An RSVP is about attending, so the link lives until the event is over.</summary>
		public static DateTime ExpiresOn(CalendarItem calendarItem)
		{
			return calendarItem.End > calendarItem.Start ? calendarItem.End : calendarItem.Start;
		}

		private static string CreateToken(int calendarItemId, string userId, long expiresSeconds, byte[] key)
		{
			return string.Join(".",
				calendarItemId.ToString(CultureInfo.InvariantCulture),
				userId,
				expiresSeconds.ToString(CultureInfo.InvariantCulture),
				Sign(calendarItemId, userId, expiresSeconds, key));
		}

		private static string Sign(int calendarItemId, string userId, long expiresSeconds, byte[] key)
		{
			var payload = $"calendar-rsvp|{calendarItemId.ToString(CultureInfo.InvariantCulture)}|{userId}|{expiresSeconds.ToString(CultureInfo.InvariantCulture)}";
			using var hmac = new HMACSHA256(key);
			var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));

			return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		}

		private static byte[] SigningKey()
		{
			var passphrase = Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase;
			if (string.IsNullOrWhiteSpace(passphrase) || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passphrase.Trim()))) == DockerSamplePassphraseSha256)
				return null;

			// Derived, so an RSVP signature can never be replayed as any other signed value made with the passphrase.
			return SHA256.HashData(Encoding.UTF8.GetBytes("resgrid-calendar-rsvp|" + passphrase));
		}
	}
}
