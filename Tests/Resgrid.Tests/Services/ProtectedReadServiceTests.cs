using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Model.Checklists;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Attended protected-read pipeline (plan section 7.1): unprotected passthrough, redaction with
	/// machine-readable reasons for every grant failure mode, one batched broker round trip on a
	/// valid grant, and fail-closed behavior on broker faults — a client never sees ciphertext.
	/// </summary>
	[TestFixture]
	public class ProtectedReadServiceTests
	{
		private const int DeptId = 42;
		private const long Epoch = 3;
		private const string UserId = "user-1";

		private X509Certificate2 _certificate;
		private ProtectedDataGrantService _grantService;
		private Mock<IDepartmentDataProtectionService> _dataProtectionService;
		private Mock<IProtectedDataBrokerClient> _brokerClient;
		private ProtectedReadService _service;

		[OneTimeSetUp]
		public void OneTimeSetUp()
		{
			using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
			var request = new CertificateRequest("CN=adp-read-tests", ecdsa, HashAlgorithmName.SHA256);
			_certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
		}

		[OneTimeTearDown]
		public void OneTimeTearDown() => _certificate?.Dispose();

		[SetUp]
		public void SetUp()
		{
			_grantService = new ProtectedDataGrantService(() => _certificate, () => _certificate);

			_dataProtectionService = new Mock<IDepartmentDataProtectionService>();
			_dataProtectionService.Setup(x => x.IsProtectionEnforcedAsync(DeptId)).ReturnsAsync(true);
			_dataProtectionService.Setup(x => x.GetPolicyByDepartmentIdAsync(DeptId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentDataProtectionPolicy { DepartmentId = DeptId, PolicyEpoch = Epoch, CatalogVersion = 1 });

			_brokerClient = new Mock<IProtectedDataBrokerClient>();

			_service = new ProtectedReadService(_dataProtectionService.Object, _grantService, _brokerClient.Object, new ProtectedFieldCatalog());
		}

		private string IssueGrant(string userId = UserId, long epoch = Epoch)
		{
			return _grantService.IssueGrant(new ProtectedDataGrantIssueRequest
			{
				UserId = userId,
				DepartmentId = DeptId,
				PolicyEpoch = epoch,
				WindowMinutes = 15,
				Scopes = new[] { ProtectedDataGrantScopes.Read, ProtectedDataGrantScopes.Write },
				MfaAtUtc = DateTime.UtcNow
			}).Token;
		}

		[Test]
		public async Task Checklist_content_encrypts_and_reseals_after_an_authorized_read_while_outcomes_stay_typed()
		{
			// Score / Passed / IsFailure are outcome state, not private (catalog 15 retired 2026-10-17): they stay in
			// their queryable typed columns through every write and read; only the private members (ProtectedContent) are sealed.
			SetupWriteEnforced();
			_dataProtectionService.Setup(x => x.GetPolicyByDepartmentIdAsync(DeptId, It.IsAny<bool>())).ReturnsAsync(new DepartmentDataProtectionPolicy { DepartmentId = DeptId, PolicyEpoch = Epoch, CatalogVersion = 15 });
			var crypto = new ProtectedFieldCryptoService(); var key = RandomNumberGenerator.GetBytes(32);
			_brokerClient.Setup(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) => new ProtectedDataBrokerResult
				{ Success = true, Items = items.Select(i => new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, Value = crypto.EncryptText(key, 1, i.Value, d, i.FieldId, i.RowKey) }).ToList() });
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) => new ProtectedDataBrokerResult
				{ Success = true, Items = items.Select(i => new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, Value = crypto.DecryptText(key, i.Value, d, i.FieldId, i.RowKey) }).ToList() });
			var row = new ChecklistCompletion { DepartmentId = DeptId, Content = "{\"LocationDescription\":\"Bay 2\"}", ProtectedContent = "SYNTHETIC-PHI-CANARY", Score = 87.25m, Passed = false };
			var grant = IssueGrant();
			var write = await _service.PrepareRecordsEntityWriteAsync(DeptId, row, null, row.Id, ChecklistTables.Fields<ChecklistCompletion>(), () => row.IsProtected = true, grant, UserId, false);
			write.Success.Should().BeTrue(); row.Score.Should().Be(87.25m); row.Passed.Should().BeFalse();
			row.ProtectedContent.Should().StartWith("rgdp:").And.NotContain("SYNTHETIC-PHI-CANARY"); row.Content.Should().Be("{\"LocationDescription\":\"Bay 2\"}");
			row.ProtectedScoreEnvelope.Should().BeNull(); row.ProtectedPassedEnvelope.Should().BeNull();
			var stored = Newtonsoft.Json.JsonConvert.DeserializeObject<ChecklistCompletion>(Newtonsoft.Json.JsonConvert.SerializeObject(row));
			var read = await _service.ResolveRecordsEntitiesForReadAsync(DeptId, new[] { (row, row.Id) }, ChecklistTables.Fields<ChecklistCompletion>(), grant, UserId);
			read.RedactedFields.Should().BeEmpty(); row.ProtectedContent.Should().Be("SYNTHETIC-PHI-CANARY"); row.Score.Should().Be(87.25m); row.Passed.Should().BeFalse();
			row.Passed = true;
			(await _service.PrepareRecordsEntityWriteAsync(DeptId, row, null, row.Id, ChecklistTables.Fields<ChecklistCompletion>(), () => row.IsProtected = true, grant, UserId, false)).Success.Should().BeTrue();
			row.Score.Should().Be(87.25m); row.Passed.Should().BeTrue(); row.ProtectedPassedEnvelope.Should().BeNull();
			crypto.DecryptText(key, row.ProtectedContent, DeptId, "checklistcompletions.protectedcontent", row.Id).Should().Be("SYNTHETIC-PHI-CANARY", "the revealed content is resealed on the next save");
			var denied = await _service.ResolveRecordsEntitiesForReadAsync(DeptId, new[] { (stored, stored.Id) }, ChecklistTables.Fields<ChecklistCompletion>(), null, UserId);
			denied.RedactedFields.Should().BeEquivalentTo(new[] { "checklistcompletions.protectedcontent" });
			stored.ProtectedContent.Should().Be(ProtectedDataEnvelope.RedactionValue); stored.Content.Should().Be("{\"LocationDescription\":\"Bay 2\"}"); stored.Score.Should().Be(87.25m); stored.Passed.Should().BeFalse();
			var item = new ChecklistCompletionItem { DepartmentId = DeptId, Content = "{}", ProtectedContent = "SYNTHETIC-ANSWER", IsFailure = true };
			(await _service.PrepareRecordsEntityWriteAsync(DeptId, item, null, item.Id, ChecklistTables.Fields<ChecklistCompletionItem>(), () => item.IsProtected = true, grant, UserId, false)).Success.Should().BeTrue();
			item.IsFailure.Should().BeTrue(); item.ProtectedIsFailureEnvelope.Should().BeNull(); item.ProtectedContent.Should().NotContain("SYNTHETIC-ANSWER");
			(await _service.ResolveRecordsEntitiesForReadAsync(DeptId, new[] { (item, item.Id) }, ChecklistTables.Fields<ChecklistCompletionItem>(), grant, UserId)).RedactedFields.Should().BeEmpty();
			item.ProtectedContent.Should().Be("SYNTHETIC-ANSWER"); item.IsFailure.Should().BeTrue();
			CryptographicOperations.ZeroMemory(key);
		}

		[TestCase("missing"), TestCase("other-user"), TestCase("revoked")]
		public async Task Checklist_content_cannot_be_revealed_with_invalid_grants_and_outcomes_stay_readable(string reason)
		{
			// The private members (ProtectedContent) are sealed; the metadata in Content needs no grant (review §8).
			var row = new ChecklistCompletion { DepartmentId = DeptId, Content = "{\"LocationDescription\":\"Bay 2\"}", ProtectedContent = "rgdp:1:1:content==", Score = 87.25m, Passed = false };
			var grant = reason == "missing" ? null : IssueGrant(reason == "other-user" ? "different-user" : UserId, reason == "revoked" ? Epoch - 1 : Epoch);
			var result = await _service.ResolveRecordsEntitiesForReadAsync(DeptId, new[] { (row, row.Id) }, ChecklistTables.Fields<ChecklistCompletion>(), grant, UserId);
			result.RedactedFields.Should().BeEquivalentTo(new[] { "checklistcompletions.protectedcontent" }); row.ProtectedContent.Should().Be(ProtectedDataEnvelope.RedactionValue);
			row.Content.Should().Be("{\"LocationDescription\":\"Bay 2\"}", "metadata is readable without a grant");
			row.Score.Should().Be(87.25m, "an outcome is state, readable without a grant"); row.Passed.Should().BeFalse();
			_brokerClient.Verify(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// The call's name and address are operational and stay plaintext (2026-10-17); the enveloped
		// fields are the private ones about the caller and the patient.
		private static Call EnvelopedCall(int callId = 17) => new Call
		{
			CallId = callId,
			DepartmentId = DeptId,
			Number = "C-100",
			Name = "Structure Fire",
			Address = "1 Main St",
			ContactName = "rgdp:1:1:contactname==",
			NatureOfCall = "rgdp:1:1:nature==",
			Notes = "rgdp:1:1:notes==",
			ContactNumber = null
		};

		[Test]
		public async Task Unprotected_department_passes_through_untouched()
		{
			_dataProtectionService.Setup(x => x.IsProtectionEnforcedAsync(DeptId)).ReturnsAsync(false);
			var call = new Call { CallId = 1, Name = "Structure Fire", NatureOfCall = "Smoke showing" };

			var result = await _service.ResolveForReadAsync(DeptId, call, null, UserId);

			result.IsProtected.Should().BeFalse();
			result.ProtectedReason.Should().BeNull();
			result.RedactedFields.Should().BeEmpty();
			result.Call.Name.Should().Be("Structure Fire");
			_brokerClient.Verify(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Missing_grant_redacts_every_enveloped_field_with_step_up_required()
		{
			var call = EnvelopedCall();

			var result = await _service.ResolveForReadAsync(DeptId, call, null, UserId);

			result.IsProtected.Should().BeTrue();
			result.ProtectedReason.Should().Be("step_up_required");
			result.RedactedFields.Should().BeEquivalentTo("calls.contactname", "calls.natureofcall", "calls.notes");
			result.Call.ContactName.Should().Be(ProtectedDataEnvelope.RedactionValue);
			result.Call.NatureOfCall.Should().Be(ProtectedDataEnvelope.RedactionValue);
			result.Call.Notes.Should().Be(ProtectedDataEnvelope.RedactionValue);
			result.Call.Number.Should().Be("C-100", "non-cataloged fields are untouched");
			result.Call.Name.Should().Be("Structure Fire", "the call name is operational and readable without a grant");
			result.Call.Address.Should().Be("1 Main St", "the call address is operational and readable without a grant");
			_brokerClient.Verify(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Revoked_grant_after_epoch_bump_redacts_with_grant_revoked()
		{
			var staleGrant = IssueGrant(epoch: Epoch - 1);

			var result = await _service.ResolveForReadAsync(DeptId, EnvelopedCall(), staleGrant, UserId);

			result.ProtectedReason.Should().Be("grant_revoked");
			result.Call.ContactName.Should().Be(ProtectedDataEnvelope.RedactionValue);
		}

		[Test]
		public async Task Grant_bound_to_another_user_redacts_with_protected_access_denied()
		{
			var foreignGrant = IssueGrant(userId: "someone-else");

			var result = await _service.ResolveForReadAsync(DeptId, EnvelopedCall(), foreignGrant, UserId);

			result.ProtectedReason.Should().Be("protected_access_denied");
			result.Call.ContactName.Should().Be(ProtectedDataEnvelope.RedactionValue);
		}

		[Test]
		public async Task Valid_grant_batches_one_broker_request_and_substitutes_plaintext()
		{
			var calls = new List<Call> { EnvelopedCall(17), EnvelopedCall(18) };
			IReadOnlyList<ProtectedFieldOperationItem> sentItems = null;
			_brokerClient.Setup(x => x.DecryptAsync(DeptId, It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.Callback<int, string, string, IReadOnlyList<ProtectedFieldOperationItem>, CancellationToken>(
					(d, g, r, items, ct) => sentItems = items)
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult
						{
							FieldId = i.FieldId,
							RowKey = i.RowKey,
							Value = $"plain:{i.RowKey}:{i.FieldId}"
						}).ToList()
					});

			var results = await _service.ResolveForReadAsync(DeptId, calls, IssueGrant(), UserId);

			sentItems.Should().HaveCount(6, "three enveloped fields per call, one batch");
			results.Should().OnlyContain(r => r.ProtectedReason == null && r.RedactedFields.Count == 0 && r.IsProtected);
			results[0].Call.ContactName.Should().Be("plain:17:calls.contactname");
			results[1].Call.NatureOfCall.Should().Be("plain:18:calls.natureofcall");
			sentItems.Select(i => i.FieldId).Should().NotContain(new[] { "calls.name", "calls.address" }, "operational fields never reach the broker");
			_brokerClient.Verify(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Broker_fault_redacts_everything_and_never_leaks_ciphertext()
		{
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedDataBrokerResult { Success = false, ErrorCode = "broker_unavailable" });

			var result = await _service.ResolveForReadAsync(DeptId, EnvelopedCall(), IssueGrant(), UserId);

			result.ProtectedReason.Should().Be("broker_unavailable");
			result.Call.ContactName.Should().Be(ProtectedDataEnvelope.RedactionValue);
			result.Call.NatureOfCall.Should().NotStartWith("rgdp:");
			result.Call.Notes.Should().NotStartWith("rgdp:");
		}

		[Test]
		public async Task Per_item_broker_error_redacts_only_that_field()
		{
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => i.FieldId == "calls.notes"
							? new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, ErrorCode = "decrypt_failed" }
							: new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, Value = "plain" }).ToList()
					});

			var result = await _service.ResolveForReadAsync(DeptId, EnvelopedCall(), IssueGrant(), UserId);

			result.Call.ContactName.Should().Be("plain");
			result.Call.Notes.Should().Be(ProtectedDataEnvelope.RedactionValue);
			result.RedactedFields.Should().BeEquivalentTo("calls.notes");
			result.ProtectedReason.Should().Be("broker_unavailable");
		}

		[Test]
		public void Field_accessor_map_covers_every_catalog_v1_calls_column()
		{
			var callsBinding = AdpTableBindings.V1.Single(b => b.TableName == "Calls");
			var boundFieldIds = callsBinding.Columns.Select(c => c.FieldId).ToList();

			ProtectedReadService.CallFieldAccessors.Keys.Should().BeEquivalentTo(boundFieldIds,
				"a catalog binding without a read accessor would silently leak an envelope");
		}

		[Test]
		public void Child_accessor_maps_cover_every_catalog_v1_child_column()
		{
			var notesBinding = AdpTableBindings.V1.Single(b => b.TableName == "CallNotes");
			ProtectedReadService.NoteFieldAccessors.Keys.Should().BeEquivalentTo(notesBinding.Columns.Select(c => c.FieldId));

			var attachmentsBinding = AdpTableBindings.V1.Single(b => b.TableName == "CallAttachments");
			var attachmentAccessorIds = ProtectedReadService.AttachmentFieldAccessors.Keys
				.Concat(new[] { ProtectedReadService.AttachmentDataFieldId });
			attachmentAccessorIds.Should().BeEquivalentTo(attachmentsBinding.Columns.Select(c => c.FieldId));

			var contactsBinding = AdpTableBindings.V1.Single(b => b.TableName == "Contacts");
			var contactAccessorIds = ProtectedReadService.ContactFieldAccessors.Keys
				.Concat(new[] { ProtectedReadService.ContactImageFieldId });
			contactAccessorIds.Should().BeEquivalentTo(contactsBinding.Columns.Select(c => c.FieldId));

			var contactNotesBinding = AdpTableBindings.V1.Single(b => b.TableName == "ContactNotes");
			ProtectedReadService.ContactNoteFieldAccessors.Keys
				.Should().BeEquivalentTo(contactNotesBinding.Columns.Select(c => c.FieldId));

			// Catalog v12: Contacts pre-plans, hazards and site attachments (Contacts plan Phase A).
			var preplansBinding = AdpTableBindings.V1.Single(b => b.TableName == "ContactPreplans");
			ProtectedReadService.ContactPreplanFieldAccessors.Keys
				.Should().BeEquivalentTo(preplansBinding.Columns.Select(c => c.FieldId));

			var hazardsBinding = AdpTableBindings.V1.Single(b => b.TableName == "ContactPreplanHazards");
			ProtectedReadService.ContactPreplanHazardFieldAccessors.Keys
				.Should().BeEquivalentTo(hazardsBinding.Columns.Select(c => c.FieldId));

			var contactAttachmentsBinding = AdpTableBindings.V1.Single(b => b.TableName == "ContactAttachments");
			ProtectedReadService.ContactAttachmentFieldAccessors.Keys
				.Concat(new[] { ProtectedReadService.ContactAttachmentDataFieldId })
				.Should().BeEquivalentTo(contactAttachmentsBinding.Columns.Select(c => c.FieldId));

			var unitStatesBinding = AdpTableBindings.V1.Single(b => b.TableName == "UnitStates");
			ProtectedReadService.UnitStateFieldAccessors.Keys
				.Should().BeEquivalentTo(unitStatesBinding.Columns.Select(c => c.FieldId));

			var udfBinding = AdpTableBindings.V1.Single(b => b.TableName == "UdfFieldValues");
			ProtectedReadService.UdfFieldValueAccessors.Keys
				.Should().BeEquivalentTo(udfBinding.Columns.Select(c => c.FieldId));

			var logsBinding = AdpTableBindings.V1.Single(b => b.TableName == "Logs");
			ProtectedReadService.LogFieldAccessors.Keys
				.Should().BeEquivalentTo(logsBinding.Columns.Select(c => c.FieldId));

			var sensitiveBinding = AdpTableBindings.V1.Single(b => b.TableName == "DepartmentMemberSensitiveData");
			ProtectedReadService.MemberSensitiveDataAccessors.Keys
				.Should().BeEquivalentTo(sensitiveBinding.Columns.Select(c => c.FieldId));

			var emergencyBinding = AdpTableBindings.V1.Single(b => b.TableName == "DepartmentMemberEmergencyContacts");
			ProtectedReadService.MemberEmergencyContactAccessors.Keys
				.Should().BeEquivalentTo(emergencyBinding.Columns.Select(c => c.FieldId));
		}

		/// <summary>
		/// The per-table assertions above enumerate tables by hand, so a NEW binding added without a
		/// read accessor map would slip past them silently — and a bound-but-unreadable column is
		/// exactly how an envelope reaches a client as ciphertext. This pins the whole set: every
		/// bound table either has accessor coverage or is on the explicit exclusion list below.
		/// </summary>
		[Test]
		public void Every_bound_table_either_has_read_accessors_or_is_explicitly_excluded()
		{
			// Migrated (so their columns DO get enveloped) but not read back through this service.
			// Anything added here needs its own safe-display or reveal path before it is read.
			var withoutReadAccessors = Array.Empty<string>();

			var covered = new[]
			{
				"Calls", "CallNotes", "CallAttachments", "Contacts", "ContactNotes",
				"UnitStates", "UdfFieldValues", "Logs", "DepartmentMemberSensitiveData",
				"DepartmentMemberEmergencyContacts", "PersonnelCertifications", "CallLogs", "CallReferences",
				"Messages", "MessageRecipients",
				"ModerationRequests", "ModerationReports", "ModerationActions",
				"ChatMessageFlags", "ChatModerationActions", "ChatExports",
				"UnitLogs", "UserStates", "CalendarItems", "Documents", "DistributionLists",
				// Records (RMS) family, catalog v10: read through the generic Records resolvers behind IRecordsProtectionService.
				// RmsLocations is deliberately absent: an incident's address and position are operational (2026-10-17).
				"RmsOperationalRecordDetails", "RmsNarratives", "RmsSourceFacts", "RmsCasualtyRescues", "RmsExposures",
				"RmsIncidentModules", "RmsIncidentProperties", "RmsIncidentVehicles", "RmsIncidentResources", "RmsRevisions",
				"RmsSubmissions", "RmsSignatures", "RmsEvidenceArtifacts", "RmsDisclosureRequests", "RmsDisclosureProductions",
				"RmsRecordLegalHolds", "RmsRecordAttachments", "RmsExportRuns",
				// Typed values of department definitions, catalog v11: read through the same Records resolvers.
				"RmsRecordValues",
				// Contacts pre-plans, catalog v12 (Contacts plan Phase A).
				"ContactPreplans", "ContactPreplanHazards", "ContactAttachments",
				// Workforce & Business Operations: invoices, receipts, bids, contracts, compliance documents, daily time reports,
				// expenses and attachments are read by customers without a login (pay page, bid e-mail, invoice packet) and are
				// deliberately NOT bound. Only what stays inside the department is:
				// Certifications, catalog v26 (Phase D): read through the generic Records resolvers with CertificationProtectedFields accessors (CertificationService.Protection.cs).
				"UnitCertifications", "PersonnelCertificationCredits",
				// Deployment core, catalog v27 (Phase C): the wrapper's internal notes, read with DeploymentProtectedFields accessors (DeploymentService.Protection.cs).
				"Deployments",
				// Workforce pay data, field costing and California pay data reporting, catalog v28 (Phase E): read with
				// WorkforceProtectedFields accessors through WorkforceProtectionSeam (grant reads and the workforce-costing /
				// pay-data-reporting workload purposes); export bytes use the binary resolver.
				// WorkforceEstablishments and WorkforceWorkers are deliberately absent: addresses, payroll keys and labels are operational (2026-10-17).
				"WorkforceEmployerProfiles", "WorkforceAffiliatedEntities", "WorkforceLaborContractors",
				"EmployeeCompensationProfiles", "EmployeePayComponents", "EmployeeCostComponents", "WorkforceWorkEntries", "WorkforceAnnualPayFacts",
				"FieldCostLines", "PayDataReportingDemographics", "PayDataReportRuns", "PayDataReportEmployeeSnapshots", "PayDataReportRows", "PayDataExportArtifacts",
				// RMS-5 prevention and investigations plus the RMS-4 quality review, catalog v13: read through the generic Records resolvers.
				"RmsOccupancies", "RmsOccupancyHazards", "RmsInspections", "RmsViolations", "RmsPermits", "RmsPlanReviews",
				"RmsInvestigationCases", "RmsInvestigationNotes", "RmsInvestigationEvidence", "RmsInvestigationCustody", "RmsInvestigationReferrals",
				"RmsQualityReviews", "RmsPreventionAttachments",
				// Checklist content uses ChecklistTables.Fields<T>() and the generic resolver (outcomes are plaintext state).
				// Definitions, definition versions and department checklist settings are configuration and unbound (2026-10-17).
				"ChecklistOccurrences", "ChecklistCompletions",
				"ChecklistCompletionItems", "ChecklistCompletionFiles", "ChecklistSchedules",
				// Work-order content uses WorkOrderTables.Fields<T>(); file downloads use the binary resolver. Policies, operation
				// receipts, recurrences and failure intents are configuration and unbound (2026-10-17).
                "WorkOrders", "WorkOrderActivities", "WorkOrderLabors", "WorkOrderParts", "WorkOrderFiles",
                "WorkOrderVendorCharges", "WorkOrderPartMovements",
                "WorkOrderSafetyHolds", "WorkOrderRecurrenceVersions", "WorkOrderMeterReadings", "WorkOrderRecurrenceChanges",
				// Inventory content uses InventoryTables.Fields<T>() through the generic protected resolver. Only the tables that
				// can hold free text about people are bound; catalog items, locations, lots, stock, assets, transfers, kits,
				// count lines and alerts are metadata (2026-10-17).
				"InventoryTransactions", "InventoryOperations",
				"InventoryIssuances", "RecordInventoryUsages",
				"InventoryVendors", "InventoryPurchaseOrders", "InventoryPurchaseOrderItems",
				"InventoryCounts",
				// ReadinessHistoryFields supplies masked audit/run/log views; outbox consumers use the safe routing copy.
				"AuditLogs", "DomainEventOutbox", "WorkflowRuns", "WorkflowRunLogs",
				// Admin Assist content (registry §4G, §4I), each read through the generic Records resolver: findings (catalog v30) by
				// AdminAssistWorklistService, dispatch traces (v30) by AdminAssistDiagnosticSource, shared AI generations (v31) by
				// AdminAssistConversationProtection, diagnostic runs (v32) by AdminAssistDiagnosticProtection and change plans (v33)
				// by AdminAssistPlanProtection.
				"AdminAssistFindings", "AdminAssistDispatchTraces", "AiGenerations", "AdminAssistDiagnosticRuns", "AdminAssistPlans",
				// Member wellness WL0, catalog v37: read through the generic Records resolver with WellnessProtectedFields accessors
				// (MemberWellnessService.RevealAsync); a sealed value the caller cannot reveal shows as REDACTED.
				"RmsResponderExposures", "RmsResponderScreeningFlags",
				// Member wellness WL1, catalog v38: read through the generic Records resolver with MemberHealthProtectedFields accessors
				// (MemberHealthService.RevealAsync); a sealed value the caller cannot reveal shows as REDACTED.
				"RmsExposureIncidents", "RmsMemberInjuries", "RmsMedicalClearances",
				// Protocols + Training/LMS under ADP, catalog v39: a call's protocols ride ResolveForReadAsync(call) and
				// CallProtocolProtection.ResolveAsync; the Records-owned signature names are shown through
				// SignatureRequestSigner.ExternalNameForDisplay (REDACTED without a grant) and never decrypted by the unattended evidence.
				"CallProtocols", "SignatureRequestSigners", "SignatureRecords", "SignatureCaptures",
				// Step-through notes (M0403, catalog v39): read with ContentProtectedFields.StepNotes in ProtocolStepThroughService.RevealNotesAsync.
				"CallProtocolStepNotes",
				// Workforce Pro SM10 tasks (M0428, catalog v40): task and timeline Content use WorkforceTables.Fields<T>() through the
				// generic protected resolver. Categories are configuration and unbound.
				"DepartmentTasks", "DepartmentTaskEvents",
				// Workforce Pro SM11 review comments (catalog v40): ChecklistReviewActions Content through WorkforceTables.Fields<T>().
				"ChecklistReviewActions",
				// Workforce Pro SM10b (M0431, catalog v40): the recurrence's and a file's Content through WorkforceTables.Fields<T>(), a file's
				// Data through ResolveRecordsBinaryForReadAsync (departmenttaskfiles.data) in DepartmentTasksService.GetFileAsync.
				"DepartmentTaskRecurrences", "DepartmentTaskFiles"
			};
			// Incident Back Office, catalogs v34-v36: read through IncidentProtectionSeam with the generated
			// IncidentBackOfficeProtectedFields accessor map of each table (IIncidentLedgerService<T>.GetAsync with reveal).
			covered = covered.Concat(Resgrid.Model.IncidentLogistics.IncidentBackOfficeProtectedFields.All().Select(f => f.Table).Distinct()).ToArray();
			// Shifts SM4 time off, catalog v41: read through the TimeOffProtectedFields accessor map in TimeOffService (approver-only details).
			covered = covered.Concat(Resgrid.Model.TimeOffProtectedFields.All().Select(f => f.Table).Distinct()).ToArray();
			// Workforce Pro SM7 time and pay, catalog v42: wholly private Content through WorkforcePayTables.Fields<T>() in WorkforcePayService
			// (reveal with the grant; pricing, reports and exports through the costing workload purpose). Setup tables are configuration and unbound.
			covered = covered.Concat(Resgrid.Model.WorkforcePay.WorkforcePayTables.ProtectedContent).ToArray();
			// Shifts SM4 labor rules, catalog v43: an override's reason through the LaborRuleProtectedFields.Overrides accessor map in
			// LaborRulesService.RevealAsync (rule set managers, override holders and the member; REDACTED otherwise).
			covered = covered.Concat(Resgrid.Model.LaborRuleProtectedFields.All().Select(f => f.Table).Distinct()).ToArray();
			// Workforce Pro SM9 labor analytics, catalog v44: a budget's wholly private Content through LaborAnalyticsTables.Fields<T>()
			// in LaborAnalyticsService.RevealBudgetsAsync (money readers only; withheld otherwise). Funding sources, tags and saved
			// report definitions are operational and unbound.
			covered = covered.Concat(Resgrid.Model.LaborAnalytics.LaborAnalyticsTables.ProtectedContent).ToArray();

			AdpTableBindings.V1.Select(b => b.TableName)
				.Should().BeEquivalentTo(covered.Concat(withoutReadAccessors),
					"a newly bound table must get a read accessor map (or be deliberately listed as unread)");
		}

		[Test]
		public async Task Contacts_redact_without_a_grant_and_strip_the_enveloped_image()
		{
			var contact = new Contact
			{
				ContactId = "c-1",
				DepartmentId = DeptId,
				FirstName = "rgdp:1:1:first==",
				CellPhoneNumber = "rgdp:1:1:cell==",
				Website = "https://example.org",
				Image = System.Text.Encoding.ASCII.GetBytes("rgdpb:1:1:").Concat(new byte[] { 1, 2 }).ToArray()
			};

			var result = await _service.ResolveContactsForReadAsync(DeptId, new[] { contact }, null, UserId);

			result.IsProtected.Should().BeTrue();
			result.ProtectedReason.Should().Be("step_up_required");
			result.RedactedFields.Should().BeEquivalentTo("contacts.firstname", "contacts.cellphonenumber");
			contact.FirstName.Should().Be(ProtectedDataEnvelope.RedactionValue);
			contact.CellPhoneNumber.Should().Be(ProtectedDataEnvelope.RedactionValue);
			contact.Website.Should().Be("https://example.org", "non-cataloged fields are untouched");
			contact.Image.Should().BeNull("enveloped image bytes must never ride out through a serializer");
		}

		[Test]
		public async Task Contacts_reveal_with_a_valid_grant_in_one_broker_batch()
		{
			var contact = new Contact { ContactId = "c-1", DepartmentId = DeptId, FirstName = "rgdp:1:1:first==", LastName = "rgdp:1:1:last==" };
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult
						{
							FieldId = i.FieldId,
							RowKey = i.RowKey,
							Value = i.FieldId == "contacts.firstname" ? "Jane" : "Smith"
						}).ToList()
					});

			var result = await _service.ResolveContactsForReadAsync(DeptId, new[] { contact }, IssueGrant(), UserId);

			result.ProtectedReason.Should().BeNull();
			contact.FirstName.Should().Be("Jane");
			contact.LastName.Should().Be("Smith");
			_brokerClient.Verify(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Messages_redact_without_a_grant_and_carry_their_recipients_along()
		{
			var message = new Message
			{
				MessageId = 11,
				DepartmentId = DeptId,
				Subject = "rgdp:1:1:subject==",
				Body = "rgdp:1:1:body==",
				MessageRecipients = new List<MessageRecipient>
				{
					new MessageRecipient
					{
						MessageRecipientId = 21,
						DepartmentId = DeptId,
						Response = "rgdp:1:1:response==",
						Latitude = 39.7392m,
						Longitude = -104.9903m
					}
				}
			};

			var result = await _service.ResolveMessagesForReadAsync(DeptId, new[] { message }, null, UserId);

			result.IsProtected.Should().BeTrue();
			result.ProtectedReason.Should().Be("step_up_required");
			message.Subject.Should().Be(ProtectedDataEnvelope.RedactionValue);
			message.Body.Should().Be(ProtectedDataEnvelope.RedactionValue);
			message.MessageRecipients.First().Response.Should().Be(ProtectedDataEnvelope.RedactionValue);
			message.MessageRecipients.First().Latitude.Should().Be(39.7392m, "the reply position is operational and readable without a grant");
			message.MessageRecipients.First().Longitude.Should().Be(-104.9903m);
			result.RedactedFields.Should().Contain("messages.subject").And.Contain("messagerecipients.response");
			result.RedactedFields.Should().NotContain(new[] { "messagerecipients.latitude", "messagerecipients.longitude" });
		}

		[Test]
		public async Task Messages_and_their_recipients_reveal_in_one_broker_batch()
		{
			var message = new Message
			{
				MessageId = 11,
				DepartmentId = DeptId,
				Subject = "rgdp:1:1:subject==",
				Body = "rgdp:1:1:body==",
				MessageRecipients = new List<MessageRecipient>
				{
					new MessageRecipient { MessageRecipientId = 21, DepartmentId = DeptId, Response = "rgdp:1:1:response==" }
				}
			};

			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult
						{
							FieldId = i.FieldId,
							RowKey = i.RowKey,
							Value = i.FieldId == "messages.subject" ? "Shift swap"
								: i.FieldId == "messages.body" ? "Can you cover Saturday?"
								: "YES"
						}).ToList()
					});

			var result = await _service.ResolveMessagesForReadAsync(DeptId, new[] { message }, IssueGrant(), UserId);

			result.ProtectedReason.Should().BeNull();
			message.Subject.Should().Be("Shift swap");
			message.Body.Should().Be("Can you cover Saturday?");
			message.MessageRecipients.First().Response.Should().Be("YES");
			_brokerClient.Verify(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Once,
				"the conversation resolves in one round trip, not one call per row");
		}

		// â”€â”€ protected writes â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

		[Test]
		public async Task A_message_write_envelopes_the_subject_and_the_body()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();

			var message = new Message { MessageId = 11, DepartmentId = DeptId, Subject = "Shift swap", Body = "Saturday?" };

			var result = await _service.PrepareMessageWriteAsync(DeptId, message, null, null, workloadCaller: true);

			result.Success.Should().BeTrue();
			result.Changed.Should().BeTrue();
			message.Subject.Should().Be("rgdp:1:1:messages.subject==");
			message.Body.Should().Be("rgdp:1:1:messages.body==");
		}

		[Test]
		public async Task A_recipient_write_seals_the_text_and_leaves_the_coordinates_typed()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();

			var recipient = new MessageRecipient
			{
				MessageRecipientId = 21,
				DepartmentId = DeptId,
				Response = "YES",
				Note = "Running 10 minutes late",
				PromptMetadata = "calendar-rsvp:5",
				Latitude = 39.7392m,
				Longitude = -104.9903m
			};

			var result = await _service.PrepareMessageRecipientWriteAsync(DeptId, recipient, null, null, workloadCaller: true);

			result.Success.Should().BeTrue();
			recipient.Response.Should().Be("rgdp:1:1:messagerecipients.response==");
			recipient.Latitude.Should().Be(39.7392m, "the reply position is operational and stays in its typed column (2026-10-17)");
			recipient.Longitude.Should().Be(-104.9903m);
			recipient.ProtectedLatitudeEnvelope.Should().BeNull("no companion envelope is written for an operational coordinate");
			recipient.ProtectedLongitudeEnvelope.Should().BeNull();
			recipient.IsProtected.Should().BeTrue();
			recipient.Note.Should().Be("rgdp:1:1:messagerecipients.note==", "the note is cataloged with the rest of the message family");
			recipient.PromptMetadata.Should().Be("calendar-rsvp:5",
				"the prompt token is read by grantless paths and is deliberately never cataloged");
		}

		private void SetupWriteEnforced(bool enforced = true)
		{
			_dataProtectionService.Setup(x => x.ShouldEncryptNewWritesAsync(DeptId)).ReturnsAsync(enforced);
		}

		private void SetupEncryptEcho()
		{
			_brokerClient.Setup(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult
						{
							FieldId = i.FieldId,
							RowKey = i.RowKey,
							Value = i.IsBinary
								? Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("rgdpb:1:1:").Concat(new byte[] { 5 }).ToArray())
								: $"rgdp:1:1:{i.FieldId}=="
						}).ToList()
					});
		}

		[Test]
		public async Task Write_passes_through_when_the_department_is_not_in_an_encrypt_state()
		{
			SetupWriteEnforced(false);
			var call = new Call { CallId = 17, DepartmentId = DeptId, Name = "Structure Fire" };

			var result = await _service.PrepareCallWriteAsync(DeptId, call, null, null, UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			result.IsProtected.Should().BeFalse();
			call.Name.Should().Be("Structure Fire");
		}

		[Test]
		public async Task Attended_write_without_a_grant_is_blocked_before_any_broker_call()
		{
			SetupWriteEnforced();
			var call = new Call { CallId = 17, DepartmentId = DeptId, Name = "Structure Fire", NatureOfCall = "Smoke showing" };

			var result = await _service.PrepareCallWriteAsync(DeptId, call, null, null, UserId, workloadCaller: false);

			result.Success.Should().BeFalse();
			result.Reason.Should().Be("step_up_required");
			call.NatureOfCall.Should().Be("Smoke showing", "a blocked write must not half-mutate the entity");
			call.Name.Should().Be("Structure Fire");
			_brokerClient.Verify(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Attended_write_with_a_valid_grant_envelopes_every_cataloged_field_in_one_batch()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			var call = new Call { CallId = 17, DepartmentId = DeptId, Number = "C-100", Name = "Structure Fire", Type = "FIRE", Address = "1 Main St", ContactName = "Pat Caller", NatureOfCall = "Smoke showing" };

			var result = await _service.PrepareCallWriteAsync(DeptId, call, null, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			result.IsProtected.Should().BeTrue();
			call.ContactName.Should().Be("rgdp:1:1:calls.contactname==");
			call.NatureOfCall.Should().Be("rgdp:1:1:calls.natureofcall==");
			call.Number.Should().Be("C-100", "non-cataloged fields are untouched");
			call.Name.Should().Be("Structure Fire", "the call name is operational and stays plaintext");
			call.Type.Should().Be("FIRE", "the call type is operational and stays plaintext");
			call.Address.Should().Be("1 Main St", "the call address is operational and stays plaintext");
			_brokerClient.Verify(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Workload_write_encrypts_without_a_grant_through_the_workload_lane()
		{
			SetupWriteEnforced();
			string sentGrant = "unset";
			_brokerClient.Setup(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.Callback<int, string, string, IReadOnlyList<ProtectedFieldOperationItem>, CancellationToken>(
					(d, g, r, items, ct) => sentGrant = g)
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, Value = "rgdp:1:1:x==" }).ToList()
					});
			var call = new Call { CallId = 17, DepartmentId = DeptId, Name = "Text-to-call import", NatureOfCall = "Caller reports smoke" };

			var result = await _service.PrepareCallWriteAsync(DeptId, call, null, null, UserId, workloadCaller: true);

			result.Success.Should().BeTrue();
			sentGrant.Should().BeNull("the workload lane sends no grant");
			call.NatureOfCall.Should().StartWith("rgdp:");
			call.Name.Should().Be("Text-to-call import");
		}

		[Test]
		public async Task Redacted_sentinel_on_an_edit_restores_the_stored_envelope()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			var stored = new Call { CallId = 17, ContactName = "rgdp:1:1:storedcontact==", NatureOfCall = "rgdp:1:1:storednature==" };
			var edited = new Call
			{
				CallId = 17,
				DepartmentId = DeptId,
				ContactName = ProtectedDataEnvelope.RedactionValue,
				NatureOfCall = "Updated nature"
			};

			var result = await _service.PrepareCallWriteAsync(DeptId, edited, stored, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			edited.ContactName.Should().Be("rgdp:1:1:storedcontact==", "REDACTED means unchanged — the stored envelope survives");
			edited.NatureOfCall.Should().Be("rgdp:1:1:calls.natureofcall==", "genuinely changed fields encrypt");
		}

		[Test]
		public async Task Redacted_sentinel_without_a_stored_row_is_neutralized_not_stored()
		{
			SetupWriteEnforced();
			IReadOnlyList<ProtectedFieldOperationItem> sentItems = null;
			_brokerClient.Setup(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.Callback<int, string, string, IReadOnlyList<ProtectedFieldOperationItem>, CancellationToken>(
					(d, g, r, items, ct) => sentItems = items)
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, Value = $"rgdp:1:1:{i.FieldId}==" }).ToList()
					});
			var call = new Call
			{
				CallId = 17,
				DepartmentId = DeptId,
				ContactName = ProtectedDataEnvelope.RedactionValue,
				NatureOfCall = "Smoke showing"
			};

			var result = await _service.PrepareCallWriteAsync(DeptId, call, null, null, UserId, workloadCaller: true);

			result.Success.Should().BeTrue();
			sentItems.Select(i => i.FieldId).Should().BeEquivalentTo(new[] { "calls.natureofcall" },
				"the placeholder must never be enveloped — that would destroy the original");

			// And it must not survive as the literal word either. These nets run AFTER the row was
			// saved, so leaving "REDACTED" in the field means it is what sits in the database, and a
			// later save encrypts it and makes the loss permanent. With no stored row there is
			// nothing to restore, so the honest outcome is an empty field.
			call.ContactName.Should().BeNull("with nothing to restore, the placeholder is cleared rather than stored");
		}

		[Test]
		public async Task Fields_added_after_the_departments_pinned_catalog_version_are_not_encrypted()
		{
			SetupWriteEnforced();
			IReadOnlyList<ProtectedFieldOperationItem> sentItems = null;
			_brokerClient.Setup(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.Callback<int, string, string, IReadOnlyList<ProtectedFieldOperationItem>, CancellationToken>(
					(d, g, r, items, ct) => sentItems = items)
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, Value = $"rgdp:1:1:{i.FieldId}==" }).ToList()
					});

			// The department is stamped at catalog v0 — it owns nothing yet, so no cataloged field
			// may be encrypted under its (older) AAD until an upgrade sweeps it.
			_dataProtectionService.Setup(x => x.GetPolicyByDepartmentIdAsync(DeptId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentDataProtectionPolicy { DepartmentId = DeptId, PolicyEpoch = Epoch, CatalogVersion = 0 });

			var call = new Call { CallId = 17, DepartmentId = DeptId, NatureOfCall = "Smoke showing" };

			var result = await _service.PrepareCallWriteAsync(DeptId, call, null, null, UserId, workloadCaller: true);

			result.Success.Should().BeTrue("an unowned field is skipped, not a blocked write");
			result.Changed.Should().BeFalse();
			call.NatureOfCall.Should().Be("Smoke showing", "the value stays plaintext for the upgrade sweep to pick up");
			sentItems.Should().BeNull("nothing reaches the broker");
		}

		[Test]
		public async Task Fields_at_or_below_the_pinned_catalog_version_still_encrypt()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			_dataProtectionService.Setup(x => x.GetPolicyByDepartmentIdAsync(DeptId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentDataProtectionPolicy { DepartmentId = DeptId, PolicyEpoch = Epoch, CatalogVersion = 1 });

			var call = new Call { CallId = 17, DepartmentId = DeptId, NatureOfCall = "Smoke showing" };

			var result = await _service.PrepareCallWriteAsync(DeptId, call, null, null, UserId, workloadCaller: true);

			result.Success.Should().BeTrue();
			result.Changed.Should().BeTrue();
			call.NatureOfCall.Should().Be("rgdp:1:1:calls.natureofcall==");
		}

		/// <summary>
		/// Stamps the department at the CURRENT catalog version — catalog-v2 fields are only written
		/// for a department that has taken the upgrade (EncryptSlotsAsync skips fields the department
		/// does not yet own), so the operational-family write tests must model an upgraded tenant.
		/// </summary>
		[Test]
		public async Task Certifications_redact_without_a_grant_and_strip_the_enveloped_document()
		{
			var certification = new PersonnelCertification
			{
				PersonnelCertificationId = 9,
				DepartmentId = DeptId,
				Name = "EMT-B",
				Number = "rgdp:1:1:number==",
				Filetype = "application/pdf",
				Data = System.Text.Encoding.ASCII.GetBytes("rgdpb:1:1:").Concat(new byte[] { 1, 2 }).ToArray()
			};

			var result = await _service.ResolveCertificationsForReadAsync(DeptId, new[] { certification }, null, UserId);

			result.IsProtected.Should().BeTrue();
			result.ProtectedReason.Should().Be("step_up_required");
			certification.Number.Should().Be(ProtectedDataEnvelope.RedactionValue);
			certification.Name.Should().Be("EMT-B", "the qualification name is operational (qualification-based dispatch reads it)");
			result.RedactedFields.Should().NotContain("personnelcertifications.name");
			certification.Data.Should().BeNull("enveloped document bytes must never ride out through a serializer");

			// Filetype is not cataloged, and the list view uses it to decide whether a document
			// exists — concealing a file must not look like deleting it.
			certification.Filetype.Should().Be("application/pdf");
		}

		[Test]
		public async Task Certification_document_decrypts_only_when_a_caller_opts_into_the_payload()
		{
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult
						{
							FieldId = i.FieldId,
							RowKey = i.RowKey,
							Value = i.IsBinary ? Convert.ToBase64String(new byte[] { 7, 7 }) : "plain"
						}).ToList()
					});

			var certification = new PersonnelCertification
			{
				PersonnelCertificationId = 9,
				DepartmentId = DeptId,
				Number = "rgdp:1:1:number==",
				Data = System.Text.Encoding.ASCII.GetBytes("rgdpb:1:1:").Concat(new byte[] { 1, 2 }).ToArray()
			};

			await _service.ResolveCertificationsForReadAsync(DeptId, new[] { certification }, IssueGrant(), UserId,
				includeData: true);

			certification.Number.Should().Be("plain");
			certification.Data.Should().Equal(new byte[] { 7, 7 });
		}

		[Test]
		public async Task Certification_write_envelopes_the_private_text_and_the_document_and_leaves_the_metadata_plaintext()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();

			var certification = new PersonnelCertification
			{
				PersonnelCertificationId = 12,
				DepartmentId = DeptId,
				Name = "EMT-B",
				Type = "Medical",
				Area = "State",
				Number = "A-4471",
				IssuedBy = "State Board",
				Filename = "card.pdf",
				Data = new byte[] { 9, 9, 9 }
			};

			var result = await _service.PrepareCertificationWriteAsync(DeptId, certification, null, IssueGrant(), UserId,
				workloadCaller: false);

			result.Success.Should().BeTrue();
			result.Changed.Should().BeTrue();
			certification.Number.Should().StartWith("rgdp:");
			certification.Filename.Should().StartWith("rgdp:");
			// Name, type, area and issuer are qualification metadata (2026-10-17).
			certification.Name.Should().Be("EMT-B");
			certification.Type.Should().Be("Medical");
			certification.Area.Should().Be("State");
			certification.IssuedBy.Should().Be("State Board");
			System.Text.Encoding.ASCII.GetString(certification.Data).Should().StartWith("rgdpb:");
			certification.IsProtected.Should().BeTrue();
		}

		[Test]
		public async Task Certification_write_restores_a_redacted_field_from_the_stored_row()
		{
			// An admin editing a member's certification without a grant posts back the placeholder.
			// Encrypting the literal "REDACTED" would destroy the member's licence number.
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();

			var stored = new PersonnelCertification
			{
				PersonnelCertificationId = 12,
				DepartmentId = DeptId,
				Number = "rgdp:1:1:stored-number==",
				Data = System.Text.Encoding.ASCII.GetBytes("rgdpb:1:1:").Concat(new byte[] { 4 }).ToArray()
			};

			var edited = new PersonnelCertification
			{
				PersonnelCertificationId = 12,
				DepartmentId = DeptId,
				Name = "EMT-P",
				Number = ProtectedDataEnvelope.RedactionValue,
				Filename = "renewed-card.pdf",
				Data = null
			};

			var result = await _service.PrepareCertificationWriteAsync(DeptId, edited, stored, IssueGrant(), UserId,
				workloadCaller: false);

			result.Success.Should().BeTrue();
			edited.Number.Should().Be("rgdp:1:1:stored-number==", "the sentinel restores the stored envelope");
			edited.Filename.Should().StartWith("rgdp:", "a genuinely edited field is still encrypted");
			edited.Name.Should().Be("EMT-P", "the qualification name is operational and stays plaintext");

			// No new upload means keep the stored document, not delete it.
			edited.Data.Should().Equal(stored.Data);
		}

		[Test]
		public async Task Certifications_are_skipped_by_a_department_pinned_below_catalog_v6()
		{
			// The department has not been swept for v6 yet, so its certification columns are still
			// plaintext by design — encrypting them now would leave rows the sweep never migrated.
			SetupWriteEnforced();
			SetupEncryptEcho();
			_dataProtectionService.Setup(x => x.GetPolicyByDepartmentIdAsync(DeptId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentDataProtectionPolicy
				{
					DepartmentId = DeptId,
					PolicyEpoch = Epoch,
					CatalogVersion = 5
				});

			var certification = new PersonnelCertification
			{
				PersonnelCertificationId = 12,
				DepartmentId = DeptId,
				Number = "A-4471"
			};

			var result = await _service.PrepareCertificationWriteAsync(DeptId, certification, null, IssueGrant(), UserId,
				workloadCaller: false);

			result.Success.Should().BeTrue();
			certification.Number.Should().Be("A-4471", "a field the department does not own yet stays plaintext");

			// The row marker still goes on, and that is correct: it means "this row has protected
			// values", not "this row is fully swept". The bulk sweep selects by department and pk
			// cursor rather than by the marker, so the catalog upgrade still revisits this row and
			// encrypts the v6 columns then.
			certification.IsProtected.Should().BeTrue();
		}

		[Test]
		public async Task Call_log_narratives_redact_without_a_grant()
		{
			// CallLogs is a different table and entity from the Log family — both call their text
			// column Narrative, and only the Log family had a read path. These rows were being
			// enveloped by the sweep and then rendered raw by the call export and the logs index.
			var log = new CallLog
			{
				CallLogId = 4,
				DepartmentId = DeptId,
				CallId = 9,
				Narrative = "rgdp:1:1:narrative=="
			};

			var result = await _service.ResolveCallLogsForReadAsync(DeptId, new[] { log }, null, UserId);

			result.IsProtected.Should().BeTrue();
			result.ProtectedReason.Should().Be("step_up_required");
			log.Narrative.Should().Be(ProtectedDataEnvelope.RedactionValue);
		}

		[Test]
		public async Task Call_log_write_envelopes_the_narrative()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();

			var log = new CallLog
			{
				CallLogId = 4,
				DepartmentId = DeptId,
				CallId = 9,
				Narrative = "Engine 1 arrived on scene"
			};

			var result = await _service.PrepareCallLogWriteAsync(DeptId, log, IssueGrant(), UserId,
				workloadCaller: false);

			result.Success.Should().BeTrue();
			result.Changed.Should().BeTrue();
			log.Narrative.Should().StartWith("rgdp:");
		}

		[Test]
		public async Task Certification_sentinel_restore_reports_changed_so_the_caller_re_persists()
		{
			// The restore mutates the entity without producing a broker slot, so nothing else would
			// set Changed. CertificationService re-saves only on Changed, so without this the row
			// keeps the literal REDACTED placeholder and the member's licence number is gone.
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();

			var stored = new PersonnelCertification
			{
				PersonnelCertificationId = 21,
				DepartmentId = DeptId,
				Filename = "rgdp:1:1:stored-filename==",
				Number = "rgdp:1:1:stored-number=="
			};

			// Every cataloged field comes back as the sentinel, so there is nothing left to encrypt.
			var edited = new PersonnelCertification
			{
				PersonnelCertificationId = 21,
				DepartmentId = DeptId,
				Filename = ProtectedDataEnvelope.RedactionValue,
				Number = ProtectedDataEnvelope.RedactionValue
			};

			var result = await _service.PrepareCertificationWriteAsync(DeptId, edited, stored, IssueGrant(), UserId,
				workloadCaller: false);

			result.Success.Should().BeTrue();
			result.Changed.Should().BeTrue("a restore with no encryption still has to be persisted");
			edited.Filename.Should().Be("rgdp:1:1:stored-filename==");
			edited.Number.Should().Be("rgdp:1:1:stored-number==");
		}

		/// <summary>
		/// The sentinel has destroyed data four times in this codebase — member addresses, emergency
		/// contacts, UDF values and certifications — because nine of the twelve write paths only
		/// refused to ENCRYPT it and let the literal word stay in the row the service had already
		/// saved. This pins the policy centrally so a new write path inherits it.
		/// </summary>
		[Test]
		public async Task No_write_path_persists_the_literal_placeholder()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();

			var note = new CallNote { CallNoteId = 3, Note = ProtectedDataEnvelope.RedactionValue };
			await _service.PrepareCallNoteWriteAsync(DeptId, note, IssueGrant(), UserId, workloadCaller: false);
			note.Note.Should().BeNull("a call note has no stored row to restore from, so the placeholder is cleared");

			var log = new Log { LogId = 4, Narrative = ProtectedDataEnvelope.RedactionValue };
			await _service.PrepareLogWriteAsync(DeptId, log, IssueGrant(), UserId, workloadCaller: false);
			log.Narrative.Should().BeNull();

			var state = new UnitState { UnitStateId = 5, Note = ProtectedDataEnvelope.RedactionValue };
			await _service.PrepareUnitStateWriteAsync(DeptId, state, IssueGrant(), UserId, workloadCaller: false);
			state.Note.Should().BeNull();

			var contact = new DepartmentMemberEmergencyContact
			{
				DepartmentMemberEmergencyContactId = 6,
				DepartmentId = DeptId,
				Name = ProtectedDataEnvelope.RedactionValue
			};
			await _service.PrepareMemberEmergencyContactWriteAsync(DeptId, contact, null, IssueGrant(), UserId,
				workloadCaller: false);
			contact.Name.Should().BeNull();
		}

		[Test]
		public async Task A_neutralized_sentinel_reports_changed_so_the_row_is_re_persisted()
		{
			// Nothing reaches the broker, so Changed would otherwise stay false and the caller would
			// leave the placeholder sitting in the database.
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();

			var note = new CallNote { CallNoteId = 8, Note = ProtectedDataEnvelope.RedactionValue };

			var result = await _service.PrepareCallNoteWriteAsync(DeptId, note, IssueGrant(), UserId,
				workloadCaller: false);

			result.Success.Should().BeTrue();
			result.Changed.Should().BeTrue();
		}

		private void SetupCurrentCatalogVersion()
		{
			_dataProtectionService.Setup(x => x.GetPolicyByDepartmentIdAsync(DeptId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentDataProtectionPolicy
				{
					DepartmentId = DeptId,
					PolicyEpoch = Epoch,
					CatalogVersion = new ProtectedFieldCatalog().Version
				});
		}

		[Test]
		public async Task Unit_state_write_seals_the_note_and_leaves_the_position_plaintext()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();
			var state = new UnitState
			{
				UnitStateId = 55,
				UnitId = 7,
				Note = "Crew of 3, air packs on",
				GeoLocationData = "39.19,-119.76",
				Latitude = 39.19m,
				Longitude = -119.76m
			};

			var result = await _service.PrepareUnitStateWriteAsync(DeptId, state, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			state.IsProtected.Should().BeTrue();
			state.Note.Should().Be("rgdp:1:1:unitstates.note==");
			// Where a unit filed its status from is operational (closest unit, maps) and stays plaintext (2026-10-17).
			state.GeoLocationData.Should().Be("39.19,-119.76");
			state.Latitude.Should().Be(39.19m, "the typed coordinate survives a protected write unchanged");
			state.Longitude.Should().Be(-119.76m);
			state.ProtectedLatitudeEnvelope.Should().BeNull("no companion envelope is written for an operational coordinate");
			state.ProtectedLongitudeEnvelope.Should().BeNull();
		}

		[Test]
		public async Task Unit_state_read_reveals_the_note_and_passes_the_typed_coordinates_through()
		{
			var state = new UnitState
			{
				UnitStateId = 55,
				UnitId = 7,
				Note = "rgdp:1:1:note==",
				GeoLocationData = "39.19,-119.76",
				Latitude = 39.19m,
				Longitude = -119.76m
			};
			IReadOnlyList<ProtectedFieldOperationItem> sentItems = null;
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult
						{
							FieldId = i.FieldId,
							RowKey = i.RowKey,
							Value = "Crew of 3, air packs on"
						}).ToList()
					})
				.Callback<int, string, string, IReadOnlyList<ProtectedFieldOperationItem>, CancellationToken>((d, g, r, items, ct) => sentItems = items);

			var result = await _service.ResolveUnitStatesForReadAsync(DeptId, new[] { state }, IssueGrant(), UserId);

			result.IsProtected.Should().BeTrue();
			state.Note.Should().Be("Crew of 3, air packs on");
			sentItems.Select(i => i.FieldId).Should().BeEquivalentTo(new[] { "unitstates.note" }, "only the note is private");
			state.GeoLocationData.Should().Be("39.19,-119.76");
			state.Latitude.Should().Be(39.19m, "the coordinate is stored plaintext and never round-trips the broker");
			state.Longitude.Should().Be(-119.76m);
		}

		[Test]
		public async Task Unit_state_read_without_a_grant_redacts_the_note_and_keeps_the_position_readable()
		{
			var state = new UnitState
			{
				UnitStateId = 55,
				UnitId = 7,
				Note = "rgdp:1:1:note==",
				GeoLocationData = "39.19,-119.76",
				Latitude = 39.19m,
				Longitude = -119.76m
			};

			var result = await _service.ResolveUnitStatesForReadAsync(DeptId, new[] { state }, null, UserId);

			result.ProtectedReason.Should().Be("step_up_required");
			state.Note.Should().Be(ProtectedDataEnvelope.RedactionValue);
			state.GeoLocationData.Should().Be("39.19,-119.76", "the position is operational and readable without a grant");
			state.Latitude.Should().Be(39.19m);
			state.Longitude.Should().Be(-119.76m);
			result.RedactedFields.Should().BeEquivalentTo(new[] { "unitstates.note" });
		}

		[Test]
		public async Task Udf_field_value_round_trips_through_the_protected_pipeline()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();
			var value = new UdfFieldValue { UdfFieldValueId = "udf-value-1", UdfFieldId = "f1", Value = "Patient is diabetic" };

			var write = await _service.PrepareUdfFieldValueWriteAsync(DeptId, value, IssueGrant(), UserId, workloadCaller: false);

			write.Success.Should().BeTrue();
			value.Value.Should().Be("rgdp:1:1:udffieldvalues.value==");

			var read = await _service.ResolveUdfFieldValuesForReadAsync(DeptId, new[] { value }, null, UserId);

			read.ProtectedReason.Should().Be("step_up_required");
			value.Value.Should().Be(ProtectedDataEnvelope.RedactionValue, "no grant means the placeholder, never ciphertext");
		}

		[Test]
		public async Task Incident_log_round_trips_through_the_protected_pipeline()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();
			var log = new Log
			{
				LogId = 88,
				DepartmentId = DeptId,
				Narrative = "Patient extricated at 0412",
				BodyLocation = "Second floor bedroom",
				ContactNumber = "555-0100"
			};

			var write = await _service.PrepareLogWriteAsync(DeptId, log, IssueGrant(), UserId, workloadCaller: false);

			write.Success.Should().BeTrue();
			log.Narrative.Should().Be("rgdp:1:1:logs.narrative==");
			log.BodyLocation.Should().Be("rgdp:1:1:logs.bodylocation==");
			log.ContactNumber.Should().Be("rgdp:1:1:logs.contactnumber==");

			var read = await _service.ResolveLogsForReadAsync(DeptId, new[] { log }, null, UserId);

			read.ProtectedReason.Should().Be("step_up_required");
			log.Narrative.Should().Be(ProtectedDataEnvelope.RedactionValue, "no grant means the placeholder, never ciphertext");
			read.RedactedFields.Should().Contain("logs.bodylocation");
		}

		[Test]
		public async Task Member_addresses_are_protected_as_a_unit()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			SetupCurrentCatalogVersion();
			var data = new DepartmentMemberSensitiveData
			{
				DepartmentMemberSensitiveDataId = 12,
				DepartmentId = DeptId,
				UserId = "user-1",
				HomeAddress1 = "12 Elm Street",
				HomeCity = "Carson City",
				HomeState = "NV",
				HomePostalCode = "89701",
				HomeCountry = "United States"
			};

			var result = await _service.PrepareMemberSensitiveDataWriteAsync(DeptId, data, null, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();

			// Every component, not just the street line: a city/state/postal left in the clear
			// re-identifies a member in a small department.
			data.HomeAddress1.Should().Be("rgdp:1:1:departmentmembersensitivedata.homeaddress1==");
			data.HomeCity.Should().Be("rgdp:1:1:departmentmembersensitivedata.homecity==");
			data.HomeState.Should().Be("rgdp:1:1:departmentmembersensitivedata.homestate==");
			data.HomePostalCode.Should().Be("rgdp:1:1:departmentmembersensitivedata.homepostalcode==");
			data.HomeCountry.Should().Be("rgdp:1:1:departmentmembersensitivedata.homecountry==");
		}

		[Test]
		public async Task Member_address_read_without_a_grant_redacts_every_component()
		{
			var data = new DepartmentMemberSensitiveData
			{
				DepartmentMemberSensitiveDataId = 12,
				DepartmentId = DeptId,
				UserId = "user-1",
				HomeAddress1 = "rgdp:1:1:street==",
				HomeCity = "rgdp:1:1:city==",
				MailingPostalCode = "rgdp:1:1:zip=="
			};

			var result = await _service.ResolveMemberSensitiveDataForReadAsync(DeptId, new[] { data }, null, UserId);

			result.ProtectedReason.Should().Be("step_up_required");
			data.HomeAddress1.Should().Be(ProtectedDataEnvelope.RedactionValue);
			data.HomeCity.Should().Be(ProtectedDataEnvelope.RedactionValue);
			data.MailingPostalCode.Should().Be(ProtectedDataEnvelope.RedactionValue);
		}

		[Test]
		public async Task Broker_fault_blocks_the_write_and_applies_nothing()
		{
			SetupWriteEnforced();
			_brokerClient.Setup(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedDataBrokerResult { Success = false, ErrorCode = "broker_unavailable" });
			var call = new Call { CallId = 17, DepartmentId = DeptId, Name = "Structure Fire", NatureOfCall = "Smoke showing", ContactName = "Pat Caller" };

			var result = await _service.PrepareCallWriteAsync(DeptId, call, null, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeFalse();
			result.Reason.Should().Be("broker_unavailable");
			call.NatureOfCall.Should().Be("Smoke showing", "all-or-nothing: nothing applies on failure");
			call.ContactName.Should().Be("Pat Caller");
		}

		[Test]
		public async Task Note_write_seals_the_text_and_leaves_the_coordinates_typed()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			var note = new CallNote { CallNoteId = 7, CallId = 17, Note = "Occupant on O2", Latitude = 39.19m, Longitude = -119.76m };

			var result = await _service.PrepareCallNoteWriteAsync(DeptId, note, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			note.IsProtected.Should().BeTrue();
			note.Note.Should().Be("rgdp:1:1:callnotes.note==");
			// Where a note was made is the member's position: operational, plaintext (2026-10-17).
			note.Latitude.Should().Be(39.19m, "the typed coordinate survives a protected write unchanged");
			note.Longitude.Should().Be(-119.76m);
			note.ProtectedLatitudeEnvelope.Should().BeNull("no companion envelope is written for an operational coordinate");
			note.ProtectedLongitudeEnvelope.Should().BeNull();
		}

		[Test]
		public async Task Attachment_write_encrypts_the_binary_payload_too()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			var attachment = new CallAttachment
			{
				CallAttachmentId = 9,
				CallId = 17,
				FileName = "photo.png",
				Data = new byte[] { 1, 2, 3 }
			};

			var result = await _service.PrepareCallAttachmentWriteAsync(DeptId, attachment, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			attachment.IsProtected.Should().BeTrue();
			attachment.FileName.Should().StartWith("rgdp:");
			System.Text.Encoding.ASCII.GetString(attachment.Data, 0, 6).Should().Be("rgdpb:");
		}

		[Test]
		public async Task Write_preflight_blocks_attended_callers_without_a_grant_and_passes_workload_callers()
		{
			SetupWriteEnforced();

			var attended = await _service.PreflightWriteAsync(DeptId, null, UserId, workloadCaller: false);
			attended.Success.Should().BeFalse();
			attended.Reason.Should().Be("step_up_required");

			var workload = await _service.PreflightWriteAsync(DeptId, null, UserId, workloadCaller: true);
			workload.Success.Should().BeTrue();
			workload.IsProtected.Should().BeTrue();
		}

		[Test]
		public async Task Contact_preplans_hazards_and_attachments_redact_without_a_grant_and_strip_binary_ciphertext()
		{
			var preplan = new ContactPreplan { ContactPreplanId = "pp-1", ContactId = "c-1", GateCode = "rgdp:1:1:gate==", KnoxBoxLocation = "North door", OccupantLoad = 40 };
			var hazard = new ContactPreplanHazard { ContactPreplanHazardId = "h-1", ContactId = "c-1", Title = "rgdp:1:1:title==", Severity = 2 };
			var attachment = new ContactAttachment { ContactAttachmentId = 9, ContactId = "c-1", FileName = "rgdp:1:1:file==", Data = new byte[] { (byte)'r', (byte)'g', (byte)'d', (byte)'p', (byte)'b', (byte)':', 1, 2 } };

			var preplanRead = await _service.ResolveContactPreplansForReadAsync(DeptId, new[] { preplan }, null, UserId);
			var hazardRead = await _service.ResolveContactPreplanHazardsForReadAsync(DeptId, new[] { hazard }, null, UserId);
			var attachmentRead = await _service.ResolveContactAttachmentsForReadAsync(DeptId, new[] { attachment }, null, UserId, includeData: false);

			preplanRead.ProtectedReason.Should().Be("step_up_required");
			preplanRead.RedactedFields.Should().BeEquivalentTo("contactpreplans.gatecode");
			preplan.GateCode.Should().Be(ProtectedDataEnvelope.RedactionValue);
			preplan.KnoxBoxLocation.Should().Be("North door", "a plaintext column (unprotected department, or pre-upgrade row) passes through");
			preplan.OccupantLoad.Should().Be(40, "structural columns are never cataloged");

			hazardRead.RedactedFields.Should().BeEquivalentTo("contactpreplanhazards.title");
			hazard.Title.Should().Be(ProtectedDataEnvelope.RedactionValue);
			hazard.Severity.Should().Be(2);

			attachmentRead.RedactedFields.Should().BeEquivalentTo("contactattachments.filename");
			attachment.FileName.Should().Be(ProtectedDataEnvelope.RedactionValue);
			attachment.Data.Should().BeNull("a metadata-only resolution never carries ciphertext bytes out");
		}

		[Test]
		public async Task Contact_preplan_write_envelopes_the_cataloged_text_and_stamps_the_row_marker()
		{
			SetupWriteEnforced();
			SetupCurrentCatalogVersion();
			SetupEncryptEcho();
			var preplan = new ContactPreplan { ContactPreplanId = "pp-guid-1", ContactId = "c-1", DepartmentId = DeptId, GateCode = "4411#", TacticalSummary = "Defensive only", OccupantLoad = 12 };

			var result = await _service.PrepareContactPreplanWriteAsync(DeptId, preplan, null, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			preplan.GateCode.Should().Be("rgdp:1:1:contactpreplans.gatecode==");
			preplan.TacticalSummary.Should().Be("rgdp:1:1:contactpreplans.tacticalsummary==");
			preplan.OccupantLoad.Should().Be(12);
			preplan.IsProtected.Should().BeTrue();
		}

		[Test]
		public async Task Contact_preplan_write_restores_a_round_tripped_sentinel_from_the_stored_row()
		{
			SetupWriteEnforced();
			SetupCurrentCatalogVersion();
			SetupEncryptEcho();
			var stored = new ContactPreplan { ContactPreplanId = "pp-guid-1", ContactId = "c-1", DepartmentId = DeptId, GateCode = "rgdp:1:1:stored==" };
			var edited = new ContactPreplan { ContactPreplanId = "pp-guid-1", ContactId = "c-1", DepartmentId = DeptId, GateCode = ProtectedDataEnvelope.RedactionValue, AccessNotes = "Use side gate" };

			var result = await _service.PrepareContactPreplanWriteAsync(DeptId, edited, stored, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			result.Changed.Should().BeTrue();
			edited.GateCode.Should().Be("rgdp:1:1:stored==", "an editor who never had the gate code revealed must not overwrite it with the placeholder");
			edited.AccessNotes.Should().Be("rgdp:1:1:contactpreplans.accessnotes==");
		}

		[Test]
		public async Task Contact_notes_redact_without_a_grant()
		{
			var note = new ContactNote { ContactNoteId = "cn-1", ContactId = "c-1", Note = "rgdp:1:1:note==" };

			var result = await _service.ResolveContactNotesForReadAsync(DeptId, new[] { note }, null, UserId);

			result.ProtectedReason.Should().Be("step_up_required");
			result.RedactedFields.Should().BeEquivalentTo("contactnotes.note");
			note.Note.Should().Be(ProtectedDataEnvelope.RedactionValue);
		}

		// The note text is private; the coordinates are the member's position and stay plaintext (2026-10-17).
		private static CallNote EnvelopedNote(int noteId = 7) => new CallNote
		{
			CallNoteId = noteId,
			CallId = 17,
			Note = "rgdp:1:1:note==",
			IsProtected = true,
			Latitude = 39.1911420m,
			Longitude = -119.7674100m
		};

		[Test]
		public async Task Notes_redact_text_and_keep_the_typed_coordinates_without_a_grant()
		{
			var note = EnvelopedNote();

			var result = await _service.ResolveNotesForReadAsync(DeptId, new[] { note }, null, UserId);

			result.IsProtected.Should().BeTrue();
			result.ProtectedReason.Should().Be("step_up_required");
			result.RedactedFields.Should().BeEquivalentTo("callnotes.note");
			note.Note.Should().Be(ProtectedDataEnvelope.RedactionValue);
			note.Latitude.Should().Be(39.1911420m, "the position is operational and readable without a grant");
			note.Longitude.Should().Be(-119.7674100m);
		}

		[Test]
		public async Task Notes_reveal_text_with_a_valid_grant_and_never_send_the_coordinates_to_the_broker()
		{
			var note = EnvelopedNote();
			IReadOnlyList<ProtectedFieldOperationItem> sentItems = null;
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult
						{
							FieldId = i.FieldId,
							RowKey = i.RowKey,
							Value = "Occupant on O2"
						}).ToList()
					})
				.Callback<int, string, string, IReadOnlyList<ProtectedFieldOperationItem>, CancellationToken>((d, g, r, items, ct) => sentItems = items);

			var result = await _service.ResolveNotesForReadAsync(DeptId, new[] { note }, IssueGrant(), UserId);

			result.ProtectedReason.Should().BeNull();
			note.Note.Should().Be("Occupant on O2");
			sentItems.Select(i => i.FieldId).Should().BeEquivalentTo(new[] { "callnotes.note" });
			note.Latitude.Should().Be(39.1911420m);
			note.Longitude.Should().Be(-119.7674100m);
		}

		private static byte[] BinaryEnvelope() =>
			System.Text.Encoding.ASCII.GetBytes("rgdpb:1:1:").Concat(new byte[] { 1, 2, 3, 4 }).ToArray();

		[Test]
		public async Task Attachment_data_is_stripped_on_metadata_only_reads_and_decrypted_when_opted_in()
		{
			var metadataOnly = new CallAttachment { CallAttachmentId = 9, CallId = 17, FileName = "rgdp:1:1:fn==", Data = BinaryEnvelope(), IsProtected = true };
			await _service.ResolveAttachmentsForReadAsync(DeptId, new[] { metadataOnly }, null, UserId, includeData: false);
			metadataOnly.Data.Should().BeNull("ciphertext bytes must never ride out on a metadata read");
			metadataOnly.FileName.Should().Be(ProtectedDataEnvelope.RedactionValue);

			var plaintextBytes = new byte[] { 9, 9, 9 };
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult
						{
							FieldId = i.FieldId,
							RowKey = i.RowKey,
							Value = i.FieldId == ProtectedReadService.AttachmentDataFieldId
								? Convert.ToBase64String(plaintextBytes)
								: "photo.png"
						}).ToList()
					});

			var withData = new CallAttachment { CallAttachmentId = 10, CallId = 17, FileName = "rgdp:1:1:fn==", Data = BinaryEnvelope(), IsProtected = true };
			var result = await _service.ResolveAttachmentsForReadAsync(DeptId, new[] { withData }, IssueGrant(), UserId, includeData: true);

			result.ProtectedReason.Should().BeNull();
			withData.FileName.Should().Be("photo.png");
			withData.Data.Should().BeEquivalentTo(plaintextBytes);
		}

		[Test]
		public async Task Attachment_data_redacts_to_null_when_the_grant_is_missing_on_a_data_read()
		{
			var attachment = new CallAttachment { CallAttachmentId = 11, CallId = 17, FileName = "photo.png", Data = BinaryEnvelope(), IsProtected = true };

			var result = await _service.ResolveAttachmentsForReadAsync(DeptId, new[] { attachment }, null, UserId, includeData: true);

			result.ProtectedReason.Should().Be("step_up_required");
			result.RedactedFields.Should().Contain(ProtectedReadService.AttachmentDataFieldId);
			attachment.Data.Should().BeNull();
		}

		[Test]
		public async Task Call_resolution_carries_populated_children_in_the_same_batch()
		{
			var call = EnvelopedCall();
			call.CallNotes = new List<CallNote> { EnvelopedNote() };
			IReadOnlyList<ProtectedFieldOperationItem> sentItems = null;
			_brokerClient.Setup(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.Callback<int, string, string, IReadOnlyList<ProtectedFieldOperationItem>, CancellationToken>(
					(d, g, r, items, ct) => sentItems = items)
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, Value = "1" }).ToList()
					});

			await _service.ResolveForReadAsync(DeptId, call, IssueGrant(), UserId);

			sentItems.Should().NotBeNull();
			sentItems.Select(i => i.FieldId).Should().Contain(new[] { "calls.contactname", "callnotes.note" });
			sentItems.Select(i => i.FieldId).Should().NotContain(new[] { "calls.name", "calls.address", "callnotes.latitude", "callnotes.longitude" },
				"operational fields never reach the broker");
			_brokerClient.Verify(x => x.DecryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		// â”€â”€ contact writes â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

		[Test]
		public async Task Contact_write_envelopes_text_fields_and_the_binary_image()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			var contact = new Contact
			{
				ContactId = "contact-guid-1",
				DepartmentId = DeptId,
				FirstName = "Pat",
				LastName = "Doe",
				CellPhoneNumber = "555-0100",
				Image = new byte[] { 1, 2, 3 }
			};

			var result = await _service.PrepareContactWriteAsync(DeptId, contact, null, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			result.Changed.Should().BeTrue();
			contact.FirstName.Should().Be("rgdp:1:1:contacts.firstname==");
			contact.LastName.Should().Be("rgdp:1:1:contacts.lastname==");
			contact.CellPhoneNumber.Should().Be("rgdp:1:1:contacts.cellphonenumber==");
			ProtectedReadService.IsBinaryEnveloped(contact.Image).Should().BeTrue();
		}

		[Test]
		public async Task Contact_write_skips_enveloped_values_and_the_workload_lane_sends_no_grant()
		{
			SetupWriteEnforced();
			string sentGrant = "unset";
			IReadOnlyList<ProtectedFieldOperationItem> sentItems = null;
			_brokerClient.Setup(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.Callback<int, string, string, IReadOnlyList<ProtectedFieldOperationItem>, CancellationToken>(
					(d, g, r, items, ct) => { sentGrant = g; sentItems = items; })
				.ReturnsAsync((int d, string g, string r, IReadOnlyList<ProtectedFieldOperationItem> items, CancellationToken ct) =>
					new ProtectedDataBrokerResult
					{
						Success = true,
						Items = items.Select(i => new ProtectedFieldOperationResult { FieldId = i.FieldId, RowKey = i.RowKey, Value = $"rgdp:1:1:{i.FieldId}==" }).ToList()
					});
			var contact = new Contact
			{
				ContactId = "contact-guid-1",
				DepartmentId = DeptId,
				FirstName = "rgdp:1:1:already==",
				LastName = "Doe"
			};

			var result = await _service.PrepareContactWriteAsync(DeptId, contact, null, null, UserId, workloadCaller: true);

			result.Success.Should().BeTrue();
			sentGrant.Should().BeNull("the workload lane sends no grant");
			sentItems.Select(i => i.FieldId).Should().BeEquivalentTo(new[] { "contacts.lastname" });
			contact.FirstName.Should().Be("rgdp:1:1:already==", "already-enveloped values are never re-encrypted");
		}

		[Test]
		public async Task Contact_redacted_sentinel_on_an_edit_restores_the_stored_envelope()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			var stored = new Contact { ContactId = "contact-guid-1", FirstName = "rgdp:1:1:storedfirst==" };
			var edited = new Contact
			{
				ContactId = "contact-guid-1",
				DepartmentId = DeptId,
				FirstName = ProtectedDataEnvelope.RedactionValue,
				LastName = "Updated"
			};

			var result = await _service.PrepareContactWriteAsync(DeptId, edited, stored, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			edited.FirstName.Should().Be("rgdp:1:1:storedfirst==");
			edited.LastName.Should().Be("rgdp:1:1:contacts.lastname==");
		}

		[Test]
		public async Task Contact_note_write_envelopes_the_note_and_a_broker_fault_applies_nothing()
		{
			SetupWriteEnforced();
			SetupEncryptEcho();
			var note = new ContactNote { ContactNoteId = "note-guid-1", ContactId = "contact-guid-1", DepartmentId = DeptId, Note = "Gate code 4411" };

			var result = await _service.PrepareContactNoteWriteAsync(DeptId, note, IssueGrant(), UserId, workloadCaller: false);

			result.Success.Should().BeTrue();
			note.Note.Should().Be("rgdp:1:1:contactnotes.note==");

			_brokerClient.Setup(x => x.EncryptAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyList<ProtectedFieldOperationItem>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedDataBrokerResult { Success = false, ErrorCode = "broker_unavailable" });
			var faulted = new ContactNote { ContactNoteId = "note-guid-2", ContactId = "contact-guid-1", DepartmentId = DeptId, Note = "Second note" };

			var blocked = await _service.PrepareContactNoteWriteAsync(DeptId, faulted, IssueGrant(), UserId, workloadCaller: false);

			blocked.Success.Should().BeFalse();
			blocked.Reason.Should().Be("broker_unavailable");
			faulted.Note.Should().Be("Second note", "all-or-nothing: nothing applies on failure");
		}
	}
}
