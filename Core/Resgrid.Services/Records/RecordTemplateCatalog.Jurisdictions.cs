using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model;

namespace Resgrid.Services.Records
{
	/// <summary>
	/// Industrial ERT G8 CA2: Canadian and Ontario record packs, held for review. Resgrid-authored and paraphrased; nothing is copied
	/// from an Act, a regulation or a standard. Each pack names its basis with the edition where known; "(to confirm)" marks a
	/// deadline, article or edition the gap plan §7 still asks to check against the primary text. Per decision ERT-D10 these stay out
	/// of <see cref="Packs"/> (and so out of the gallery, cloning and the product-scope mirror) until a Canadian fire-protection or OHS
	/// reviewer signs them off, unless the operator turns on <see cref="Resgrid.Config.ContentPacksConfig.ShowUnreviewedPacks"/>.
	/// Approval = move the pack into the published list, set its ReviewedOn and drop IsPreview where it no longer applies.
	/// English first (en-CA only); fr-CA labels on request (CA3). "Supports record keeping for", never "complies with".
	/// </summary>
	public static partial class RecordTemplateCatalog
	{
		public const string IndustrialOntarioPackKey = "pack.industrial-ca-on";
		public const string IndustrialCanadaPsmPackKey = "pack.industrial-ca-psm";

		private static List<RecordTemplatePack> BuildPendingReview() => new List<RecordTemplatePack>
		{
			IndustrialOntarioPack(),
			IndustrialCanadaPsmPack()
		};

		/// <summary>A source awaiting review: no reviewed date until a reviewer signs the pack off.</summary>
		private static RmsSourceProvenance PendingSource(string identifier, string title, string publisher, string version, string url)
			=> new RmsSourceProvenance { Identifier = identifier, Title = title, Publisher = publisher, Version = version, Url = url, ReviewedOn = null, Kind = "operational-aid" };

		/// <summary>A single-select field with explicit option keys (the labels here are too long to derive a key from).</summary>
		private static RecordFieldSchema Choice(string key, string label, bool required, bool workflow, params (string Key, string Label)[] options)
		{
			var field = F(key, label, RmsFieldType.SingleSelect, required, true, workflow);
			field.Options = options.Select(o => new RecordOptionSchema { Key = o.Key, Label = o.Label }).ToList();
			return field;
		}

		private static RecordSectionSchema WithHelp(RecordSectionSchema section, string help)
		{
			section.Help = help;
			return section;
		}

		// ---- Ontario incident notification (CA-ON) ----------------------------------------------------

