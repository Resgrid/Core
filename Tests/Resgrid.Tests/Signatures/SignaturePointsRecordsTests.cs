using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Records;
using Resgrid.Tests.Rms;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// e-Sign §20 signature points in Records: a Signature field of a department record (L1), permit issuance (L2), investigation findings
	/// approval (L2), disclosure release approval (L2) and connector terms acceptance (L1). Each artifact holds only what the decision does
	/// not change, so the signature still verifies after the module records the decision.
	/// </summary>
	[TestFixture]
	public class SignaturePointsRecordsTests
	{
		private const int Dept = 44;

		private CultureInfo _culture;
		private Mock<IRecordsAuthorizationService> _auth;

		[SetUp]
		public void SetUp()
		{
			_culture = CultureInfo.CurrentUICulture;
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
			_auth = new Mock<IRecordsAuthorizationService>();
			_auth.Setup(a => a.IsActiveMemberAsync(It.IsAny<string>(), Dept)).ReturnsAsync(true);
		}

		[TearDown]
		public void TearDown() => CultureInfo.CurrentUICulture = _culture;

		private static string SharedReason(string reason) => Resgrid.Localization.Areas.User.Signatures.SignatureTexts.Get("PointReason" + reason, "en");

		private static SignatureRecord SignedOver(SignaturePointSubject subject) =>
			new SignatureRecord { DepartmentId = Dept, ArtifactSha256 = subject.ArtifactSha256, RevisionId = subject.RevisionId, Level = (int)SignatureLevels.StepUp };

		private RecordsPreventionGate Gate(bool enabled)
		{
			var cutover = new Mock<IRecordsCutoverService>();
			cutover.Setup(c => c.GetModuleStateAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new RecordsModuleState { FlagEnabled = true, Activated = true, CutoverState = RmsDepartmentCutoverState.Active });
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.IsEnabledAsync(It.IsAny<string>(), Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(enabled);
			return new RecordsPreventionGate(cutover.Object, flags.Object, _auth.Object, null, null, null);
		}

		// ---------------------------------------------------------------- Record field signature (L1)

		private RmsOperationalRecord _record;
		private RmsRevision _recordRevision;
		private Mock<IRmsOperationalRecordsRepository> _records;

		private RecordFieldSignatureSource FieldSource()
		{
			_record = new RmsOperationalRecord
			{
				RmsOperationalRecordId = "rec-1", DepartmentId = Dept, DefinitionKey = "inspection.walkthrough", DefinitionVersion = 2,
				State = (int)RmsRecordState.Draft, DraftReference = "DR-0012", AuthorUserId = "author", OwnerUserId = "author"
			};
			_recordRevision = new RmsRevision { RmsRevisionId = "rev-1", DepartmentId = Dept, RecordId = "rec-1", Checksum = "ABC123" };
			var version = new RmsRecordDefinitionVersion
			{
				DepartmentId = Dept, DefinitionKey = "inspection.walkthrough", Version = 2,
				Schema = new RecordDefinitionSchema
				{
					Sections = new List<RecordSectionSchema>
					{
						new RecordSectionSchema
						{
							Key = "signoff", Label = "Sign-off", Fields = new List<RecordFieldSchema>
							{
								new RecordFieldSchema { Key = "officerSignature", Label = "Officer signature", Type = RmsFieldType.Signature },
								new RecordFieldSchema { Key = "notes", Label = "Notes", Type = RmsFieldType.ShortText }
							}
						},
						new RecordSectionSchema
						{
							Key = "crew", Label = "Crew", Repeating = true, Fields = new List<RecordFieldSchema>
							{
								new RecordFieldSchema { Key = "crewSignature", Label = "Crew signature", Type = RmsFieldType.Signature }
							}
						}
					}
				}
			};

			_records = new Mock<IRmsOperationalRecordsRepository>();
			_records.Setup(r => r.GetByIdForDepartmentAsync(Dept, "rec-1")).ReturnsAsync(() => _record);
			var versions = new Mock<IRmsRecordDefinitionVersionsRepository>();
			versions.Setup(v => v.GetAsync(Dept, "inspection.walkthrough", 2)).ReturnsAsync(version);
			var revisions = new Mock<IRmsRevisionsRepository>();
			revisions.Setup(r => r.GetByIdForDepartmentAsync(Dept, "rev-1")).ReturnsAsync(() => _recordRevision);

			_auth.Setup(a => a.HasPermissionAsync(It.IsAny<string>(), Dept, PermissionTypes.CreateRecord)).ReturnsAsync(true);
			_auth.Setup(a => a.CanUserViewRecordAsync(It.IsAny<string>(), "rec-1", Dept)).ReturnsAsync(true);
			return new RecordFieldSignatureSource(_records.Object, versions.Object, revisions.Object, _auth.Object);
		}

		private static string FieldSubject(string fieldKey = "officerSignature") => RecordFieldSignatureSource.SubjectIdFor("rec-1", fieldKey);

		[Test]
		public async Task Field_signature_the_records_author_can_sign_the_draft()
		{
			var source = FieldSource();

			var subject = await source.DescribeAsync(Dept, "author", FieldSubject());

			subject.CanSign.Should().BeTrue();
			subject.Hidden.Should().BeFalse();
			subject.RevisionId.Should().Be("draft");
			subject.Artifact.Should().Contain("field=officerSignature").And.Contain("draftReference=DR-0012");
		}

		[Test]
		public async Task Field_signature_a_department_admin_or_an_open_amendment_lets_another_member_sign()
		{
			var source = FieldSource();
			_auth.Setup(a => a.IsDepartmentAdminAsync("chief", Dept)).ReturnsAsync(true);
			(await source.DescribeAsync(Dept, "chief", FieldSubject())).CanSign.Should().BeTrue();

			_auth.Setup(a => a.HasPermissionAsync("amender", Dept, PermissionTypes.AmendRecords)).ReturnsAsync(true);
			(await source.DescribeAsync(Dept, "amender", FieldSubject())).CanSign.Should().BeFalse("no amendment is open");
			_record.AmendsRevisionId = "rev-0";
			(await source.DescribeAsync(Dept, "amender", FieldSubject())).CanSign.Should().BeTrue();
		}

		[Test]
		public async Task Field_signature_a_member_who_cannot_edit_the_record_cannot_sign_and_does_not_see_the_panel()
		{
			var source = FieldSource();

			var subject = await source.DescribeAsync(Dept, "bystander", FieldSubject());
			subject.CanSign.Should().BeFalse();
			subject.Hidden.Should().BeTrue();
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));

			_auth.Setup(a => a.CanUserViewRecordAsync("author", "rec-1", Dept)).ReturnsAsync(false);
			(await source.DescribeAsync(Dept, "author", FieldSubject())).CanSign.Should().BeFalse("the author no longer sees the record");
		}

		[Test]
		public async Task Field_signature_on_a_voided_record_is_hidden()
		{
			var source = FieldSource();
			_record.State = (int)RmsRecordState.Voided;

			var subject = await source.DescribeAsync(Dept, "author", FieldSubject());

			subject.CanSign.Should().BeFalse();
			subject.Hidden.Should().BeTrue();
			subject.CannotSignReason.Should().Be(SharedReason("NotReady"));
		}

		[Test]
		public async Task Field_signature_names_only_a_signature_field_of_a_non_repeating_section()
		{
			var source = FieldSource();

			(await source.DescribeAsync(Dept, "author", FieldSubject("notes"))).Should().BeNull("not a Signature field");
			(await source.DescribeAsync(Dept, "author", FieldSubject("crewSignature"))).Should().BeNull("a repeating section has a value per row");
			(await source.DescribeAsync(Dept, "author", FieldSubject("OFFICERSIGNATURE"))).Should().BeNull("the key must match exactly");
			(await source.DescribeAsync(Dept, "author", "rec-1")).Should().BeNull();
			(await source.DescribeAsync(Dept, "author", "rec-1:")).Should().BeNull();

			_record.DefinitionKey = RmsDefinitionKeys.SystemPrefix + "walkthrough";
			(await source.DescribeAsync(Dept, "author", FieldSubject())).Should().BeNull("system definitions have their own approval");
		}

		[Test]
		public async Task Field_signature_artifact_is_the_same_for_every_reader_and_moves_to_the_finalized_revision()
		{
			var source = FieldSource();
			var draft = await source.DescribeAsync(Dept, null, FieldSubject());
			(await source.DescribeAsync(Dept, "author", FieldSubject())).ArtifactSha256.Should().Be(draft.ArtifactSha256);

			// A workflow move that writes no revision changes nothing the signature covers.
			_record.State = (int)RmsRecordState.ReadyForReview;
			(await source.DescribeAsync(Dept, null, FieldSubject())).ArtifactSha256.Should().Be(draft.ArtifactSha256);

			_record.State = (int)RmsRecordState.Finalized;
			_record.RecordNumber = "INSP-2026-0031";
			_record.CurrentRevisionId = "rev-1";
			var finalized = await source.DescribeAsync(Dept, null, FieldSubject());
			finalized.RevisionId.Should().Be("rev-1");
			finalized.ArtifactSha256.Should().NotBe(draft.ArtifactSha256);
			finalized.Artifact.Should().Contain("revisionChecksum=abc123");
		}

		[Test]
		public async Task Field_signature_signing_changes_nothing_on_the_record()
		{
			var source = FieldSource();
			var subject = await source.DescribeAsync(Dept, "author", FieldSubject());
			var reads = _records.Invocations.Count;

			await source.OnSignedAsync(Dept, "author", FieldSubject(), SignedOver(subject));

			_records.Invocations.Count.Should().Be(reads);
			_record.State.Should().Be((int)RmsRecordState.Draft);
		}

		// ---------------------------------------------------------------- Permit issuance (L2)

		private RmsPermit _permit;
		private Mock<IRecordsPermitsService> _permitService;

		private PermitIssuanceSignatureSource PermitSource(bool moduleOn = true)
		{
			_permit = new RmsPermit
			{
				RmsPermitId = "permit-1", DepartmentId = Dept, PermitNumber = "PRM-2026-0004", RmsPermitTypeId = "hot-work", RmsOccupancyId = "occ-1",
				Description = "Roof torch work", Conditions = "Fire watch for 60 minutes after work stops", WorkArea = "Roof, east wing", State = (int)RmsPermitState.Approved,
				AppliedOn = new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc), ReviewedOn = new DateTime(2026, 11, 3, 14, 30, 15, DateTimeKind.Utc),
				ReviewedByUserId = "reviewer", FeeAmount = 50m, ApplicantName = "envelope:v1", ReviewNotes = "envelope:v1", RowVersion = 3
			};
			var permits = new Mock<IRmsPermitsRepository>();
			permits.Setup(p => p.GetByIdForDepartmentAsync(Dept, "permit-1")).ReturnsAsync(() => _permit);

			_permitService = new Mock<IRecordsPermitsService>();
			_permitService.Setup(s => s.TransitionAsync(Dept, It.IsAny<string>(), "permit-1", RmsPermitState.Issued, null, null, null, It.IsAny<CancellationToken>()))
				.Returns((int department, string userId, string permitId, RmsPermitState target, string reason, DateTime? effectiveOn, DateTime? expiresOn, CancellationToken token) =>
				{
					var now = DateTime.UtcNow;
					_permit.State = (int)RmsPermitState.Issued; _permit.IssuedOn = now; _permit.IssuedByUserId = userId;
					_permit.EffectiveOn = now; _permit.ExpiresOn = now.AddDays(365); _permit.ModifiedOn = now; _permit.RowVersion++;
					return Task.FromResult(_permit);
				});

			_auth.Setup(a => a.HasPermissionAsync("prevention-admin", Dept, PermissionTypes.RecordsPreventionAdmin)).ReturnsAsync(true);
			return new PermitIssuanceSignatureSource(permits.Object, _auth.Object, new Lazy<RecordsPreventionGate>(() => Gate(moduleOn)),
				new Lazy<IRecordsPermitsService>(() => _permitService.Object));
		}

		[Test]
		public async Task Permit_a_prevention_admin_can_sign_an_approved_permit()
		{
			var source = PermitSource();

			var subject = await source.DescribeAsync(Dept, "prevention-admin", "permit-1");

			subject.CanSign.Should().BeTrue();
			subject.Hidden.Should().BeFalse();
			subject.RevisionId.Should().Be("approved:2026-11-03T14:30:15");
			subject.Artifact.Should().NotContain("envelope", "the applicant's details and review notes are protected");
		}

		[Test]
		public async Task Permit_a_member_without_prevention_admin_cannot_sign_and_does_not_see_the_panel()
		{
			var source = PermitSource();

			var subject = await source.DescribeAsync(Dept, "inspector", "permit-1");

			subject.CanSign.Should().BeFalse();
			subject.Hidden.Should().BeTrue();
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
		}

		[Test]
		public async Task Permit_cannot_be_signed_while_the_permits_module_is_off()
		{
			var source = PermitSource(moduleOn: false);

			(await source.DescribeAsync(Dept, "prevention-admin", "permit-1")).CanSign.Should().BeFalse();
		}

		[Test]
		public async Task Permit_not_yet_approved_waits_and_an_issued_one_is_decided()
		{
			var source = PermitSource();
			_permit.State = (int)RmsPermitState.UnderReview;
			var waiting = await source.DescribeAsync(Dept, "prevention-admin", "permit-1");
			waiting.CanSign.Should().BeFalse();
			waiting.Hidden.Should().BeTrue();
			waiting.CannotSignReason.Should().Be(SharedReason("NotReady"));

			_permit.State = (int)RmsPermitState.Issued;
			var issued = await source.DescribeAsync(Dept, "prevention-admin", "permit-1");
			issued.CanSign.Should().BeFalse();
			issued.CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		[Test]
		public async Task Permit_issuance_leaves_the_signed_artifact_unchanged()
		{
			var source = PermitSource();
			var before = await source.DescribeAsync(Dept, null, "permit-1");

			await source.OnSignedAsync(Dept, "prevention-admin", "permit-1", SignedOver(before));
			_permit.FeePaidOn = DateTime.UtcNow; _permit.InvoiceReference = "INV-7";

			var after = await source.DescribeAsync(Dept, null, "permit-1");
			_permit.State.Should().Be((int)RmsPermitState.Issued);
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
		}

		[Test]
		public async Task Permit_signature_issues_the_permit_through_the_module()
		{
			var source = PermitSource();
			var before = await source.DescribeAsync(Dept, "prevention-admin", "permit-1");

			await source.OnSignedAsync(Dept, "prevention-admin", "permit-1", SignedOver(before));

			_permitService.Verify(s => s.TransitionAsync(Dept, "prevention-admin", "permit-1", RmsPermitState.Issued, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Permit_signature_is_refused_when_the_approved_terms_changed_before_it_was_stored()
		{
			var source = PermitSource();
			var before = await source.DescribeAsync(Dept, "prevention-admin", "permit-1");
			_permit.Conditions = "No fire watch";

			Func<Task> act = () => source.OnSignedAsync(Dept, "prevention-admin", "permit-1", SignedOver(before));

			await act.Should().ThrowAsync<InvalidOperationException>();
			_permitService.Verify(s => s.TransitionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<RmsPermitState>(), It.IsAny<string>(),
				It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- Investigation findings approval (L2)

		private RmsInvestigationCase _case;
		private Mock<IRecordsInvestigationsService> _investigations;

		private InvestigationFindingsApprovalSignatureSource CaseSource()
		{
			_case = new RmsInvestigationCase
			{
				RmsInvestigationCaseId = "case-1", DepartmentId = Dept, CaseNumber = "INV-2026-0002", State = (int)RmsInvestigationCaseState.PendingReview,
				Findings = "envelope:v1", CauseDetail = "envelope:v1", FindingsAuthorUserId = "lead", FindingsRecordedOn = new DateTime(2026, 11, 20, 16, 5, 0, DateTimeKind.Utc),
				CauseClassification = 2, RecommendsIncidentAmendment = true, RowVersion = 7
			};
			var cases = new Mock<IRmsInvestigationCasesRepository>();
			cases.Setup(c => c.GetByIdForDepartmentAsync(Dept, "case-1")).ReturnsAsync(() => _case);
			var members = new Mock<IRmsInvestigationCaseMembersRepository>();
			members.Setup(m => m.GetForCaseAsync(Dept, "case-1")).ReturnsAsync(new List<RmsInvestigationCaseMember>
			{
				new RmsInvestigationCaseMember { RmsInvestigationCaseId = "case-1", DepartmentId = Dept, UserId = "lead", Role = (int)RmsInvestigationRole.Lead },
				new RmsInvestigationCaseMember { RmsInvestigationCaseId = "case-1", DepartmentId = Dept, UserId = "reviewer", Role = (int)RmsInvestigationRole.Reviewer },
				new RmsInvestigationCaseMember { RmsInvestigationCaseId = "case-1", DepartmentId = Dept, UserId = "investigator", Role = (int)RmsInvestigationRole.Investigator },
				new RmsInvestigationCaseMember { RmsInvestigationCaseId = "case-1", DepartmentId = Dept, UserId = "former-reviewer", Role = (int)RmsInvestigationRole.Reviewer, RemovedOn = DateTime.UtcNow.AddDays(-1) }
			});

			_investigations = new Mock<IRecordsInvestigationsService>();
			_investigations.Setup(s => s.ApproveFindingsAsync(Dept, It.IsAny<string>(), "case-1", It.IsAny<CancellationToken>()))
				.Returns((int department, string userId, string caseId, CancellationToken token) =>
				{
					var now = DateTime.UtcNow;
					_case.FindingsApprovedOn = now; _case.FindingsApprovedByUserId = userId; _case.State = (int)RmsInvestigationCaseState.Active;
					_case.ModifiedOn = now; _case.RowVersion++;
					return Task.FromResult(_case);
				});

			_auth.Setup(a => a.HasPermissionAsync(It.IsAny<string>(), Dept, PermissionTypes.ViewRestrictedRecords)).ReturnsAsync(true);
			return new InvestigationFindingsApprovalSignatureSource(cases.Object, members.Object, _auth.Object, new Lazy<RecordsPreventionGate>(() => Gate(true)),
				new Lazy<IRecordsInvestigationsService>(() => _investigations.Object));
		}

		[Test]
		public async Task Findings_a_reviewer_on_the_case_can_approve_them()
		{
			var source = CaseSource();

			var subject = await source.DescribeAsync(Dept, "reviewer", "case-1");

			subject.CanSign.Should().BeTrue();
			subject.Hidden.Should().BeFalse();
			subject.RevisionId.Should().Be("findings:2026-11-20T16:05:00");
			subject.Artifact.Should().NotContain("envelope", "the findings text is protected and stays out of the artifact");
		}

		[Test]
		public async Task Findings_their_author_sees_the_panel_but_cannot_approve_their_own_findings()
		{
			var source = CaseSource();

			var subject = await source.DescribeAsync(Dept, "lead", "case-1");

			subject.CanSign.Should().BeFalse();
			subject.Hidden.Should().BeFalse();
			subject.CannotSignReason.Should().Be(SharedReason("Separation"));
		}

		[Test]
		public async Task Findings_members_who_are_not_an_active_lead_or_reviewer_do_not_see_the_panel()
		{
			var source = CaseSource();

			foreach (var user in new[] { "investigator", "former-reviewer", "outsider" })
			{
				var subject = await source.DescribeAsync(Dept, user, "case-1");
				subject.CanSign.Should().BeFalse(user);
				subject.Hidden.Should().BeTrue(user);
			}

			_auth.Setup(a => a.HasPermissionAsync("reviewer", Dept, PermissionTypes.ViewRestrictedRecords)).ReturnsAsync(false);
			(await source.DescribeAsync(Dept, "reviewer", "case-1")).CanSign.Should().BeFalse("restricted Records access is required");
		}

		[Test]
		public async Task Findings_not_awaiting_approval_are_not_signable()
		{
			var source = CaseSource();
			_case.State = (int)RmsInvestigationCaseState.Active;
			var returned = await source.DescribeAsync(Dept, "reviewer", "case-1");
			returned.CanSign.Should().BeFalse();
			returned.CannotSignReason.Should().Be(SharedReason("NotReady"));

			_case.FindingsApprovedOn = DateTime.UtcNow;
			(await source.DescribeAsync(Dept, "reviewer", "case-1")).CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		[Test]
		public async Task Findings_approval_leaves_the_signed_artifact_unchanged()
		{
			var source = CaseSource();
			var before = await source.DescribeAsync(Dept, null, "case-1");

			await source.OnSignedAsync(Dept, "reviewer", "case-1", SignedOver(before));
			// A rewrap of the protected text (key rotation, ADP enrollment) changes the stored envelope, not the findings.
			_case.Findings = "envelope:v2"; _case.CauseDetail = "envelope:v2";

			var after = await source.DescribeAsync(Dept, null, "case-1");
			_case.FindingsApprovedOn.Should().NotBeNull();
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
		}

		[Test]
		public async Task Findings_recorded_again_need_a_new_signature()
		{
			var source = CaseSource();
			var before = await source.DescribeAsync(Dept, null, "case-1");

			_case.FindingsRecordedOn = _case.FindingsRecordedOn.Value.AddHours(2);
			var after = await source.DescribeAsync(Dept, null, "case-1");

			after.RevisionId.Should().NotBe(before.RevisionId);
			after.ArtifactSha256.Should().NotBe(before.ArtifactSha256);
			Func<Task> stale = () => source.OnSignedAsync(Dept, "reviewer", "case-1", SignedOver(before));
			await stale.Should().ThrowAsync<InvalidOperationException>();
			_investigations.Verify(s => s.ApproveFindingsAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Findings_signature_approves_them_through_the_module()
		{
			var source = CaseSource();
			var before = await source.DescribeAsync(Dept, "reviewer", "case-1");

			await source.OnSignedAsync(Dept, "reviewer", "case-1", SignedOver(before));

			_investigations.Verify(s => s.ApproveFindingsAsync(Dept, "reviewer", "case-1", It.IsAny<CancellationToken>()), Times.Once);
		}

		// ---------------------------------------------------------------- Disclosure release approval (L2)

		private RmsDisclosureProduction _production;
		private RmsDisclosureRequest _request;
		private RecordsDisclosureConfig _disclosureConfig;

		private DisclosureReleaseApprovalSignatureSource DisclosureSource()
		{
			_request = new RmsDisclosureRequest { RmsDisclosureRequestId = "req-1", DepartmentId = Dept, RequestNumber = "PRR-2026-0009", State = (int)RmsDisclosureState.InReview };
			_production = new RmsDisclosureProduction
			{
				RmsDisclosureProductionId = "prod-1", DepartmentId = Dept, DisclosureRequestId = "req-1", ProductionNumber = 1, RedactionProfile = RmsRedactionProfiles.Standard,
				Checksum = "ABCDEF0123", RecordCount = 3, WithheldFieldCount = 2, PreparedByUserId = "clerk", PreparedOn = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
				ArtifactJson = "envelope:v1", RowVersion = 1
			};
			_disclosureConfig = new RecordsDisclosureConfig { ReleaseApproverUserId = "approver" };

			var productions = new Mock<IRmsDisclosureProductionsRepository>();
			productions.Setup(p => p.GetByIdForDepartmentAsync(Dept, "prod-1")).ReturnsAsync(() => _production);
			var requests = new Mock<IRmsDisclosureRequestsRepository>();
			requests.Setup(r => r.GetByIdForDepartmentAsync(Dept, "req-1")).ReturnsAsync(() => _request);
			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(s => s.GetRecordsDisclosureConfigAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => _disclosureConfig);
			_auth.Setup(a => a.HasPermissionAsync("clerk", Dept, PermissionTypes.ManageRecordDisclosures)).ReturnsAsync(true);
			return new DisclosureReleaseApprovalSignatureSource(productions.Object, requests.Object, settings.Object, _auth.Object);
		}

		[Test]
		public async Task Disclosure_the_release_approver_can_sign_the_production()
		{
			var source = DisclosureSource();

			var subject = await source.DescribeAsync(Dept, "approver", "prod-1");

			subject.CanSign.Should().BeTrue();
			subject.Hidden.Should().BeFalse();
			subject.RevisionId.Should().Be("abcdef0123");
		}

		[Test]
		public async Task Disclosure_a_custodian_sees_why_the_release_waits_and_other_members_see_nothing()
		{
			var source = DisclosureSource();

			var custodian = await source.DescribeAsync(Dept, "clerk", "prod-1");
			custodian.CanSign.Should().BeFalse();
			custodian.Hidden.Should().BeFalse();
			custodian.CannotSignReason.Should().Be("This packet cannot be released until the release approver signs it.");

			var member = await source.DescribeAsync(Dept, "firefighter", "prod-1");
			member.CanSign.Should().BeFalse();
			member.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task Disclosure_panel_is_hidden_when_the_department_names_no_release_approver()
		{
			var source = DisclosureSource();
			_disclosureConfig.ReleaseApproverUserId = null;

			var subject = await source.DescribeAsync(Dept, "approver", "prod-1");

			subject.CanSign.Should().BeFalse();
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task Disclosure_release_leaves_the_signed_artifact_unchanged()
		{
			var source = DisclosureSource();
			var before = await source.DescribeAsync(Dept, null, "prod-1");
			await source.OnSignedAsync(Dept, "approver", "prod-1", SignedOver(before));
			_production.ReleasedOn.Should().BeNull("the approval signature changes nothing itself");

			var now = DateTime.UtcNow;
			_production.ReleasedOn = now; _production.ReleasedByUserId = "clerk"; _production.DeliveryMethod = "Counter"; _production.DeliveryReference = "Receipt 4";
			_production.ModifiedOn = now; _production.RowVersion++;
			_request.State = (int)RmsDisclosureState.Released; _request.ClosedOn = now; _request.ClosedByUserId = "clerk"; _request.RowVersion++;

			var after = await source.DescribeAsync(Dept, null, "prod-1");
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
			(await source.DescribeAsync(Dept, "approver", "prod-1")).CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		// ---------------------------------------------------------------- Connector terms acceptance (L1)

		private RmsExternalOrderConnector _connector;
		private Mock<IRecordDeploymentConnectorsService> _connectorService;

		private ConnectorTermsAcceptanceSignatureSource ConnectorSource()
		{
			_connector = new RmsExternalOrderConnector
			{
				RmsExternalOrderConnectorId = "conn-1", DepartmentId = Dept, ProviderKey = "generic-feed", Name = "County orders",
				BaseUrl = "https://orders.example.test/feed", TermsReference = "https://orders.example.test/terms", RowVersion = 2
			};
			var connectors = new Mock<IRmsExternalOrderConnectorsRepository>();
			connectors.Setup(c => c.GetByIdForDepartmentAsync(Dept, "conn-1")).ReturnsAsync(() => _connector);

			_connectorService = new Mock<IRecordDeploymentConnectorsService>();
			_connectorService.Setup(s => s.AcknowledgeTermsAsync(Dept, It.IsAny<string>(), "conn-1", It.IsAny<CancellationToken>()))
				.Returns((int department, string userId, string connectorId, CancellationToken token) =>
				{
					var now = DateTime.UtcNow;
					_connector.TermsAcknowledgedOn = now; _connector.TermsAcknowledgedByUserId = userId; _connector.ModifiedOn = now; _connector.ModifiedByUserId = userId; _connector.RowVersion++;
					return Task.FromResult(_connector);
				});

			_auth.Setup(a => a.IsDepartmentAdminAsync("admin", Dept)).ReturnsAsync(true);
			return new ConnectorTermsAcceptanceSignatureSource(connectors.Object, _auth.Object, new Lazy<IRecordDeploymentConnectorsService>(() => _connectorService.Object));
		}

		[Test]
		public async Task Connector_a_department_admin_can_accept_recorded_terms()
		{
			var source = ConnectorSource();

			var subject = await source.DescribeAsync(Dept, "admin", "conn-1");

			subject.CanSign.Should().BeTrue();
			subject.Hidden.Should().BeFalse();
		}

		[Test]
		public async Task Connector_a_member_who_is_not_an_admin_does_not_see_the_panel()
		{
			var source = ConnectorSource();

			var subject = await source.DescribeAsync(Dept, "member", "conn-1");

			subject.CanSign.Should().BeFalse();
			subject.Hidden.Should().BeTrue();
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
		}

		[Test]
		public async Task Connector_terms_with_no_reference_cannot_be_accepted_yet()
		{
			var source = ConnectorSource();
			_connector.TermsReference = " ";

			var subject = await source.DescribeAsync(Dept, "admin", "conn-1");

			subject.CanSign.Should().BeFalse();
			subject.Hidden.Should().BeFalse();
			subject.CannotSignReason.Should().Be("Record where the source's terms are before accepting them.");
		}

		[Test]
		public async Task Connector_acceptance_leaves_the_signed_artifact_unchanged()
		{
			var source = ConnectorSource();
			var before = await source.DescribeAsync(Dept, null, "conn-1");

			await source.OnSignedAsync(Dept, "admin", "conn-1", SignedOver(before));
			_connector.Name = "County CAD orders";
			_connector.LastPolledOn = DateTime.UtcNow;

			var after = await source.DescribeAsync(Dept, null, "conn-1");
			_connector.TermsAcknowledgedOn.Should().NotBeNull();
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
			(await source.DescribeAsync(Dept, "admin", "conn-1")).CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		[Test]
		public async Task Connector_signature_acknowledges_the_terms_through_the_module()
		{
			var source = ConnectorSource();
			var before = await source.DescribeAsync(Dept, "admin", "conn-1");

			await source.OnSignedAsync(Dept, "admin", "conn-1", SignedOver(before));

			_connectorService.Verify(s => s.AcknowledgeTermsAsync(Dept, "admin", "conn-1", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Connector_pointed_at_another_feed_is_a_new_artifact_and_a_stale_signature_is_refused()
		{
			var source = ConnectorSource();
			var before = await source.DescribeAsync(Dept, "admin", "conn-1");

			_connector.BaseUrl = "https://other.example.test/feed";
			var after = await source.DescribeAsync(Dept, "admin", "conn-1");
			after.ArtifactSha256.Should().NotBe(before.ArtifactSha256);
			after.RevisionId.Should().NotBe(before.RevisionId);

			Func<Task> stale = () => source.OnSignedAsync(Dept, "admin", "conn-1", SignedOver(before));
			await stale.Should().ThrowAsync<InvalidOperationException>();
			_connectorService.Verify(s => s.AcknowledgeTermsAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}
	}

	/// <summary>
	/// e-Sign §20: when the department names a release approver (setting 77), RecordsDisclosureService.ReleaseAsync refuses to release a
	/// production until that approver's valid L2 signature covers the production's checksum. With no approver the release is unchanged.
	/// </summary>
	[TestFixture]
	public class SignaturePointsRecordsDisclosureGateTests
	{
		private const int Dept = 21;

		private FakeRmsStore _store;
		private FakeIncidentStore _incidentStore;
		private Mock<IRecordsAuthorizationService> _authorization;
		private Mock<IDepartmentSettingsService> _settings;
		private RecordsDisclosureConfig _config;
		private Mock<ISignatureService> _signatures;
		private List<SignatureVerification> _verified;
		private RmsOperationalRecord _finalized;
		private CultureInfo _culture;

		[SetUp]
		public void SetUp()
		{
			_culture = CultureInfo.CurrentUICulture;
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
			_incidentStore = new FakeIncidentStore(); _store = _incidentStore.Shared;

			_authorization = new Mock<IRecordsAuthorizationService>();
			_authorization.Setup(a => a.HasPermissionAsync(It.IsAny<string>(), Dept, It.IsAny<PermissionTypes>())).ReturnsAsync(true);
			_authorization.Setup(a => a.GetVisibleGroupIdsAsync(It.IsAny<string>(), Dept)).ReturnsAsync((List<int>)null);
			_authorization.Setup(a => a.CanUserViewRecordAsync(It.IsAny<string>(), It.IsAny<string>(), Dept)).ReturnsAsync(true);
			_authorization.Setup(a => a.IsActiveMemberAsync(It.IsAny<string>(), Dept)).ReturnsAsync(true);
			_authorization.Setup(a => a.IsDepartmentAdminAsync(It.IsAny<string>(), Dept)).ReturnsAsync(true);

			_config = new RecordsDisclosureConfig { StatutoryClockDays = 5, DefaultRedactionProfile = RmsRedactionProfiles.Standard, ReleaseApproverUserId = "approver" };
			_settings = new Mock<IDepartmentSettingsService>();
			_settings.Setup(s => s.GetRecordsDisclosureConfigAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => _config);

			_verified = new List<SignatureVerification>();
			_signatures = new Mock<ISignatureService>();
			_signatures.Setup(s => s.GetVerifiedForSubjectAsync(Dept, SignatureSubjectKinds.DisclosureReleaseApproval, It.IsAny<string>())).ReturnsAsync(() => _verified);

			_finalized = SeedRecord();
			SeedRevision(_finalized);
		}

		[TearDown]
		public void TearDown() => CultureInfo.CurrentUICulture = _culture;

		private RecordsDisclosureService Service(bool withSignatures = true)
		{
			var pdf = new Mock<Resgrid.Model.Providers.IPdfProvider>();
			pdf.Setup(p => p.ConvertHtmlToPdf(It.IsAny<string>(), "Letter")).Returns(System.Text.Encoding.ASCII.GetBytes("%PDF-fixture"));
			var scanner = new Mock<IRecordAttachmentScanner>();
			scanner.Setup(s => s.ScanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new RecordAttachmentScanResult { State = RmsAttachmentScanState.Clean });
			var incidents = new Mock<IIncidentReportsService>();
			var udf = new RecordsUdfService(Mock.Of<IRmsUdfDefinitionsRepository>(), Mock.Of<IUdfFieldRepository>(), Mock.Of<IUdfFieldValueRepository>(), _authorization.Object,
				Mock.Of<IDepartmentGroupsService>(), _store.UnitOfWork.Object, Mock.Of<IDepartmentDataProtectionService>());
			var documents = new RecordsDocumentService(_authorization.Object, _store.RecordsRepo.Object, _incidentStore.ReportsRepo.Object, _incidentStore.AnalysesRepo.Object, _store.RevisionsRepo.Object,
				incidents.Object, Mock.Of<IDepartmentProfileMediaService>(), Mock.Of<IRecordsPrintLayoutService>(), pdf.Object, Mock.Of<IRecordsEvidenceService>(), udf, new PassthroughRecordsProtection(),
				Mock.Of<IRecordDefinitionsService>());
			var sequences = new Resgrid.Tests.Services.FakeDocumentNumberSequences
			{
				Issued = kind => kind == DocumentNumberKinds.RecordsRequest ? _store.DisclosureRequests.Select(r => r.RequestNumber) : Enumerable.Empty<string>()
			};
			return new RecordsDisclosureService(_store.DisclosureRequestsRepo.Object, _store.DisclosureProductionsRepo.Object,
				_store.RecordsRepo.Object, _store.RevisionsRepo.Object, _store.AuditsRepo.Object,
				_authorization.Object, _settings.Object, _store.UnitOfWork.Object, _incidentStore.ReportsRepo.Object, documents, _store.AttachmentsRepo.Object, pdf.Object,
				_incidentStore.AnalysesRepo.Object, scanner.Object, udf, new PassthroughRecordsProtection(),
				new DomainEventOutboxService(_store.OutboxRepo.Object, Mock.Of<Resgrid.Model.Providers.IEventAggregator>()),
				new Resgrid.Services.DocumentNumberingService(_settings.Object, Mock.Of<IDepartmentsService>(), sequences),
				withSignatures ? new Lazy<ISignatureService>(() => _signatures.Object) : null);
		}

		private async Task<RmsDisclosureProduction> ProduceAsync(RecordsDisclosureService service)
		{
			var request = await service.CreateRequestAsync(Dept, "clerk", new RmsDisclosureRequest
			{
				RequesterName = "A. Reporter", RequesterOrganization = "Local Paper", JurisdictionProfile = "US-IL", ReceivedOn = DateTime.UtcNow.AddDays(-1)
			});
			await service.SaveScopeAsync(Dept, "clerk", request.RmsDisclosureRequestId, "All run reports from last month",
				new RmsRecordQuery { States = new List<int> { (int)RmsRecordState.Finalized }, DefinitionKey = RmsDefinitionKeys.Run }, RmsRedactionProfiles.Standard);
			var review = await service.GetReviewAsync(Dept, "clerk", request.RmsDisclosureRequestId);
			review.Reviewed = true; review.Authority = "Test jurisdiction rule 4"; review.Basis = "Fixture custodian review"; review.UnresolvedScopeHandling = "Separate review tracked by fixture";
			return await service.ProduceAsync(Dept, "clerk", request.RmsDisclosureRequestId, review: review);
		}

		private static SignatureVerification Approval(RmsDisclosureProduction production, string signer = "approver", SignatureLevels level = SignatureLevels.StepUp,
			string revisionId = null, SignatureVerificationStates state = SignatureVerificationStates.Valid, DateTime? voidedOn = null) =>
			new SignatureVerification
			{
				State = state,
				Record = new SignatureRecord
				{
					SignatureRecordId = 901, DepartmentId = Dept, SubjectKind = (int)SignatureSubjectKinds.DisclosureReleaseApproval,
					SubjectId = production.RmsDisclosureProductionId, RevisionId = revisionId ?? production.Checksum.ToLowerInvariant(), SignerUserId = signer,
					Level = (int)level, SignedOn = DateTime.UtcNow, VoidedOn = voidedOn
				}
			};

		private Task<RmsDisclosureProduction> ReleaseAsync(RecordsDisclosureService service, RmsDisclosureProduction production) =>
			service.ReleaseAsync(Dept, "clerk", production.RmsDisclosureProductionId, deliveryMethod: "Custodian handover", deliveryReference: "Fixture receipt 9");

		[Test]
		public async Task Release_is_refused_until_the_release_approver_has_signed_the_production()
		{
			var service = Service();
			var production = await ProduceAsync(service);

			foreach (var approval in new[]
			{
				null,
				Approval(production, signer: "clerk"),
				Approval(production, level: SignatureLevels.Attest),
				Approval(production, revisionId: "0000"),
				Approval(production, voidedOn: DateTime.UtcNow),
				Approval(production, state: SignatureVerificationStates.ArtifactChanged)
			})
			{
				_verified.Clear();
				if (approval != null)
					_verified.Add(approval);

				Func<Task> release = () => ReleaseAsync(service, production);

				(await release.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(RecordsDisclosureService.ReleaseApprovalRequired);
			}

			_store.DisclosureProductions.Single().ReleasedOn.Should().BeNull();
			_store.Audits.Should().NotContain(a => a.Purpose == "Disclosure released");
		}

		[Test]
		public async Task Release_goes_ahead_once_the_approver_signed_and_the_signed_artifact_still_verifies()
		{
			var service = Service();
			var production = await ProduceAsync(service);
			var source = new DisclosureReleaseApprovalSignatureSource(_store.DisclosureProductionsRepo.Object, _store.DisclosureRequestsRepo.Object, _settings.Object, _authorization.Object);
			var before = await source.DescribeAsync(Dept, "approver", production.RmsDisclosureProductionId);
			before.CanSign.Should().BeTrue();
			_verified.Add(Approval(production, signer: "APPROVER"));

			var released = await ReleaseAsync(service, production);

			released.ReleasedOn.Should().NotBeNull();
			released.ReleasedByUserId.Should().Be("clerk");
			var after = await source.DescribeAsync(Dept, null, production.RmsDisclosureProductionId);
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
		}

		[Test]
		public async Task Release_needs_no_signature_when_the_department_names_no_release_approver()
		{
			_config.ReleaseApproverUserId = "  ";
			var service = Service(withSignatures: false);
			var production = await ProduceAsync(service);

			var released = await ReleaseAsync(service, production);

			released.ReleasedOn.Should().NotBeNull();
			_signatures.Verify(s => s.GetVerifiedForSubjectAsync(It.IsAny<int>(), It.IsAny<SignatureSubjectKinds>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task Release_fails_closed_when_an_approver_is_named_but_signatures_are_not_available()
		{
			var service = Service(withSignatures: false);
			var production = await ProduceAsync(service);

			Func<Task> release = () => ReleaseAsync(service, production);

			(await release.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(RecordsDisclosureService.ReleaseApprovalRequired);
		}

		private RmsOperationalRecord SeedRecord()
		{
			var record = new RmsOperationalRecord
			{
				RmsOperationalRecordId = Guid.NewGuid().ToString(), DepartmentId = Dept, ProtectionId = Guid.NewGuid().ToString(), DefinitionKey = RmsDefinitionKeys.Run,
				DefinitionVersion = 1, RecordType = (int)RmsOperationalRecordType.Run, State = (int)RmsRecordState.Finalized, RecordNumber = "RUN-2026-0007",
				DisplaySummary = "Structure fire response", AuthorUserId = "author", StartedOn = DateTime.UtcNow.AddDays(-30), FinalizedOn = DateTime.UtcNow.AddDays(-29),
				CreatedOn = DateTime.UtcNow.AddDays(-30), ModifiedOn = DateTime.UtcNow.AddDays(-29), RowVersion = 2
			};
			_store.Records.Add(record);
			return record;
		}

		private void SeedRevision(RmsOperationalRecord record)
		{
			var snapshot = new RecordSnapshot
			{
				RecordId = record.RmsOperationalRecordId, DepartmentId = Dept, DefinitionKey = record.DefinitionKey, RecordNumber = record.RecordNumber,
				Details = new RmsOperationalRecordDetail { RecordId = record.RmsOperationalRecordId, Narrative = "Crew made entry and knocked the fire down.", Location = "100 Main St" },
				Participants = new List<RmsRecordParticipant> { new RmsRecordParticipant { UserId = "member-1", DisplayNameSnapshot = "A. Firefighter", Role = "Attended" } }
			};
			var json = RecordSnapshotSerializer.Serialize(snapshot);
			var revision = new RmsRevision
			{
				RmsRevisionId = Guid.NewGuid().ToString(), DepartmentId = Dept, ProtectionId = Guid.NewGuid().ToString(), RecordId = record.RmsOperationalRecordId,
				RecordKind = (int)RmsRecordKind.Operational, RevisionNumber = 1, Transition = (int)RmsRevisionTransition.Finalized, DefinitionKey = record.DefinitionKey,
				DefinitionVersion = 1, SnapshotJson = json, Checksum = RecordSnapshotSerializer.Checksum(json), ActorUserId = "author", CreatedOn = DateTime.UtcNow.AddDays(-29)
			};
			_store.Revisions.Add(revision);
			record.CurrentRevisionId = revision.RmsRevisionId;
		}
	}
}
