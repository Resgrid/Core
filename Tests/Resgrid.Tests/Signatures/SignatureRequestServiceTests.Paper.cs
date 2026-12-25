using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Services.Signatures;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// "Signed on paper" (owner decision 2026-12-07): typed customer and occupant names are no longer taken. The member records the name of
	/// the person who signed a paper copy with their own L1 attestation, bound to the subject's revision; the module keeps the name. A
	/// protected name (Records) never enters the attestation's statement, and an attestation the module could not back is voided.
	/// </summary>
	public partial class SignatureRequestServiceTests
	{
		private SignatureRequest _attested;

		private void MemberSignsWith(SignatureOutcomes outcome)
		{
			_attested = null; // NUnit keeps one fixture instance for every test
			_memberSignatures.Setup(x => x.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((SignatureRequest r, SignatureProof _, CancellationToken __) =>
				{
					_attested = r;
					if (outcome != SignatureOutcomes.Signed)
						return new SignatureResult { Outcome = outcome };
					var record = new SignatureRecord
					{
						SignatureRecordId = _records.Count + 700, DepartmentId = r.DepartmentId, SubjectKind = (int)r.Use.SubjectKind, SubjectId = r.SubjectId,
						ArtifactSha256 = r.ArtifactSha256, StatementText = r.StatementText, SignerUserId = Member, SignedOn = DateTime.UtcNow, Level = (int)r.Use.Floor
					};
					_records.Add(record);
					return new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = record };
				});
		}

		private Task<PaperSignatureResult> PaperAsync(string name, SignatureSubjectKinds kind = SignatureSubjectKinds.TimeReport) =>
			_service.RecordPaperSignatureAsync(Dept, kind, "dtr-1", name, Member, SignatureProof.SessionOnly(Member, "203.0.113.9", "tests"));

		[Test]
		public async Task Paper_signature_is_the_members_attestation_bound_to_the_revision_and_the_module_keeps_the_name()
		{
			MemberSignsWith(SignatureOutcomes.Signed);

			var result = await PaperAsync("  Casey Customer ");

			result.Succeeded.Should().BeTrue();
			_service.SupportsPaperSignature(SignatureSubjectKinds.TimeReport).Should().BeTrue();
			_attested.Use.Should().BeSameAs(SignatureUse.PaperSignatureAttestation);
			_attested.Use.Floor.Should().Be(SignatureLevels.Attest, "the member attests; the person signed on paper");
			_attested.SubjectId.Should().Be((int)SignatureSubjectKinds.TimeReport + ":dtr-1");
			_attested.ArtifactSha256.Should().Be(_source.Revision);
			_attested.StatementText.Should().Contain("Casey Customer").And.Contain(SignaturePolicy.ShortCode(_source.Revision));
			_source.PaperNames.Should().ContainSingle().Which.Should().Be(("dtr-1", "Casey Customer", Member));
			_requests.Should().BeEmpty("no external request is opened for a paper signature");
		}

		[Test]
		public async Task A_protected_name_stays_out_of_the_attestation_statement()
		{
			_source.NameIsProtected = true;
			MemberSignsWith(SignatureOutcomes.Signed);

			var result = await PaperAsync("Olive Occupant");

			result.Succeeded.Should().BeTrue();
			_attested.StatementText.Should().NotContain("Olive", "the module's protected field is the only place the name is kept");
			_source.PaperNames.Should().ContainSingle().Which.Name.Should().Be("Olive Occupant");
		}

		[TestCase(null), TestCase(""), TestCase("   ")]
		public async Task A_paper_signature_needs_a_name(string name)
		{
			MemberSignsWith(SignatureOutcomes.Signed);

			var result = await PaperAsync(name);

			result.Succeeded.Should().BeFalse();
			result.Error.Should().Be(PaperSignatures.NameRequired);
			_attested.Should().BeNull();
			_source.PaperNames.Should().BeEmpty();
		}

		[Test]
		public async Task A_name_longer_than_the_module_field_is_refused()
		{
			MemberSignsWith(SignatureOutcomes.Signed);

			(await PaperAsync(new string('x', SignatureRequestService.PaperSignerNameMaxLength + 1))).Error.Should().Be(PaperSignatures.NameRequired);
			_attested.Should().BeNull();
		}

		[Test]
		public async Task A_subject_without_a_paper_target_or_gone_is_refused()
		{
			MemberSignsWith(SignatureOutcomes.Signed);

			_service.SupportsPaperSignature(SignatureSubjectKinds.Bid).Should().BeFalse();
			(await PaperAsync("Casey", SignatureSubjectKinds.Bid)).Error.Should().Be(PaperSignatures.Unsupported);

			_source.Exists = false;
			(await PaperAsync("Casey")).Error.Should().Be(PaperSignatures.SubjectNotFound);
			_attested.Should().BeNull();
			_source.PaperNames.Should().BeEmpty();
		}

		[Test]
		public async Task A_refused_attestation_records_no_name()
		{
			MemberSignsWith(SignatureOutcomes.StepUpRequired);

			var result = await PaperAsync("Casey Customer");

			result.Succeeded.Should().BeFalse();
			result.NeedsStepUp.Should().BeTrue();
			result.Error.Should().Be(nameof(SignatureOutcomes.StepUpRequired));
			_source.PaperNames.Should().BeEmpty();
		}

		[Test]
		public async Task An_attestation_the_module_could_not_back_is_voided()
		{
			_source.RefusePaper = true;
			MemberSignsWith(SignatureOutcomes.Signed);

			var result = await PaperAsync("Casey Customer");

			result.Succeeded.Should().BeFalse();
			result.Error.Should().Be(PaperSignatures.NotRecorded);
			_memberSignatures.Verify(x => x.VoidAsync(Dept, result.Signature.Record.SignatureRecordId, Member, "paper_signer_not_recorded", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task The_subject_summary_offers_paper_and_lists_attestations_checked_against_the_current_revision()
		{
			MemberSignsWith(SignatureOutcomes.Signed);
			(await PaperAsync("Casey Customer")).Succeeded.Should().BeTrue();

			var summary = await _service.GetSubjectSummaryAsync(Dept, SignatureSubjectKinds.TimeReport, "dtr-1", Member);
			summary.PaperAvailable.Should().BeTrue();
			summary.PaperAttestations.Should().ContainSingle().Which.State.Should().Be(SignatureVerificationStates.Valid);
			summary.Signatures.Should().NotContain(s => s.Record.SubjectKind == (int)SignatureSubjectKinds.PaperSignatureAttestation);

			_source.Revision = new string('b', 64);
			summary = await _service.GetSubjectSummaryAsync(Dept, SignatureSubjectKinds.TimeReport, "dtr-1", Member);
			summary.PaperAttestations.Single().State.Should().Be(SignatureVerificationStates.ArtifactChanged, "the attestation stands for the revision the person signed");
		}

		[Test]
		public async Task The_attestation_verifies_against_the_subjects_current_hash()
		{
			MemberSignsWith(SignatureOutcomes.Signed);
			var signed = await PaperAsync("Casey Customer");
			var artifacts = new PaperSignatureAttestationArtifactSource(new Lazy<ISignatureRequestService>(() => _service));

			artifacts.Kind.Should().Be(SignatureSubjectKinds.PaperSignatureAttestation);
			(await artifacts.CurrentHashAsync(signed.Signature.Record)).Should().Be(_source.Revision);
			(await artifacts.CurrentHashAsync(new SignatureRecord { DepartmentId = Dept, SubjectId = "not-a-paper-id", SignerUserId = Member })).Should().BeNull();
		}

		[TestCase(SignatureSubjectKinds.TimeReport, "dtr-1"), TestCase(SignatureSubjectKinds.RecordsInspection, "a:b:c")]
		public void Paper_subject_ids_round_trip(SignatureSubjectKinds kind, string subjectId)
		{
			var id = PaperSignatures.SubjectId(kind, subjectId);
			PaperSignatures.TryParse(id, out var parsedKind, out var parsedId).Should().BeTrue();
			parsedKind.Should().Be(kind);
			parsedId.Should().Be(subjectId);
			PaperSignatures.SubjectId(kind, " ").Should().BeNull();
			PaperSignatures.TryParse("x:1", out _, out _).Should().BeFalse();
			PaperSignatures.TryParse("12:", out _, out _).Should().BeFalse();
		}
	}
}
