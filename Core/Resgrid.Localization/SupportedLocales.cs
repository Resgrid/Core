using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Resgrid.Localization
{
	public static class SupportedLocales
	{
		public static Dictionary<string, string> SupportedLanguagesMap = new Dictionary<string, string>()
						{
							{"en", "English (United States)"}, //"en-US"
							{"es", "Spanish (Latin America)"}, //"es-MX"
							{"sv", "Swedish"},                  //"sv-SE"
							{"de", "German"},                   //"de-DE"
							{"fr", "French"},                   //"fr-FR"
							{"it", "Italian"},                  //"it-IT"
							{"nl", "Dutch"},                    //"nl-BE"
							{"pl", "Polish"},                   //"pl-PL"
							{"uk", "Ukrainian"},                //"uk-UA"
							{"ar", "Arabic"},                   //"ar"
							{"el", "Greek"},                    //"el-GR"
						};

		/// <summary>
		/// Languages whose translation is still being filled in, screen group by screen group. Members can pick them and see
		/// English where a screen is not translated yet. Pages for the public and texts someone has to approve leave them out.
		/// </summary>
		private static readonly HashSet<string> InProgress = new HashSet<string> { "nl" };

		/// <summary>True for a supported language whose translation is complete.</summary>
		public static bool IsComplete(string culture) => !string.IsNullOrEmpty(culture) && SupportedLanguagesMap.ContainsKey(culture) && !InProgress.Contains(culture);

		public static string[] GetSupportedCultures()
		{
			return SupportedLanguagesMap.Select(x => x.Key).ToArray();
		}

		public static List<CultureInfo> GetSupportedCultureInfos()
		{
			return SupportedLanguagesMap.Select(x => new CultureInfo(x.Key)).ToList();
		}

		public static List<CultureInfo> DefaultENCultureInfos()
		{
			var cultures = new List<CultureInfo>();
			cultures.Add(new CultureInfo("en"));

			return cultures;
		}
	}
}
