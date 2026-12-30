using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.IncidentLogistics;
using Resgrid.Model.Onboarding;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.IncidentLogistics;
using Resgrid.Services.Signatures;
using Resgrid.Tests.TrainingSubmissions;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// e-Sign §20 signature points in Incident Back Office (time approval, demob release approval, procurement conflict attestation, purchase
	/// receipt acceptance), department import (second approval) and training (submission verification). Each artifact holds only what the
	/// decision does not change, so the signature still verifies after the module records the decision, and the revision stays the same.
	/// </summary>
	[TestFixture]
	public class SignaturePointsIncidentOnboardingTests
	{
		private const int Dept = 61;
		private const string Activation = "act-1";

		private CultureInfo _culture;

		[SetUp]
		public void SetUp()
		{
			_culture = CultureInfo.CurrentUICulture;
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
		}

		[TearDown]
		public void TearDown() => CultureInfo.CurrentUICulture = _culture;

		private static string SharedReason(string reason) => Resgrid.Localization.Areas.User.Signatures.SignatureTexts.Get("PointReason" + reason, "en");

		private static SignatureRecord SignedOver(SignaturePointSubject subject, string subjectId) => new SignatureRecord
		{
			DepartmentId = Dept, SubjectId = subjectId, ArtifactSha256 = subject.ArtifactSha256, RevisionId = subject.RevisionId, Level = (int)SignatureLevels.StepUp,
			IpAddress = "10.0.0.9", UserAgent = "tests"
		};

		/// <summary>The department's members and the Incident Back Office permission rows the signer check reads.</summary>
		private sealed class Members
		{
			public readonly Mock<IDepartmentsService> Departments = new();
			public readonly Mock<IPermissionsService> Permissions = new();
			public readonly Mock<IDepartmentGroupsService> Groups = new();
			public readonly Mock<IPersonnelRolesService> Roles = new();
			public readonly Mock<IIncidentBackOfficeAccessService> Access = new();
			public readonly Mock<IIncidentBackOfficeSettingsService> Settings = new();
			public readonly Mock<IIncidentLookupService> Lookups = new();
			public readonly Dictionary<PermissionTypes, PermissionActions> Rows = new();
			public IncidentBackOfficeAccess Licence = new IncidentBackOfficeAccess
			{
				Enabled = true, BusinessEnabled = true, Licensed = true, Level = IncidentBackOfficeAccessLevels.Full
			};
			public IncidentFinancePolicy Finance = new IncidentFinancePolicy();

			public Members(params string[] userIds)
			{
				Departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>()))
					.ReturnsAsync((string user, int dept, bool _) => userIds.Contains(user) ? new DepartmentMember { DepartmentId = Dept, UserId = user } : null);
				Departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = "owner" });
				Permissions.Setup(p => p.GetAllPermissionsForDepartmentAsync(Dept))
					.ReturnsAsync(() => Rows.Select(r => new Permission { DepartmentId = Dept, PermissionType = (int)r.Key, Action = (int)r.Value }).ToList());
				Roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
				Access.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(() => Licence);
				Settings.Setup(s => s.GetAsync<IncidentFinancePolicy>(Dept, It.IsAny<bool>())).ReturnsAsync(() => Finance);
				Lookups.Setup(l => l.GetLabelsAsync(It.IsAny<IncidentActor>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((IncidentActor a, string table, IEnumerable<string> ids, CancellationToken _) =>
						(IReadOnlyDictionary<string, string>)ids.ToDictionary(i => i, i => "Engine 7 crew"));
				Rows[PermissionTypes.ViewIncidentBackOffice] = PermissionActions.Everyone;
			}

			public void Grant(PermissionTypes type) => Rows[type] = PermissionActions.Everyone;
			public void AdminsOnly(PermissionTypes type) => Rows[type] = PermissionActions.DepartmentAdminsOnly;
		}

		private static Mock<IIncidentLedgerRepository<T>> Repository<T>(string id, Func<T> row) where T : class, IIncidentLedgerEntity
		{
			var repository = new Mock<IIncidentLedgerRepository<T>>();
			repository.Setup(r => r.GetForDepartmentAsync(Dept, id, It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(row);
			return repository;
		}

		// ---------------------------------------------------------------- Plain status changes the desk refuses

		[Test]
		public void The_desk_hides_and_refuses_only_the_status_changes_a_signature_makes()
		{
			IncidentSignaturePoints.KindFor(typeof(IncidentTimeRecord)).Should().Be(SignatureSubjectKinds.IncidentTimeApproval);
			IncidentSignaturePoints.KindFor(typeof(IncidentDemobPlan)).Should().Be(SignatureSubjectKinds.DemobReleaseApproval);
			IncidentSignaturePoints.KindFor(typeof(PurchaseRequisition)).Should().Be(SignatureSubjectKinds.ProcurementConflictAttestation);
			IncidentSignaturePoints.KindFor(typeof(PurchaseReceipt)).Should().Be(SignatureSubjectKinds.PurchaseReceiptAcceptance);
			IncidentSignaturePoints.KindFor(typeof(IncidentCommitment)).Should().BeNull();

			IncidentSignaturePoints.IsSignedTransition(typeof(IncidentTimeRecord), (int)IncidentTimeStatuses.Approved).Should().BeTrue();
			IncidentSignaturePoints.IsSignedTransition(typeof(IncidentTimeRecord), (int)IncidentTimeStatuses.Void).Should().BeFalse();
			IncidentSignaturePoints.IsSignedTransition(typeof(IncidentDemobPlan), (int)IncidentDemobStatuses.Approved).Should().BeTrue();
			IncidentSignaturePoints.IsSignedTransition(typeof(IncidentDemobPlan), (int)IncidentDemobStatuses.Cancelled).Should().BeFalse();
			IncidentSignaturePoints.IsSignedTransition(typeof(PurchaseReceipt), (int)IncidentReceiptStatuses.Accepted).Should().BeTrue();
			IncidentSignaturePoints.IsSignedTransition(typeof(PurchaseReceipt), (int)IncidentReceiptStatuses.Rejected).Should().BeFalse();
			IncidentSignaturePoints.IsSignedTransition(typeof(PurchaseRequisition), (int)IncidentRequisitionStatuses.Approved).Should().BeFalse("the S4 approval chain decides it");
			IncidentSignaturePoints.IsSignedTransition(typeof(IncidentReceipt), (int)IncidentReceiptStatuses.Accepted).Should().BeFalse("logistics receipts are not a point");
		}

		// ---------------------------------------------------------------- Incident time approval

		private IncidentTimeRecord _time;
		private Mock<IIncidentLedgerService<IncidentTimeRecord>> _timeLedger;

		private IncidentTimeApprovalSignatureSource TimeSource(Members members)
		{
			_time = new IncidentTimeRecord
			{
				IncidentTimeRecordId = "time-1", DepartmentId = Dept, IncidentActivationId = Activation, IncidentParticipantId = "part-1",
				StartOn = new DateTime(2026, 12, 1, 7, 0, 0), EndOn = new DateTime(2026, 12, 1, 19, 0, 0), UnpaidBreakMinutes = 30, PaymentClass = 1,
				RateSnapshotId = "rate-1", Currency = "usd", Status = (int)IncidentTimeStatuses.Certified, CertifiedByUserId = "certifier",
				CertifiedOn = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc), RowVersion = 4
			};
			_timeLedger = new Mock<IIncidentLedgerService<IncidentTimeRecord>>();
			members.Grant(PermissionTypes.ApproveIncidentTime);
			return new IncidentTimeApprovalSignatureSource(Repository("time-1", () => _time).Object, new Lazy<IIncidentLedgerService<IncidentTimeRecord>>(() => _timeLedger.Object),
				members.Settings.Object, members.Lookups.Object, members.Access.Object, members.Departments.Object, members.Permissions.Object, members.Groups.Object,
				members.Roles.Object);
		}

		[Test]
		public async Task Time_approval_a_time_approver_signs_certified_time_and_the_certifier_is_kept_out()
		{
			var members = new Members("approver", "certifier", "member", "owner");
			var source = TimeSource(members);

			var subject = await source.DescribeAsync(Dept, "approver", "time-1");
			subject.CanSign.Should().BeTrue();
			subject.Hidden.Should().BeFalse();
			subject.Title.Should().Contain("Engine 7 crew");
			subject.RevisionId.Should().Be("certified:20261201200000");

			var certifier = await source.DescribeAsync(Dept, "certifier", "time-1");
			certifier.Should().Match<SignaturePointSubject>(s => !s.CanSign && !s.Hidden && s.CannotSignReason == SharedReason("Separation"));
			members.Finance = new IncidentFinancePolicy { AllowSinglePersonOperation = true, SinglePersonAcknowledgedByUserId = "owner" };
			(await source.DescribeAsync(Dept, "certifier", "time-1")).CanSign.Should().BeTrue("single-person operation is acknowledged");

			members.AdminsOnly(PermissionTypes.ApproveIncidentTime);
			(await source.DescribeAsync(Dept, "member", "time-1")).Should().Match<SignaturePointSubject>(s => !s.CanSign && s.Hidden);
			(await source.DescribeAsync(Dept, "owner", "time-1")).CanSign.Should().BeTrue("a department admin holds every permission");

			members.Licence = new IncidentBackOfficeAccess { Enabled = true, BusinessEnabled = false, Level = IncidentBackOfficeAccessLevels.Full };
			(await source.DescribeAsync(Dept, "owner", "time-1")).Hidden.Should().BeTrue("time approval is a business-area write");

			(await source.DescribeAsync(Dept, "stranger", "time-1")).Hidden.Should().BeTrue("only current members sign");
			(await source.DescribeAsync(Dept + 1, "approver", "time-1")).Should().BeNull();
		}

		[Test]
		public async Task Time_approval_draft_or_decided_time_shows_no_point_and_verification_still_reads_the_artifact()
		{
			var members = new Members("approver");
			var source = TimeSource(members);
			var signable = await source.DescribeAsync(Dept, "approver", "time-1");

			_time.Status = (int)IncidentTimeStatuses.Submitted;
			(await source.DescribeAsync(Dept, "approver", "time-1")).Should().Match<SignaturePointSubject>(s => !s.CanSign && s.Hidden && s.CannotSignReason == SharedReason("NotReady"));
			_time.Status = (int)IncidentTimeStatuses.Approved;
			(await source.DescribeAsync(Dept, "approver", "time-1")).CannotSignReason.Should().Be(SharedReason("Decided"));

			var verification = await source.DescribeAsync(Dept, null, "time-1");
			verification.Hidden.Should().BeTrue();
			verification.ArtifactSha256.Should().Be(signable.ArtifactSha256);
		}

		[Test]
		public async Task Time_approval_the_signature_approves_through_the_ledger_and_still_verifies_after()
		{
			var members = new Members("approver");
			var source = TimeSource(members);
			var subject = await source.DescribeAsync(Dept, "approver", "time-1");
			var signature = SignedOver(subject, "time-1");
			_timeLedger.Setup(l => l.TransitionAsync(It.IsAny<IncidentActor>(), "time-1", (int)IncidentTimeStatuses.Approved, null, 4, It.IsAny<CancellationToken>()))
				.Callback(() =>
				{
					_time.Status = (int)IncidentTimeStatuses.Approved;
					_time.ApprovedByUserId = "approver";
					_time.ApprovedOn = DateTime.UtcNow;
					_time.EditedOn = DateTime.UtcNow;
					_time.RowVersion = 5;
				})
				.ReturnsAsync(() => _time);

			await source.OnSignedAsync(Dept, "approver", "time-1", signature);

			_timeLedger.Verify(l => l.TransitionAsync(It.Is<IncidentActor>(a => a.UserId == "approver" && a.DepartmentId == Dept && a.IpAddress == "10.0.0.9"), "time-1",
				(int)IncidentTimeStatuses.Approved, null, 4, It.IsAny<CancellationToken>()), Times.Once);
			(await source.CurrentHashAsync(signature)).Should().Be(signature.ArtifactSha256, "the approval changes nothing the signature covers");
			(await source.DescribeAsync(Dept, null, "time-1")).RevisionId.Should().Be(subject.RevisionId);
		}

		[Test]
		public async Task Time_approval_changed_time_or_a_rule_refusal_records_nothing_and_says_why()
		{
			var members = new Members("approver");
			var source = TimeSource(members);
			var signature = SignedOver(await source.DescribeAsync(Dept, "approver", "time-1"), "time-1");

			_timeLedger.Setup(l => l.TransitionAsync(It.IsAny<IncidentActor>(), "time-1", It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new IncidentRuleException("SeparationOfDuties"));
			var refused = async () => await source.OnSignedAsync(Dept, "approver", "time-1", signature);
			(await refused.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("single-person operation");

			_time.EndOn = _time.EndOn.AddHours(2);
			_timeLedger.Invocations.Clear();
			var changed = async () => await source.OnSignedAsync(Dept, "approver", "time-1", signature);
			(await changed.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Someone else changed");
			_timeLedger.Verify(l => l.TransitionAsync(It.IsAny<IncidentActor>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int?>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- Demob release approval

		private IncidentDemobPlan _plan;
		private Mock<IIncidentLedgerService<IncidentDemobPlan>> _demobLedger;

		private DemobReleaseApprovalSignatureSource DemobSource(Members members)
		{
			_plan = new IncidentDemobPlan
			{
				IncidentDemobPlanId = "plan-1", DepartmentId = Dept, IncidentActivationId = Activation, SubjectType = (int)IncidentSubjectTypes.Resource, SubjectId = "res-1",
				Status = (int)IncidentDemobStatuses.Tentative, TentativeReleaseOn = new DateTime(2026, 12, 9, 8, 0, 0), DepartureWindowStart = new DateTime(2026, 12, 9, 8, 0, 0),
				DepartureWindowEnd = new DateTime(2026, 12, 9, 12, 0, 0), Destination = "Home station", TravelMode = "Ground", RowVersion = 2
			};
			_demobLedger = new Mock<IIncidentLedgerService<IncidentDemobPlan>>();
			members.Grant(PermissionTypes.ReceiveIncidentRequest);
			return new DemobReleaseApprovalSignatureSource(Repository("plan-1", () => _plan).Object, new Lazy<IIncidentLedgerService<IncidentDemobPlan>>(() => _demobLedger.Object),
				members.Lookups.Object, members.Access.Object, members.Departments.Object, members.Permissions.Object, members.Groups.Object, members.Roles.Object);
		}

		[Test]
		public async Task Demob_release_a_desk_writer_signs_a_tentative_plan_and_the_approval_keeps_it_verifiable()
		{
			var members = new Members("planner", "member");
			var source = DemobSource(members);
			var subject = await source.DescribeAsync(Dept, "planner", "plan-1");
			subject.CanSign.Should().BeTrue();
			subject.Title.Should().Contain("Engine 7 crew");

			members.AdminsOnly(PermissionTypes.ReceiveIncidentRequest);
			members.AdminsOnly(PermissionTypes.ManageIncidentParticipants);
			(await source.DescribeAsync(Dept, "member", "plan-1")).Should().Match<SignaturePointSubject>(s => s.Hidden && s.CannotSignReason == SharedReason("NotAllowed"));
			members.Grant(PermissionTypes.ManageIncidentParticipants);
			(await source.DescribeAsync(Dept, "member", "plan-1")).CanSign.Should().BeTrue("managing participants also approves releases");

			var signature = SignedOver(subject, "plan-1");
			_demobLedger.Setup(l => l.TransitionAsync(It.IsAny<IncidentActor>(), "plan-1", (int)IncidentDemobStatuses.Approved, null, 2, It.IsAny<CancellationToken>()))
				.Callback(() =>
				{
					_plan.Status = (int)IncidentDemobStatuses.Approved;
					_plan.ApprovedByUserId = "planner";
					_plan.ApprovedReleaseOn = _plan.TentativeReleaseOn;
					_plan.RowVersion = 3;
				})
				.ReturnsAsync(() => _plan);

			await source.OnSignedAsync(Dept, "planner", "plan-1", signature);

			_demobLedger.Verify(l => l.TransitionAsync(It.IsAny<IncidentActor>(), "plan-1", (int)IncidentDemobStatuses.Approved, null, 2, It.IsAny<CancellationToken>()), Times.Once);
			(await source.CurrentHashAsync(signature)).Should().Be(signature.ArtifactSha256);
			(await source.DescribeAsync(Dept, null, "plan-1")).RevisionId.Should().Be(subject.RevisionId);
			(await source.DescribeAsync(Dept, "planner", "plan-1")).Should().Match<SignaturePointSubject>(s => !s.CanSign && s.CannotSignReason == SharedReason("Decided"));

			_plan.Destination = "Staging area";
			(await source.CurrentHashAsync(signature)).Should().NotBe(signature.ArtifactSha256, "a changed plan is not what was approved");
		}

		// ---------------------------------------------------------------- Procurement conflict-of-interest attestation

		private PurchaseRequisition _requisition;
		private Mock<IIncidentLedgerService<PurchaseRequisition>> _requisitionLedger;

		private ProcurementConflictAttestationSignatureSource AttestationSource(Members members)
		{
			_requisition = new PurchaseRequisition
			{
				PurchaseRequisitionId = "req-1", DepartmentId = Dept, IncidentActivationId = Activation, RequisitionNumber = "REQ-0007", VendorId = "vendor-1",
				Method = 1, Description = "Portable lighting", EstimatedAmount = 1250.50m, Currency = "USD", Justification = "Night operations",
				Status = (int)IncidentRequisitionStatuses.Draft, RequestedByUserId = "requester", RowVersion = 3
			};
			_requisitionLedger = new Mock<IIncidentLedgerService<PurchaseRequisition>>();
			members.Grant(PermissionTypes.ManageIncidentProcurement);
			return new ProcurementConflictAttestationSignatureSource(Repository("req-1", () => _requisition).Object,
				new Lazy<IIncidentLedgerService<PurchaseRequisition>>(() => _requisitionLedger.Object), members.Access.Object, members.Departments.Object,
				members.Permissions.Object, members.Groups.Object, members.Roles.Object);
		}

		[Test]
		public async Task Conflict_attestation_only_the_requester_attests_and_the_flag_is_set_through_the_ledger()
		{
			var members = new Members("requester", "buyer");
			var source = AttestationSource(members);

			var subject = await source.DescribeAsync(Dept, "requester", "req-1");
			subject.CanSign.Should().BeTrue();
			subject.Title.Should().Contain("REQ-0007");
			(await source.DescribeAsync(Dept, "buyer", "req-1")).Should().Match<SignaturePointSubject>(s => s.Hidden && !s.CanSign, "only the requester attests");

			_requisition.Status = (int)IncidentRequisitionStatuses.Submitted;
			(await source.DescribeAsync(Dept, "requester", "req-1")).CanSign.Should().BeTrue("a submitted requisition can still be attested");

			var signature = SignedOver(subject, "req-1");
			_requisitionLedger.Setup(l => l.SaveAsync(It.IsAny<IncidentActor>(), It.IsAny<PurchaseRequisition>(), 3, It.IsAny<CancellationToken>()))
				.Callback((IncidentActor actor, PurchaseRequisition saved, int? version, CancellationToken _) =>
				{
					_requisition = saved;
					_requisition.RowVersion = 4;
				})
				.ReturnsAsync(() => _requisition);

			await source.OnSignedAsync(Dept, "requester", "req-1", signature);

			_requisitionLedger.Verify(l => l.SaveAsync(It.Is<IncidentActor>(a => a.UserId == "requester"), It.Is<PurchaseRequisition>(r => r.ConflictOfInterestAttested),
				3, It.IsAny<CancellationToken>()), Times.Once);
			(await source.CurrentHashAsync(signature)).Should().Be(signature.ArtifactSha256, "the flag is not part of what the requester attests about");
			(await source.DescribeAsync(Dept, null, "req-1")).RevisionId.Should().Be(subject.RevisionId);

			await source.OnSignedAsync(Dept, "requester", "req-1", signature);
			_requisitionLedger.Verify(l => l.SaveAsync(It.IsAny<IncidentActor>(), It.IsAny<PurchaseRequisition>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Once,
				"an attested requisition is not written again");

			_requisition.Status = (int)IncidentRequisitionStatuses.Approved;
			(await source.DescribeAsync(Dept, "requester", "req-1")).Should().Match<SignaturePointSubject>(s => s.Hidden && s.CannotSignReason == SharedReason("Decided"));
		}

		// ---------------------------------------------------------------- Purchase receipt acceptance

		private PurchaseReceipt _receipt;
		private IncidentCommitment _commitment;
		private Mock<IIncidentLedgerService<PurchaseReceipt>> _receiptLedger;

		private PurchaseReceiptAcceptanceSignatureSource ReceiptSource(Members members)
		{
			_receipt = new PurchaseReceipt
			{
				PurchaseReceiptId = "prc-1", DepartmentId = Dept, IncidentActivationId = Activation, IncidentCommitmentId = "com-1", IncidentReceiptId = "lrc-1",
				Quantity = 4m, Amount = 600.00m, Currency = "USD", Status = (int)IncidentReceiptStatuses.Received, AcceptedByUserId = "receiver",
				AcceptedOn = new DateTime(2026, 12, 2, 9, 0, 0), AddedOn = new DateTime(2026, 12, 2, 9, 0, 0), AddedByUserId = "receiver", RowVersion = 1
			};
			_commitment = new IncidentCommitment
			{
				IncidentCommitmentId = "com-1", DepartmentId = Dept, IncidentActivationId = Activation, CommitmentNumber = "COM-0003", PurchaseRequisitionId = "req-1",
				CommittedByUserId = "committer", Status = (int)IncidentCommitmentStatuses.Open
			};
			var logistics = new IncidentReceipt { IncidentReceiptId = "lrc-1", DepartmentId = Dept, ReceivedOn = new DateTime(2026, 12, 2, 8, 30, 0) };
			_receiptLedger = new Mock<IIncidentLedgerService<PurchaseReceipt>>();
			members.Grant(PermissionTypes.ManageIncidentProcurement);
			return new PurchaseReceiptAcceptanceSignatureSource(Repository("prc-1", () => _receipt).Object, Repository("com-1", () => _commitment).Object,
				Repository("lrc-1", () => logistics).Object, new Lazy<IIncidentLedgerService<PurchaseReceipt>>(() => _receiptLedger.Object), members.Settings.Object,
				members.Access.Object, members.Departments.Object, members.Permissions.Object, members.Groups.Object, members.Roles.Object);
		}

		[Test]
		public async Task Receipt_acceptance_a_buyer_other_than_the_committer_accepts_and_the_receipt_still_verifies()
		{
			var members = new Members("buyer", "committer");
			var source = ReceiptSource(members);

			var subject = await source.DescribeAsync(Dept, "buyer", "prc-1");
			subject.CanSign.Should().BeTrue();
			subject.Title.Should().Contain("COM-0003");
			(await source.DescribeAsync(Dept, "committer", "prc-1")).Should().Match<SignaturePointSubject>(s => !s.CanSign && !s.Hidden &&
				s.CannotSignReason == SharedReason("Separation"));

			_commitment.Status = (int)IncidentCommitmentStatuses.Void;
			(await source.DescribeAsync(Dept, "buyer", "prc-1")).Should().Match<SignaturePointSubject>(s => s.Hidden && s.CannotSignReason == SharedReason("NotReady"));
			_commitment.Status = (int)IncidentCommitmentStatuses.Open;

			var signature = SignedOver(subject, "prc-1");
			_receiptLedger.Setup(l => l.TransitionAsync(It.IsAny<IncidentActor>(), "prc-1", (int)IncidentReceiptStatuses.Accepted, null, 1, It.IsAny<CancellationToken>()))
				.Callback(() =>
				{
					_receipt.Status = (int)IncidentReceiptStatuses.Accepted;
					_receipt.AcceptedByUserId = "buyer";
					_receipt.AcceptedOn = DateTime.UtcNow;
					_receipt.RowVersion = 2;
				})
				.ReturnsAsync(() => _receipt);

			await source.OnSignedAsync(Dept, "buyer", "prc-1", signature);

			_receiptLedger.Verify(l => l.TransitionAsync(It.IsAny<IncidentActor>(), "prc-1", (int)IncidentReceiptStatuses.Accepted, null, 1, It.IsAny<CancellationToken>()), Times.Once);
			(await source.CurrentHashAsync(signature)).Should().Be(signature.ArtifactSha256, "acceptance stamps are not part of the receipt as recorded");
			(await source.DescribeAsync(Dept, null, "prc-1")).RevisionId.Should().Be(subject.RevisionId);
			(await source.DescribeAsync(Dept, "buyer", "prc-1")).Should().Match<SignaturePointSubject>(s => s.Hidden && s.CannotSignReason == SharedReason("Decided"));
		}

		[Test]
		public async Task Receipt_acceptance_the_ledger_rule_stamps_the_acceptor_and_keeps_the_committer_out()
		{
			var commitment = new IncidentCommitment
			{
				IncidentCommitmentId = "com-1", DepartmentId = Dept, IncidentActivationId = Activation, CommittedByUserId = "committer", Status = (int)IncidentCommitmentStatuses.Open
			};
			var commitments = Repository("com-1", () => commitment);
			var settings = new Mock<IIncidentBackOfficeSettingsService>();
			settings.Setup(s => s.GetAsync<IncidentFinancePolicy>(Dept, It.IsAny<bool>())).ReturnsAsync(new IncidentFinancePolicy());
			var rule = new IncidentPurchaseReceiptRule(commitments.Object, new Mock<IIncidentLedgerRepository<PurchaseReceipt>>().Object, settings.Object);

			IncidentLedgerChange<PurchaseReceipt> Accept(string userId)
			{
				var existing = new PurchaseReceipt
				{
					PurchaseReceiptId = "prc-1", DepartmentId = Dept, IncidentActivationId = Activation, IncidentCommitmentId = "com-1",
					Status = (int)IncidentReceiptStatuses.Received, AcceptedByUserId = "receiver", AcceptedOn = new DateTime(2026, 12, 2, 9, 0, 0)
				};
				var entity = new PurchaseReceipt
				{
					PurchaseReceiptId = "prc-1", DepartmentId = Dept, IncidentActivationId = Activation, IncidentCommitmentId = "com-1",
					Status = (int)IncidentReceiptStatuses.Accepted, AcceptedByUserId = "receiver", AcceptedOn = existing.AcceptedOn
				};
				return new IncidentLedgerChange<PurchaseReceipt>
				{
					Actor = new IncidentActor { DepartmentId = Dept, UserId = userId }, Entity = entity, Existing = existing, IsTransition = true,
					OldStatus = (int)IncidentReceiptStatuses.Received, NewStatus = (int)IncidentReceiptStatuses.Accepted
				};
			}

			var accepted = Accept("buyer");
			await rule.BeforeSaveAsync(accepted, CancellationToken.None);
			accepted.Entity.AcceptedByUserId.Should().Be("buyer");
			accepted.Entity.AcceptedOn.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));

			var committer = async () => await rule.BeforeSaveAsync(Accept("committer"), CancellationToken.None);
			(await committer.Should().ThrowAsync<IncidentRuleException>()).Which.MessageKey.Should().Be("SeparationOfDuties");
		}

		// ---------------------------------------------------------------- Import second approval

		private ImportRun _run;
		private Mock<IDepartmentImportAccessService> _importAccess;
		private Mock<IImportApprovalService> _approval;

		private ImportSecondApprovalSignatureSource ImportSource()
		{
			_run = new ImportRun
			{
				Id = "run-1", DepartmentId = Dept, WorkspaceId = "ws-1", Kind = (int)ImportRunKind.Commit, Status = (int)ImportRunStatus.AwaitingChecker,
				DatasetIds = "[\"units\",\"personnel\"]", WriteMode = 1, ApprovalDigest = "D1GEST", ConsequenceDecisions = "{\"invite\":true}",
				RequestedBy = "maker", RequestedOn = new DateTime(2026, 12, 3, 9, 0, 0), ApprovedBy = "maker", ApprovedOn = new DateTime(2026, 12, 3, 9, 5, 0)
			};
			var runs = new Mock<IImportRunsRepository>();
			runs.Setup(r => r.GetByIdAsync(Dept, "run-1", It.IsAny<CancellationToken>())).ReturnsAsync(() => _run);
			_importAccess = new Mock<IDepartmentImportAccessService>();
			_importAccess.Setup(a => a.CanManageAsync(Dept, It.IsIn("checker", "maker"), It.IsAny<bool>())).ReturnsAsync(true);
			_approval = new Mock<IImportApprovalService>();
			return new ImportSecondApprovalSignatureSource(runs.Object, _importAccess.Object, new Lazy<IImportApprovalService>(() => _approval.Object));
		}

		[Test]
		public async Task Import_second_approval_another_administrator_signs_and_the_first_approver_is_kept_out()
		{
			var source = ImportSource();

			var subject = await source.DescribeAsync(Dept, "checker", "run-1");
			subject.CanSign.Should().BeTrue();
			subject.Artifact.Should().Contain("digest=d1gest").And.Contain("datasets=personnel,units");
			(await source.DescribeAsync(Dept, "maker", "run-1")).Should().Match<SignaturePointSubject>(s => !s.CanSign && !s.Hidden &&
				s.CannotSignReason == SharedReason("Separation"));
			(await source.DescribeAsync(Dept, "member", "run-1")).Should().Match<SignaturePointSubject>(s => s.Hidden && s.CannotSignReason == SharedReason("NotAllowed"));

			_run.Authority = "{\"Kind\":2,\"StaffOperator\":\"staff-1\"}";
			(await source.DescribeAsync(Dept, "checker", "run-1")).Should().Match<SignaturePointSubject>(s => s.Hidden && s.CannotSignReason == SharedReason("NotReady"),
				"a staff-run import needs its staff checker first");
			_run.Authority = null;

			_run.Kind = (int)ImportRunKind.Analysis;
			(await source.DescribeAsync(Dept, "checker", "run-1")).Should().BeNull("only a commit (or a staff rollback) is signed");
		}

		[Test]
		public async Task Import_second_approval_the_signature_approves_as_checker_and_still_verifies_after()
		{
			var source = ImportSource();
			var subject = await source.DescribeAsync(Dept, "checker", "run-1");
			var signature = SignedOver(subject, "run-1");
			_approval.Setup(a => a.ApproveAsCheckerAsync(Dept, "checker", "run-1", It.IsAny<CancellationToken>()))
				.Callback(() =>
				{
					_run.Status = (int)ImportRunStatus.Queued;
					_run.SecondApprovedBy = "checker";
					_run.SecondApprovedOn = DateTime.UtcNow;
				})
				.ReturnsAsync(() => _run);

			await source.OnSignedAsync(Dept, "checker", "run-1", signature);

			_approval.Verify(a => a.ApproveAsCheckerAsync(Dept, "checker", "run-1", It.IsAny<CancellationToken>()), Times.Once);
			(await source.CurrentHashAsync(signature)).Should().Be(signature.ArtifactSha256);
			(await source.DescribeAsync(Dept, null, "run-1")).RevisionId.Should().Be(subject.RevisionId);
			(await source.DescribeAsync(Dept, "checker", "run-1")).Should().Match<SignaturePointSubject>(s => s.Hidden && s.CannotSignReason == SharedReason("Decided"));
		}

		[Test]
		public async Task Import_second_approval_a_refused_approval_is_reported_in_the_imports_own_words()
		{
			var source = ImportSource();
			var signature = SignedOver(await source.DescribeAsync(Dept, "checker", "run-1"), "run-1");
			_approval.Setup(a => a.ApproveAsCheckerAsync(Dept, "checker", "run-1", It.IsAny<CancellationToken>()))
				.ThrowsAsync(new DepartmentImportException("import_checker_must_differ"));

			var refused = async () => await source.OnSignedAsync(Dept, "checker", "run-1", signature);

			var message = (await refused.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
			message.Should().Be(ImportSecondApprovalSignatureSource.ImportText("import_checker_must_differ")).And.NotBe("Error.import_checker_must_differ");

			_run.ApprovalDigest = "OTHER";
			_approval.Invocations.Clear();
			var stale = async () => await source.OnSignedAsync(Dept, "checker", "run-1", signature);
			await stale.Should().ThrowAsync<InvalidOperationException>();
			_approval.Verify(a => a.ApproveAsCheckerAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- Training submission verification

		private static SignatureProof SteppedUp(string userId)
		{
			var proof = SignatureProof.SessionOnly(userId, "10.0.0.9", "tests");
			proof.StepUpVerifiedOnUtc = DateTime.UtcNow;
			proof.StepUpMethod = 1;
			return proof;
		}

		[Test]
		public async Task Training_verification_without_a_step_up_verifies_nothing()
		{
			var signatures = new Mock<ISignatureService>();
			signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(SignatureResult.Of(SignatureOutcomes.StepUpRequired));
			var world = new TrainingSubmissionTests.World(new Lazy<ISignatureService>(() => signatures.Object));
			var record = await world.SubmitAsync(TrainingSubmissionTests.Member, null, TrainingSubmissionTests.File("certificate.pdf", TrainingSubmissionTests.Pdf()));

			var outcome = await world.Service.ApproveAsync(TrainingSubmissionTests.Dept, record.LearningRecordId, TrainingSubmissionTests.Captain, "ok", 7.5m,
				CancellationToken.None, SignatureProof.SessionOnly(TrainingSubmissionTests.Captain));

			outcome.Refusal.Should().Be(TrainingSubmissionSignature.StepUpRequired);
			world.Stored(record.LearningRecordId).Status.Should().NotBe((int)LearningRecordStatuses.Verified);
			world.Stored(record.LearningRecordId).Hours.Should().Be(record.Hours);
			signatures.Verify(s => s.SignAsync(It.Is<SignatureRequest>(r => r.Use == SignatureUse.TrainingSubmissionVerification), It.IsAny<SignatureProof>(),
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Training_verification_signs_the_submission_as_approved_and_the_stored_record_recomputes_the_same_hash()
		{
			SignatureRequest signed = null;
			var signatures = new Mock<ISignatureService>();
			signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((SignatureRequest request, SignatureProof proof, CancellationToken _) =>
				{
					signed = request;
					return new SignatureResult
					{
						Outcome = SignatureOutcomes.Signed,
						Record = new SignatureRecord
						{
							SignatureRecordId = 81, DepartmentId = request.DepartmentId, SubjectId = request.SubjectId, RevisionId = request.RevisionId,
							ArtifactSha256 = request.ArtifactSha256, SignerUserId = proof.UserId
						}
					};
				});
			var world = new TrainingSubmissionTests.World(new Lazy<ISignatureService>(() => signatures.Object));
			var record = await world.SubmitAsync(TrainingSubmissionTests.Member, null, TrainingSubmissionTests.File("certificate.pdf", TrainingSubmissionTests.Pdf()));

			var outcome = await world.Service.ApproveAsync(TrainingSubmissionTests.Dept, record.LearningRecordId, TrainingSubmissionTests.Captain, "Checked", 7.5m,
				CancellationToken.None, SteppedUp(TrainingSubmissionTests.Captain));

			outcome.Refusal.Should().BeNull();
			var stored = world.Stored(record.LearningRecordId);
			stored.Should().Match<LearningRecord>(r => r.Status == (int)LearningRecordStatuses.Verified && r.Hours == 7.5m);
			signed.Should().NotBeNull();
			signed.SubjectId.Should().Be(record.LearningRecordId.ToString(CultureInfo.InvariantCulture));
			signed.StatementText.Should().NotBeNullOrWhiteSpace();
			signed.ArtifactSha256.Should().Be(TrainingSubmissionSignature.Hash(stored, 7.5m, world.Files), "the artifact carries the hours as approved");

			var verification = new TrainingSubmissionVerificationArtifactSource(new Lazy<ILearningRecordService>(() => world.Ledger));
			var signature = new SignatureRecord { DepartmentId = TrainingSubmissionTests.Dept, SubjectId = signed.SubjectId, ArtifactSha256 = signed.ArtifactSha256 };
			verification.Kind.Should().Be(SignatureSubjectKinds.TrainingSubmissionVerification);
			(await verification.CurrentHashAsync(signature)).Should().Be(signed.ArtifactSha256, "verification recomputes the artifact from the stored record");
			signatures.Verify(s => s.VoidAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

			world.Files.Single().Sha256 = new string('0', 64);
			(await verification.CurrentHashAsync(signature)).Should().NotBe(signed.ArtifactSha256, "swapped evidence no longer matches the signature");
		}

		[Test]
		public async Task Training_verification_a_refused_verification_voids_the_signature_and_no_proof_keeps_the_unsigned_path()
		{
			var world = (TrainingSubmissionTests.World)null;
			var signatures = new Mock<ISignatureService>();
			signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((SignatureRequest request, SignatureProof proof, CancellationToken _) =>
				{
					// Someone else decides the submission between the signature and the verification.
					world.Records.Rows.Single(r => r.LearningRecordId.ToString(CultureInfo.InvariantCulture) == request.SubjectId).Status = (int)LearningRecordStatuses.Verified;
					return new SignatureResult
					{
						Outcome = SignatureOutcomes.Signed,
						Record = new SignatureRecord { SignatureRecordId = 82, DepartmentId = request.DepartmentId, SubjectId = request.SubjectId, ArtifactSha256 = request.ArtifactSha256 }
					};
				});
			world = new TrainingSubmissionTests.World(new Lazy<ISignatureService>(() => signatures.Object));
			var first = await world.SubmitAsync();

			var refused = await world.Service.ApproveAsync(TrainingSubmissionTests.Dept, first.LearningRecordId, TrainingSubmissionTests.Captain, null, null,
				CancellationToken.None, SteppedUp(TrainingSubmissionTests.Captain));

			refused.Refusal.Should().NotBeNull();
			signatures.Verify(s => s.VoidAsync(TrainingSubmissionTests.Dept, 82, TrainingSubmissionTests.Captain, It.Is<string>(r => r.StartsWith("module_refused")),
				It.IsAny<CancellationToken>()), Times.Once);

			var second = await world.SubmitAsync();
			signatures.Invocations.Clear();
			(await world.Service.ApproveAsync(TrainingSubmissionTests.Dept, second.LearningRecordId, TrainingSubmissionTests.Captain, null, null)).Refusal.Should().BeNull();
			signatures.Verify(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()), Times.Never,
				"a service caller without a proof (worker, older path) is not asked to sign");
		}
	}
}
