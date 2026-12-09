using System;
using System.Globalization;
using System.Linq;
using System.Resources;

namespace Resgrid.Localization.Areas.User.CallbackLists
{
	/// <summary>
	/// Text for the Workforce Pro hiring assistant (shifts plan §4.11, SM6): ranking (callback) lists and their policy editor and presets,
	/// the ranking, tiers and exemptions, manual moves, resets, the charge ledger and its corrections and chain check, offer replay, fill
	/// metrics and equalization, the member's own lists, and the ranked, posting, batch and forced hire parts of Shifts → Callbacks.
	/// </summary>
	public class CallbackLists
	{
	}

	/// <summary>
	/// Culture-explicit access to <see cref="CallbackLists"/> for text composed for someone else (a notice, an export): read in the
	/// recipient's language and never from the ambient thread culture. A key missing in a language falls back to English; a missing key
	/// surfaces the key name.
	/// </summary>
	public static class CallbackListsText
	{
		private static readonly ResourceManager Strings = new ResourceManager(typeof(CallbackLists).FullName!, typeof(CallbackLists).Assembly);

		public static CultureInfo English => CultureInfo.GetCultureInfo("en");

		private static CultureInfo Supported(CultureInfo? culture)
		{
			if (culture == null)
				return English;
			try
			{
				var language = culture.TwoLetterISOLanguageName;
				return SupportedLocales.GetSupportedCultures().Contains(language) ? CultureInfo.GetCultureInfo(language) : English;
			}
			catch (CultureNotFoundException)
			{
				return English;
			}
		}

		/// <summary>The text of <paramref name="key"/> in <paramref name="culture"/>'s language, else English, else the key.</summary>
		public static string Get(string key, CultureInfo? culture)
		{
			if (string.IsNullOrEmpty(key))
				return string.Empty;
			try
			{
				return Strings.GetResourceSet(Supported(culture), true, false)?.GetString(key)
					?? Strings.GetResourceSet(English, true, false)?.GetString(key)
					?? Strings.GetString(key, CultureInfo.InvariantCulture)
					?? key;
			}
			catch (MissingManifestResourceException)
			{
				return key;
			}
		}

		/// <summary><see cref="Get"/> with the arguments filled in, formatted in <paramref name="culture"/>.</summary>
		public static string Format(string key, CultureInfo? culture, params object?[] args)
		{
			var text = Get(key, culture);
			try
			{
				return args == null || args.Length == 0 ? text : string.Format(culture ?? English, text, args);
			}
			catch (FormatException)
			{
				return text;
			}
		}
	}
}
