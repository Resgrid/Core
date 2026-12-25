using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Lms;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services.Approvals;
using Resgrid.Services.Signatures;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// e-Sign S3/S4 and the plan §20 points signed where the module decides: the payroll run approval subject, the LMS roster artifact,
	/// the shift trade approval and the dispatcher's own desk sign-off. Each artifact covers only what the decision does not change, so a
	/// signature verifies after the decision is recorded.
	/// </summary>
	[TestFixture]
	public class OperationalSignatureTests
	{
		private const int Dept = 31;

		// ---------------------------------------------------------------- payroll run approval (S4)

		private static WorkforcePayrollExportBatch Batch(string id = "batch-1", string checksum = "ABCDEF") => new WorkforcePayrollExportBatch
		{
			Id = id, DepartmentId = Dept, ProfileId = "p1", ProfileVersion = 3, ProfileName = "ADP hours", PayCalendarId = "cal",
			PeriodStart = new DateTime(2026, 11, 16), PeriodEnd = new DateTime(2026, 11, 29), TimecardCount = 4, MemberCount = 4, LineCount = 9,
			TotalHours = 321.5m, Checksum = checksum, FileName = "payroll.csv", CreatedOn = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc), CreatedBy = "clerk"
		};

		[Test]
		public void PayrollRun_hash_binds_to_the_file_checksum_not_to_labels()
		{
			var a = PayrollRunApprovalSource.Describe(Batch(), false);
			var renamed = Batch();
			renamed.ProfileName = "Renamed layout";
			renamed.FileName = "other.csv";
			renamed.CreatedOn = renamed.CreatedOn.AddHours(5);

			PayrollRunApprovalSource.Describe(renamed, false).ContentSha256.Should().Be(a.ContentSha256);
			PayrollRunApprovalSource.Describe(Batch(checksum: "abcdef"), false).ContentSha256.Should().Be(a.ContentSha256, "the checksum is compared in lower case");
			PayrollRunApprovalSource.Describe(Batch(checksum: "012345"), false).ContentSha256.Should().NotBe(a.ContentSha256);
			a.RevisionId.Should().Be("abcdef");
			a.Kind.Should().Be(SignatureSubjectKinds.PayrollRunApproval);
		}

		[Test]
		public void PayrollRun_document_carries_hours_and_checksum_and_a_superseded_batch_is_not_submittable()
		{
			var info = PayrollRunApprovalSource.Describe(Batch(), true);

			info.Submittable.Should().BeFalse();
			info.DocumentHtml.Should().Contain("321.50").And.Contain("abcdef").And.Contain("2026-11-16");
			info.DocumentHtml.Should().NotContain("$");
			PayrollRunApprovalSource.Describe(Batch(), false).Submittable.Should().BeTrue();
		}

		[Test]
		public async Task PayrollRun_candidates_leave_out_replaced_batches()
		{
			var replacement = Batch("batch-2", "999999");
			replacement.SupersedesBatchId = "batch-1";
			var rows = new Mock<IWorkforceRowRepository>();
			rows.Setup(r => r.ListAsync<WorkforcePayrollExportBatch>(Dept, null, 0, 200, true))
				.ReturnsAsync(new List<WorkforcePayrollExportBatch> { replacement, Batch() });
			var source = new PayrollRunApprovalSource(rows.Object, new Lazy<IWorkforceProAccessService>(() => Mock.Of<IWorkforceProAccessService>()),
				new Lazy<IFeatureToggleService>(() => Mock.Of<IFeatureToggleService>()));

			var candidates = await source.GetCandidatesAsync(Dept, 10);

			candidates.Select(c => c.SubjectId).Should().Equal("batch-2");
		}

		// ---------------------------------------------------------------- LMS class roster (S3)

		[Test]
		public void LmsRoster_artifact_counts_enrolled_attendees_only_and_follows_attendance()
		{
			var session = new LmsClassSession { LmsClassSessionId = 5, Title = "Ladders", StartsOn = new DateTime(2026, 12, 1, 18, 0, 0), EndsOn = new DateTime(2026, 12, 1, 21, 0, 0) };
			var roster = new List<LmsClassEnrollment>
			{
				new LmsClassEnrollment { LmsClassEnrollmentId = 2, UserId = "B", Status = (int)LmsClassEnrollmentStatuses.Enrolled, Attendance = (int)LmsClassAttendanceStates.Attended, Hours = 3m },
				new LmsClassEnrollment { LmsClassEnrollmentId = 1, UserId = "a", Status = (int)LmsClassEnrollmentStatuses.Enrolled, Attendance = (int)LmsClassAttendanceStates.Absent },
				new LmsClassEnrollment { LmsClassEnrollmentId = 3, UserId = "w", Status = (int)LmsClassEnrollmentStatuses.Waitlisted }
			};
			var instructors = new List<LmsClassInstructor> { new LmsClassInstructor { LmsClassInstructorId = 1, Name = " Guest Trainer " } };

			var artifact = LmsClassRosterSignature.Artifact(session, roster, instructors);

			artifact.Should().Contain("attendee=a|" + (int)LmsClassAttendanceStates.Absent + "|0.00");
			artifact.Should().Contain("attendee=b|" + (int)LmsClassAttendanceStates.Attended + "|3.00");
			artifact.Should().NotContain("attendee=w");
			artifact.Should().Contain("instructor=name:Guest Trainer");
			artifact.IndexOf("attendee=a", StringComparison.Ordinal).Should().BeLessThan(artifact.IndexOf("attendee=b", StringComparison.Ordinal), "ordered by enrollment id");

			roster[0].Attendance = (int)LmsClassAttendanceStates.Absent;
			LmsClassRosterSignature.Hash(session, roster, instructors).Should().NotBe(SignaturePolicy.HashArtifact(artifact));
		}

		// ---------------------------------------------------------------- shift trade approval (§20)

		private static ShiftSignupTrade Trade() => new ShiftSignupTrade
		{
			ShiftSignupTradeId = 12, SourceShiftSignupId = 40, TargetShiftSignupId = 41, SourceUserId = "FROM", UserId = "To", DepartmentId = Dept,
			SourceDay = new DateTime(2026, 12, 10), RequestedOn = new DateTime(2026, 12, 1, 9, 30, 0), ApprovalPending = true
		};

		[Test]
		public void ShiftTrade_artifact_is_unchanged_by_the_approval_itself()
		{
			var trade = Trade();
			var before = ShiftTradeApprovalSignature.Hash(trade);

			trade.ApprovalPending = false;
			trade.ReviewedByUserId = "boss";
			trade.ReviewedOn = DateTime.UtcNow;
			trade.ReviewNote = "ok";

			ShiftTradeApprovalSignature.Hash(trade).Should().Be(before);
			trade.SourceDay = trade.SourceDay.Value.AddDays(1);
			ShiftTradeApprovalSignature.Hash(trade).Should().NotBe(before);
		}

		[Test]
		public void ShiftTrade_artifact_ignores_the_date_kind_a_cached_read_may_lose()
		{
			var utc = Trade();
			utc.SourceDay = DateTime.SpecifyKind(utc.SourceDay.Value, DateTimeKind.Utc);
			utc.RequestedOn = DateTime.SpecifyKind(utc.RequestedOn.Value, DateTimeKind.Utc);

			ShiftTradeApprovalSignature.Hash(utc).Should().Be(ShiftTradeApprovalSignature.Hash(Trade()));
		}

		[Test]
		public void ShiftTrade_is_signed_only_when_an_approval_would_be_recorded()
		{
			ShiftTradeApprovalSignature.NeedsSignature(Trade(), true).Should().BeTrue();
			ShiftTradeApprovalSignature.NeedsSignature(Trade(), false).Should().BeFalse("a denial is not signed");
			var decided = Trade();
			decided.ApprovalPending = false;
			ShiftTradeApprovalSignature.NeedsSignature(decided, true).Should().BeFalse();
			ShiftTradeApprovalSignature.NeedsSignature(null, true).Should().BeFalse();
		}

		[Test]
		public async Task ShiftTrade_signature_is_an_L1_approval_of_the_trade()
		{
			var signatures = new Mock<ISignatureService>();
			SignatureRequest request = null;
			signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Callback<SignatureRequest, SignatureProof, CancellationToken>((r, _, __) => request = r)
				.ReturnsAsync(new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = new SignatureRecord { SignatureRecordId = 1 } });

			var result = await ShiftTradeApprovalSignature.SignAsync(signatures.Object, Dept, Trade(), SignatureProof.SessionOnly("boss"));

			result.Succeeded.Should().BeTrue();
			request.Use.Should().BeSameAs(SignatureUse.ShiftTradeApproval);
			request.Use.Floor.Should().Be(SignatureLevels.Attest);
			request.SubjectId.Should().Be("12");
			request.ArtifactSha256.Should().Be(ShiftTradeApprovalSignature.Hash(Trade()));
			request.StatementText.Should().Contain("#12").And.Contain(SignaturePolicy.ShortCode(request.ArtifactSha256));
		}

		[Test]
		public async Task ShiftTrade_verification_recomputes_from_the_stored_trade_of_the_department()
		{
			var shifts = new Mock<IShiftsService>();
			shifts.Setup(s => s.GetShiftTradeByIdAsync(12)).ReturnsAsync(Trade());
			var source = new ShiftTradeApprovalArtifactSource(new Lazy<IShiftsService>(() => shifts.Object));

			(await source.CurrentHashAsync(new SignatureRecord { DepartmentId = Dept, SubjectId = "12" })).Should().Be(ShiftTradeApprovalSignature.Hash(Trade()));
			(await source.CurrentHashAsync(new SignatureRecord { DepartmentId = Dept + 1, SubjectId = "12" })).Should().BeNull();
			(await source.CurrentHashAsync(new SignatureRecord { DepartmentId = Dept, SubjectId = "x" })).Should().BeNull();
		}

		// ---------------------------------------------------------------- dispatcher desk sign-off (§20)

		private static DispatcherPresence Presence(DateTime signedIn) => new DispatcherPresence
		{
			DispatcherPresenceId = "8F1D-presence", DepartmentId = Dept, UserId = "Disp-1", State = 1, SignedInOn = signedIn
		};

		[Test]
		public void DeskSignOff_subject_names_one_session_and_parses_back()
		{
			var signedIn = new DateTime(2026, 12, 7, 6, 0, 0, 123, DateTimeKind.Utc);
			var subjectId = DispatcherDeskSignOffSignature.SubjectId(Presence(signedIn));

			DispatcherDeskSignOffSignature.TryParse(subjectId, out var presenceId, out var parsed).Should().BeTrue();
			presenceId.Should().Be("8F1D-presence", "the stored id is kept as it is for the lookup");
			parsed.Should().Be(signedIn);
			DispatcherDeskSignOffSignature.SubjectId(new DispatcherPresence { DispatcherPresenceId = "x" }).Should().BeNull("no session, nothing to sign");
			DispatcherDeskSignOffSignature.TryParse("no-ticks", out _, out _).Should().BeFalse();
		}

		[Test]
		public async Task DeskSignOff_still_verifies_after_the_dispatcher_signs_in_again()
		{
			var first = new DateTime(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc);
			var signatures = new Mock<ISignatureService>();
			SignatureRequest request = null;
			signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Callback<SignatureRequest, SignatureProof, CancellationToken>((r, _, __) => request = r)
				.ReturnsAsync(new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = new SignatureRecord { SignatureRecordId = 2 } });
			await DispatcherDeskSignOffSignature.SignAsync(signatures.Object, Dept, Presence(first), SignatureProof.SessionOnly("Disp-1"));
			request.Use.Should().BeSameAs(SignatureUse.DispatcherDeskSignOff);

			// The next session reuses the presence row with a new sign-in time.
			var presences = new Mock<IDispatcherPresencesRepository>();
			presences.Setup(p => p.GetByIdAsync("8F1D-presence")).ReturnsAsync(Presence(first.AddHours(12)));
			var source = new DispatcherDeskSignOffArtifactSource(presences.Object);

			(await source.CurrentHashAsync(new SignatureRecord { DepartmentId = Dept, SubjectId = request.SubjectId })).Should().Be(request.ArtifactSha256);
			(await source.CurrentHashAsync(new SignatureRecord { DepartmentId = Dept + 1, SubjectId = request.SubjectId })).Should().BeNull();
		}

		// ---------------------------------------------------------------- shared

		[Test]
		public async Task A_signature_whose_decision_was_not_recorded_is_voided_and_a_failing_void_is_swallowed()
		{
			var signatures = new Mock<ISignatureService>();
			signatures.Setup(s => s.VoidAsync(Dept, 9, "boss", "approval_not_recorded: NotPending", It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db"));
			var signed = new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = new SignatureRecord { SignatureRecordId = 9 } };

			Func<Task> voiding = () => OperationalSignatures.VoidQuietlyAsync(signatures.Object, Dept, signed, "boss", "approval_not_recorded: NotPending");

			await voiding.Should().NotThrowAsync();
			signatures.Verify(s => s.VoidAsync(Dept, 9, "boss", "approval_not_recorded: NotPending", It.IsAny<CancellationToken>()), Times.Once);
			await OperationalSignatures.VoidQuietlyAsync(signatures.Object, Dept, null, "boss", "x");
			OperationalSignatures.RefusalText(new SignatureResult { Outcome = SignatureOutcomes.StepUpRequired }).Should().NotBeNullOrWhiteSpace().And.NotBe("OutcomeStepUpRequired");
			OperationalSignatures.RefusalText(null).Should().NotBe("OutcomeInvalidRequest");
		}
	}
}
