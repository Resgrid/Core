using System;
using System.Security.Cryptography;
using System.Text;

namespace Resgrid.Model.WorkforcePay
{
	/// <summary>
	/// The time clock's location check (shifts plan §7.3, reusing the GPS check-in pattern): a punch's position against the member's station within
	/// the rule set's radius. Pure; the station point comes from the caller (IGeoService.GetStationCoordinatesAsync).
	/// </summary>
	public static class TimeClockGeofence
	{
		public const int DefaultRadiusMeters = 150;
		public const int MinRadiusMeters = 25;
		public const int MaxRadiusMeters = 5000;

		public static int Radius(int? configured) => Math.Clamp(configured ?? DefaultRadiusMeters, MinRadiusMeters, MaxRadiusMeters);

		/// <summary>A usable fix: present, in range, not 0,0.</summary>
		public static bool IsValidPosition(decimal? latitude, decimal? longitude) =>
			latitude.HasValue && longitude.HasValue && latitude.Value >= -90m && latitude.Value <= 90m && longitude.Value >= -180m && longitude.Value <= 180m
			&& !(latitude.Value == 0m && longitude.Value == 0m);

		/// <summary>The check's result and the distance in metres (null when not measured). The reported accuracy is given the member's benefit
		/// up to the radius (a 40 m fix 160 m away from a 150 m fence counts inside), never more.</summary>
		public static (PunchGeofenceResults Result, decimal? Distance) Evaluate(GeoMath.GeoPoint? station, decimal? latitude, decimal? longitude, decimal? accuracyMeters, int? radiusMeters)
		{
			if (!IsValidPosition(latitude, longitude)) return (PunchGeofenceResults.NoLocation, null);
			if (station == null) return (PunchGeofenceResults.NoStation, null);
			var distance = GeoMath.HaversineMeters(station.Value.Latitude, station.Value.Longitude, (double)latitude.Value, (double)longitude.Value);
			var radius = Radius(radiusMeters);
			var slack = Math.Min(Math.Max(0d, (double)(accuracyMeters ?? 0m)), radius);
			var rounded = Math.Round((decimal)distance, 2, MidpointRounding.AwayFromZero);
			return (distance <= radius + slack ? PunchGeofenceResults.Inside : PunchGeofenceResults.Outside, rounded);
		}
	}

	/// <summary>
	/// The rotating code a time clock kiosk shows (shifts plan §7.3): an HMAC of the 30-second slice under the kiosk's secret, six digits. The
	/// current and previous slice are accepted (a scan that crosses a change still counts). Pure.
	/// </summary>
	public static class TimeClockKioskCodes
	{
		public const int SliceSeconds = 30;

		public static string NewSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

		public static long Slice(DateTime utcNow) => new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds() / SliceSeconds;

		public static string CodeFor(string secret, long slice)
		{
			if (string.IsNullOrEmpty(secret)) return null;
			using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
			var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(slice.ToString(System.Globalization.CultureInfo.InvariantCulture)));
			var offset = hash[hash.Length - 1] & 0x0F;
			var value = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
			return (value % 1000000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
		}

		public static string Current(string secret, DateTime utcNow) => CodeFor(secret, Slice(utcNow));

		/// <summary>Seconds until the code changes.</summary>
		public static int SecondsLeft(DateTime utcNow) =>
			SliceSeconds - (int)(new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds() % SliceSeconds);

		public static bool IsValid(string secret, string code, DateTime utcNow)
		{
			if (string.IsNullOrEmpty(secret) || string.IsNullOrWhiteSpace(code)) return false;
			var given = Encoding.ASCII.GetBytes(code.Trim());
			var slice = Slice(utcNow);
			foreach (var candidate in new[] { CodeFor(secret, slice), CodeFor(secret, slice - 1) })
				if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(candidate), given)) return true;
			return false;
		}
	}
}
