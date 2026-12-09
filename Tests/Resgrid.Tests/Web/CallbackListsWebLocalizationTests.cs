using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// Workforce Pro SM6 hiring assistant web pages (Shifts → Callbacks → Ranking lists, My lists, the ranked, posting, batch and forced hire
	/// parts of Callbacks): the CallbackLists area ships fully translated, every enum value the pages show has its text, the SM5 callback
	/// texts cover the new offer states, the policy editor carries the not-legal-advice notice, and corrected hours parse in any culture.
	/// </summary>
	[TestFixture]
	public class CallbackListsWebLocalizationTests
	{
		private static readonly string[] Languages = { "ar", "de", "el", "es", "fr", "it", "pl", "sv", "uk" };

		/// <summary>Values spelled the same as English in that language (checked by hand).</summary>
		private static readonly HashSet<string> SameAsEnglish = new HashSet<string>(StringComparer.Ordinal)
		{
			"de|Col.Name", "de|Field.Name", "de|Col.Status", "de|VersionValue", "de|Col.Hash", "de|Col.Version",
			"es|Field.RoleIds", "es|Col.Hash", "es|HoursValue", "es|MinutesValue", "es|No", "es|ResetReason.Manual", "es|Purpose.Manual",
			"fr|Active", "fr|VersionValue", "fr|Col.Version", "fr|HoursValue", "fr|MinutesValue",
			"it|Col.Hash", "it|HoursValue", "it|MinutesValue", "it|No",
			"pl|Col.Status", "pl|MinutesValue", "pl|SystemActor",
			"sv|Col.Status", "sv|VersionValue", "sv|Col.Hash", "sv|Col.Version", "sv|HoursValue", "sv|MinutesValue"
		};

		private static string RepositoryRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !System.IO.File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;
			directory.Should().NotBeNull("the repository root should be locatable from the test directory");
			return directory!.FullName;
		}

		private static string AreaFile(string area, string language) =>
			Path.Combine(RepositoryRoot(), "Core", "Resgrid.Localization", "Areas", "User", area, area + (language == null ? "" : "." + language) + ".resx");

		private static Dictionary<string, string> Load(string path) =>
			XDocument.Load(path).Root!.Elements("data").ToDictionary(x => (string)x.Attribute("name")!, x => (string)x.Element("value") ?? string.Empty);

		private static IEnumerable<string> FormatItems(string value) =>
			Regex.Matches(value ?? string.Empty, @"\{\d+\}").Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal);

		[Test]
		public void CallbackLists_is_fully_translated_in_every_language()
		{
			var english = Load(AreaFile("CallbackLists", "en"));
			english.Should().NotBeEmpty();
			Load(AreaFile("CallbackLists", null)).Keys.Should().BeEquivalentTo(english.Keys, "the neutral file mirrors English");

			foreach (var language in Languages)
			{
				var translated = Load(AreaFile("CallbackLists", language));
				translated.Keys.Should().BeEquivalentTo(english.Keys, $"{language} carries every CallbackLists key");
				foreach (var (key, value) in english)
				{
					translated[key].Should().NotBeNullOrWhiteSpace($"{language} {key} has text");
					FormatItems(translated[key]).Should().Equal(FormatItems(value), $"{language} {key} keeps the format items");
					if (!SameAsEnglish.Contains(language + "|" + key))
						translated[key].Should().NotBe(value, $"{language} {key} is translated, not an English copy");
				}
			}
		}

		private static void ShouldCover<TEnum>(Dictionary<string, string> texts, string prefix, params TEnum[] except) where TEnum : struct, Enum
		{
			foreach (var value in Enum.GetValues(typeof(TEnum)).Cast<TEnum>().Except(except))
				texts.Should().ContainKey(prefix + "." + value, $"{typeof(TEnum).Name}.{value} is shown on the hiring assistant pages");
		}

		[Test]
		public void Every_value_the_list_pages_show_has_its_text()
		{
			var texts = Load(AreaFile("CallbackLists", "en"));
			ShouldCover<CallbackListStyles>(texts, "Style");
			ShouldCover<CallbackListStyles>(texts, "StyleHelp");
			ShouldCover<CallbackSeedSources>(texts, "Seed");
			ShouldCover(texts, "FillKind", CallbackFillKinds.None);
			ShouldCover<CallbackHoursBases>(texts, "HoursBasis");
			ShouldCover(texts, "MoveIf", CallbackMoveOutcomes.None);
			ShouldCover<CallbackHoursCharges>(texts, "HoursCharge");
			ShouldCover<CallbackResetSchedules>(texts, "Reset");
			ShouldCover<CallbackNewMemberPlacements>(texts, "Placement");
			ShouldCover<CallbackFallbackKinds>(texts, "Fallback");
			ShouldCover<CallbackEscalationModes>(texts, "Escalation");
			ShouldCover(texts, "AutoStart", CallbackAutoStartSources.None);
			ShouldCover<VacancyCampaignModes>(texts, "CampaignMode");
			ShouldCover<VacancyCampaignModes>(texts, "Mode");
			ShouldCover<MemberLaborClassKinds>(texts, "LaborClass");
			ShouldCover<CallbackChargeKinds>(texts, "ChargeKind");
			ShouldCover(texts, "Flag", CallbackChargeFlags.None);
			ShouldCover(texts, "OverrideReason", CallbackOverrideReasons.None);
			ShouldCover(texts, "CorrectionReason", CallbackCorrectionReasons.None);
			ShouldCover(texts, "ResetReason", CallbackResetReasons.None);
			ShouldCover(texts, "ExemptReason", CallbackExemptReasons.None);
			ShouldCover<CallbackSnapshotPurposes>(texts, "Purpose");
			ShouldCover(texts, "Error", HiringErrors.None);
			ShouldCover(texts, "PolicyError", CallbackPolicyErrors.None);

			foreach (var preset in CallbackListPresets.All)
			{
				texts.Should().ContainKey("Preset." + preset.Key + ".Name");
				texts.Should().ContainKey("Preset." + preset.Key + ".Help");
			}
		}

		[Test]
		public void Callback_texts_cover_the_ranked_posting_and_forced_hire_states()
		{
			var texts = Load(AreaFile("ShiftCallbacks", "en"));
			ShouldCover<VacancyOfferStatuses>(texts, "OfferStatus");
			ShouldCover<VacancySkipReasons>(texts, "Skip");
			ShouldCover<VacancyOfferActions>(texts, "Action");
			ShouldCover<VacancyReasonCodes>(texts, "Reason");
			ShouldCover<VacancyFillMethods>(texts, "FillMethod");
			ShouldCover<OfferResponseOutcomes>(texts, "Outcome");
			texts.Should().ContainKey("TabRankingLists");
			texts.Should().ContainKey("TabMyLists");
		}

		[Test]
		public void The_policy_editor_shows_the_not_legal_advice_notice_with_its_presets()
		{
			var english = Load(AreaFile("CallbackLists", "en"));
			english["LegalNotice"].Should().Contain("not legal or contract advice");
			var editor = System.IO.File.ReadAllText(Path.Combine(RepositoryRoot(), "Web", "Resgrid.Web", "Areas", "User", "Views", "CallbackLists", "Edit.cshtml"));
			var presets = editor.IndexOf("callback-list-presets\"", StringComparison.Ordinal);
			presets.Should().BeGreaterThan(0, "the editor has a preset picker");
			editor.IndexOf("text[\"LegalNotice\"]", presets, StringComparison.Ordinal).Should().BeGreaterThan(presets, "the preset picker carries the notice");
		}

		[TestCase("de-DE", "1,5", 1.5)]
		[TestCase("de-DE", "1.5", 1.5)]
		[TestCase("de-DE", "-2,25", -2.25)]
		[TestCase("en-US", "1.5", 1.5)]
		[TestCase("en-US", "-2", -2)]
		[TestCase("fr-FR", "0,5", 0.5)]
		public void Corrected_hours_parse_in_the_member_culture_or_invariant(string culture, string text, double expected)
		{
			var previous = CultureInfo.CurrentCulture;
			try
			{
				CultureInfo.CurrentCulture = new CultureInfo(culture);
				CallbackListsController.ParseHours(text).Should().Be((decimal)expected);
			}
			finally
			{
				CultureInfo.CurrentCulture = previous;
			}
		}

		[TestCase("en-US", "1,5")]
		[TestCase("en-US", "abc")]
		[TestCase("de-DE", "")]
		public void Unreadable_hours_are_refused(string culture, string text)
		{
			var previous = CultureInfo.CurrentCulture;
			try
			{
				CultureInfo.CurrentCulture = new CultureInfo(culture);
				CallbackListsController.ParseHours(text).Should().BeNull();
			}
			finally
			{
				CultureInfo.CurrentCulture = previous;
			}
		}
	}
}
