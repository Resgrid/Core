using System.Globalization;
using System.Resources;

namespace Resgrid.Localization.Areas.User.ResponseObjectives
{
	/// <summary>
	/// Text for Shifts → Packs → Response objectives (Shifts SM9, R19): the objective set and its NFPA 1710- and 1720-style presets, the metrics,
	/// the report (page, CSV and the scheduled PDF, ReportTypes 23), the refusals and the not-legal-advice notice. The report says how often an
	/// objective was met, never that a department complies.
	/// </summary>
	public class ResponseObjectives
	{
	}

	/// <summary>Culture-explicit access to <see cref="ResponseObjectives"/> for code without a localizer (service, scheduled PDF, v4 API).</summary>
	public static class ResponseObjectivesText
	{
		private static readonly ResourceManager Strings = new ResourceManager(typeof(ResponseObjectives).FullName!, typeof(ResponseObjectives).Assembly);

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

		public static bool Has(string key, CultureInfo? culture = null)
		{
			try { return !string.IsNullOrEmpty(key) && Strings.GetString(key, culture ?? CultureInfo.CurrentUICulture) != null; }
			catch (MissingManifestResourceException) { return false; }
			catch (MissingSatelliteAssemblyException) { return false; }
		}
	}
}
