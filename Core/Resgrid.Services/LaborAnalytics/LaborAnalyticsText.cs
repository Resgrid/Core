using System.Globalization;
using System.Resources;
using Resgrid.Localization;

namespace Resgrid.Services
{
	/// <summary>The labor analytics strings the service itself writes (dimension labels such as "No rank", export column names), from the
	/// LaborAnalytics area resx in the caller's UI culture; the key's English fallback when a resource cannot be read.</summary>
	public static class LaborAnalyticsText
	{
		private static readonly ResourceManager Strings = new ResourceManager("Resgrid.Localization.Areas.User.LaborAnalytics.LaborAnalytics", typeof(SupportedLocales).Assembly);

		public static string Get(string key, string fallback, CultureInfo culture = null)
		{
			try { return Strings.GetString(key, culture ?? CultureInfo.CurrentUICulture) ?? fallback; }
			catch (MissingManifestResourceException) { return fallback; }
			catch (MissingSatelliteAssemblyException) { return fallback; }
		}

		public static string Format(string key, string fallback, CultureInfo culture, params object[] args) =>
			string.Format(culture ?? CultureInfo.CurrentCulture, Get(key, fallback, culture), args);
	}
}
