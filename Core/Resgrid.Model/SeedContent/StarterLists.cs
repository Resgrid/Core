using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Resgrid.Model.CommandBoards;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Model
{
	/// <summary>
	/// Names of the short built-in lists a department can add as its own rows (fire watch types, asset classes with their service
	/// requirements, dispatch console positions, emergency operations center levels and positions), and the unit type and role names the
	/// command board examples look for. They are stored in the language of the
	/// person who adds them, English when that language ships no translation; the department can rename them.
	/// </summary>
	public static class StarterLists
	{
		public static string Text(string english) =>
			SeedContentLocalization.Translate(SeedContentLocalization.StarterLists, english, CultureInfo.CurrentUICulture.Name);

		/// <summary>True when a stored name is the built-in one, in English or in any shipped translation: a list is never added a second time.</summary>
		public static bool Same(string english, string stored) => string.Equals(english, stored?.Trim(), StringComparison.OrdinalIgnoreCase)
			|| SeedContentLocalization.IsTranslation(SeedContentLocalization.StarterLists, english, stored?.Trim());

		/// <summary>Every English name of the lists (what the translations cover).</summary>
		public static IReadOnlyList<string> AllText()
		{
			var culture = CultureInfo.CurrentUICulture;
			try
			{
				CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
				var eoc = EocPresets.NimsStyle();
				return FireWatchPresets.All().Select(t => t.Name)
					.Concat(AssetClassPresets.All().SelectMany(p => p.Requirements.Select(r => r.Name).Prepend(p.Name)))
					.Concat(EccPresets.ConsolePositions.Select(p => p.Name))
					.Concat(eoc.Levels.SelectMany(l => l.Positions.Select(p => p.Name).Prepend(l.Name))).Concat(eoc.PeriodTemplates.Select(p => p.Name))
					.Concat(CommandBoardTemplateCatalog.All.SelectMany(t => t.Lanes).SelectMany(l => l.SuggestedUnitTypes.Concat(l.SuggestedPersonnelRoles)))
					.Distinct().ToList();
			}
			finally { CultureInfo.CurrentUICulture = culture; }
		}
	}
}
