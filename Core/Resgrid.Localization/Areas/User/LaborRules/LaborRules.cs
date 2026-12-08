using System;
using System.Globalization;
using System.Resources;

namespace Resgrid.Localization.Areas.User.LaborRules
{
	/// <summary>
	/// Text for Shifts → Labor Rules (Shifts SM4, shifts plan §4.12): the free safety packs, rule kinds and their limits, severities, where a
	/// rule is checked, the rule set, activation preview, opt-out and overrides pages, the labor rule check in front of sign-up, assignment and
	/// trade, the refusals and the menu link.
	/// </summary>
	public class LaborRules
	{
	}

	/// <summary>
	/// Culture-explicit access to <see cref="LaborRules"/> for code without a localizer (the Shifts controllers' flashes, the v4 API's finding
	/// text). Kinds, severities and points are passed by their enum names (this project does not reference the model). A key missing in a
	/// language falls back to English; a missing key surfaces the key name.
	/// </summary>
	public static class LaborRulesText
	{
		private static readonly ResourceManager Strings = new ResourceManager(typeof(LaborRules).FullName!, typeof(LaborRules).Assembly);

		/// <summary>The text of <paramref name="key"/> in <paramref name="culture"/> (the current UI culture when null).</summary>
		public static string Get(string key, CultureInfo? culture = null)
		{
			if (string.IsNullOrEmpty(key))
				return string.Empty;
			try
			{
				return Strings.GetString(key, culture ?? CultureInfo.CurrentUICulture) ?? key;
			}
			catch (MissingManifestResourceException)
			{
				return key;
			}
		}

		/// <summary>A rule kind's name ("MaxShiftLength" → "Maximum shift length").</summary>
		public static string KindName(string kind, CultureInfo? culture = null) => Get("Kind." + kind, culture);

		public static string SeverityName(string severity, CultureInfo? culture = null) => Get("Severity." + severity, culture);

		public static string PointName(string point, CultureInfo? culture = null) => Get("Point." + point, culture);

		/// <summary>One finding in words: the kind's explanation with the measured value and the limit ("26 hours of continuous work; ...").</summary>
		public static string Explain(string kind, decimal measured, decimal limit, CultureInfo? culture = null)
		{
			var c = culture ?? CultureInfo.CurrentUICulture;
			var template = Get("Explain." + kind, c);
			try
			{
				return string.Format(c, template, measured.ToString("0.##", c), limit.ToString("0.##", c));
			}
			catch (FormatException)
			{
				return template;
			}
		}

		/// <summary>The built-in overlap finding's name ("Overlapping shift").</summary>
		public static string OverlapName(CultureInfo? culture = null) => Get("Kind.OverlappingShift", culture);

		/// <summary>
		/// The built-in overlap finding in words: the other shift (when known) and the overlapping hours ("Overlaps Station 1 A by 24 hours.").
		/// </summary>
		public static string ExplainOverlap(string? otherShift, decimal hours, CultureInfo? culture = null)
		{
			var c = culture ?? CultureInfo.CurrentUICulture;
			var named = !string.IsNullOrWhiteSpace(otherShift);
			var template = Get(named ? "Explain.OverlappingShift" : "Explain.OverlappingShiftUnnamed", c);
			try
			{
				return named
					? string.Format(c, template, otherShift!.Trim(), hours.ToString("0.##", c))
					: string.Format(c, template, hours.ToString("0.##", c));
			}
			catch (FormatException)
			{
				return template;
			}
		}
	}
}
