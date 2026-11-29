using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Certifications;
using Resgrid.Model.Checklists;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.Records;
using Resgrid.Tests.Rms;

namespace Resgrid.Tests.Services
{
	/// <summary>Industrial ERT G8 CA1 (jurisdiction on template catalogs) and CA2 (content held for reviewer sign-off).</summary>
	[TestFixture, NonParallelizable]
	public class TemplateJurisdictionTests
	{
		[TestCase(null, "CA-ON", true)]
		[TestCase("CA", null, true)]
		[TestCase("CA", "CA-ON", true)]
		[TestCase("CA-ON", "CA-ON", true)]
		[TestCase("CA-ON", "CA", true)]
		[TestCase("CA-ON", "CA-BC", false)]
		[TestCase("CA-BC", "CA-ON", false)]
		[TestCase("US", "CA-ON", false)]
		[TestCase("EU", "DE", true)]
		[TestCase("EU", "GB", false)]
		[TestCase("GB", "GB", true)]
		[TestCase("ca-on", "CA-ON", true)]
		public void A_template_fits_its_country_and_subdivision_and_generic_fits_everywhere(string template, string department, bool fits)
			=> TemplateJurisdictions.Fits(template, department).Should().Be(fits);

		[TestCase("Canada", "Ontario", "CA-ON")]
		[TestCase("CA", "ON", "CA-ON")]
		[TestCase("CAN", "ontario", "CA-ON")]
		[TestCase("canada", null, "CA")]
		[TestCase("Canada", "Somewhere", "CA")]
		[TestCase("USA", "Texas", "US-TX")]
		[TestCase("United States", "tx", "US-TX")]
		[TestCase("Germany", "Bayern", "DE")]
		[TestCase("Atlantis", "ON", null)]
		[TestCase(null, "Ontario", null)]
		[TestCase("  ", null, null)]
		public void A_free_text_address_becomes_a_code(string country, string state, string expected)
			=> TemplateJurisdictions.FromAddress(country, state).Should().Be(expected);

		[Test]
		public void Region_specific_certification_templates_are_tagged_and_professional_qualifications_stay_general()
		{
			CertificationTypeTemplateCatalog.GetById("on-security").Jurisdiction.Should().Be("CA-ON");
			CertificationTypeTemplateCatalog.GetById("bc-swl").Jurisdiction.Should().Be("CA-BC");
			CertificationTypeTemplateCatalog.GetById("ca-whmis").Jurisdiction.Should().Be("CA");
			CertificationTypeTemplateCatalog.GetById("nremt-emt").Jurisdiction.Should().Be("US");
			CertificationTypeTemplateCatalog.GetById("eu-faw").Jurisdiction.Should().Be("EU");
			CertificationTypeTemplateCatalog.GetById("ff1").Jurisdiction.Should().BeNull("NFPA professional qualifications are used across North America");
			CertificationTypeTemplateCatalog.Jurisdictions.Keys.Should().OnlyContain(code => CertificationTypeTemplateCatalog.GetById(code.ToLowerInvariant()) != null, "every tag names a real template");

			var ontario = CertificationTypeTemplateCatalog.ForJurisdiction(CertificationTypeTemplateCatalog.All, "CA-ON");
			ontario.Should().Contain(t => t.Code == "ON-SECURITY").And.Contain(t => t.Code == "CA-WHMIS").And.Contain(t => t.Code == "FF1");
			ontario.Should().NotContain(t => t.Code == "BC-SWL").And.NotContain(t => t.Code == "NREMT-EMT").And.NotContain(t => t.Code == "UK-SIA");
			CertificationTypeTemplateCatalog.ForJurisdiction(CertificationTypeTemplateCatalog.All, null).Should().HaveCount(CertificationTypeTemplateCatalog.All.Count);
		}

		[Test]
		public void Localized_templates_keep_their_jurisdiction()
		{
			CertificationTypeTemplateCatalog.AllFor("de").Single(t => t.Code == "ON-SECURITY").Jurisdiction.Should().Be("CA-ON");
			TrainingCategoryTemplateCatalog.AllFor("fr").Single(t => t.Key == TrainingCategoryTemplateCatalog.CanadaWorkplace).Jurisdiction.Should().Be("CA");
		}