		private static RecordTemplatePack IndustrialOntarioPack()
		{
			var pack = new RecordTemplatePack
			{
				Key = IndustrialOntarioPackKey, Name = "Industrial Incident Reporting — Ontario", Category = "Industrial", IsPreview = true,
				Description = "The industrial incident / near-miss report with Ontario's notice triggers and a log of the notices given to the Ministry of Labour, the joint health and safety committee or representative, the union and the WSIB. The deadlines are reminders written by Resgrid; confirm them against the current Act, its regulations and WSIB rules before relying on them.",
				SupportedProfiles = new List<string> { "ca" }, SupportedLocales = new List<string> { "en-CA" }, ReviewedOn = null,
				Jurisdiction = "CA-ON",
				Basis = "Ontario Occupational Health and Safety Act, ss. 51–53 (notice of a death or critical injury, of a disabling injury or occupational illness, and of prescribed occurrences; deadlines to confirm) and the WSIB employer's report of injury or illness (Form 7; deadline to confirm)",
				ReleaseNotes = "Written 2026-11-28 for review (G8 CA2, ERT-D10); not yet reviewed.",
				Sources =
				{
					PendingSource("OHSA ss. 51–53", "Occupational Health and Safety Act, R.S.O. 1990, c. O.1 — notices of death, injury, illness and occurrences", "Government of Ontario", "current consolidation (to confirm)", "https://www.ontario.ca/laws/statute/90o01"),
					PendingSource("WSIB Form 7", "WSIB Employer's Report of Injury/Disease (Form 7)", "Workplace Safety and Insurance Board (Ontario)", "to confirm", "https://www.wsib.ca/")
				}
			};

			// A fresh copy of the published industrial incident / near-miss report (same sections, rules and protected-data floors), plus
			// the Ontario sections before the approval. The published template itself is never touched.
			var report = IndustrialPack().Definitions.Single(d => d.Key == "pack.industrial.incident-near-miss");
			report.Key = pack.Key + ".incident-near-miss";
			report.PackKey = pack.Key;
			report.Name = "Incident / Near Miss (Ontario)";
			report.Description = "Incident, near miss or unsafe condition with classification, causes and actions, plus the Ontario notice triggers and the notices given.";

			var triggers = WithHelp(Section("on_triggers", "Ontario notice triggers",
				F("on_critical_or_fatal", "A person was killed or critically injured at the workplace (OHSA s. 51)", RmsFieldType.Boolean, false, false, true),
				F("on_scene_held", "The scene was left undisturbed until an inspector allowed otherwise, apart from the exceptions the Act allows (s. 51(2))", RmsFieldType.Boolean),
				F("on_disabling_or_medical", "A person was disabled from their usual work or needed medical attention, with no death or critical injury (s. 52(1))", RmsFieldType.Boolean, false, false, true),
				F("on_occupational_illness", "A worker reported an occupational illness, or a WSIB claim for one (s. 52(2))", RmsFieldType.Boolean, false, false, true),
				F("on_prescribed_occurrence", "An accident, explosion, fire or other occurrence that needs notice even without an injury (s. 53 and the regulations; to confirm for this workplace)", RmsFieldType.Boolean, false, false, true),
				F("on_wsib_reportable", "Health care beyond first aid, time lost after the day of the injury, or lost wages (WSIB employer's report)", RmsFieldType.Boolean, false, false, true)),
				"Answer each question; a Yes needs the notices listed under Ontario notices. 'Critical injury' has the meaning in the regulations (O. Reg. 834; to confirm). These prompts support record keeping; they are not legal advice.");
			triggers.Fields.Single(f => f.Key == "on_scene_held").Rules.Add(ShowWhen("on_critical_or_fatal", "true"));

			var notices = WithHelp(Rows("on_notices", "Ontario notices given (deadlines to confirm)", null, 20,
				Choice("on_notice", "Notice", true, true,
					("inspector-immediate", "Inspector (Ministry of Labour) told at once by phone: death or critical injury"),
					("jhsc-union-immediate", "JHSC or representative and union told at once: death or critical injury"),
					("director-report-48h", "Written report to a Ministry director within 48 hours: death or critical injury"),
					("injury-notice-4d", "Written notice within 4 days: disabling injury or medical attention (s. 52(1))"),
					("illness-notice-4d", "Written notice within 4 days of being told: occupational illness (s. 52(2))"),
					("occurrence-notice-2d", "Written notice within 2 days: prescribed occurrence (s. 53)"),
					("wsib-form-7-3d", "WSIB Form 7 employer's report within 3 days of learning of it"),
					("other", "Other notice")),
				F("on_due_by", "Due by", RmsFieldType.DateTime),
				F("on_given_at", "Given at", RmsFieldType.DateTime, true),
				F("on_given_by", "Given by", RmsFieldType.Person),
				Select("on_method", "How", false, false, "Phone", "Email", "Online", "In person", "Letter"),
				F("on_given_to", "Office or role told", RmsFieldType.ShortText),
				Ext("on_reference", "Reference number", "regulator")),
				"One row per notice given. Reminders written by Resgrid, to confirm: for a death or critical injury, an inspector and the committee or representative and the union are told at once and a written report reaches a director within 48 hours; for a disabling injury or medical attention, written notice to the committee or representative and the union within 4 days (and to a director where an inspector asks); for an occupational illness, written notice to a director, the committee or representative and the union within 4 days of being told; s. 53 covers project sites, mines and mining plants (an industrial establishment checks the notices its regulations require); the WSIB employer's report within 3 days of learning of the injury or illness. Set 'Due by' from the deadline your reviewer confirms.");

			var approval = report.Schema.Sections.FindIndex(s => s.Key == "approval");
			report.Schema.Sections.InsertRange(approval < 0 ? report.Schema.Sections.Count : approval, new[] { triggers, notices });
			pack.Definitions.Add(report);
			return pack;
		}

