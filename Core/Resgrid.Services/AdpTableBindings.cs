using System.Collections.Generic;
using System.Linq;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Code-reviewed table bindings for catalog v1 (P0 families), shared by the migration engine and
	/// the sizing scan. FieldIds MUST match ProtectedFieldCatalog exactly — they are AAD components
	/// and stable forever. Child tables derive department ownership through their verified parent
	/// (plan section 6). Add bindings only together with their catalog entries and, where a typed
	/// column is involved, the companion-column migration.
	/// </summary>
	public static class AdpTableBindings
	{
		public static readonly IReadOnlyList<AdpTableBinding> V1 = Build();

		/// <summary>
		/// The bindings restricted to the columns whose catalog fields were added in
		/// (fromCatalogVersion, toCatalogVersion] — the exact work list for a catalog-upgrade sweep.
		/// Tables left with no in-range column are dropped entirely, so an upgrade never re-reads a
		/// table it has nothing to do in. A range covering everything returns the full bindings.
		/// </summary>
		public static IReadOnlyList<AdpTableBinding> ForVersionRange(IProtectedFieldCatalog catalog,
			int fromCatalogVersion, int toCatalogVersion)
		{
			if (catalog == null || toCatalogVersion <= fromCatalogVersion)
				return new List<AdpTableBinding>();

			var inRange = new HashSet<string>(
				catalog.GetAddedBetween(fromCatalogVersion, toCatalogVersion).Select(e => e.FieldId),
				System.StringComparer.OrdinalIgnoreCase);

			var scoped = new List<AdpTableBinding>();
			foreach (var binding in V1)
			{
				var columns = binding.Columns.Where(c => inRange.Contains(c.FieldId)).ToList();
				if (columns.Count == 0)
					continue;

				// Columns is constructor-only, so rebuild the binding with the in-range subset and
				// carry the init-only marker column across.
				scoped.Add(new AdpTableBinding(binding.TableName, binding.PkColumn, binding.PkIsNumeric,
					binding.DepartmentColumn, binding.ParentFkColumn, binding.ParentTable, binding.ParentPkColumn,
					columns) with { ProtectedMarkerColumn = binding.ProtectedMarkerColumn, CarrierColumns = binding.CarrierColumns, RowFilterColumn = binding.RowFilterColumn, Discriminator = binding.Discriminator });
			}

			return scoped;
		}

		private static IReadOnlyList<AdpTableBinding> Build()
		{
			AdpColumnSpec Text(string table, string column) =>
				new AdpColumnSpec(column, $"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", ProtectedFieldStorageKind.Text);
			AdpColumnSpec Binary(string table, string column) =>
				new AdpColumnSpec(column, $"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", ProtectedFieldStorageKind.Binary);
			AdpColumnSpec Packed(string table, string column) =>
				new AdpColumnSpec(column, $"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", ProtectedFieldStorageKind.PackedJson);
			// No companion (typed column + envelope) bindings remain: every coordinate and outcome they protected is
			// operational data (2026-10-17). AdpColumnSpec still supports them for a future private typed value.

			var bindings = new List<AdpTableBinding>
			{
				AdpTableBinding.Direct("AuditLogs", "AuditLogId", true, "DepartmentId", new[] { Text("AuditLogs", "Data") })
					with { Discriminator = new AdpRowDiscriminator("LogType", Resgrid.Model.Checklists.ReadinessHistoryFields.AuditTypes) },
				AdpTableBinding.Direct("DomainEventOutbox", "DomainEventOutboxId", true, "DepartmentId", new[] { Text("DomainEventOutbox", "PayloadJson"), Text("DomainEventOutbox", "LastError") })
					with { Discriminator = new AdpRowDiscriminator("ProducerSubsystem", Texts: Resgrid.Model.Checklists.ChecklistWorkflowPayload.ReadinessProducers) },
				AdpTableBinding.Direct("WorkflowRuns", "WorkflowRunId", false, "DepartmentId", new[] { Text("WorkflowRuns", "InputPayload"), Text("WorkflowRuns", "ErrorMessage") })
					with { Discriminator = new AdpRowDiscriminator("TriggerEventType", Resgrid.Model.Checklists.ChecklistWorkflowPayload.Triggers) },
				AdpTableBinding.ViaParent("WorkflowRunLogs", "WorkflowRunLogId", false, "WorkflowRunId", "WorkflowRuns", "WorkflowRunId", new[] { Text("WorkflowRunLogs", "RenderedOutput"), Text("WorkflowRunLogs", "ActionResult"), Text("WorkflowRunLogs", "ErrorMessage") })
					with { Discriminator = new AdpRowDiscriminator("TriggerEventType", Resgrid.Model.Checklists.ChecklistWorkflowPayload.Triggers, OnParent: true) },
				// Name, type, address, location, What3Words and identifiers are operational and stay plaintext (2026-10-17).
				AdpTableBinding.Direct("Calls", "CallId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("Calls", "NatureOfCall"), Text("Calls", "Notes"), Text("Calls", "CompletedNotes"),
					Text("Calls", "ContactName"), Text("Calls", "ContactNumber"), Text("Calls", "CallFormData"),
					Text("Calls", "DeletedReason"), Text("Calls", "SubjectIdentifiers")
				}),

				AdpTableBinding.ViaParent("CallNotes", "CallNoteId", pkIsNumeric: true, "CallId", "Calls", "CallId", new[]
				{
					Text("CallNotes", "Note"), Text("CallNotes", "FlaggedReason")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.ViaParent("CallAttachments", "CallAttachmentId", pkIsNumeric: true, "CallId", "Calls", "CallId", new[]
				{
					Text("CallAttachments", "Name"), Text("CallAttachments", "FileName"),
					Text("CallAttachments", "FlaggedReason"), Binary("CallAttachments", "Data")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("CallLogs", "CallLogId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("CallLogs", "Narrative")
				}),

				AdpTableBinding.ViaParent("CallReferences", "CallReferenceId", pkIsNumeric: false, "SourceCallId", "Calls", "CallId", new[]
				{
					Text("CallReferences", "Note")
				}),

				// Workforce & Business Operations plan, Phase D (ADP catalog 26): unit certification records and credit entries.
				AdpTableBinding.Direct("UnitCertifications", "UnitCertificationId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("UnitCertifications", "Notes"), Text("UnitCertifications", "FileName"), Binary("UnitCertifications", "Data"),
					Text("UnitCertifications", "StatusReason")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				AdpTableBinding.Direct("PersonnelCertificationCredits", "PersonnelCertificationCreditId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("PersonnelCertificationCredits", "Description"), Text("PersonnelCertificationCredits", "FileName"), Binary("PersonnelCertificationCredits", "Data")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// Workforce & Business Operations plan, Phase C (ADP catalog 27): the deployment wrapper's internal notes only.
				// Customer-facing rows (invoices, bids, contracts, DTRs, receipts, compliance documents) are not bound.
				AdpTableBinding.Direct("Deployments", "DeploymentId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("Deployments", "Notes")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): WorkforceEmployerProfiles.
				AdpTableBinding.Direct("WorkforceEmployerProfiles", "WorkforceEmployerProfileId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("WorkforceEmployerProfiles", "Fein"), Text("WorkforceEmployerProfiles", "Sein"), Text("WorkforceEmployerProfiles", "SosNumber"), Text("WorkforceEmployerProfiles", "FilingContactName"), Text("WorkforceEmployerProfiles", "FilingContactEmail"), Text("WorkforceEmployerProfiles", "FilingContactPhone")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): WorkforceAffiliatedEntities.
				AdpTableBinding.Direct("WorkforceAffiliatedEntities", "WorkforceAffiliatedEntityId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("WorkforceAffiliatedEntities", "Fein"), Text("WorkforceAffiliatedEntities", "Sein"), Text("WorkforceAffiliatedEntities", "SosNumber"), Text("WorkforceAffiliatedEntities", "HeadquartersAddress")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// WorkforceEstablishments and WorkforceWorkers are not bound: a business address and a worker's payroll key and
				// display label are operational (2026-10-17). Affiliated entities and every FEIN/SEIN/SOS number stay protected.
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): WorkforceLaborContractors.
				AdpTableBinding.Direct("WorkforceLaborContractors", "WorkforceLaborContractorId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("WorkforceLaborContractors", "Fein"), Text("WorkforceLaborContractors", "ContactDetails")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): EmployeeCompensationProfiles.
				AdpTableBinding.Direct("EmployeeCompensationProfiles", "EmployeeCompensationProfileId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("EmployeeCompensationProfiles", "BaseAmount"), Text("EmployeeCompensationProfiles", "RegularHourlyEquivalent"), Text("EmployeeCompensationProfiles", "RateMultipliersJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): EmployeePayComponents.
				AdpTableBinding.Direct("EmployeePayComponents", "EmployeePayComponentId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("EmployeePayComponents", "Amount")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): EmployeeCostComponents.
				AdpTableBinding.Direct("EmployeeCostComponents", "EmployeeCostComponentId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("EmployeeCostComponents", "RateAmount"), Text("EmployeeCostComponents", "Cap")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): WorkforceWorkEntries.
				AdpTableBinding.Direct("WorkforceWorkEntries", "WorkforceWorkEntryId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("WorkforceWorkEntries", "ApprovedPayrollCost")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): WorkforceAnnualPayFacts.
				AdpTableBinding.Direct("WorkforceAnnualPayFacts", "WorkforceAnnualPayFactId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("WorkforceAnnualPayFacts", "W2Box5"), Text("WorkforceAnnualPayFacts", "W2Box1"), Text("WorkforceAnnualPayFacts", "EarningsUsed"), Text("WorkforceAnnualPayFacts", "ClientAllocatedEarnings")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): FieldCostLines.
				AdpTableBinding.Direct("FieldCostLines", "FieldCostLineId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("FieldCostLines", "ProtectedDetailJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): PayDataReportingDemographics.
				AdpTableBinding.Direct("PayDataReportingDemographics", "PayDataReportingDemographicId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("PayDataReportingDemographics", "HispanicLatino"), Text("PayDataReportingDemographics", "RaceEthnicityCodes"), Text("PayDataReportingDemographics", "SexCode")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): PayDataReportRuns.
				AdpTableBinding.Direct("PayDataReportRuns", "PayDataReportRunId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("PayDataReportRuns", "EmployerSnapshotJson"), Text("PayDataReportRuns", "RunRemarks")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): PayDataReportEmployeeSnapshots.
				AdpTableBinding.Direct("PayDataReportEmployeeSnapshots", "PayDataReportEmployeeSnapshotId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("PayDataReportEmployeeSnapshots", "DemographicCode"), Text("PayDataReportEmployeeSnapshots", "AnnualEarnings"), Text("PayDataReportEmployeeSnapshots", "HourlyRate")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): PayDataReportRows.
				AdpTableBinding.Direct("PayDataReportRows", "PayDataReportRowId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("PayDataReportRows", "DemographicCode"), Text("PayDataReportRows", "MeanHourlyRate"), Text("PayDataReportRows", "MedianHourlyRate"), Text("PayDataReportRows", "RowRemarks")
				}) with { ProtectedMarkerColumn = "IsProtected" },
				// Workforce & Business Operations plan, Phase E (ADP catalog 28): PayDataExportArtifacts.
				AdpTableBinding.Direct("PayDataExportArtifacts", "PayDataExportArtifactId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Binary("PayDataExportArtifacts", "Data")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("AiGenerations", "Id", pkIsNumeric: false, "DepartmentId", new[] { Text("AiGenerations", "Content") }) with { ProtectedMarkerColumn = "IsProtected" },
				AdpTableBinding.Direct("AdminAssistDiagnosticRuns", "Id", pkIsNumeric: false, "DepartmentId", new[] { Text("AdminAssistDiagnosticRuns", "Content") }) with { ProtectedMarkerColumn = "IsProtected" },
				AdpTableBinding.Direct("AdminAssistPlans", "Id", pkIsNumeric: false, "DepartmentId", new[] { Text("AdminAssistPlans", "Content") }) with { ProtectedMarkerColumn = "IsProtected" },
				AdpTableBinding.Direct("AdminAssistFindings", "AdminAssistFindingId", pkIsNumeric: false, "DepartmentId", new[] { Text("AdminAssistFindings", "Content") }) with { ProtectedMarkerColumn = "IsProtected" },
				AdpTableBinding.Direct("AdminAssistDispatchTraces", "AdminAssistDispatchTraceId", pkIsNumeric: false, "DepartmentId", new[] { Text("AdminAssistDispatchTraces", "Content") }) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("Contacts", "ContactId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("Contacts", "FirstName"), Text("Contacts", "MiddleName"), Text("Contacts", "LastName"),
					Text("Contacts", "OtherName"), Text("Contacts", "Email"),
					Text("Contacts", "CountryIssuedIdNumber"), Text("Contacts", "CountryIdName"),
					Text("Contacts", "StateIdNumber"), Text("Contacts", "StateIdName"), Text("Contacts", "StateIdCountryName"),
					Text("Contacts", "HomePhoneNumber"), Text("Contacts", "CellPhoneNumber"), Text("Contacts", "FaxPhoneNumber"),
					Text("Contacts", "OfficePhoneNumber"), Text("Contacts", "Description"), Text("Contacts", "OtherInfo"),
					Binary("Contacts", "Image"), Text("Contacts", "LocationGpsCoordinates"),
					Text("Contacts", "EntranceGpsCoordinates"), Text("Contacts", "ExitGpsCoordinates"),
					Text("Contacts", "LocationGeofence")
				}),

				AdpTableBinding.ViaParent("ContactNotes", "ContactNoteId", pkIsNumeric: false, "ContactId", "Contacts", "ContactId", new[]
				{
					Text("ContactNotes", "Note")
				}),

				// Catalog v2 (section 5.2). Neither table carries its own DepartmentId, so ownership
				// derives from a verified parent: UDF values through their definition, unit states
				// through the unit. (Messages and MessageRecipients were absent for the same reason
				// until M0137 gave them a DepartmentId of their own; they are bound below at v7.)
				// Catalog v3: the incident log carries its own DepartmentId.
				AdpTableBinding.Direct("Logs", "LogId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("Logs", "Narrative"),
					Text("Logs", "InitialReport"),
					Text("Logs", "Cause"),
					Text("Logs", "ContactName"),
					Text("Logs", "ContactNumber"),
					Text("Logs", "BodyLocation"),
					Text("Logs", "PronouncedDeceasedBy")
				}),

				AdpTableBinding.ViaParent("UdfFieldValues", "UdfFieldValueId", pkIsNumeric: false, "UdfDefinitionId", "UdfDefinitions", "UdfDefinitionId", new[]
				{
					Text("UdfFieldValues", "Value")
				}),

				AdpTableBinding.ViaParent("UnitStates", "UnitStateId", pkIsNumeric: true, "UnitId", "Units", "UnitId", new[]
				{
					Text("UnitStates", "Note")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// Catalog v4: a member's department-scoped emergency contacts (several per member).
				AdpTableBinding.Direct("DepartmentMemberEmergencyContacts", "DepartmentMemberEmergencyContactId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("DepartmentMemberEmergencyContacts", "Name"),
					Text("DepartmentMemberEmergencyContacts", "Relationship"),
					Text("DepartmentMemberEmergencyContacts", "PhoneNumber"),
					Text("DepartmentMemberEmergencyContacts", "AlternatePhoneNumber"),
					Text("DepartmentMemberEmergencyContacts", "Email"),
					Text("DepartmentMemberEmergencyContacts", "Notes")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("DepartmentMemberSensitiveData", "DepartmentMemberSensitiveDataId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("DepartmentMemberSensitiveData", "IdentificationNumber"),
					Text("DepartmentMemberSensitiveData", "Notes"),
					Text("DepartmentMemberSensitiveData", "HomeAddress1"),
					Text("DepartmentMemberSensitiveData", "HomeCity"),
					Text("DepartmentMemberSensitiveData", "HomeState"),
					Text("DepartmentMemberSensitiveData", "HomePostalCode"),
					Text("DepartmentMemberSensitiveData", "HomeCountry"),
					Text("DepartmentMemberSensitiveData", "MailingAddress1"),
					Text("DepartmentMemberSensitiveData", "MailingCity"),
					Text("DepartmentMemberSensitiveData", "MailingState"),
					Text("DepartmentMemberSensitiveData", "MailingPostalCode"),
					Text("DepartmentMemberSensitiveData", "MailingCountry")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("PersonnelCertifications", "PersonnelCertificationId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("PersonnelCertifications", "Number"),
					Text("PersonnelCertifications", "Filename"),
					Binary("PersonnelCertifications", "Data"),
					// Completion pass (ADP catalog 27): the status reason behind a suspension / revocation.
					Text("PersonnelCertifications", "StatusReason")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// Catalog v7: member messaging. Both are Direct on their OWN DepartmentId (M0137)
				// rather than ViaParent — a recipient row is scoped by the same column its parent
				// is, and the AAD needs a value on the row itself. Rows the M0137 backfill could
				// not attribute have a NULL DepartmentId and are therefore never selected by a
				// department-scoped sweep: unresolved ownership means untouched, not guessed.
				//
				// Messages has no IsProtected marker column (M0129 added one to MessageRecipients
				// only); reads detect the envelope prefix, exactly as they do for Contacts.
				AdpTableBinding.Direct("Messages", "MessageId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("Messages", "Subject"),
					Text("Messages", "Body")
				}),

				// Note is here only because M0138 moved the prompt metadata it used to share a column
				// with into PromptMetadata (which stays plaintext for the grantless readers).
				AdpTableBinding.Direct("MessageRecipients", "MessageRecipientId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("MessageRecipients", "Response"),
					Text("MessageRecipients", "Note")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// Catalog v8: moderation (section 5.3). All six tables carry their own DepartmentId
				// and a string primary key the service assigns before insert, so every row can be
				// enveloped BEFORE it first reaches the table - no transient plaintext anywhere in
				// this family. Markers come from M0139.
				AdpTableBinding.Direct("ModerationRequests", "ModerationRequestId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("ModerationRequests", "OriginalSubject"),
					Text("ModerationRequests", "OriginalText"),
					Text("ModerationRequests", "OriginalFileName"),
					Text("ModerationRequests", "OriginalContentType"),
					Binary("ModerationRequests", "OriginalContent"),
					Text("ModerationRequests", "OriginalMetadataJson"),
					Text("ModerationRequests", "AdminNote")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("ModerationReports", "ModerationReportId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("ModerationReports", "Note")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("ModerationActions", "ModerationActionId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("ModerationActions", "Note"),
					Text("ModerationActions", "DetailsJson"),
					Text("ModerationActions", "EvidenceText"),
					Binary("ModerationActions", "EvidenceContent"),
					Text("ModerationActions", "EvidenceMetadataJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("ChatMessageFlags", "ChatMessageFlagId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("ChatMessageFlags", "Note"),
					Text("ChatMessageFlags", "ResolutionNote")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("ChatModerationActions", "ChatModerationActionId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("ChatModerationActions", "Reason"),
					Text("ChatModerationActions", "DetailsJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("ChatExports", "ChatExportId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Binary("ChatExports", "Data"),
					Text("ChatExports", "Error")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// Catalog v9: the plan's remaining candidates. UnitLogs has no DepartmentId of its
				// own, so it derives ownership through its unit exactly as UnitStates does; the rest
				// carry their own. Markers come from M0140.
				AdpTableBinding.ViaParent("UnitLogs", "UnitLogId", pkIsNumeric: true, "UnitId", "Units", "UnitId", new[]
				{
					Text("UnitLogs", "Narrative")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("UserStates", "UserStateId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("UserStates", "Note")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("CalendarItems", "CalendarItemId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("CalendarItems", "Description")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("Documents", "DocumentId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("Documents", "Description"),
					Text("Documents", "Filename"),
					Binary("Documents", "Data")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("DistributionLists", "DistributionListId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("DistributionLists", "Username"),
					Text("DistributionLists", "Password")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// Catalog v10: Records (RMS). Every RMS table carries its own DepartmentId and a string GUID
				// primary key (client-compatible ids, RMS plan 5.3), so each is a Direct binding with a
				// non-numeric key. Marker columns exist on every table below (M0150-M0171, M0176).

				AdpTableBinding.Direct("RmsOperationalRecordDetails", "RmsOperationalRecordDetailId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsOperationalRecordDetails", "Narrative"), Text("RmsOperationalRecordDetails", "InitialReport"), Text("RmsOperationalRecordDetails", "Cause"), Text("RmsOperationalRecordDetails", "ContactName"), Text("RmsOperationalRecordDetails", "ContactNumber"), Text("RmsOperationalRecordDetails", "BodyLocation"), Text("RmsOperationalRecordDetails", "PronouncedDeceasedBy"), Text("RmsOperationalRecordDetails", "Destination"), Text("RmsOperationalRecordDetails", "CallNature")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsNarratives", "RmsNarrativeId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsNarratives", "Narrative"), Text("RmsNarratives", "ImpedimentNarrative"), Text("RmsNarratives", "OutcomeNarrative"), Text("RmsNarratives", "SupplementalJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// RmsLocations is not bound: an incident's address and position are operational (2026-10-17).

				AdpTableBinding.Direct("RmsSourceFacts", "RmsSourceFactId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsSourceFacts", "SourceValue"), Text("RmsSourceFacts", "CurrentValue")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsCasualtyRescues", "RmsCasualtyRescueId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsCasualtyRescues", "PersonnelUserId"), Text("RmsCasualtyRescues", "Rank"), Text("RmsCasualtyRescues", "JobClassification"), Text("RmsCasualtyRescues", "BirthMonthYear"), Text("RmsCasualtyRescues", "Gender"), Text("RmsCasualtyRescues", "Race"), Text("RmsCasualtyRescues", "CasualtyCause"), Text("RmsCasualtyRescues", "CasualtyAction"), Text("RmsCasualtyRescues", "CasualtyTimeline"), Text("RmsCasualtyRescues", "InjuryDetailJson"), Text("RmsCasualtyRescues", "DetailJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsExposures", "RmsExposureId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsExposures", "DetailJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsIncidentModules", "RmsIncidentModuleId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsIncidentModules", "DetailJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsIncidentProperties", "RmsIncidentPropertyId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsIncidentProperties", "DetailJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsIncidentVehicles", "RmsIncidentVehicleId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsIncidentVehicles", "Vin"), Text("RmsIncidentVehicles", "LicensePlate"), Text("RmsIncidentVehicles", "DetailJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsIncidentResources", "RmsIncidentResourceId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsIncidentResources", "Detail")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsRevisions", "RmsRevisionId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsRevisions", "SnapshotJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsSubmissions", "RmsSubmissionId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsSubmissions", "PayloadJson"), Text("RmsSubmissions", "ResponseJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsSignatures", "RmsSignatureId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsSignatures", "StatementText")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsEvidenceArtifacts", "RmsEvidenceArtifactId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsEvidenceArtifacts", "Title"), Text("RmsEvidenceArtifacts", "CaptureReason"), Text("RmsEvidenceArtifacts", "ManifestJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsDisclosureRequests", "RmsDisclosureRequestId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsDisclosureRequests", "RequesterName"), Text("RmsDisclosureRequests", "RequesterOrganization"), Text("RmsDisclosureRequests", "RequesterContact"), Text("RmsDisclosureRequests", "ScopeNarrative"), Text("RmsDisclosureRequests", "DispositionReason")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsDisclosureProductions", "RmsDisclosureProductionId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsDisclosureProductions", "ArtifactJson")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsRecordLegalHolds", "RmsRecordLegalHoldId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsRecordLegalHolds", "ReferenceNumber"), Text("RmsRecordLegalHolds", "Notes"), Text("RmsRecordLegalHolds", "ReleaseNotes")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsRecordAttachments", "RmsRecordAttachmentId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsRecordAttachments", "FileName"), Text("RmsRecordAttachments", "Description"), Binary("RmsRecordAttachments", "Data")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsExportRuns", "RmsExportRunId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Binary("RmsExportRuns", "Data")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// Catalog v11: typed values of department definitions (RMS-1B). Only rows flagged ProtectionRequired
				// (a Protected-classified field) are swept; the typed siblings are packed into ProtectedEnvelope and
				// cleared while sealed, so Standard/Restricted values stay plaintext for search and reports.
				AdpTableBinding.Direct("RmsRecordValues", "RmsRecordValueId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Packed("RmsRecordValues", "ProtectedEnvelope")
				}) with { ProtectedMarkerColumn = "IsProtected", CarrierColumns = RmsRecordValuePack.CarrierColumns, RowFilterColumn = "ProtectionRequired" },

				// Catalog v12: Contacts pre-plans (Contacts plan Phase A). All three tables carry their own
				// DepartmentId, and each was created with the IsProtected marker (M0183/M0184).
				AdpTableBinding.Direct("ContactPreplans", "ContactPreplanId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("ContactPreplans", "OccupancyNotes"), Text("ContactPreplans", "OccupancyHours"),
					Text("ContactPreplans", "OccupantsNeedingAssistanceNotes"),
					Text("ContactPreplans", "GasShutoffLocation"), Text("ContactPreplans", "ElectricShutoffLocation"),
					Text("ContactPreplans", "WaterShutoffLocation"), Text("ContactPreplans", "UtilityNotes"),
					Text("ContactPreplans", "KnoxBoxLocation"), Text("ContactPreplans", "GateCode"),
					Text("ContactPreplans", "AlarmPanelLocation"), Text("ContactPreplans", "AlarmCompany"),
					Text("ContactPreplans", "AlarmCompanyPhone"), Text("ContactPreplans", "AccessNotes"),
					Text("ContactPreplans", "NearestHydrantLocation"), Text("ContactPreplans", "WaterSupplyNotes"),
					Text("ContactPreplans", "EmergencyContactName"), Text("ContactPreplans", "EmergencyContactPhone"),
					Text("ContactPreplans", "SecondaryContactName"), Text("ContactPreplans", "SecondaryContactPhone"),
					Text("ContactPreplans", "GeneralHazardNotes"), Text("ContactPreplans", "TacticalSummary")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("ContactPreplanHazards", "ContactPreplanHazardId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("ContactPreplanHazards", "Title"), Text("ContactPreplanHazards", "Description"),
					Text("ContactPreplanHazards", "LocationDescription"), Text("ContactPreplanHazards", "GpsCoordinates")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("ContactAttachments", "ContactAttachmentId", pkIsNumeric: true, "DepartmentId", new[]
				{
					Text("ContactAttachments", "Name"), Text("ContactAttachments", "FileName"), Binary("ContactAttachments", "Data")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				// Catalog v13: RMS-5 prevention and investigations plus the RMS-4 quality review (M0185/M0186). Every
				// table carries its own DepartmentId, a string GUID key and the IsProtected marker.
				AdpTableBinding.Direct("RmsOccupancies", "RmsOccupancyId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsOccupancies", "OccupantsNeedingAssistanceNotes"), Text("RmsOccupancies", "UtilityNotes"),
					Text("RmsOccupancies", "KnoxBoxLocation"), Text("RmsOccupancies", "GateCode"),
					Text("RmsOccupancies", "AlarmPanelLocation"), Text("RmsOccupancies", "AlarmCompany"),
					Text("RmsOccupancies", "AlarmCompanyPhone"), Text("RmsOccupancies", "AccessNotes"),
					Text("RmsOccupancies", "WaterSupplyNotes"), Text("RmsOccupancies", "EmergencyContactName"),
					Text("RmsOccupancies", "EmergencyContactPhone"), Text("RmsOccupancies", "GeneralHazardNotes"),
					Text("RmsOccupancies", "TacticalSummary")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsOccupancyHazards", "RmsOccupancyHazardId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsOccupancyHazards", "Description"), Text("RmsOccupancyHazards", "LocationDescription"), Text("RmsOccupancyHazards", "GpsCoordinates")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsInspections", "RmsInspectionId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsInspections", "Notes"), Text("RmsInspections", "SignatureName")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsViolations", "RmsViolationId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsViolations", "Description"), Text("RmsViolations", "CorrectiveAction")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsPermits", "RmsPermitId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsPermits", "ApplicantName"), Text("RmsPermits", "ApplicantPhone"), Text("RmsPermits", "ApplicantEmail"), Text("RmsPermits", "ReviewNotes")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsPlanReviews", "RmsPlanReviewId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsPlanReviews", "Comments")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsInvestigationCases", "RmsInvestigationCaseId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsInvestigationCases", "IncidentSummary"), Text("RmsInvestigationCases", "CauseDetail"),
					Text("RmsInvestigationCases", "OriginDescription"), Text("RmsInvestigationCases", "Findings"), Text("RmsInvestigationCases", "ClosureReason")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsInvestigationNotes", "RmsInvestigationNoteId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsInvestigationNotes", "Subject"), Text("RmsInvestigationNotes", "Body")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsInvestigationEvidence", "RmsInvestigationEvidenceId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsInvestigationEvidence", "Description"), Text("RmsInvestigationEvidence", "CollectedFrom"), Text("RmsInvestigationEvidence", "CurrentCustodianExternal")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsInvestigationCustody", "RmsInvestigationCustodyId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsInvestigationCustody", "FromExternal"), Text("RmsInvestigationCustody", "ToExternal"), Text("RmsInvestigationCustody", "Reason")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsInvestigationReferrals", "RmsInvestigationReferralId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsInvestigationReferrals", "Reason")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsQualityReviews", "RmsQualityReviewId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsQualityReviews", "FindingsJson"), Text("RmsQualityReviews", "Note")
				}) with { ProtectedMarkerColumn = "IsProtected" },

				AdpTableBinding.Direct("RmsPreventionAttachments", "RmsPreventionAttachmentId", pkIsNumeric: false, "DepartmentId", new[]
				{
					Text("RmsPreventionAttachments", "FileName"), Text("RmsPreventionAttachments", "Description"), Binary("RmsPreventionAttachments", "Data")
				}) with { ProtectedMarkerColumn = "IsProtected" }
			};
			// Incident Back Office (ADP catalogs 34-36): every table with catalogued columns, keyed by its string id; the IsProtected
			// marker on each row says whether its values are sealed.
			bindings.AddRange(Resgrid.Model.IncidentLogistics.IncidentBackOfficeProtectedFields.All().GroupBy(f => f.Table).Select(table =>
				AdpTableBinding.Direct(table.Key, Resgrid.Model.IncidentLogistics.IncidentBackOfficeTables.All.First(t => t.Table == table.Key).Key, false, "DepartmentId",
					table.Select(f => Text(table.Key, f.Column)).ToArray()) with { ProtectedMarkerColumn = "IsProtected" }));
			// Member wellness WL0 (ADP catalog 37, M0360): the health facts of an exposure entry and the screening plan. The member,
			// call, category, dates and statuses stay plaintext (§25.4 item 4c).
			bindings.AddRange(Resgrid.Model.WellnessProtectedFields.All().GroupBy(f => f.Table).Select(table =>
				AdpTableBinding.Direct(table.Key, table.Key == "RmsResponderExposures" ? "RmsResponderExposureId" : "RmsResponderScreeningFlagId", false, "DepartmentId",
					table.Select(f => Text(table.Key, f.Column)).ToArray()) with { ProtectedMarkerColumn = "IsProtected" }));
			// Member wellness WL1 (ADP catalog 38, M0372-M0374): exposure case notes, injury details and the clearance restriction detail.
			// Member, call, dates, stage, duty and clearance status stay plaintext (§25.4 item 4c).
			bindings.AddRange(Resgrid.Model.MemberHealthProtectedFields.All().GroupBy(f => f.Table).Select(table =>
				AdpTableBinding.Direct(table.Key, Resgrid.Model.MemberHealthProtectedFields.KeyColumn(table.Key), false, "DepartmentId",
					table.Select(f => Text(table.Key, f.Column)).ToArray()) with { ProtectedMarkerColumn = "IsProtected" }));
			// Shifts SM4 time off (ADP catalog 41, M0442): the request reason, decision notes and document name/content, keyed by the int
			// identity id. Member, type, dates, hours, state and routing stay plaintext.
			bindings.AddRange(Resgrid.Model.TimeOffProtectedFields.All().GroupBy(f => f.Table).Select(table =>
				AdpTableBinding.Direct(table.Key, Resgrid.Model.TimeOffProtectedFields.KeyColumn(table.Key), true, "DepartmentId",
					table.Select(f => Text(table.Key, f.Column)).ToArray()) with { ProtectedMarkerColumn = "IsProtected" }));
			// Shifts SM4 labor rules (ADP catalog 43, M0450): an override's reason, keyed by the int identity id. Rule, member, subject and
			// measure stay plaintext.
			bindings.AddRange(Resgrid.Model.LaborRuleProtectedFields.All().GroupBy(f => f.Table).Select(table =>
				AdpTableBinding.Direct(table.Key, Resgrid.Model.LaborRuleProtectedFields.KeyColumn(table.Key), true, "DepartmentId",
					table.Select(f => Text(table.Key, f.Column)).ToArray()) with { ProtectedMarkerColumn = "IsProtected" }));
			// Protocols + Training/LMS under ADP (catalog 39, round 8). A call's case content derives its department through the call (like
			// CallReferences); the signature tables are scoped through their request, and only requests on a Records-owned subject
			// (RecordsInspection, CustodyTransfer) are swept: a customer's, vendor's or outside evaluator's name is never encrypted.
			var content = Resgrid.Model.ContentProtectedFields.All().GroupBy(f => f.Table).ToDictionary(g => g.Key, g => g.Select(f => Text(g.Key, f.Column)).ToArray());
			bindings.Add(AdpTableBinding.ViaParent("CallProtocols", "CallProtocolId", pkIsNumeric: true, "CallId", "Calls", "CallId", content["CallProtocols"]));
			// Step-through notes (M0403): their own rows, department-scoped, string key, IsProtected marker.
			bindings.Add(AdpTableBinding.Direct("CallProtocolStepNotes", "CallProtocolStepNoteId", pkIsNumeric: false, "DepartmentId", content["CallProtocolStepNotes"])
				with { ProtectedMarkerColumn = "IsProtected" });
			foreach (var table in new[] { "SignatureRequestSigners", "SignatureRecords", "SignatureCaptures" })
				bindings.Add(AdpTableBinding.ViaParent(table, Resgrid.Model.ContentProtectedFields.KeyColumn(table), pkIsNumeric: true, "SignatureRequestId", "SignatureRequests", "SignatureRequestId", content[table])
					with { Discriminator = new AdpRowDiscriminator("SubjectKind", Resgrid.Model.ContentProtectedFields.RecordsSignatureSubjectKinds, OnParent: true) });
			bindings.AddRange(Resgrid.Model.WorkOrders.WorkOrderTables.All.Values.Where(Resgrid.Model.WorkOrders.WorkOrderTables.ProtectedContent.Contains).Select(table =>
				AdpTableBinding.Direct(table, "Id", false, "DepartmentId", table == "WorkOrderFiles" ? new[] { Text(table, "Content"), Binary(table, "Data") } : new[] { Text(table, Resgrid.Model.WorkOrders.WorkOrderTables.SealedColumn(table)) }) with { ProtectedMarkerColumn = "IsProtected" }));
			// Workforce Pro SM10 tasks (catalog 40, M0428): the task and timeline Content, keyed by the GUID text id; the IsProtected marker says
			// whether a row's Content is sealed.
			bindings.AddRange(Resgrid.Model.DepartmentTasks.WorkforceTables.All.Values.Where(Resgrid.Model.DepartmentTasks.WorkforceTables.ProtectedContent.Contains).Select(table =>
				AdpTableBinding.Direct(table, "Id", false, "DepartmentId", table == "DepartmentTaskFiles" ? new[] { Text(table, "Content"), Binary(table, "Data") } : new[] { Text(table, "Content") })
					with { ProtectedMarkerColumn = "IsProtected" }));
			// Workforce Pro SM7 time and pay (catalog 42, M0443): the wholly private Content of pay rows, keyed by the GUID text id.
			bindings.AddRange(Resgrid.Model.WorkforcePay.WorkforcePayTables.ProtectedContent.OrderBy(t => t, System.StringComparer.Ordinal).Select(table =>
				AdpTableBinding.Direct(table, "Id", false, "DepartmentId", new[] { Text(table, "Content") }) with { ProtectedMarkerColumn = "IsProtected" }));
			// Workforce Pro SM9 labor budgets (catalog 44, M0462): the budget amounts in Content, keyed by the GUID text id.
			bindings.AddRange(Resgrid.Model.LaborAnalytics.LaborAnalyticsTables.ProtectedContent.OrderBy(t => t, System.StringComparer.Ordinal).Select(table =>
				AdpTableBinding.Direct(table, "Id", false, "DepartmentId", new[] { Text(table, "Content") }) with { ProtectedMarkerColumn = "IsProtected" }));
			// Inventory transactions use their stable GUID public Id for field AAD, independently of the bigint EntryId ledger key.
			bindings.AddRange(Resgrid.Model.Inventories.InventoryTables.All.Values.Where(Resgrid.Model.Inventories.InventoryTables.ProtectedContent.Contains).Select(table =>
				AdpTableBinding.Direct(table, "Id", false, "DepartmentId", new[] { Text(table, Resgrid.Model.Inventories.InventoryTables.SealedColumn(table)) }) with { ProtectedMarkerColumn = "IsProtected" }));
			return bindings.Concat(Resgrid.Model.Checklists.ChecklistTables.All.Values.Where(Resgrid.Model.Checklists.ChecklistTables.ProtectedContent.Contains).Select(table =>
				AdpTableBinding.Direct(table, "Id", false, "DepartmentId", table switch
				{
					"ChecklistCompletionFiles" => new[] { Text(table, "Content"), Binary(table, "Data") },
					_ => new[] { Text(table, Resgrid.Model.Checklists.ChecklistTables.SealedColumn(table)) }
				}) with { ProtectedMarkerColumn = "IsProtected" })).ToList();
		}
	}
}