		[Test]
		public void Training_category_region_templates_are_tagged()
		{
			TrainingCategoryTemplateCatalog.Find(TrainingCategoryTemplateCatalog.CanadaWorkplace).Jurisdiction.Should().Be("CA");
			TrainingCategoryTemplateCatalog.Find(TrainingCategoryTemplateCatalog.NremtNccp).Jurisdiction.Should().Be("US");
			TrainingCategoryTemplateCatalog.Find(TrainingCategoryTemplateCatalog.IndustrialSafety).Jurisdiction.Should().BeNull();
			TrainingCategoryTemplateCatalog.ForJurisdiction(TrainingCategoryTemplateCatalog.All, "CA-ON").Should().NotContain(t => t.Key == TrainingCategoryTemplateCatalog.EuWorkplace);
		}

		[Test]
		public void Unreviewed_jurisdiction_packs_are_never_offered_unless_the_operator_shows_them()
		{
			// ERT-D10: Canadian/Ontario content stays out of the catalogs until a reviewer signs it off.
			ContentPacksConfigScope(false, () =>
			{
				ChecklistTemplateCatalog.All.Should().NotContain(t => t.Id == "ca-on-extinguisher-monthly");
				ChecklistTemplateCatalog.GetById("post-hot-work-fire-watch").Should().BeNull();
				CertificationTypeTemplateCatalog.GetById("on-wah").Should().BeNull();
				CertificationTypeTemplateCatalog.Search("brigade").Should().NotContain(t => t.Code.StartsWith("NFPA1081"));
			});
			ContentPacksConfigScope(true, () =>
			{
				var template = ChecklistTemplateCatalog.GetById("ca-on-extinguisher-monthly");
				template.Should().NotBeNull(); template.Jurisdiction.Should().Be("CA-ON"); ChecklistTemplateCatalog.IsUnreviewed(template).Should().BeTrue();
				CertificationTypeTemplateCatalog.GetById("on-wah").Jurisdiction.Should().Be("CA-ON");
				CertificationTypeTemplateCatalog.IsUnreviewed(CertificationTypeTemplateCatalog.GetById("nfpa1081-is")).Should().BeTrue();
				CertificationTypeTemplateCatalog.IsUnreviewed(CertificationTypeTemplateCatalog.GetById("ff1")).Should().BeFalse();
			});
		}

		[Test]
		public void Pending_content_is_well_formed_cites_its_basis_and_applies_with_new_ids()
		{
			var all = ChecklistTemplateCatalog.All.Concat(ChecklistTemplateCatalog.PendingReview).ToList();
			all.Select(t => t.Id).Should().OnlyHaveUniqueItems();
			all.SelectMany(t => t.Sections).SelectMany(s => s.Items).Select(i => i.ItemId).Should().OnlyHaveUniqueItems();
			foreach (var template in ChecklistTemplateCatalog.PendingReview)
			{
				template.Basis.Should().NotBeNullOrWhiteSpace(template.Id + " must say what it is paraphrased from");
				template.Basis.Should().NotContain("complies", "packs support record keeping, they never claim compliance");
				var form = ChecklistForm.FromTemplate(template);
				ChecklistValidation.Validate(form).Should().BeEmpty(template.Name);
			}
			var certificates = CertificationTypeTemplateCatalog.All.Concat(CertificationTypeTemplateCatalog.PendingReview).ToList();
			certificates.Select(t => t.Code).Should().OnlyHaveUniqueItems();
			CertificationTypeTemplateCatalog.PendingReview.Where(t => t.Code.StartsWith("ON-")).Should().OnlyContain(t => t.Jurisdiction == "CA-ON");
		}

		private const string LithiumIonSet = "lithium-ion-battery-starter";
		private const string OntarioReport = RecordTemplateCatalog.IndustrialOntarioPackKey + ".incident-near-miss";

