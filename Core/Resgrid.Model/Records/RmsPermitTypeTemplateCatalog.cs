using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model
{
	/// <summary>A starter Records Prevention permit type as shipped in code (Industrial ERT G3 FW0 / FW4 content packs).</summary>
	public sealed class RmsPermitTypeTemplate
	{
		public string Id { get; set; }
		public string Name { get; set; }
		public string Code { get; set; }
		public string Description { get; set; }
		public int DefaultValidityDays { get; set; }
		public bool RequiresPlanReview { get; set; }
		/// <summary>Default conditions pre-filled on a new permit, one per line (<see cref="RmsPermitType.ConditionsTemplate"/>).</summary>
		public string ConditionsTemplate { get; set; }
		/// <summary>G8 CA1: where the template applies, or null for a generic template (<see cref="TemplateJurisdictions"/>).</summary>
		public string Jurisdiction { get; set; }
		/// <summary>What the content is paraphrased from, with the edition where known ("Supports record keeping for", never "complies with").</summary>
		public string Basis { get; set; }
		/// <summary>Checklist templates that go with a permit of this type (ids in <see cref="Checklists.ChecklistTemplateCatalog"/>).</summary>
		public IReadOnlyList<string> CompanionChecklistTemplateIds { get; set; } = Array.Empty<string>();

		/// <summary>
		/// An unsaved department permit type from the template, for <c>IRecordsPermitsService.SaveTypeAsync</c> (the department then owns and
		/// edits it). No fee, and no fire watch type: the department picks its own watch type where it runs fire watches.
		/// </summary>
		public RmsPermitType ToPermitType() => new RmsPermitType
		{
			Name = Name, Code = Code, Description = Description, DefaultValidityDays = DefaultValidityDays, RequiresPlanReview = RequiresPlanReview,
			ConditionsTemplate = ConditionsTemplate, IsActive = true
		};
	}

	/// <summary>
	/// Starter permit types for Records Prevention. Resgrid-authored and paraphrased; nothing is copied from a standard. Like the checklist
	/// jurisdiction packs (G8 CA2, decision ERT-D10), a template is written into <see cref="PendingReview"/> and stays out of
	/// <see cref="All"/> until a fire-protection reviewer signs it off, unless the operator turns on
	/// <see cref="Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks"/>. Approval = move the entry into the published list.
	/// </summary>
	public static class RmsPermitTypeTemplateCatalog
	{
		public const string HotWork = "hot-work";

		/// <summary>The published templates (and, while unreviewed packs are shown, the ones awaiting review).</summary>
		public static IReadOnlyList<RmsPermitTypeTemplate> All => Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks ? WithUnreviewed : Published;

		private static readonly IReadOnlyList<RmsPermitTypeTemplate> Published = new List<RmsPermitTypeTemplate>();

		/// <summary>Written, not yet signed off by a reviewer.</summary>
		public static IReadOnlyList<RmsPermitTypeTemplate> PendingReview { get; } = new List<RmsPermitTypeTemplate>
		{
			new RmsPermitTypeTemplate
			{
				Id = HotWork, Name = "Hot work", Code = "HW", DefaultValidityDays = 1, RequiresPlanReview = false,
				Description = "Welding, cutting, brazing, soldering, grinding, torch-applied roofing and other work that makes sparks, flame or heat, outside a designated hot-work area. One permit per job and shift; the permit-authorizing individual inspects the area before signing.",
				ConditionsTemplate = string.Join("\n", new[]
				{
					"The work cannot be avoided or moved to a designated hot-work area, and the permit-authorizing individual inspected the area before signing.",
					"Combustibles within 11 m (35 ft) of the work, or the radius written on this permit, are moved away or covered with approved fire-resistant covers or shields.",
					"Floors within that radius are swept clean of combustible debris; combustible floors are wetted, covered or otherwise protected.",
					"Openings, cracks and gaps in walls, floors and ducts within that radius are covered or sealed so sparks cannot pass through.",
					"Flammable liquids, gases, vapours and dusts are removed from the area, or the atmosphere is tested and shown safe.",
					"Sprinklers and fire detection stay in service; any impairment is authorized separately with its own precautions.",
					"A charged extinguisher of the right type, or a charged hose line, is at the work.",
					"A fire watch is posted during the work and for at least 60 minutes after it ends, with any further monitoring period written on this permit.",
					"The fire watch can raise the alarm, has no other duties and is not the person doing the hot work.",
					"The permit-authorizing individual signs this permit before work starts; the fire watch signs it off when the watch ends."
				}),
				Basis = "NFPA 51B (2019 or later): the hot-work permit, area precautions within the stated radius, the fire watch during and after the work and the permit-authorizing individual's sign-off (radius and monitoring period to confirm against the adopted edition); Ontario Fire Code Division B Part 5 hot-work precautions where it applies (article to confirm)",
				CompanionChecklistTemplateIds = new[] { "post-hot-work-fire-watch" }
			}
		};

		private static readonly IReadOnlyList<RmsPermitTypeTemplate> WithUnreviewed = Published.Concat(PendingReview).ToList();

		/// <summary>True when the template is written but not yet signed off by a reviewer.</summary>
		public static bool IsUnreviewed(RmsPermitTypeTemplate template) => template != null && PendingReview.Any(t => t.Id == template.Id);

		public static RmsPermitTypeTemplate GetById(string id) => All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

		/// <summary>G8 CA1: the templates offered to a department in <paramref name="jurisdiction"/> (generic ones always).</summary>
		public static IReadOnlyList<RmsPermitTypeTemplate> ForJurisdiction(IEnumerable<RmsPermitTypeTemplate> templates, string jurisdiction)
			=> TemplateJurisdictions.Filter(templates, t => t.Jurisdiction, jurisdiction);
	}
}
