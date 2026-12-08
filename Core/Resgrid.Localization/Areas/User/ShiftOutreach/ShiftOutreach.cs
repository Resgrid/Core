using System.Globalization;
using System.Resources;

namespace Resgrid.Localization.Areas.User.ShiftOutreach
{
	/// <summary>
	/// Text for Shifts SM5 outreach (shifts plan §4.10): what a vacancy offer, an emergency recall or a deployment poll says to a member by
	/// push, text message, voice call and email, and what the member hears or reads back once they answer. Composed for a member, not for
	/// the request, so every lookup passes the member's culture (UserProfile.Language).
	/// </summary>
	public class ShiftOutreach
	{
	}

	/// <summary>
	/// Culture-explicit access to the outreach texts. A missing culture for a key falls back to English; a missing key surfaces the key name.
	/// </summary>
	public static class ShiftOutreachResources
	{
		private static readonly ResourceManager ResourceManager = new ResourceManager(
			typeof(ShiftOutreach).FullName!, typeof(ShiftOutreach).Assembly);

		public static string Get(string key, string? culture, params object[] arguments)
		{
			var cultureInfo = GetSupportedCulture(culture);
			var value = ResourceManager.GetString(key, cultureInfo)
				?? ResourceManager.GetString(key, CultureInfo.GetCultureInfo("en"))
				?? key;

			return arguments == null || arguments.Length == 0
				? value
				: string.Format(cultureInfo, value, arguments);
		}

		/// <summary>The supported culture for a profile language ("en" when none or unsupported): "de-AT" becomes "de".</summary>
		public static CultureInfo GetSupportedCulture(string? culture)
		{
			var candidate = string.IsNullOrWhiteSpace(culture) ? "en" : culture.Trim();
			var separator = candidate.IndexOfAny(new[] { '-', '_' });
			if (separator > 0)
				candidate = candidate.Substring(0, separator);

			candidate = candidate.ToLowerInvariant();
			return SupportedLocales.SupportedLanguagesMap.ContainsKey(candidate)
				? CultureInfo.GetCultureInfo(candidate)
				: CultureInfo.GetCultureInfo("en");
		}
	}
}
