using System.Globalization;
using System.Resources;

namespace Resgrid.Localization.Areas.User.ScreenText
{
	/// <summary>
	/// Text that was written straight into the sign-in, home, call, unit, personnel, map, message and shift screens before they were
	/// localized: page text, form errors set by controllers and text built in page scripts. Script text has the "Js." prefix; the layout
	/// hands those keys to resgrid.text() (wwwroot/js/app/resgrid.js).
	/// </summary>
	public class ScreenText
	{
		public const string ScriptPrefix = "Js.";
	}

	/// <summary>
	/// The same text in the request's language, for controllers and other code without a localizer. A missing key surfaces its name.
	/// </summary>
	public static class ScreenTexts
	{
		private static readonly ResourceManager ResourceManager = new ResourceManager(typeof(ScreenText).FullName!, typeof(ScreenText).Assembly);

		public static string Get(string key, params object[] arguments)
		{
			var value = ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;

			return arguments == null || arguments.Length == 0 ? value : string.Format(CultureInfo.CurrentCulture, value, arguments);
		}

		/// <summary>The text, or null when no such text exists.</summary>
		public static string? Find(string key) => ResourceManager.GetString(key, CultureInfo.CurrentUICulture);
	}
}