		[Test]
		public void The_rest_of_the_jurisdiction_content_is_hidden_by_default_and_offered_only_with_the_flag()
		{
			// G8 CA2 remainder and the G3 FW0/FW4 packs, held like the first batch (ERT-D10).
			ContentPacksConfigScope(false, () =>
			{
				ChecklistTemplateCatalog.GetById("impairment-precautions").Should().BeNull();
				ChecklistTemplateCatalog.Search("standby").Should().NotContain(t => t.Id == "standby-fire-watch");
				TrainingCategoryTemplateCatalog.Find(TrainingCategoryTemplateCatalog.FacilityFireBrigade).Should().BeNull();
				TrainingCategoryTemplateCatalog.AllFor("fr").Should().NotContain(t => t.Key == TrainingCategoryTemplateCatalog.FacilityFireBrigade);
				RmsPermitTypeTemplateCatalog.GetById(RmsPermitTypeTemplateCatalog.HotWork).Should().BeNull();
				RmsPermitTypeTemplateCatalog.All.Should().NotContain(t => t.Id == RmsPermitTypeTemplateCatalog.HotWork);
				ProtocolTemplateLibrary.Get(LithiumIonSet).Should().BeNull();
				ProtocolTemplateLibrary.SetsFor("en-CA").Should().NotContain(s => s.Set.Key == LithiumIonSet);
				RecordTemplateCatalog.Packs.Select(p => p.Key).Should().NotContain(new[] { RecordTemplateCatalog.IndustrialOntarioPackKey, RecordTemplateCatalog.IndustrialCanadaPsmPackKey });
				RecordTemplateCatalog.Find(OntarioReport).Should().BeNull("hidden packs cannot be offered or cloned");
				RecordTemplateCatalog.FindAny(OntarioReport).Should().NotBeNull("a definition cloned while the packs were shown keeps its pack floors");
			});
			ContentPacksConfigScope(true, () =>
			{
				foreach (var id in new[] { "impairment-precautions", "standby-fire-watch" })
				{
					var checklist = ChecklistTemplateCatalog.GetById(id);
					checklist.Should().NotBeNull(id); checklist.Jurisdiction.Should().BeNull("generic"); ChecklistTemplateCatalog.IsUnreviewed(checklist).Should().BeTrue();
				}
				var brigade = TrainingCategoryTemplateCatalog.Find(TrainingCategoryTemplateCatalog.FacilityFireBrigade);
				brigade.Should().NotBeNull(); brigade.Jurisdiction.Should().BeNull(); TrainingCategoryTemplateCatalog.IsUnreviewed(brigade).Should().BeTrue();
				brigade.Items.Select(i => i.Code).Should().Equal("FB-INC", "FB-AE", "FB-IS", "FB-LDR", "FB-DRILL");
				TrainingCategoryTemplateCatalog.IsUnreviewed(TrainingCategoryTemplateCatalog.Find(TrainingCategoryTemplateCatalog.IndustrialSafety)).Should().BeFalse();

				var hotWork = RmsPermitTypeTemplateCatalog.GetById(RmsPermitTypeTemplateCatalog.HotWork);
				hotWork.Should().NotBeNull(); hotWork.DefaultValidityDays.Should().Be(1); hotWork.Jurisdiction.Should().BeNull(); RmsPermitTypeTemplateCatalog.IsUnreviewed(hotWork).Should().BeTrue();

				var battery = ProtocolTemplateLibrary.Get(LithiumIonSet);
				battery.Should().NotBeNull(); ProtocolTemplateLibrary.IsUnreviewed(battery).Should().BeTrue();
				ProtocolTemplateLibrary.IsUnreviewed(ProtocolTemplateLibrary.Get("industrial-hazard-starter")).Should().BeFalse();
				ProtocolTemplateLibrary.SetsFor("en-CA").Should().Contain(s => s.Set.Key == LithiumIonSet);

				var ontario = RecordTemplateCatalog.Packs.Single(p => p.Key == RecordTemplateCatalog.IndustrialOntarioPackKey);
				ontario.Jurisdiction.Should().Be("CA-ON"); RecordTemplateCatalog.IsUnreviewed(ontario).Should().BeTrue();
				RecordTemplateCatalog.Packs.Single(p => p.Key == RecordTemplateCatalog.IndustrialCanadaPsmPackKey).Jurisdiction.Should().Be("CA");
				RecordTemplateCatalog.IsUnreviewed(RecordTemplateCatalog.Packs.Single(p => p.Key == "pack.industrial")).Should().BeFalse();
				RecordTemplateCatalog.Find(OntarioReport).Should().NotBeNull();
			});
		}

