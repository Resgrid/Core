using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Services.Records
{
	public static partial class RecordTemplateCatalog
	{
		/// <summary>
		/// Add-on packs: content that ships with a paid add-on. They are never offered in the template catalog (<see cref="Packs"/>) and never
		/// cloned through the definition designer; the add-on's own service installs them after its gate (RecordDefinitionsService
		/// .CreateFromAddOnTemplateAsync). <see cref="FindAny"/> resolves them so an installed definition keeps its pack floors.
		/// </summary>
		public static IReadOnlyList<RecordTemplatePack> AddOnPacks { get; } = new List<RecordTemplatePack> { WorkforceShiftLogPack() };

		/// <summary>An add-on template by key (null for a catalog template).</summary>
		public static RecordTemplateDefinition FindAddOn(string key) => AddOnPacks.SelectMany(p => p.Definitions).FirstOrDefault(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));

		/// <summary>A read-only, server-computed field (RmsFieldType.ActivityDigest) of one digest kind.</summary>
		private static RecordFieldSchema Digest(string key, string label, string kind, string help = null) => new RecordFieldSchema
		{
			Key = key, Label = label, Help = help, Type = RmsFieldType.ActivityDigest, ReferenceType = kind, Classification = RmsFieldClassification.Standard,
			Searchable = false, Filterable = false, Sortable = false, Groupable = false, Aggregatable = false, WorkflowExposed = false, Exportable = true
		};

		/// <summary>
		/// Workforce Pro SM12 Shift log and handover (shifts plan §11.6, D31): one log per crew per shift window, opened by the add-on's sweep.
		/// Header (window, group, shift, crew), the activity digest (calls, unit status, checks, tasks, training, inventory, work orders:
		/// references and counts only, computed live and frozen at finalize), timestamped entries by the crew, and the handover (summary, open
		/// tasks carried over, the outgoing L1 sign-off and the incoming acknowledgement). Entry text and the handover summary are free text
		/// about people: Protected (ProtectionRequired), with a pack floor so a department clone can never loosen them. The free Records
		/// templates (shift summary, EOC duty log, industrial shift handover) are unchanged.
		/// </summary>
		private static RecordTemplatePack WorkforceShiftLogPack()
		{
			var pack = new RecordTemplatePack
			{
				Key = ShiftLogRules.TemplateKey, Name = "Workforce Pro shift log", Category = "Workforce", ArtifactStatus = RmsArtifactStatus.DepartmentLocal,
				Description = "The Workforce Pro shift log: one log per crew per shift with the activity digest, crew entries and the handover.",
				SupportedProfiles = new List<string> { "generic" }, ReleaseNotes = "Workforce Pro SM12.",
				ReviewedOn = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc)
			};

			var entryText = F("text", "Entry", RmsFieldType.LongText, true, false, false, RmsFieldClassification.Protected);
			entryText.MaxLength = ShiftLogRules.EntryTextMaxLength;
			var summary = F("summary", "Handover summary", RmsFieldType.LongText, false, false, false, RmsFieldClassification.Protected);
			summary.MaxLength = ShiftLogRules.SummaryMaxLength;

			var log = Template(ShiftLogRules.TemplateKey, pack.Key, "Shift log", "Workforce", "One crew's shift: activity, entries and the handover to the next crew.",
				RmsLifecyclePreset.QuickEntry, "SLG", "group",
				Section("header", "Shift",
					F("window_start", "Starts", RmsFieldType.DateTime), F("window_end", "Ends", RmsFieldType.DateTime), F("group", "Group", RmsFieldType.Group, false, true),
					F("shift", "Shift", RmsFieldType.ShortText, false, true), Digest("crew", "Crew", ShiftLogDigestKinds.Crew, "The roster used when the log opened.")),
				Section("activity", "Activity",
					Digest("digest", "Activity digest", ShiftLogDigestKinds.Activity, "Computed from module data for the shift window; frozen when the log is finalized.")),
				Rows("entries", "Entries", null, ShiftLogRules.MaxEntries,
					F("time", "Time", RmsFieldType.DateTime, true), Select("category", "Category", true, false, "General", "Operations", "Equipment", "Personnel", "Safety", "Training", "Other"),
					entryText, F("author", "Author", RmsFieldType.Person)),
				Section("handover", "Handover",
					summary, Digest("open_tasks", "Open tasks carried over", ShiftLogDigestKinds.OpenTasks, "The crew's open tasks; they stay open."),
					Digest("outgoing_signoff", "Outgoing sign-off", ShiftLogDigestKinds.HandoverSignoff),
					Digest("incoming_ack", "Incoming acknowledgement", ShiftLogDigestKinds.HandoverAcknowledgement)));
			log.ClientSurface = RecordDefinitionClientSurface.WebOnly(false);
			Policy(log, "shift-log-narrative", RmsFieldClassification.Protected, "Entry text and the handover summary are free text about people.", "text", "summary");
			log.LockedClassificationFieldKeys = new List<string> { "text", "summary" };
			log.Overlays["generic"] = new RecordTemplateOverlay { ProfileKey = "generic", ArtifactStatus = RmsArtifactStatus.DepartmentLocal };
			pack.Definitions.Add(log);
			return pack;
		}
	}
}