		// ---- Canadian process safety management (CA, CSA Z767) --------------------------------------

		private static RecordTemplatePack IndustrialCanadaPsmPack()
		{
			var pack = new RecordTemplatePack
			{
				Key = IndustrialCanadaPsmPackKey, Name = "Process Safety Management Pack (Canada)", Category = "Industrial", IsPreview = true,
				Description = "Canadian variant of the industrial process safety records, citing CSA Z767 instead of the US OSHA rule: management of change, pre-startup safety review, process safety incident investigation and mechanical integrity inspection. The shift handover and incident / near-miss reports of the Industrial Operations pack apply as they are.",
				SupportedProfiles = new List<string> { "ca" }, SupportedLocales = new List<string> { "en-CA" }, ReviewedOn = null,
				Jurisdiction = "CA",
				Basis = "CSA Z767, Process safety management (edition to confirm): the management of change, pre-startup safety review, incident investigation and mechanical integrity elements; whether a province or the site's own program adopts it varies (to confirm)",
				ReleaseNotes = "Written 2026-11-28 for review (G8 CA2, ERT-D10); not yet reviewed.",
				Sources = { PendingSource("CSA Z767", "Process safety management", "CSA Group", "edition to confirm", "https://www.csagroup.org/") }
			};

			var moc = Template(pack.Key + ".management-of-change", pack.Key, "Management of Change (MOC)", "Process safety", "A change to process chemistry, technology, equipment, procedures, facilities or organization: its basis, hazard review, updates, approvals and close-out.", RmsLifecyclePreset.ApprovalAcknowledgement, "MOC", "unit,group,contact",
				Section("change", "Proposed change",
					F("change_title", "Change", RmsFieldType.ShortText, true, true, true), F("unit_area", "Unit / area", RmsFieldType.ShortText, true, true, true),
					Select("change_type", "Type of change", true, true, "Process chemistry", "Technology", "Equipment", "Procedure", "Facility", "Organization or staffing"),
					F("temporary", "Temporary change", RmsFieldType.Boolean, false, false, true), F("temporary_until", "Temporary until", RmsFieldType.Date),
					F("requested_by", "Requested by", RmsFieldType.Person, true), F("requested_on", "Requested on", RmsFieldType.Date, true)),
				Section("basis", "Technical basis and hazard review",
					F("technical_basis", "Technical basis for the change", RmsFieldType.LongText, true),
					Select("review_method", "Hazard review method", false, true, "HAZOP", "What-if", "Checklist", "LOPA", "Other"),
					F("hazard_review", "Hazards and how the change affects them", RmsFieldType.LongText, true),
					Select("safety_impact", "Safety and health impact", true, true, "None", "Low", "Medium", "High")),
				Rows("updates", "Documents and training to update", null, 100,
					F("item", "Item", RmsFieldType.ShortText, true, true), Select("kind", "Kind", true, true, "Operating procedure", "Drawing or P and ID", "Operating limits", "Training", "Maintenance plan", "Emergency plan", "Other"),
					F("owner", "Owner", RmsFieldType.Person), F("done", "Done", RmsFieldType.Boolean, false, false, true)),
				Rows("approvals", "Approvals", 1, 20,
					F("approver", "Approver", RmsFieldType.Person, true), F("approver_role", "Role", RmsFieldType.ShortText),
					Select("decision", "Decision", true, true, "Approved", "Approved with conditions", "Rejected"), F("decided_on", "Decided on", RmsFieldType.Date)),
				Section("closeout", "Close-out",
					F("pssr_required", "Pre-startup safety review required", RmsFieldType.Boolean, false, false, true), Ext("pssr_reference", "Pre-startup safety review", "record"),
					F("workers_informed", "Affected workers and contractors informed and trained before start-up", RmsFieldType.Boolean, false, false, true),
					F("closed_on", "Closed on", RmsFieldType.Date), F("closeout_signature", "Close-out signature", RmsFieldType.Signature, true)));
			moc.Schema.FindField("temporary_until").Rules.Add(ShowWhen("temporary", "true"));
			moc.Schema.FindField("temporary_until").Rules.Add(RequireWhen("temporary", "true"));
			moc.Schema.FindField("pssr_reference").Rules.Add(ShowWhen("pssr_required", "true"));
			pack.Definitions.Add(WithOverlays(moc));

			var pssr = Template(pack.Key + ".pre-startup-safety-review", pack.Key, "Pre-Startup Safety Review (PSSR)", "Process safety", "Confirms a new or modified facility is ready before hazardous materials are introduced: construction, procedures, hazard review, training and open items.", RmsLifecyclePreset.ApprovalAcknowledgement, "PSSR", "unit,group",
				Section("scope", "Scope",
					F("unit_area", "Unit / area", RmsFieldType.ShortText, true, true, true), Ext("moc_reference", "Management of change", "record"),
					Select("startup_type", "Start-up", true, true, "New facility", "Modified facility", "Restart after turnaround", "Restart after an incident"),
					F("planned_startup", "Planned start-up", RmsFieldType.DateTime, true)),
				Section("checks", "Readiness checks",
					Select("design_conforms", "Construction and equipment match the design specifications", true, true, "Pass", "Fail", "Not applicable"),
					Select("procedures_ready", "Safety, operating, maintenance and emergency procedures are in place and adequate", true, true, "Pass", "Fail", "Not applicable"),
					Select("hazard_review_done", "A hazard review was done (new facility) or the management of change was followed (modified facility)", true, true, "Pass", "Fail", "Not applicable"),
					Select("recommendations_resolved", "Hazard review recommendations are resolved or scheduled before start-up", true, true, "Pass", "Fail", "Not applicable"),
					Select("training_done", "Each affected worker is trained", true, true, "Pass", "Fail", "Not applicable"),
					Select("integrity_ready", "Inspections, tests and baseline records for the equipment are in place", true, true, "Pass", "Fail", "Not applicable"),
					Select("emergency_ready", "The emergency response plan and equipment reflect the change", true, true, "Pass", "Fail", "Not applicable")),
				Rows("open_items", "Open items", null, 100,
					F("item", "Item", RmsFieldType.ShortText, true, true), F("before_startup", "Must close before start-up", RmsFieldType.Boolean, false, false, true),
					F("owner", "Owner", RmsFieldType.Person), F("due", "Due", RmsFieldType.Date), F("closed", "Closed", RmsFieldType.Boolean, false, false, true)),
				Section("authorization", "Start-up authorization",
					F("authorized", "Start-up authorized", RmsFieldType.Boolean, false, false, true), F("authorized_by", "Authorized by", RmsFieldType.Person),
					F("authorized_at", "Authorized at", RmsFieldType.DateTime), F("authorization_signature", "Signature", RmsFieldType.Signature, true)));
			pack.Definitions.Add(WithOverlays(pssr));

			var investigation = Template(pack.Key + ".incident-investigation", pack.Key, "Process Safety Incident Investigation", "Process safety", "Investigation of a process safety incident or near miss: the team, the sequence of events, causes, recommendations and their resolution, and sharing the findings.", RmsLifecyclePreset.ApprovalAcknowledgement, "PSI", "unit,group,contact",
				Section("event", "Event",
					F("occurred_at", "Occurred at", RmsFieldType.DateTime, true), F("unit_area", "Unit / area", RmsFieldType.ShortText, true, true, true),
					Select("event_class", "Event", true, true, "Loss of containment", "Fire or explosion", "Toxic release", "Process upset", "Near miss", "Other"),
					Select("severity", "Actual or potential severity", true, true, "Low", "Medium", "High", "Catastrophic"),
					Ext("incident_report", "Incident / near-miss report", "record"), F("investigation_started", "Investigation started", RmsFieldType.DateTime, true)),
				Rows("team", "Investigation team", 1, 20,
					F("member", "Member", RmsFieldType.Person, true), Select("team_role", "Role", true, false, "Lead", "Process knowledge", "Operations", "Maintenance", "Worker representative", "Contractor", "Other")),
				Section("findings", "Findings",
					F("description", "What happened", RmsFieldType.LongText, true), F("sequence", "Sequence of events", RmsFieldType.LongText),
					F("causal_factors", "Factors that contributed", RmsFieldType.LongText, true), F("root_causes", "Underlying causes", RmsFieldType.LongText)),
				Rows("recommendations", "Recommendations", null, 50,
					F("recommendation", "Recommendation", RmsFieldType.ShortText, true), F("owner", "Owner", RmsFieldType.Person), F("due", "Due", RmsFieldType.Date),
					Select("status", "Status", true, true, "Open", "In progress", "Closed", "Declined with reason"), F("work_order", "Work order", RmsFieldType.ChecklistWorkOrderReference)),
				Section("review", "Review and sharing",
					F("shared_with_staff", "Findings reviewed with the affected workers and contractors", RmsFieldType.Boolean, false, false, true), F("lessons", "Lessons learned", RmsFieldType.LongText),
					F("investigated_by", "Investigation lead", RmsFieldType.Person), F("approver_signature", "Approver signature", RmsFieldType.Signature, true)));
			foreach (var field in investigation.Schema.FindSection("recommendations").Fields.Where(f => f.Key == "work_order")) field.ReferenceType = "workorder";
			pack.Definitions.Add(WithOverlays(investigation));

			var integrity = Template(pack.Key + ".mechanical-integrity-inspection", pack.Key, "Mechanical Integrity Inspection", "Process safety", "An inspection or test of process equipment (vessels, piping, relief devices, safety systems): method, readings, result, follow-up and the next due date.", RmsLifecyclePreset.ReviewRequired, "MII", "unit,group,inventory",
				Section("equipment", "Equipment",
					F("equipment_tag", "Equipment tag", RmsFieldType.ShortText, true, true, true), F("unit_area", "Unit / area", RmsFieldType.ShortText, false, true, true),
					Select("equipment_class", "Equipment class", true, true, "Pressure vessel", "Piping", "Relief device", "Storage tank", "Pump or compressor", "Safety instrumented system", "Emergency shutdown", "Other")),
				Section("inspection", "Inspection or test",
					F("inspected_on", "Inspected on", RmsFieldType.Date, true),
					Select("method", "Method", true, true, "Visual", "Thickness measurement", "Pressure test", "Function test", "Calibration", "Other"),
					F("practice_followed", "Code or practice followed", RmsFieldType.ShortText), F("inspector", "Inspector", RmsFieldType.Person, true), F("inspector_qualification", "Inspector qualification", RmsFieldType.ShortText)),
				Rows("readings", "Readings", null, 100,
					F("point", "Point or item", RmsFieldType.ShortText, true), F("reading", "Reading", RmsFieldType.ShortText, true), F("limit", "Acceptance limit", RmsFieldType.ShortText), F("within_limits", "Within limits", RmsFieldType.Boolean, false, false, true)),
				Section("outcome", "Result",
					Select("result", "Result", true, true, "Acceptable", "Acceptable with follow-up", "Deficient", "Out of service"),
					F("deficiency", "Deficiency and the measures taken until it is fixed", RmsFieldType.LongText), F("work_order", "Repair work order", RmsFieldType.ChecklistWorkOrderReference),
					F("next_due", "Next inspection due", RmsFieldType.Date, false, false, true), F("reviewer", "Reviewed by", RmsFieldType.Person), F("inspector_signature", "Inspector signature", RmsFieldType.Signature, true)));
			integrity.Schema.FindField("deficiency").Rules.Add(ShowWhenIn("result", "acceptable-with-follow-up", "deficient", "out-of-service"));
			integrity.Schema.FindField("work_order").ReferenceType = "workorder";
			pack.Definitions.Add(WithOverlays(integrity));
			return pack;
		}
	}
}