		[Test]
		public void A_definition_cloned_from_an_unreviewed_pack_keeps_its_provenance_and_preview_label_after_the_packs_are_hidden()
		{
			var profile = RecordTemplateCatalog.FindProfile("ca");
			RecordTemplateRendering shown = null, hidden = null;
			ContentPacksConfigScope(true, () => shown = RecordTemplatePacksService.Render(RecordTemplateCatalog.Find(OntarioReport), profile, "ca", "en-CA"));
			ContentPacksConfigScope(false, () =>
			{
				RecordTemplateCatalog.PackOf(OntarioReport).Should().BeNull("the gallery lookup stays filtered");
				RecordTemplateCatalog.PackOfAny(OntarioReport).Key.Should().Be(RecordTemplateCatalog.IndustrialOntarioPackKey);
				hidden = RecordTemplatePacksService.Render(RecordTemplateCatalog.FindAny(OntarioReport), profile, "ca", "en-CA");
			});
			shown.ProvenanceStatement.Should().Contain("Preview");
			hidden.ProvenanceStatement.Should().Be(shown.ProvenanceStatement);
			hidden.Sources.Select(s => s.Identifier).Should().Equal(shown.Sources.Select(s => s.Identifier)).And.NotBeEmpty();
		}

		[Test]
		public void Pending_training_permit_and_protocol_content_is_well_formed_cites_its_basis_and_keeps_ids_unique()
		{
			ContentPacksConfigScope(true, () =>
			{
				TrainingCategoryTemplateCatalog.All.Select(t => t.Key).Should().OnlyHaveUniqueItems();
				TrainingCategoryTemplateCatalog.All.SelectMany(t => t.Items).Select(i => i.Code).Should().OnlyHaveUniqueItems();
				ProtocolTemplateLibrary.Sets.Select(s => s.Set.Key).Should().OnlyHaveUniqueItems();
				RmsPermitTypeTemplateCatalog.All.Select(t => t.Id).Should().OnlyHaveUniqueItems();
				RmsPermitTypeTemplateCatalog.All.Select(t => t.Code).Should().OnlyHaveUniqueItems();
			});

			foreach (var template in TrainingCategoryTemplateCatalog.PendingReview)
			{
				template.Source.Should().NotBeNullOrWhiteSpace(template.Key + " must say what it is written from");
				template.Source.Should().NotContain("complies");
				template.Kind.Should().Be(TrainingCategoryKinds.Custom);
				template.Items.Should().NotBeEmpty().And.OnlyContain(i => i.TargetHours == null, "structure only: the brigade sets its own hours");
				template.Items.Should().OnlyContain(i => !string.IsNullOrWhiteSpace(i.Name) && !string.IsNullOrWhiteSpace(i.Description) && !string.IsNullOrWhiteSpace(i.TargetAppliesTo));
			}

			var checklistIds = ChecklistTemplateCatalog.All.Concat(ChecklistTemplateCatalog.PendingReview).Select(t => t.Id).ToList();
			foreach (var template in RmsPermitTypeTemplateCatalog.PendingReview)
			{
				template.Basis.Should().NotBeNullOrWhiteSpace(); template.Basis.Should().NotContain("complies");
				template.DefaultValidityDays.Should().BeInRange(1, 3650);
				template.Code.Length.Should().BeLessThanOrEqualTo(32);
				template.ConditionsTemplate.Length.Should().BeLessThanOrEqualTo(4000, "the permit type editor caps conditions at 4000 characters");
				template.ConditionsTemplate.Split('\n').Should().OnlyContain(line => line.Trim().Length > 0);
				template.CompanionChecklistTemplateIds.Should().OnlyContain(id => checklistIds.Contains(id));
				var type = template.ToPermitType();
				type.RmsPermitTypeId.Should().BeNull("an unsaved type the department then owns");
				type.Name.Should().Be(template.Name); type.Code.Should().Be(template.Code); type.DefaultValidityDays.Should().Be(template.DefaultValidityDays);
				type.ConditionsTemplate.Should().Be(template.ConditionsTemplate); type.FireWatchTypeId.Should().BeNull(); type.FeeAmount.Should().BeNull(); type.IsActive.Should().BeTrue();
			}
			var hotWork = RmsPermitTypeTemplateCatalog.PendingReview.Single(t => t.Id == RmsPermitTypeTemplateCatalog.HotWork).ConditionsTemplate;
			foreach (var precaution in new[] { "Combustibles within", "swept", "Openings", "Sprinklers", "extinguisher", "60 minutes", "permit-authorizing individual signs" })
				hotWork.Should().Contain(precaution);

			var publishedCodes = ProtocolTemplateLibrary.Sets.SelectMany(s => s.Protocols).Select(p => p.Code).ToList();
			ProtocolTemplateLibrary.PendingReview.Select(s => s.Set.Key).Should().Equal(LithiumIonSet);
			foreach (var set in ProtocolTemplateLibrary.PendingReview)
			{
				ProtocolTemplateLibrary.PendingBasis.TryGetValue(set.Set.Key, out var basis).Should().BeTrue(set.Set.Key + " must say what it is written from");
				basis.Should().NotContain("complies");
				ProtocolTemplateLibrary.Sets.Should().NotContain(s => s.Set.Key == set.Set.Key, "a pending set is never also published");
				set.Version.Should().Be(2);
				set.Format.Should().Be(ProtocolExchangeDocument.FormatName);
				ContentLicenses.IsContributable(set.Set.License).Should().BeTrue();
				set.Set.LicenseUrl.Should().Be(ContentLicenses.UrlFor(set.Set.License));
				set.Protocols.Select(p => p.Code).Should().OnlyHaveUniqueItems().And.NotIntersectWith(publishedCodes);
				foreach (var item in set.Protocols)
				{
					item.IsLicensedContent.Should().BeFalse();
					Enum.TryParse<ProtocolKinds>(item.Kind, out var kind).Should().BeTrue(item.Code);
					ProtocolKindRules.IsAuthorable((int)kind).Should().BeTrue(item.Code);
					ProtocolRules.Validate(new DispatchProtocol { Name = item.Name, Code = item.Code, Description = item.Description }).Should().BeEmpty(item.Code);
					var normalized = ProtocolBlocks.Normalize(item.Content);
					normalized.Blocks.Should().HaveCount(item.Content.Blocks.Count, item.Code + " has no block the normalizer drops");
					normalized.Render().Should().NotBeNullOrWhiteSpace();
				}
			}
			ProtocolTemplateLibrary.PendingBasis.Keys.Should().BeEquivalentTo(ProtocolTemplateLibrary.PendingReview.Select(s => s.Set.Key));
		}

