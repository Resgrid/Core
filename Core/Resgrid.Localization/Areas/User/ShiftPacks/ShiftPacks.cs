using System.Globalization;
using System.Resources;

namespace Resgrid.Localization.Areas.User.ShiftPacks
{
	/// <summary>
	/// Text for Shifts → Packs (shifts plan SM9, free segment packs): the packs hub, the ECC pack (console position presets, CTO/trainee pairing,
	/// the net-available-hours / FTE calculator), EMS demand (hour-of-week demand curve, unit hour utilization), the EOC pack (activation levels,
	/// positions, depth, operational periods), SAR/WL deployment rotation alerts (settings, day counts, and the alert a member and their managers
	/// receive), the not-legal-advice notices and the refusals.
	/// </summary>
	public class ShiftPacks
	{
	}

	/// <summary>
	/// Culture-explicit access to the pack texts: the v4 API (current UI culture) and the deployment alert sent to a member (their
	/// UserProfile.Language). A missing culture falls back to English; a missing key returns the key.
	/// </summary>
	public static class ShiftPacksText
	{
		private static readonly ResourceManager Strings = new ResourceManager(typeof(ShiftPacks).FullName!, typeof(ShiftPacks).Assembly);

		/// <summary>The text of <paramref name="key"/> in <paramref name="culture"/> (the current UI culture when null).</summary>
		public static string Get(string key, CultureInfo? culture = null)
		{
			if (string.IsNullOrEmpty(key))
				return string.Empty;
			try
			{
				return Strings.GetString(key, culture ?? CultureInfo.CurrentUICulture)
					?? Strings.GetString(key, CultureInfo.GetCultureInfo("en"))
					?? key;
			}
			catch (MissingManifestResourceException)
			{
				return key;
			}
		}

		/// <summary>The text of <paramref name="key"/> in a profile language ("de-AT" is "de"; none or unsupported is English), formatted.</summary>
		public static string Get(string key, string? culture, params object[] arguments)
		{
			var info = GetSupportedCulture(culture);
			var value = Get(key, info);
			return arguments == null || arguments.Length == 0 ? value : string.Format(info, value, arguments);
		}

		/// <summary>The supported language of a profile language ("de-AT" is "de"; none or unsupported is "en").</summary>
		public static string Language(string? language) => GetSupportedCulture(language).Name;

		public static CultureInfo GetSupportedCulture(string? culture)
		{
			var candidate = string.IsNullOrWhiteSpace(culture) ? "en" : culture!.Trim();
			var separator = candidate.IndexOfAny(new[] { '-', '_' });
			if (separator > 0)
				candidate = candidate.Substring(0, separator);
			candidate = candidate.ToLowerInvariant();
			return SupportedLocales.SupportedLanguagesMap.ContainsKey(candidate) ? CultureInfo.GetCultureInfo(candidate) : CultureInfo.GetCultureInfo("en");
		}
	}
}
