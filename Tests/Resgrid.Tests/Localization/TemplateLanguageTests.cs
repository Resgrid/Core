using System;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.CommandBoards;
using Resgrid.Model.CustomStates;
using Resgrid.Model.RunCards;
using Resgrid.Model.UnitRoles;
using Resgrid.Services.Records;
using Resgrid.Tests.Rms;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Localization
{
	/// <summary>
	/// Ready-made templates in a reader's language: the words change, the keys, colors, rules and counts do not, English stays what it was,
	/// and a department that already uses the English names is still recognized.
	/// </summary>
	[TestFixture]
	public class TemplateLanguageTests
	{
		private static readonly string[] Languages = SeedContentLocalization.TemplateLanguages.ToArray();

		private static void In(string language, Action action)
		{
			var before = CultureInfo.CurrentUICulture;
			try { CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language); action(); }
			finally { CultureInfo.CurrentUICulture = before; }
		}

		private static string[] Structure(RecordDefinitionSchema schema) => schema.Sections.SelectMany(s => s.Fields
			.Select(f => $"{s.Key}/{f.Key}/{f.Type}/{f.Required}/{string.Join(",", f.Options.Select(o => o.Key))}")).ToArray();

		[TestCaseSource(nameof(Languages))]
		public void A_record_template_changes_its_words_and_nothing_else(string language)
		{
			var profile = RecordTemplateCatalog.FindProfile("generic");
			foreach (var template in RecordTemplateCatalog.AllTemplates)
			{
				var english = RecordTemplatePacksService.Render(template, profile, profile.ProfileKey, "en-US");
				var translated = RecordTemplatePacksService.Render(template, profile, profile.ProfileKey, language);

				Structure(translated.Schema).Should().Equal(Structure(english.Schema), template.Key);
				english.Name.Should().Be(template.Name);
				translated.Name.Should().Be(SeedContentLocalization.Translate(SeedContentLocalization.RecordTemplates, template.Name, language));
				translated.Schema.Sections.Select(s => s.Label).Should().NotEqual(english.Schema.Sections.Select(s => s.Label), template.Key);
				foreach (var field in translated.Schema.AllFields().Where(f => f.Options.Count > 0))
				{
					var source = english.Schema.FindField(field.Key).Options.Select(o => o.Label).ToList();
					if (source.Distinct().Count() == source.Count)
						field.Options.Select(o => o.Label).Should().OnlyHaveUniqueItems($"{template.Key}/{field.Key}: two choices must not read the same");
				}
			}
		}

		[TestCaseSource(nameof(Languages))]
		public void A_definition_made_in_another_language_is_not_reported_as_changed(string language)
		{
			var service = new RmsDefinitionHarness().Templates;
			var profile = RecordTemplateCatalog.FindProfile("generic");
			foreach (var template in RecordTemplateCatalog.AllTemplates)
			{
				var made = RecordTemplatePacksService.Render(template, profile, profile.ProfileKey, language).Schema;
				service.DiffAgainstTemplate(template.Key, "generic", "en-US", made, "test", 1).Entries.Should().BeEmpty(template.Key);
			}

			var reworded = RecordTemplatePacksService.Render(RecordTemplateCatalog.AllTemplates.First(), profile, profile.ProfileKey, language).Schema;
			reworded.AllFields().First().Label = "Our own words";
			service.DiffAgainstTemplate(RecordTemplateCatalog.AllTemplates.First().Key, "generic", "en-US", reworded, "test", 1).Entries.Should().ContainSingle();
		}

		[TestCaseSource(nameof(Languages))]
		public void The_provenance_statement_follows_the_reader(string language)
		{
			var template = RecordTemplateCatalog.AllTemplates.First();
			var profile = RecordTemplateCatalog.FindProfile("generic");
			var english = RecordTemplatePacksService.Render(template, profile, profile.ProfileKey, "en-US");
			var read = RecordTemplatePacksService.Render(template, profile, profile.ProfileKey, "en-US", language);
			read.ProvenanceStatement.Should().NotBe(english.ProvenanceStatement).And.NotContain("{");
			read.Schema.Sections.Select(s => s.Label).Should().Equal(english.Schema.Sections.Select(s => s.Label));
		}

		[TestCaseSource(nameof(Languages))]
		public void A_checklist_template_is_found_in_both_languages(string language)
		{
			foreach (var template in ChecklistTemplateCatalog.All)
			{
				var localized = ChecklistTemplateCatalog.Localized(template, language);
				localized.Id.Should().Be(template.Id);
				localized.Sections.Select(s => s.Items.Count).Should().Equal(template.Sections.Select(s => s.Items.Count));
				ChecklistTemplateCatalog.Search(template.Name, language).Select(t => t.Id).Should().Contain(template.Id);
				ChecklistTemplateCatalog.Search(localized.Name, language).Select(t => t.Id).Should().Contain(template.Id);
			}
			ChecklistTemplateCatalog.Localized(ChecklistTemplateCatalog.All[0], "en").Should().BeSameAs(ChecklistTemplateCatalog.All[0]);
		}

		[TestCaseSource(nameof(Languages))]
		public void Status_role_and_run_card_templates_keep_their_structure(string language)
		{
			foreach (var template in CustomStateTemplateCatalog.All)
			{
				var localized = CustomStateTemplateCatalog.Localized(template, language);
				localized.Id.Should().Be(template.Id);
				localized.Details.Select(o => $"{o.ButtonColor}/{o.BaseType}/{o.Order}").Should().Equal(template.Details.Select(o => $"{o.ButtonColor}/{o.BaseType}/{o.Order}"));
				localized.Details.Select(o => o.ButtonText).Should().OnlyHaveUniqueItems(template.Id);
			}
			foreach (var template in UnitRoleTemplateCatalog.All)
			{
				var localized = UnitRoleTemplateCatalog.Localized(template, language);
				localized.Roles.Should().HaveCount(template.Roles.Count);
				localized.Roles.Select(r => r.Name).Distinct().Should().HaveCount(template.Roles.Select(r => r.Name).Distinct().Count(), template.Id);
				foreach (var role in template.Roles.Where(r => !string.IsNullOrWhiteSpace(r.SuggestedPersonnelRole)))
					UnitRoleTemplateCatalog.PersonnelRoleNames(role, language).Should().Contain(role.SuggestedPersonnelRole);
			}
			foreach (var template in RunCardTemplateCatalog.All)
			{
				var localized = RunCardTemplateCatalog.Localized(template, language);
				localized.Packages.Select(p => p.Key).Should().Equal(template.Packages.Select(p => p.Key));
				localized.Packages.Select(p => p.Name).Should().OnlyHaveUniqueItems(template.Id);
				(localized.CallTypeClass, localized.Priority).Should().Be((template.CallTypeClass, template.Priority));
			}
		}

		[TestCaseSource(nameof(Languages))]
		public void A_command_board_starts_in_the_language_of_the_person_who_makes_it(string language)
		{
			foreach (var template in CommandBoardTemplateCatalog.All)
			{
				var english = template.CreateDefinition(null, null);
				In(language, () =>
				{
					var board = CommandBoardTemplateText.Word(template.CreateDefinition(null, null), template);
					board.Name.Should().Be(CommandBoardTemplateText.Name(template)).And.NotBe(english.Name);
					board.Assignments.Should().HaveCount(template.Lanes.Count);
					board.Assignments.Select(a => a.LaneType).Should().Equal(english.Assignments.Select(a => a.LaneType));
					board.Assignments.Select(a => a.Name).Should().OnlyHaveUniqueItems(template.Id);
				});
				In("en", () => CommandBoardTemplateText.Word(template.CreateDefinition(null, null), template).Name.Should().Be(english.Name));
			}
		}

		[TestCaseSource(nameof(Languages))]
		public void A_starter_name_is_recognized_in_either_language(string language)
		{
			foreach (var name in StarterLists.AllText())
				In(language, () =>
				{
					StarterLists.Same(name, StarterLists.Text(name)).Should().BeTrue();
					StarterLists.Same(name, name).Should().BeTrue();
				});
			StarterLists.Same("Call taker", "Our own seat").Should().BeFalse();
		}
	}
}