		[Test]
		public async Task Pending_record_packs_render_and_validate_under_their_profiles_without_touching_the_published_report()
		{
			var saved = Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks;
			try
			{
				Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks = true;
				var h = new RmsDefinitionHarness();
				RecordTemplateCatalog.Packs.Select(p => p.Key).Should().OnlyHaveUniqueItems();
				RecordTemplateCatalog.Packs.SelectMany(p => p.Definitions).Select(d => d.Key).Should().OnlyHaveUniqueItems("template keys are unique across published and pending packs");
				RecordTemplateCatalog.PendingReview.Select(p => p.Key).Should().Equal(RecordTemplateCatalog.IndustrialOntarioPackKey, RecordTemplateCatalog.IndustrialCanadaPsmPackKey);
				foreach (var pack in RecordTemplateCatalog.PendingReview)
				{
					pack.Basis.Should().NotBeNullOrWhiteSpace(pack.Key + " must say what it is paraphrased from");
					pack.Basis.Should().NotContain("complies", "packs support record keeping, they never claim compliance");
					pack.Jurisdiction.Should().NotBeNull(); pack.IsPreview.Should().BeTrue(); pack.ReviewedOn.Should().BeNull("not reviewed yet");
					pack.Sources.Should().NotBeEmpty().And.OnlyContain(s => s.ReviewedOn == null);
					pack.SupportedLocales.Should().Equal(new[] { "en-CA" }, "English first (ERT-D10)");
					pack.SupportedProfiles.Should().OnlyContain(p => TemplateJurisdictions.Fits(pack.Jurisdiction, RecordTemplateCatalog.FindProfile(p).Country));
					pack.Definitions.Should().OnlyContain(d => d.PackKey == pack.Key && d.Key.StartsWith(pack.Key + "."));
					foreach (var template in pack.Definitions)
						foreach (var profile in pack.SupportedProfiles)
							foreach (var locale in pack.SupportedLocales)
							{
								var rendering = await h.Templates.RenderAsync(template.Key, profile, locale);
								rendering.Should().NotBeNull(template.Key);
								var draft = new RecordDefinitionDraftInput
								{
									Name = rendering.Template.Name, Schema = rendering.Schema, LifecyclePreset = rendering.Template.LifecyclePreset,
									Numbering = new RecordDefinitionNumbering { Prefix = rendering.Template.NumberPrefix }, PermittedSubjectTypes = rendering.Template.PermittedSubjectTypes,
									Classification = rendering.Template.Classification, RetentionYears = rendering.Template.RetentionYears, ClientSurface = rendering.Template.ClientSurface
								};
								var validation = await h.Definitions.ValidateAsync(RmsDefinitionHarness.Dept, draft);
								validation.Issues.Where(i => i.Severity == "error").Should().BeEmpty($"{template.Key} under {profile}/{locale}: {string.Join("; ", validation.Issues.Where(i => i.Severity == "error").Select(i => i.Path + " " + i.Code + " " + i.Message))}");
								rendering.ProvenanceStatement.Should().Contain("Preview");
								rendering.Schema.AllFields().Should().OnlyContain(f => !string.IsNullOrWhiteSpace(f.Label));
							}
				}

				var ontario = await h.Templates.RenderAsync(OntarioReport, "ca", "en-CA");
				ontario.Schema.Sections.Select(s => s.Key).Should().EndWith(new[] { "on_triggers", "on_notices", "approval" });
				ontario.Schema.FindSection("on_notices").Repeating.Should().BeTrue();
				ontario.Schema.FindField("on_notice").Options.Select(o => o.Key).Should().Contain(new[] { "inspector-immediate", "director-report-48h", "injury-notice-4d", "illness-notice-4d", "wsib-form-7-3d" });
				ontario.Schema.FindField("injury_details").Classification.Should().Be(RmsFieldClassification.Protected, "the variant keeps the industrial pack's floors");
				ontario.Schema.FindField("reported_by").Classification.Should().Be(RmsFieldClassification.Restricted);
				ontario.Sources.Select(s => s.Identifier).Should().Contain("WSIB Form 7");
				Func<Task> unitedStates = () => h.Templates.RenderAsync(OntarioReport, "us", null);
				await unitedStates.Should().ThrowAsync<ArgumentException>().WithMessage("*does not support profile*", "an Ontario pack does not render under the US profile");

				RecordTemplateCatalog.Packs.Single(p => p.Key == RecordTemplateCatalog.IndustrialCanadaPsmPackKey).Definitions.Select(d => d.Key.Substring(RecordTemplateCatalog.IndustrialCanadaPsmPackKey.Length + 1))
					.Should().Equal("management-of-change", "pre-startup-safety-review", "incident-investigation", "mechanical-integrity-inspection");

				var published = RecordTemplateCatalog.Find("pack.industrial.incident-near-miss");
				published.Schema.FindSection("on_triggers").Should().BeNull("the published report is unchanged");
				published.PackKey.Should().Be("pack.industrial");
				h.Templates.GetTemplate(OntarioReport).Should().NotBeNull();
			}
			finally { Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks = saved; }
		}

		[Test]
		public async Task Department_jurisdiction_comes_from_its_address_and_never_breaks_a_page()
		{
			var departments = new Mock<IDepartmentsService>(); var addresses = new Mock<IAddressService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(5, false)).ReturnsAsync(new Department { DepartmentId = 5, AddressId = 9 });
			addresses.Setup(a => a.GetAddressByIdAsync(9)).ReturnsAsync(new Address { Country = "Canada", State = "Ontario" });
			var service = new DepartmentJurisdictionService(departments.Object, addresses.Object);
			(await service.GetJurisdictionAsync(5)).Should().Be("CA-ON");
			departments.Setup(d => d.GetDepartmentByIdAsync(6, false)).ThrowsAsync(new InvalidOperationException("cache down"));
			(await service.GetJurisdictionAsync(6)).Should().BeNull("an unreadable address only means the catalog shows everything");
			(await service.GetJurisdictionAsync(0)).Should().BeNull();
		}

		private static void ContentPacksConfigScope(bool show, Action body)
		{
			var saved = Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks;
			try { Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks = show; body(); }
			finally { Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks = saved; }
		}
	}
}
