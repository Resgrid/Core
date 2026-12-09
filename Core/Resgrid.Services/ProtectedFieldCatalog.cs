using System;
using System.Collections.Generic;
using System.Linq;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Catalog v2 (draft until the Phase 0 catalog freeze): the P0 families from ADP plan section 5.1
	/// — calls, call children, department-scoped personnel data, and contacts. FieldIds are stable
	/// forever (they are AAD components); entries are only ever ADDED, with the catalog version
	/// incremented. Section 5.2/5.3 operational, moderation, and section 22.1 audit families land in
	/// later versions before the freeze. Linked Address rows are deliberately absent until the
	/// shared-Address ownership migration exists (section 5.1).
	///
	/// Only private content belongs here: what describes a patient, a caller or a person outside the department,
	/// free-text narratives, credentials and money. Operational data the system runs on — types, ids, metadata,
	/// configuration, statuses, states, locations of calls, units and personnel, and call, personnel and unit names —
	/// is never catalogued, in any module (Shawn, 2026-10-17). It must be readable without a grant, and it is what
	/// Enhanced AI decision models may use.
	/// </summary>
	public class ProtectedFieldCatalog : IProtectedFieldCatalog
	{
		private const string CallsFamily = "Calls";
		private const string PersonnelFamily = "Personnel";
		private const string ContactsFamily = "Contacts";
		private const string OperationalFamily = "Operational";
		private const string MessagingFamily = "Messaging";
		private const string ModerationFamily = "Moderation";
		private const string DocumentsFamily = "Documents";
		private const string CredentialsFamily = "Credentials";
		private const int ChecklistContentCatalogVersion = 14;
		// Version 15 (checklist outcomes) is retired; see RetiredCatalogVersions.
		// Readiness history is version 16, owned by ReadinessHistoryFields.CatalogVersion.
		private const int ChecklistScheduleCatalogVersion = 17;

		/// <summary>Catalog version the section 5.2 operational entries were added in.</summary>
		private const int OperationalCatalogVersion = 2;

		/// <summary>Catalog version the section 5.2 Log (incident report) family was added in.</summary>
		private const int LogCatalogVersion = 3;

		/// <summary>Catalog version the department-scoped emergency-contact family was added in.</summary>
		private const int EmergencyContactCatalogVersion = 4;

		/// <summary>Catalog version the department-scoped member address columns were added in.</summary>
		private const int MemberAddressCatalogVersion = 5;

		/// <summary>Catalog version the personnel certification family was added in.</summary>
		private const int CertificationCatalogVersion = 6;

		/// <summary>Catalog version the member-messaging family was added in.</summary>
		private const int MessagingCatalogVersion = 7;

		/// <summary>Catalog version the moderation family was added in.</summary>
		private const int ModerationCatalogVersion = 8;

		/// <summary>
		/// Catalog version the plan's remaining candidates were added in: unit logs, user state
		/// notes, calendar items, documents and the stored mailbox credentials.
		/// </summary>
		private const int RemainingCandidatesCatalogVersion = 9;

		/// <summary>
		/// Catalog version the Records (RMS) family was added in (RMS plan section 5.9.2, ADP Appendix B). The
		/// entries mirror RmsProtectedFields, which is the write/read seam; RmsProtectedDataParityTests pins the
		/// two and the AdpTableBindings rows together.
		/// </summary>
		public const int RecordsCatalogVersion = 10;

		/// <summary>
		/// Catalog version the typed values of department definitions were added in (RMS-1B, plan section 5.9.4 (e)):
		/// one PackedJson field per RmsRecordValues row, sealed only where the field is Protected-classified.
		/// </summary>
		public const int RecordsTypedValuesCatalogVersion = 11;

		/// <summary>
		/// Catalog version the Contacts pre-plan family was added in (Contacts plan Phase A, A8 / risk 1): the
		/// pre-incident plan's access secrets, utility/water/occupancy notes, on-site contact names and numbers,
		/// tactical text, the premise hazard text and coordinates, and the site attachment name/file/bytes.
		/// Structural columns (enum values, occupant load, fire flow, flags, review dates) stay plaintext so the
		/// review-currency badge and NERIS crosswalk still work without a grant.
		/// </summary>
		public const int ContactPreplansCatalogVersion = 12;

		/// <summary>
		/// Catalog version the RMS-5 prevention and investigation tables (and the RMS-4 quality review) were added in:
		/// the occupancy master's access secrets and hazard text, inspection notes, violation text, permit applicant
		/// identity and review notes, the whole investigation case narrative (Tier 1), QA findings, and the
		/// prevention attachment name/description/bytes. Entries mirror RmsProtectedFields (the seam).
		/// </summary>
		public const int PreventionCatalogVersion = 13;

		/// <summary>
		/// Protected Workflows for EHR integration (catalog 29, registered with M0233): Calls.SubjectIdentifiers, the JSON
		/// object of external subject and record identifiers (EHR client id, encounter id). The id calls.subjectidentifiers
		/// is part of the envelope AAD and never changes. A department pinned below 29 keeps the column plaintext until the
		/// catalog upgrade sweep reaches it.
		/// </summary>
		public const int SubjectIdentifiersCatalogVersion = 29;

		/// <summary>
		/// Admin Assist Ask (catalog 31): AiGenerations.Content, the stored grounded-answer turns. A department that encrypts new
		/// writes and is pinned below 31 cannot use Ask until the catalog upgrade sweep reaches it.
		/// </summary>
		public const int AiGenerationsCatalogVersion = 31;

		/// <summary>
		/// Admin Assist troubleshooting (catalog 32): AdminAssistDiagnosticRuns.Content, the stored diagnostic request. A department
		/// that encrypts new writes and is pinned below 32 cannot save diagnostic runs until the catalog upgrade sweep reaches it.
		/// </summary>
		public const int AdminAssistDiagnosticsCatalogVersion = 32;

		/// <summary>
		/// Admin Assist change plans (catalog 33): AdminAssistPlans.Content, the stored plan. A department that encrypts new writes
		/// and is pinned below 33 cannot save plans until the catalog upgrade sweep reaches it.
		/// </summary>
		public const int AdminAssistPlansCatalogVersion = 33;

		/// <summary>
		/// Versions whose every entry was deleted, so they are intentionally empty. Operational data — types, ids,
		/// metadata, configuration, statuses, states, call/unit/personnel locations and call/personnel/unit names — is
		/// not private and left the catalog on 2026-10-17 (adp-catalog-review-2026-10-17.md, Path A: no department in
		/// any environment had ever enrolled, so no envelope existed). Version 15 held only checklist outcome
		/// Score/Passed/IsFailure. The numbers above it keep their meaning rather than being renumbered, because
		/// documents, constants and stored ProtectedCatalogVersion values cite them. Never reuse a retired number.
		/// </summary>
		public static IReadOnlyCollection<int> RetiredCatalogVersions { get; } = new[] { 15 };

		private static readonly IReadOnlyList<ProtectedFieldDefinition> Entries = BuildV1();
		private static readonly Dictionary<string, ProtectedFieldDefinition> ById =
			Entries.ToDictionary(e => e.FieldId, StringComparer.OrdinalIgnoreCase);
		private static readonly Dictionary<string, IReadOnlyList<ProtectedFieldDefinition>> ByTable =
			Entries.GroupBy(e => e.TableName, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => (IReadOnlyList<ProtectedFieldDefinition>)g.ToList(), StringComparer.OrdinalIgnoreCase);

		/// <summary>
		/// Current catalog version. MUST equal the highest AddedInCatalogVersion in the entries —
		/// version-scoped queries and the upgrade work list are meaningless if the constant lags the
		/// data, so it is derived rather than hand-maintained.
		/// </summary>
		public int Version { get; } = Entries.Max(e => e.AddedInCatalogVersion);

		public IReadOnlyList<ProtectedFieldDefinition> GetAll() => Entries;

		public IReadOnlyList<ProtectedFieldDefinition> GetAllForVersion(int catalogVersion)
		{
			if (catalogVersion <= 0)
				return Array.Empty<ProtectedFieldDefinition>();

			return Entries.Where(e => e.AddedInCatalogVersion <= catalogVersion).ToList();
		}

		public IReadOnlyList<ProtectedFieldDefinition> GetForTable(string tableName)
		{
			if (string.IsNullOrWhiteSpace(tableName))
				return Array.Empty<ProtectedFieldDefinition>();

			return ByTable.TryGetValue(tableName, out var entries) ? entries : Array.Empty<ProtectedFieldDefinition>();
		}

		public IReadOnlyList<ProtectedFieldDefinition> GetForTableAndVersion(string tableName, int catalogVersion)
		{
			if (catalogVersion <= 0)
				return Array.Empty<ProtectedFieldDefinition>();

			return GetForTable(tableName).Where(e => e.AddedInCatalogVersion <= catalogVersion).ToList();
		}

		public IReadOnlyList<ProtectedFieldDefinition> GetAddedBetween(int fromCatalogVersion, int toCatalogVersion)
		{
			if (toCatalogVersion <= fromCatalogVersion)
				return Array.Empty<ProtectedFieldDefinition>();

			return Entries
				.Where(e => e.AddedInCatalogVersion > fromCatalogVersion && e.AddedInCatalogVersion <= toCatalogVersion)
				.ToList();
		}

		public ProtectedFieldDefinition GetById(string fieldId)
		{
			if (string.IsNullOrWhiteSpace(fieldId))
				return null;

			return ById.TryGetValue(fieldId, out var entry) ? entry : null;
		}

		public bool IsProtectedField(string tableName, string columnName)
		{
			if (string.IsNullOrWhiteSpace(columnName))
				return false;

			return GetForTable(tableName).Any(e => string.Equals(e.ColumnName, columnName, StringComparison.OrdinalIgnoreCase));
		}

		private static IReadOnlyList<ProtectedFieldDefinition> BuildV1()
		{
			var list = new List<ProtectedFieldDefinition>();

			// ---- Calls (section 5.1). Only what is about the patient or the caller is protected: the
			// call's name, type, address, location, What3Words and identifiers are operational data the
			// system runs on (dispatch, run cards, closest unit, maps, search) and stay plaintext for every
			// department (Shawn, 2026-10-17; adp-catalog-review-2026-10-17.md §2, deleted before any
			// department enrolled).
			void Call(string column, ProtectedFieldClassification classification, ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"calls.{column.ToLowerInvariant()}", CallsFamily, "Calls", column,
					kind, classification, PermissionTypes.ViewProtectedCallData, PermissionTypes.EditProtectedCallData));

			Call("NatureOfCall", ProtectedFieldClassification.Phi);
			Call("Notes", ProtectedFieldClassification.Phi);
			Call("CompletedNotes", ProtectedFieldClassification.Phi);
			Call("ContactName", ProtectedFieldClassification.Pii);
			Call("ContactNumber", ProtectedFieldClassification.Pii);
			Call("CallFormData", ProtectedFieldClassification.Phi);
			Call("DeletedReason", ProtectedFieldClassification.Sensitive);

			// ---- Call children.
			void CallChild(string table, string column, ProtectedFieldClassification classification,
				ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", CallsFamily, table, column,
					kind, classification, PermissionTypes.ViewProtectedCallData, PermissionTypes.EditProtectedCallData));

			// Where a note or photo was made is the member's position, operational like unit and personnel
			// locations, so the coordinates stay plaintext (2026-10-17).
			CallChild("CallNotes", "Note", ProtectedFieldClassification.Phi);
			CallChild("CallNotes", "FlaggedReason", ProtectedFieldClassification.Sensitive);
			CallChild("CallLogs", "Narrative", ProtectedFieldClassification.Phi);
			CallChild("CallReferences", "Note", ProtectedFieldClassification.Phi);
			CallChild("CallAttachments", "Name", ProtectedFieldClassification.Sensitive);
			CallChild("CallAttachments", "FileName", ProtectedFieldClassification.Sensitive);
			CallChild("CallAttachments", "FlaggedReason", ProtectedFieldClassification.Sensitive);
			CallChild("CallAttachments", "Data", ProtectedFieldClassification.Phi, ProtectedFieldStorageKind.Binary);

			// ---- Personnel: department-scoped sensitive attributes live on DepartmentMemberSensitiveData
			// (never the global UserProfile row — a user can belong to several departments).
			void Member(string column, ProtectedFieldClassification classification) =>
				list.Add(new ProtectedFieldDefinition($"departmentmembersensitivedata.{column.ToLowerInvariant()}", PersonnelFamily,
					"DepartmentMemberSensitiveData", column, ProtectedFieldStorageKind.Text, classification,
					PermissionTypes.ViewProtectedPersonnelData));

			Member("IdentificationNumber", ProtectedFieldClassification.Pii);
			Member("Notes", ProtectedFieldClassification.Sensitive);

			// ---- Contacts (section 5.1: all name parts, email, government IDs, phone fields,
			// description/other information, image, GPS/geofence, and ContactNote.Note).
			void Contact(string column, ProtectedFieldClassification classification,
				ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"contacts.{column.ToLowerInvariant()}", ContactsFamily, "Contacts", column,
					kind, classification, PermissionTypes.ViewProtectedContactData));

			Contact("FirstName", ProtectedFieldClassification.Pii);
			Contact("MiddleName", ProtectedFieldClassification.Pii);
			Contact("LastName", ProtectedFieldClassification.Pii);
			Contact("OtherName", ProtectedFieldClassification.Pii);
			Contact("Email", ProtectedFieldClassification.Pii);
			Contact("CountryIssuedIdNumber", ProtectedFieldClassification.Pii);
			Contact("CountryIdName", ProtectedFieldClassification.Pii);
			Contact("StateIdNumber", ProtectedFieldClassification.Pii);
			Contact("StateIdName", ProtectedFieldClassification.Pii);
			Contact("StateIdCountryName", ProtectedFieldClassification.Pii);
			Contact("HomePhoneNumber", ProtectedFieldClassification.Pii);
			Contact("CellPhoneNumber", ProtectedFieldClassification.Pii);
			Contact("FaxPhoneNumber", ProtectedFieldClassification.Pii);
			Contact("OfficePhoneNumber", ProtectedFieldClassification.Pii);
			Contact("Description", ProtectedFieldClassification.Sensitive);
			Contact("OtherInfo", ProtectedFieldClassification.Sensitive);
			Contact("Image", ProtectedFieldClassification.Pii, ProtectedFieldStorageKind.Binary);
			Contact("LocationGpsCoordinates", ProtectedFieldClassification.Pii);
			Contact("EntranceGpsCoordinates", ProtectedFieldClassification.Pii);
			Contact("ExitGpsCoordinates", ProtectedFieldClassification.Pii);
			Contact("LocationGeofence", ProtectedFieldClassification.Pii);

			// ---- Operational free-form data (section 5.2), catalog v2 -------------------------
			// UdfFieldValues.Value is user-authored free text on any entity; the plan defaults free
			// text to sensitive in a protected department. UnitStates carry the crew's own note and
			// the position it was filed from — protected location data rides the companion columns.
			void Operational(string table, string column, ProtectedFieldClassification classification,
				ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}",
					OperationalFamily, table, column, kind, classification,
					PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData,
					OperationalCatalogVersion));

			// ---- Personnel certifications (section 5.1: "license/certification numbers and
			// documents"), catalog v6. The document itself is the binary field — a certificate scan
			// carries the member's name, licence number and often their signature. The certification's
			// name, type, area and issuer are qualification metadata (qualification-based dispatch reads
			// them) and stay plaintext (2026-10-17); the licence number, file name, document and status
			// reason stay protected.
			void Certification(string column, ProtectedFieldClassification classification,
				ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"personnelcertifications.{column.ToLowerInvariant()}",
					PersonnelFamily, "PersonnelCertifications", column, kind, classification,
					PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData,
					CertificationCatalogVersion));

			Certification("Number", ProtectedFieldClassification.Pii);
			Certification("Filename", ProtectedFieldClassification.Sensitive);
			Certification("Data", ProtectedFieldClassification.Pii, ProtectedFieldStorageKind.Binary);

			// ---- Member addresses (section 5.1), catalog v5 -----------------------------------
			// An address is protected as a UNIT: leaving the city, state or postal code in the clear
			// while encrypting the street line still re-identifies the member in a small department.
			void MemberAddress(string column) =>
				list.Add(new ProtectedFieldDefinition($"departmentmembersensitivedata.{column.ToLowerInvariant()}",
					PersonnelFamily, "DepartmentMemberSensitiveData", column, ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Pii, PermissionTypes.ViewProtectedPersonnelData,
					PermissionTypes.ViewProtectedPersonnelData, MemberAddressCatalogVersion));

			MemberAddress("HomeAddress1");
			MemberAddress("HomeCity");
			MemberAddress("HomeState");
			MemberAddress("HomePostalCode");
			MemberAddress("HomeCountry");
			MemberAddress("MailingAddress1");
			MemberAddress("MailingCity");
			MemberAddress("MailingState");
			MemberAddress("MailingPostalCode");
			MemberAddress("MailingCountry");

			// ---- Member emergency contacts (section 5.1), catalog v4 ---------------------------
			// A member may have several per department, and the values may differ per department.
			// These numbers ARE encrypted: they are next-of-kin reference data an authorized human
			// reads, never an outbound channel handed to an SMS or voice provider (the rule that
			// member NOTIFICATION numbers stay plaintext does not reach them).
			void EmergencyContact(string column, ProtectedFieldClassification classification) =>
				list.Add(new ProtectedFieldDefinition($"departmentmemberemergencycontacts.{column.ToLowerInvariant()}",
					PersonnelFamily, "DepartmentMemberEmergencyContacts", column, ProtectedFieldStorageKind.Text,
					classification, PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData,
					EmergencyContactCatalogVersion));

			EmergencyContact("Name", ProtectedFieldClassification.Pii);
			EmergencyContact("Relationship", ProtectedFieldClassification.Pii);
			EmergencyContact("PhoneNumber", ProtectedFieldClassification.Pii);
			EmergencyContact("AlternatePhoneNumber", ProtectedFieldClassification.Pii);
			EmergencyContact("Email", ProtectedFieldClassification.Pii);
			EmergencyContact("Notes", ProtectedFieldClassification.Sensitive);

			// ---- Logs (section 5.2), catalog v3 -----------------------------------------------
			// The incident/NFIRS-style log. NOTE: the separate CallLogs.Narrative entry above covers a
			// DIFFERENT table (call activity logs); both carry a Narrative column and both are
			// user-authored, so both are cataloged independently.
			void LogField(string column, ProtectedFieldClassification classification) =>
				list.Add(new ProtectedFieldDefinition($"logs.{column.ToLowerInvariant()}", OperationalFamily, "Logs",
					column, ProtectedFieldStorageKind.Text, classification,
					PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData,
					LogCatalogVersion));

			LogField("Narrative", ProtectedFieldClassification.Phi);
			LogField("InitialReport", ProtectedFieldClassification.Phi);
			LogField("Cause", ProtectedFieldClassification.Sensitive);
			LogField("ContactName", ProtectedFieldClassification.Sensitive);
			LogField("ContactNumber", ProtectedFieldClassification.Sensitive);
			LogField("BodyLocation", ProtectedFieldClassification.Phi);
			LogField("PronouncedDeceasedBy", ProtectedFieldClassification.Phi);

			// The incident location and the names of the other personnel on scene are operational and stay
			// plaintext (2026-10-17), as is the position a unit filed its status from.
			Operational("UdfFieldValues", "Value", ProtectedFieldClassification.Sensitive);
			Operational("UnitStates", "Note", ProtectedFieldClassification.Sensitive);

			list.Add(new ProtectedFieldDefinition("contactnotes.note", ContactsFamily, "ContactNotes", "Note",
				ProtectedFieldStorageKind.Text, ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedContactData));

			// ---- Member messaging (section 5.2), catalog v7 -----------------------------------
			// Member-to-member messages are free text about incidents, patients and people, and the
			// reply carries whatever the member typed back; the position a reply was filed from is
			// protected location data and rides the companion columns. Both tables became bindable
			// only with M0137, which gave them a DepartmentId of their own — an envelope AAD binds
			// the department, and until then these rows could not be attributed to one.
			//
			// Subject is cataloged with the body deliberately. A subject line like "Overdose at 14
			// Elm - do not tell the family" discloses as much as the message, and leaving it in the
			// clear would leave every inbox listing readable.
			//
			// MessageRecipients.Note needed M0138 before it could be listed here. It used to be
			// dual-purpose - besides a member's typed note it carried the TextResponsePromptMetadata
			// token naming the calendar item or poll a prompt belongs to, parsed by the chatbot
			// inbound resolver, the RSVP prompt service and both message controllers. Those paths
			// hold NO grant and the broker's workload lane is encrypt-only, so encrypting the column
			// would have silently broken calendar RSVP and poll replies for the departments that
			// turned protection on. M0138 moved the token to MessageRecipients.PromptMetadata (which
			// stays plaintext: it is a row pointer and says nothing about a person), leaving Note as
			// ordinary member free text and part of this family.
			void MessageField(string table, string column, ProtectedFieldClassification classification,
				ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}",
					MessagingFamily, table, column, kind, classification,
					PermissionTypes.ViewProtectedOperationalData, PermissionTypes.ViewProtectedOperationalData,
					MessagingCatalogVersion));

			MessageField("Messages", "Subject", ProtectedFieldClassification.Sensitive);
			MessageField("Messages", "Body", ProtectedFieldClassification.Sensitive);
			MessageField("MessageRecipients", "Response", ProtectedFieldClassification.Sensitive);
			MessageField("MessageRecipients", "Note", ProtectedFieldClassification.Sensitive);
			// The position a reply was sent from is the member's location: operational, plaintext (2026-10-17).

			// ---- Moderation (section 5.3), catalog v8 ------------------------------------------
			// A moderation record is a VERBATIM COPY of the worst content the department holds: the
			// message or note that was reported, the file that came with it, and the moderator's
			// account of why. Leaving it in the clear would mean a protected department encrypts
			// the original and keeps a plaintext duplicate one table over, reachable by anyone who
			// can read the queue.
			//
			// Moderators need their normal permission AND a current grant (plan 5.3). The queue
			// itself stays usable without one: status, reason CODE and counts are structural and
			// stay plaintext, so a moderator can triage; only the excerpts need the step-up.
			//
			// NOT cataloged, deliberately: ModerationActions.ActorRole / IpAddress / UserAgent /
			// TraceId / ServerName. Those are the security audit trail of who acted and from where
			// (section 5.4), they are not the reported content, and encrypting them would blind the
			// very trail that exists to investigate abuse of the moderation tools themselves.
			void Moderation(string table, string column, ProtectedFieldClassification classification,
				ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}",
					ModerationFamily, table, column, kind, classification,
					PermissionTypes.ViewProtectedOperationalData, PermissionTypes.ViewProtectedOperationalData,
					ModerationCatalogVersion));

			Moderation("ModerationRequests", "OriginalSubject", ProtectedFieldClassification.Sensitive);
			Moderation("ModerationRequests", "OriginalText", ProtectedFieldClassification.Sensitive);
			Moderation("ModerationRequests", "OriginalFileName", ProtectedFieldClassification.Sensitive);
			Moderation("ModerationRequests", "OriginalContentType", ProtectedFieldClassification.Sensitive);
			Moderation("ModerationRequests", "OriginalContent", ProtectedFieldClassification.Sensitive,
				ProtectedFieldStorageKind.Binary);
			Moderation("ModerationRequests", "OriginalMetadataJson", ProtectedFieldClassification.Sensitive);
			Moderation("ModerationRequests", "AdminNote", ProtectedFieldClassification.Sensitive);

			Moderation("ModerationReports", "Note", ProtectedFieldClassification.Sensitive);

			Moderation("ModerationActions", "Note", ProtectedFieldClassification.Sensitive);
			Moderation("ModerationActions", "DetailsJson", ProtectedFieldClassification.Sensitive);
			Moderation("ModerationActions", "EvidenceText", ProtectedFieldClassification.Sensitive);
			Moderation("ModerationActions", "EvidenceContent", ProtectedFieldClassification.Sensitive,
				ProtectedFieldStorageKind.Binary);
			Moderation("ModerationActions", "EvidenceMetadataJson", ProtectedFieldClassification.Sensitive);

			// Chat moderation carries the same classification (plan 5.3): flag and action notes,
			// reasons, detail JSON, and the export payload — an export is the whole conversation.
			Moderation("ChatMessageFlags", "Note", ProtectedFieldClassification.Sensitive);
			Moderation("ChatMessageFlags", "ResolutionNote", ProtectedFieldClassification.Sensitive);

			Moderation("ChatModerationActions", "Reason", ProtectedFieldClassification.Sensitive);
			Moderation("ChatModerationActions", "DetailsJson", ProtectedFieldClassification.Sensitive);

			Moderation("ChatExports", "Data", ProtectedFieldClassification.Sensitive,
				ProtectedFieldStorageKind.Binary);
			Moderation("ChatExports", "Error", ProtectedFieldClassification.Sensitive);

			// ---- The plan's remaining candidates (sections 5.2 and 22.1), catalog v9 -----------
			void Remaining(string family, string table, string column, ProtectedFieldClassification classification,
				PermissionTypes permission, ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}",
					family, table, column, kind, classification, permission, permission,
					RemainingCandidatesCatalogVersion));

			// A unit log narrative is the crew's own account of a response, and a user state note is
			// why someone is unavailable ("at the hospital with my father") - both free text about
			// people, which the plan defaults to sensitive in a protected department.
			Remaining(OperationalFamily, "UnitLogs", "Narrative", ProtectedFieldClassification.Sensitive,
				PermissionTypes.ViewProtectedOperationalData);
			Remaining(OperationalFamily, "UserStates", "Note", ProtectedFieldClassification.Sensitive,
				PermissionTypes.ViewProtectedOperationalData);

			// Calendar entries name people and places: "Meet family re: incident 4471", a home
			// address as the location. Structural scheduling columns (start/end, timezone,
			// recurrence rule) stay plaintext - a protected department's calendar must still lay out.
			Remaining(OperationalFamily, "CalendarItems", "Description", ProtectedFieldClassification.Sensitive,
				PermissionTypes.ViewProtectedOperationalData);

			// A department document is whatever they uploaded - protocols, but also incident
			// paperwork and personnel letters. The FILE is the point, so it is cataloged with its
			// name: protecting the metadata while serving the bytes in the clear protects nothing.
			Remaining(DocumentsFamily, "Documents", "Description", ProtectedFieldClassification.Sensitive,
				PermissionTypes.ViewProtectedOperationalData);
			Remaining(DocumentsFamily, "Documents", "Filename", ProtectedFieldClassification.Sensitive,
				PermissionTypes.ViewProtectedOperationalData);
			Remaining(DocumentsFamily, "Documents", "Data", ProtectedFieldClassification.Sensitive,
				PermissionTypes.ViewProtectedOperationalData, ProtectedFieldStorageKind.Binary);

			// Section 22.1 credential hygiene: a stored mailbox username and password sitting in the
			// clear is a standing credential leak. Nothing in the codebase reads these columns today
			// (the import paths take their configuration elsewhere), so binding them costs nothing —
			// but a FUTURE consumer would need an attended path or a workload-decryptable secret
			// store, because the broker's decrypt lane is grant-gated by design.
			Remaining(CredentialsFamily, "DistributionLists", "Username", ProtectedFieldClassification.Sensitive,
				PermissionTypes.ManageDepartmentDataProtection);
			Remaining(CredentialsFamily, "DistributionLists", "Password", ProtectedFieldClassification.Sensitive,
				PermissionTypes.ManageDepartmentDataProtection);

			// ---- Records (RMS), catalog v10 -----------------------------------------------------
			// The Logs catalog v3 classifications carry forward to the Records fields that replaced them
			// (RMS plan section 5.9.2); the NERIS aggregate, evidence, disclosures, legal holds and the
			// generated artifacts (revision snapshots, destination payloads, produced packets) inherit the
			// highest source classification. View permission follows the operational family; who may
			// SEE a restricted section is decided by RecordRestricted_View on top, exactly as for Logs.
			void Records(string table, string column, ProtectedFieldClassification classification,
				ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}",
					RmsProtectedFields.Family, table, column, kind, classification,
					PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData,
					RecordsCatalogVersion));

			Records("RmsOperationalRecordDetails", "Narrative", ProtectedFieldClassification.Phi);
			Records("RmsOperationalRecordDetails", "InitialReport", ProtectedFieldClassification.Phi);
			Records("RmsOperationalRecordDetails", "Cause", ProtectedFieldClassification.Sensitive);
			Records("RmsOperationalRecordDetails", "ContactName", ProtectedFieldClassification.Pii);
			// The record's copies of the call name and address, its incident location, case number and the
			// names of the other personnel are operational and stay plaintext (2026-10-17), like the call itself.
			Records("RmsOperationalRecordDetails", "ContactNumber", ProtectedFieldClassification.Pii);
			Records("RmsOperationalRecordDetails", "BodyLocation", ProtectedFieldClassification.Phi);
			Records("RmsOperationalRecordDetails", "PronouncedDeceasedBy", ProtectedFieldClassification.Phi);
			Records("RmsOperationalRecordDetails", "Destination", ProtectedFieldClassification.Sensitive);
			Records("RmsOperationalRecordDetails", "CallNature", ProtectedFieldClassification.Phi);

			Records("RmsNarratives", "Narrative", ProtectedFieldClassification.Phi);
			Records("RmsNarratives", "ImpedimentNarrative", ProtectedFieldClassification.Phi);
			Records("RmsNarratives", "OutcomeNarrative", ProtectedFieldClassification.Phi);
			Records("RmsNarratives", "SupplementalJson", ProtectedFieldClassification.Sensitive);

			Records("RmsSourceFacts", "SourceValue", ProtectedFieldClassification.Sensitive);
			Records("RmsSourceFacts", "CurrentValue", ProtectedFieldClassification.Sensitive);

			foreach (var column in new[] { "PersonnelUserId", "Rank", "JobClassification", "BirthMonthYear", "Gender", "Race", "CasualtyCause", "CasualtyAction", "CasualtyTimeline", "InjuryDetailJson", "DetailJson" })
				Records("RmsCasualtyRescues", column, ProtectedFieldClassification.Phi);

			// An exposure's address and position are incident locations: plaintext (2026-10-17).
			Records("RmsExposures", "DetailJson", ProtectedFieldClassification.Sensitive);

			Records("RmsIncidentModules", "DetailJson", ProtectedFieldClassification.Sensitive);
			Records("RmsIncidentProperties", "DetailJson", ProtectedFieldClassification.Sensitive);
			Records("RmsIncidentVehicles", "Vin", ProtectedFieldClassification.Pii);
			Records("RmsIncidentVehicles", "LicensePlate", ProtectedFieldClassification.Pii);
			Records("RmsIncidentVehicles", "DetailJson", ProtectedFieldClassification.Sensitive);
			Records("RmsIncidentResources", "Detail", ProtectedFieldClassification.Sensitive);

			Records("RmsRevisions", "SnapshotJson", ProtectedFieldClassification.Phi);
			Records("RmsSubmissions", "PayloadJson", ProtectedFieldClassification.Phi);
			Records("RmsSubmissions", "ResponseJson", ProtectedFieldClassification.Sensitive);
			Records("RmsSignatures", "StatementText", ProtectedFieldClassification.Sensitive);

			Records("RmsEvidenceArtifacts", "Title", ProtectedFieldClassification.Sensitive);
			Records("RmsEvidenceArtifacts", "CaptureReason", ProtectedFieldClassification.Sensitive);
			Records("RmsEvidenceArtifacts", "ManifestJson", ProtectedFieldClassification.Phi);

			Records("RmsDisclosureRequests", "RequesterName", ProtectedFieldClassification.Pii);
			Records("RmsDisclosureRequests", "RequesterOrganization", ProtectedFieldClassification.Pii);
			Records("RmsDisclosureRequests", "RequesterContact", ProtectedFieldClassification.Pii);
			Records("RmsDisclosureRequests", "ScopeNarrative", ProtectedFieldClassification.Sensitive);
			Records("RmsDisclosureRequests", "DispositionReason", ProtectedFieldClassification.Sensitive);
			Records("RmsDisclosureProductions", "ArtifactJson", ProtectedFieldClassification.Phi);

			Records("RmsRecordLegalHolds", "ReferenceNumber", ProtectedFieldClassification.Sensitive);
			Records("RmsRecordLegalHolds", "Notes", ProtectedFieldClassification.Sensitive);
			Records("RmsRecordLegalHolds", "ReleaseNotes", ProtectedFieldClassification.Sensitive);

			Records("RmsRecordAttachments", "FileName", ProtectedFieldClassification.Sensitive);
			Records("RmsRecordAttachments", "Description", ProtectedFieldClassification.Sensitive);
			Records("RmsRecordAttachments", "Data", ProtectedFieldClassification.Phi, ProtectedFieldStorageKind.Binary);

			// A rendered department export inherits the highest classification of what it carried.
			Records("RmsExportRuns", "Data", ProtectedFieldClassification.Phi, ProtectedFieldStorageKind.Binary);

			// ---- Records typed values (RMS-1B), catalog v11 -------------------------------------
			// A department definition's Protected-classified field values: the row's typed columns are packed into one
			// sealed envelope (PackedJson). Standard and Restricted values stay plaintext; ProtectionRequired scopes the
			// sweep. Classification is Sensitive at the catalog level because the definition author picked Protected
			// without naming PII/PHI; RecordRestricted_View still decides who sees the revealed cell.
			list.Add(new ProtectedFieldDefinition(RmsProtectedFields.ValueFieldId, RmsProtectedFields.Family, "RmsRecordValues", "ProtectedEnvelope",
				ProtectedFieldStorageKind.PackedJson, ProtectedFieldClassification.Sensitive,
				PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, RecordsTypedValuesCatalogVersion));

			// ---- Contacts pre-plans (Contacts plan Phase A), catalog v12 -----------------------
			// A pre-incident plan is the premises' access and hazard knowledge: gate codes, Knox box and
			// alarm panel locations, utility shutoffs, on-site emergency contacts, occupants who need
			// help, and the crew's tactical notes. In a protected department that is at least as
			// sensitive as the contact's phone number, so the whole text surface is cataloged under the
			// Contacts family and the same view permission. Hazard text and coordinates ride with it;
			// a site attachment (floor plan, photo, drawing) is cataloged like a call attachment: name,
			// file name and bytes together, because the file is the point.
			void Preplan(string column, ProtectedFieldClassification classification) =>
				list.Add(new ProtectedFieldDefinition($"contactpreplans.{column.ToLowerInvariant()}", ContactsFamily, "ContactPreplans",
					column, ProtectedFieldStorageKind.Text, classification, PermissionTypes.ViewProtectedContactData,
					PermissionTypes.ViewProtectedContactData, ContactPreplansCatalogVersion));

			Preplan("OccupancyNotes", ProtectedFieldClassification.Sensitive);
			Preplan("OccupancyHours", ProtectedFieldClassification.Sensitive);
			Preplan("OccupantsNeedingAssistanceNotes", ProtectedFieldClassification.Phi);
			Preplan("GasShutoffLocation", ProtectedFieldClassification.Sensitive);
			Preplan("ElectricShutoffLocation", ProtectedFieldClassification.Sensitive);
			Preplan("WaterShutoffLocation", ProtectedFieldClassification.Sensitive);
			Preplan("UtilityNotes", ProtectedFieldClassification.Sensitive);
			Preplan("KnoxBoxLocation", ProtectedFieldClassification.Sensitive);
			Preplan("GateCode", ProtectedFieldClassification.Sensitive);
			Preplan("AlarmPanelLocation", ProtectedFieldClassification.Sensitive);
			Preplan("AlarmCompany", ProtectedFieldClassification.Sensitive);
			Preplan("AlarmCompanyPhone", ProtectedFieldClassification.Pii);
			Preplan("AccessNotes", ProtectedFieldClassification.Sensitive);
			Preplan("NearestHydrantLocation", ProtectedFieldClassification.Sensitive);
			Preplan("WaterSupplyNotes", ProtectedFieldClassification.Sensitive);
			Preplan("EmergencyContactName", ProtectedFieldClassification.Pii);
			Preplan("EmergencyContactPhone", ProtectedFieldClassification.Pii);
			Preplan("SecondaryContactName", ProtectedFieldClassification.Pii);
			Preplan("SecondaryContactPhone", ProtectedFieldClassification.Pii);
			Preplan("GeneralHazardNotes", ProtectedFieldClassification.Sensitive);
			Preplan("TacticalSummary", ProtectedFieldClassification.Sensitive);

			void Hazard(string column, ProtectedFieldClassification classification) =>
				list.Add(new ProtectedFieldDefinition($"contactpreplanhazards.{column.ToLowerInvariant()}", ContactsFamily, "ContactPreplanHazards",
					column, ProtectedFieldStorageKind.Text, classification, PermissionTypes.ViewProtectedContactData,
					PermissionTypes.ViewProtectedContactData, ContactPreplansCatalogVersion));

			Hazard("Title", ProtectedFieldClassification.Sensitive);
			Hazard("Description", ProtectedFieldClassification.Sensitive);
			Hazard("LocationDescription", ProtectedFieldClassification.Sensitive);
			Hazard("GpsCoordinates", ProtectedFieldClassification.Pii);

			void SiteFile(string column, ProtectedFieldClassification classification, ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"contactattachments.{column.ToLowerInvariant()}", ContactsFamily, "ContactAttachments",
					column, kind, classification, PermissionTypes.ViewProtectedContactData,
					PermissionTypes.ViewProtectedContactData, ContactPreplansCatalogVersion));

			SiteFile("Name", ProtectedFieldClassification.Sensitive);
			SiteFile("FileName", ProtectedFieldClassification.Sensitive);
			SiteFile("Data", ProtectedFieldClassification.Sensitive, ProtectedFieldStorageKind.Binary);

			// ---- RMS-5 prevention and investigations (+ RMS-4 quality review), catalog v13 ----------
			// The occupancy master absorbs the Contacts pre-plan text (same columns, same classifications), the
			// inspection/permit rows carry reviewer notes and applicant identity, and the investigation case is a
			// Tier 1 restricted class end to end (plan section 5.9.2). Attachment name/description/bytes follow the
			// record-attachment rule. RecordRestricted_View plus case membership still decides who SEES a revealed
			// investigation value; encryption at rest is the separate protection this catalog owns.
			void Prevention(string table, string column, ProtectedFieldClassification classification,
				ProtectedFieldStorageKind kind = ProtectedFieldStorageKind.Text) =>
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}",
					RmsProtectedFields.Family, table, column, kind, classification,
					PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData,
					PreventionCatalogVersion));

			Prevention("RmsOccupancies", "OccupantsNeedingAssistanceNotes", ProtectedFieldClassification.Phi);
			Prevention("RmsOccupancies", "UtilityNotes", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancies", "KnoxBoxLocation", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancies", "GateCode", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancies", "AlarmPanelLocation", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancies", "AlarmCompany", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancies", "AlarmCompanyPhone", ProtectedFieldClassification.Pii);
			Prevention("RmsOccupancies", "AccessNotes", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancies", "WaterSupplyNotes", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancies", "EmergencyContactName", ProtectedFieldClassification.Pii);
			Prevention("RmsOccupancies", "EmergencyContactPhone", ProtectedFieldClassification.Pii);
			Prevention("RmsOccupancies", "GeneralHazardNotes", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancies", "TacticalSummary", ProtectedFieldClassification.Sensitive);

			Prevention("RmsOccupancyHazards", "Description", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancyHazards", "LocationDescription", ProtectedFieldClassification.Sensitive);
			Prevention("RmsOccupancyHazards", "GpsCoordinates", ProtectedFieldClassification.Pii);

			Prevention("RmsInspections", "Notes", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInspections", "SignatureName", ProtectedFieldClassification.Pii);
			Prevention("RmsViolations", "Description", ProtectedFieldClassification.Sensitive);
			Prevention("RmsViolations", "CorrectiveAction", ProtectedFieldClassification.Sensitive);

			Prevention("RmsPermits", "ApplicantName", ProtectedFieldClassification.Pii);
			Prevention("RmsPermits", "ApplicantPhone", ProtectedFieldClassification.Pii);
			Prevention("RmsPermits", "ApplicantEmail", ProtectedFieldClassification.Pii);
			Prevention("RmsPermits", "ReviewNotes", ProtectedFieldClassification.Sensitive);
			Prevention("RmsPlanReviews", "Comments", ProtectedFieldClassification.Sensitive);

			Prevention("RmsInvestigationCases", "IncidentSummary", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInvestigationCases", "CauseDetail", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInvestigationCases", "OriginDescription", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInvestigationCases", "Findings", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInvestigationCases", "ClosureReason", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInvestigationNotes", "Subject", ProtectedFieldClassification.Pii);
			Prevention("RmsInvestigationNotes", "Body", ProtectedFieldClassification.Phi);
			Prevention("RmsInvestigationEvidence", "Description", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInvestigationEvidence", "CollectedFrom", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInvestigationEvidence", "CurrentCustodianExternal", ProtectedFieldClassification.Pii);
			Prevention("RmsInvestigationCustody", "FromExternal", ProtectedFieldClassification.Pii);
			Prevention("RmsInvestigationCustody", "ToExternal", ProtectedFieldClassification.Pii);
			Prevention("RmsInvestigationCustody", "Reason", ProtectedFieldClassification.Sensitive);
			Prevention("RmsInvestigationReferrals", "Reason", ProtectedFieldClassification.Sensitive);

			Prevention("RmsQualityReviews", "FindingsJson", ProtectedFieldClassification.Sensitive);
			Prevention("RmsQualityReviews", "Note", ProtectedFieldClassification.Sensitive);

			Prevention("RmsPreventionAttachments", "FileName", ProtectedFieldClassification.Sensitive);
			Prevention("RmsPreventionAttachments", "Description", ProtectedFieldClassification.Sensitive);
			Prevention("RmsPreventionAttachments", "Data", ProtectedFieldClassification.Phi, ProtectedFieldStorageKind.Binary);

			foreach (var history in new[] { ("AuditLogs", "Data"), ("DomainEventOutbox", "PayloadJson"), ("DomainEventOutbox", "LastError"), ("WorkflowRuns", "InputPayload"), ("WorkflowRuns", "ErrorMessage"), ("WorkflowRunLogs", "RenderedOutput"), ("WorkflowRunLogs", "ActionResult"), ("WorkflowRunLogs", "ErrorMessage") })
				list.Add(new ProtectedFieldDefinition(history.Item1.ToLowerInvariant() + "." + history.Item2.ToLowerInvariant(), OperationalFamily, history.Item1, history.Item2, ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, Resgrid.Model.Checklists.ReadinessHistoryFields.CatalogVersion));
			// Catalog 15 (checklist outcome Score / Passed / IsFailure) is retired: outcomes are state, not private
			// (2026-10-17). See RetiredCatalogVersions.
			// A mixed table's sealed slot is ProtectedContent (its private members); its Content is plaintext metadata. The slot
			// replaced Content at the same catalog version on 2026-10-17, before any department had enrolled (review §8, option a).
			foreach (var table in Resgrid.Model.Checklists.ChecklistTables.All.Values.Where(Resgrid.Model.Checklists.ChecklistTables.ProtectedContent.Contains))
				list.Add(new ProtectedFieldDefinition(table.ToLowerInvariant() + "." + Resgrid.Model.Checklists.ChecklistTables.SealedColumn(table).ToLowerInvariant(), OperationalFamily, table, Resgrid.Model.Checklists.ChecklistTables.SealedColumn(table), ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, table == Resgrid.Model.Checklists.ChecklistTables.All[typeof(Resgrid.Model.Checklists.ChecklistSchedule)] ? ChecklistScheduleCatalogVersion : ChecklistContentCatalogVersion));
			list.Add(new ProtectedFieldDefinition("checklistcompletionfiles.data", OperationalFamily, "ChecklistCompletionFiles", "Data", ProtectedFieldStorageKind.Binary,
				ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, ChecklistContentCatalogVersion));
			foreach (var table in Resgrid.Model.WorkOrders.WorkOrderTables.All.Values.Where(Resgrid.Model.WorkOrders.WorkOrderTables.ProtectedContent.Contains))
				list.Add(new ProtectedFieldDefinition(table.ToLowerInvariant() + "." + Resgrid.Model.WorkOrders.WorkOrderTables.SealedColumn(table).ToLowerInvariant(), OperationalFamily, table, Resgrid.Model.WorkOrders.WorkOrderTables.SealedColumn(table), ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, Resgrid.Model.WorkOrders.WorkOrderTables.VersionFor(table)));
			list.Add(new ProtectedFieldDefinition("workorderfiles.data", OperationalFamily, "WorkOrderFiles", "Data", ProtectedFieldStorageKind.Binary,
				ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, Resgrid.Model.WorkOrders.WorkOrderTables.CatalogVersion));
			foreach (var table in Resgrid.Model.Inventories.InventoryTables.All.Values.Where(Resgrid.Model.Inventories.InventoryTables.ProtectedContent.Contains))
				list.Add(new ProtectedFieldDefinition(table.ToLowerInvariant() + "." + Resgrid.Model.Inventories.InventoryTables.SealedColumn(table).ToLowerInvariant(), OperationalFamily, table, Resgrid.Model.Inventories.InventoryTables.SealedColumn(table), ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, table switch {
						"RecordInventoryUsages" => Resgrid.Model.Inventories.InventoryTables.UsageCatalogVersion,
						"InventoryCounts" or "InventoryCountItems" or "InventoryAlerts" or "InventoryAlertDeliveries" => Resgrid.Model.Inventories.InventoryTables.OperationsCatalogVersion,
						"InventoryVendors" or "InventoryPurchaseOrders" or "InventoryPurchaseOrderItems" => Resgrid.Model.Inventories.InventoryTables.PurchasingCatalogVersion,
						_ => Resgrid.Model.Inventories.InventoryTables.CatalogVersion }));

			list.Add(new ProtectedFieldDefinition("aigenerations.content", OperationalFamily, "AiGenerations", "Content", ProtectedFieldStorageKind.Text,
				ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, AiGenerationsCatalogVersion));
			list.Add(new ProtectedFieldDefinition("adminassistplans.content", OperationalFamily, "AdminAssistPlans", "Content", ProtectedFieldStorageKind.Text,
				ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, AdminAssistPlansCatalogVersion));
			list.Add(new ProtectedFieldDefinition("adminassistdiagnosticruns.content", OperationalFamily, "AdminAssistDiagnosticRuns", "Content", ProtectedFieldStorageKind.Text,
				ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, AdminAssistDiagnosticsCatalogVersion));

			// Admin Assist Phase 0, registry §4G: review notes and dispatch evidence are protected derived copies.
			foreach (var table in new[] { "AdminAssistFindings", "AdminAssistDispatchTraces" })
				list.Add(new ProtectedFieldDefinition(table.ToLowerInvariant() + ".content", OperationalFamily, table, "Content", ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, 30));

			// Workforce & Business Operations plan, Phase D (catalog 26, registered with M0213/M0214): the free-text and
			// document columns of unit certification records (Operational family, beside UnitLogs) and of certification
			// credit entries (Personnel family). PersonnelCertifications itself stays catalog 6; statuses, dates and the
			// type reference are routing metadata.
			foreach (var (table, column, family, binary) in Resgrid.Model.Certifications.CertificationProtectedFields.All())
			{
				var personnel = family == Resgrid.Model.Certifications.CertificationProtectedFields.PersonnelFamily;
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", personnel ? PersonnelFamily : OperationalFamily, table, column,
					binary ? ProtectedFieldStorageKind.Binary : ProtectedFieldStorageKind.Text, binary ? ProtectedFieldClassification.Pii : ProtectedFieldClassification.Sensitive,
					personnel ? PermissionTypes.ViewProtectedPersonnelData : PermissionTypes.ViewProtectedOperationalData,
					personnel ? PermissionTypes.ViewProtectedPersonnelData : PermissionTypes.EditProtectedCallData,
					Resgrid.Model.Certifications.CertificationProtectedFields.CatalogVersion));
			}
			// Completion pass (catalog 27): the free-text status reason on both certification record tables.
			foreach (var (table, column, family) in Resgrid.Model.Certifications.CertificationProtectedFields.Completion())
			{
				var personnel = family == Resgrid.Model.Certifications.CertificationProtectedFields.PersonnelFamily;
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", personnel ? PersonnelFamily : OperationalFamily, table, column,
					ProtectedFieldStorageKind.Text, ProtectedFieldClassification.Sensitive,
					personnel ? PermissionTypes.ViewProtectedPersonnelData : PermissionTypes.ViewProtectedOperationalData,
					personnel ? PermissionTypes.ViewProtectedPersonnelData : PermissionTypes.EditProtectedCallData,
					Resgrid.Model.Certifications.CertificationProtectedFields.CompletionCatalogVersion));
			}

			// Workforce & Business Operations plan, Phase C (catalog 27): the deployment wrapper's internal notes (Contacts
			// family). Everything a customer receives — invoices, bids, contracts, daily time reports, receipts, manifests,
			// compliance documents, the billing identity — is deliberately NOT cataloged: customers who are not signed in
			// read those documents (PDF, pay page, invoice packet), so they must render whole without a grant.
			foreach (var (table, column, binary) in Resgrid.Model.Invoicing.DeploymentProtectedFields.All())
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", ContactsFamily, table, column,
					binary ? ProtectedFieldStorageKind.Binary : ProtectedFieldStorageKind.Text, ProtectedFieldClassification.Sensitive,
					PermissionTypes.ViewProtectedContactData, PermissionTypes.ViewProtectedContactData, Resgrid.Model.Invoicing.DeploymentProtectedFields.CatalogVersion));

			// Workforce & Business Operations plan, Phase E (catalog 28, registered with M0220–M0224): everything that identifies
			// or prices a person — employer / affiliate / contractor identifiers and addresses, external worker keys, compensation,
			// pay and cost components, approved payroll cost, annual earnings, demographic responses, report snapshots, aggregate
			// rows, remarks and export files (Personnel family). Hours, dates, codes, counts and run totals stay metadata.
			foreach (var (table, column, binary) in Resgrid.Model.Workforce.WorkforceProtectedFields.All())
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", PersonnelFamily, table, column,
					binary ? ProtectedFieldStorageKind.Binary : ProtectedFieldStorageKind.Text, ProtectedFieldClassification.Pii,
					PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData, Resgrid.Model.Workforce.WorkforceProtectedFields.CatalogVersion));

			// Protected Workflows for EHR integration (catalog 29): the subject identifiers identify a person in another
			// system (EHR client id, encounter id), so they are PII in the Calls family.
			list.Add(new ProtectedFieldDefinition("calls.subjectidentifiers", CallsFamily, "Calls", "SubjectIdentifiers",
				ProtectedFieldStorageKind.Text, ProtectedFieldClassification.Pii, PermissionTypes.ViewProtectedCallData,
				PermissionTypes.EditProtectedCallData, SubjectIdentifiersCatalogVersion));

			// Incident Back Office (large-incident plan §15.3a; catalogs 34 LI-A, 35 LI-B, 36 LI-C, registered with M0290-M0296):
			// the fields that identify, locate, price or describe the health of a person, or carry a financial identifier.
			// Statuses, dates, counts, codes and budget-level totals stay operational metadata.
			foreach (var (table, column, classification, family, version) in Resgrid.Model.IncidentLogistics.IncidentBackOfficeProtectedFields.All())
			{
				var (view, edit, familyName) = family switch
				{
					"Personnel" => (PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData, PersonnelFamily),
					"Contacts" => (PermissionTypes.ViewProtectedContactData, PermissionTypes.ViewProtectedContactData, ContactsFamily),
					_ => (PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData, OperationalFamily)
				};
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", familyName, table, column, ProtectedFieldStorageKind.Text,
					Enum.Parse<ProtectedFieldClassification>(classification), view, edit, version));
			}

			// Member wellness WL0 (catalog 37, registered with M0360; protocols-training-knowledge-plan §13b, §25.4 item 4c): the
			// substance, narrative, PPE, decontamination and health details of a member's exposure entry and the screening plan are
			// health data about a member (Personnel family). The member link, call, category, dates and statuses are operational.
			// Who may SEE an entry at all is decided by the wellness tier on top (the member, or the wellness officer role).
			foreach (var (table, column, classification) in Resgrid.Model.WellnessProtectedFields.All())
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", PersonnelFamily, table, column, ProtectedFieldStorageKind.Text,
					Enum.Parse<ProtectedFieldClassification>(classification), PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData,
					Resgrid.Model.WellnessProtectedFields.CatalogVersion));

			// Member wellness WL1 (catalog 38, registered with M0372-M0374; §13b, §25.4 item 4c): the notes of a BBP exposure case, the
			// description, injury, restriction, treatment and clearance notes of an injury, and a medical clearance's restriction detail.
			// Member, call, dates, stage, duty status, clearance status and the OSHA codes are operational. Who may SEE a record at all is
			// decided by the wellness tier on top (the member, the designated officer or the wellness officer role).
			foreach (var (table, column, classification) in Resgrid.Model.MemberHealthProtectedFields.All())
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", PersonnelFamily, table, column, ProtectedFieldStorageKind.Text,
					Enum.Parse<ProtectedFieldClassification>(classification), PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData,
					Resgrid.Model.MemberHealthProtectedFields.CatalogVersion));

			// Protocols + Training/LMS under ADP (catalog 39, round 8, 2026-11-25): only copies of what ADP already protects elsewhere.
			// A call's case record, questionnaire in words and override reason are caller content (Calls family, like NatureOfCall and
			// CallFormData); the determinant stays operational. The external signer of a Records-owned signature (an inspection's
			// occupant representative, a custody transfer's outside party) is Records data (Records family, like RmsInspections.SignatureName),
			// scoped by the request's subject kind so customers, vendors and outside evaluators are never encrypted.
			foreach (var (table, column, classification, family) in Resgrid.Model.ContentProtectedFields.All())
			{
				var calls = family == Resgrid.Model.ContentProtectedFields.CallsFamily;
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", calls ? CallsFamily : RmsProtectedFields.Family, table, column,
					ProtectedFieldStorageKind.Text, Enum.Parse<ProtectedFieldClassification>(classification),
					calls ? PermissionTypes.ViewProtectedCallData : PermissionTypes.ViewProtectedOperationalData,
					PermissionTypes.EditProtectedCallData, Resgrid.Model.ContentProtectedFields.CatalogVersion));
			}

			// Workforce Pro SM10 tasks (catalog 40, M0428; shifts plan §12.5): a task's Content (description, completion, block and cancel
			// notes) and a timeline event's Content (a comment, a return reason) are free text about people, wholly private JSON sealed like a
			// work order's Content. Title, number, category, priority, state, audience, source and dates are operational.
			foreach (var table in Resgrid.Model.DepartmentTasks.WorkforceTables.All.Values.Where(Resgrid.Model.DepartmentTasks.WorkforceTables.ProtectedContent.Contains))
				list.Add(new ProtectedFieldDefinition(table.ToLowerInvariant() + ".content", OperationalFamily, table, "Content", ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData,
					Resgrid.Model.DepartmentTasks.WorkforceTables.TasksCatalogVersion));
			// SM10b (M0431, same catalog 40): a recurrence's Content (the template description) joins through the loop above; a task file is
			// wholly private like a work order's: its name in Content (above) and its bytes here.
			list.Add(new ProtectedFieldDefinition(Resgrid.Model.DepartmentTasks.WorkforceTables.FileDataFieldId, OperationalFamily, "DepartmentTaskFiles", "Data", ProtectedFieldStorageKind.Binary,
				ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedOperationalData, PermissionTypes.EditProtectedCallData,
				Resgrid.Model.DepartmentTasks.WorkforceTables.TasksCatalogVersion));

			// Shifts SM4 time off (catalog 41, M0442; shifts plan §12.5): a request's reason, a decision's note and an attached document's name
			// and base64 content can describe health (Phi-capable, Personnel family). Member, type, dates, hours, state, routing and approvers
			// are operational: they cut the roster, check slot limits and feed timecards.
			foreach (var (table, column, classification) in Resgrid.Model.TimeOffProtectedFields.All())
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", PersonnelFamily, table, column, ProtectedFieldStorageKind.Text,
					Enum.Parse<ProtectedFieldClassification>(classification), PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData,
					Resgrid.Model.TimeOffProtectedFields.CatalogVersion));

			// Shifts SM4 labor rules (catalog 43, M0450; shifts plan §12.5): an override's reason can describe fatigue or health (Phi-capable,
			// Personnel family). Rule, member, subject, measure and who overrode stay operational.
			foreach (var (table, column, classification) in Resgrid.Model.LaborRuleProtectedFields.All())
				list.Add(new ProtectedFieldDefinition($"{table.ToLowerInvariant()}.{column.ToLowerInvariant()}", PersonnelFamily, table, column, ProtectedFieldStorageKind.Text,
					Enum.Parse<ProtectedFieldClassification>(classification), PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData,
					Resgrid.Model.LaborRuleProtectedFields.CatalogVersion));

			// Workforce Pro SM7 time and pay (catalog 42, M0443; shifts plan §12.5): the payroll employee id, timecard review notes, a line's
			// note and amount, a punch's note, a ledger line's reason and payout amount, and an export batch's file are pay data about a person
			// (Personnel family). Member, pay codes, dates, hours, states and findings stay operational: they build and approve the card.
			foreach (var table in Resgrid.Model.WorkforcePay.WorkforcePayTables.ProtectedContent.OrderBy(t => t, StringComparer.Ordinal))
				list.Add(new ProtectedFieldDefinition(table.ToLowerInvariant() + ".content", PersonnelFamily, table, "Content", ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData,
					Resgrid.Model.WorkforcePay.WorkforcePayTables.CatalogVersion));

			// Workforce Pro SM9 labor analytics (catalog 44, M0462; shifts plan §12.5): a budget's amounts are money (Personnel family, as SM7's
			// pay). Its name, period and group stay operational; funding sources, tags and saved report definitions hold no money.
			foreach (var table in Resgrid.Model.LaborAnalytics.LaborAnalyticsTables.ProtectedContent.OrderBy(t => t, StringComparer.Ordinal))
				list.Add(new ProtectedFieldDefinition(table.ToLowerInvariant() + ".content", PersonnelFamily, table, "Content", ProtectedFieldStorageKind.Text,
					ProtectedFieldClassification.Sensitive, PermissionTypes.ViewProtectedPersonnelData, PermissionTypes.ViewProtectedPersonnelData,
					Resgrid.Model.LaborAnalytics.LaborAnalyticsTables.CatalogVersion));
			return list;
		}
	}
}
