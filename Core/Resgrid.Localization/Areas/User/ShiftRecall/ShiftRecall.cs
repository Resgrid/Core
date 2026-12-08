using System.Globalization;
using System.Resources;
using Resgrid.Localization.Areas.User.ContentNotices;

namespace Resgrid.Localization.Areas.User.ShiftRecall
{
	/// <summary>
	/// Text for Shifts → Recall (Shifts SM5, shifts plan §4.10, VS26, VS28, VS45): the emergency recall start form and its headcount console,
	/// the deployment availability poll, the member's own answer page, the deployment holds with their backfill vacancies, the refusals and
	/// the stand-down notice sent to members who said they were coming.
	/// </summary>
	public class ShiftRecall
	{
	}

	/// <summary>
	/// Culture-explicit access to <see cref="ShiftRecall"/> for text composed for someone else (the stand-down notice): read in the
	/// recipient's language, never the ambient thread culture. A key missing in a language falls back to English; a missing key surfaces the
	/// key name.
	/// </summary>
	public static class ShiftRecallText
	{
		private static readonly ResourceManager Strings = new ResourceManager(typeof(ShiftRecall).FullName!, typeof(ShiftRecall).Assembly);

		/// <summary>The text of <paramref name="key"/> in <paramref name="culture"/>'s language, else English, else the key.</summary>
		public static string Get(string key, CultureInfo? culture)
		{
			if (string.IsNullOrEmpty(key))
				return string.Empty;
			var language = ContentNoticeText.SupportedCulture((culture ?? ContentNoticeText.English).TwoLetterISOLanguageName) ?? ContentNoticeText.English;
			try
			{
				return Strings.GetResourceSet(language, true, false)?.GetString(key)
					?? Strings.GetResourceSet(ContentNoticeText.English, true, false)?.GetString(key)
					?? key;
			}
			catch (MissingManifestResourceException)
			{
				return key;
			}
		}

		/// <summary><see cref="Get"/> with the arguments filled in, formatted in <paramref name="culture"/>.</summary>
		public static string Format(string key, CultureInfo? culture, params object?[] args) =>
			string.Format(culture ?? ContentNoticeText.English, Get(key, culture), args ?? new object?[0]);
	}
}
