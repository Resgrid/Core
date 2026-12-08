using System;
using System.Globalization;
using System.Linq;
using System.Resources;

namespace Resgrid.Localization.Areas.User.ShiftCallbacks
{
	/// <summary>
	/// Text for Shifts → Callbacks (shifts plan §4.10, SM5): vacancies, first-come callback campaigns and their preview, the offer log and
	/// its chain status, fill by hand, the member's offers, the delivery settings, metrics, the refusals and the admin notices.
	/// </summary>
	public class ShiftCallbacks
	{
	}

	/// <summary>
	/// Culture-explicit access to <see cref="ShiftCallbacks"/> for the notices the worker sends (unfilled vacancy, offer log break): composed
	/// for someone else, so read in the recipient's language and never from the ambient thread culture. A key missing in a language falls back
	/// to English; a missing key surfaces the key name.
	/// </summary>
	public static class ShiftCallbacksText
	{
		private static readonly ResourceManager Strings = new ResourceManager(typeof(ShiftCallbacks).FullName!, typeof(ShiftCallbacks).Assembly);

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
