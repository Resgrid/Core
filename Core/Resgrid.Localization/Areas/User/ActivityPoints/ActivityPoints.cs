using System.Globalization;
using System.Resources;

namespace Resgrid.Localization.Areas.User.ActivityPoints
{
	/// <summary>
	/// Text for Shifts → Packs → Activity points (Shifts SM9, shifts plan §4.15, R15): the points program and its presets, the credit ledger,
	/// manual credits and reversals, correction requests, the member's own points, the annual service-credit report (page, CSV and the scheduled
	/// PDF, ReportTypes 22), the refusals and the not-legal-advice notice.
	/// </summary>
	public class ActivityPoints
	{
	}

	/// <summary>
	/// Culture-explicit access to <see cref="ActivityPoints"/> for code without a localizer (the service's preset names, the scheduled PDF, the v4
	/// API's legal notice). A key missing in a language falls back to English; a missing key returns <c>fallback</c> (or the key).
	/// </summary>
	public static class ActivityPointsText
	{
		private static readonly ResourceManager Strings = new ResourceManager(typeof(ActivityPoints).FullName!, typeof(ActivityPoints).Assembly);

		public static string Get(string key, CultureInfo? culture = null, string? fallback = null)
		{
			if (string.IsNullOrEmpty(key))
				return string.Empty;
			try
			{
				return Strings.GetString(key, culture ?? CultureInfo.CurrentUICulture) ?? fallback ?? key;
			}
			catch (MissingManifestResourceException)
			{
				return fallback ?? key;
			}
			catch (MissingSatelliteAssemblyException)
			{
				return fallback ?? key;
			}
		}

		/// <summary>Whether the key exists (in the neutral resources).</summary>
		public static bool Has(string key, CultureInfo? culture = null)
		{
			try { return !string.IsNullOrEmpty(key) && Strings.GetString(key, culture ?? CultureInfo.CurrentUICulture) != null; }
			catch (MissingManifestResourceException) { return false; }
			catch (MissingSatelliteAssemblyException) { return false; }
		}
	}
}
