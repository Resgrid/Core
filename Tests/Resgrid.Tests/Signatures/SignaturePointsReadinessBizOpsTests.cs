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
using Resgrid.Model.Checklists;
using Resgrid.Model.CostRecovery.CalOesMars;
using Resgrid.Model.Inventories;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services.Signatures;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// e-Sign §20 signature points in Readiness (work-order spend approval, work-order verification, inventory count witness) and Business
	/// Operations (time report contractor signature, compliance document attestation, Cal OES rate profile and F-42 responder signatures).
	/// Each artifact holds only what the decision does not change, so the signature still verifies after the module records the decision.
	/// </summary>
	[TestFixture]
	public class SignaturePointsReadinessBizOpsTests
	{
		private const int Dept = 52;
		private static readonly DateTime SignedOn = new DateTime(2026, 12, 7, 18, 30, 0, DateTimeKind.Utc);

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

		private static SignatureRecord SignedOver(SignaturePointSubject subject, string statement = "I approve this as shown.") => new SignatureRecord
		{
			DepartmentId = Dept, ArtifactSha256 = subject.ArtifactSha256, RevisionId = subject.RevisionId, Level = (int)SignatureLevels.StepUp,
			StatementText = statement, SignerNameSnapshot = "Sam Signer", SignedOn = SignedOn, IpAddress = "10.0.0.7", UserAgent = "test-agent"
		};

		private static Lazy<T> Lazy<T>(Mock<T> mock) where T : class => new Lazy<T>(() => mock.Object);

		private static Mock<IProtectedGrantContext> Grant()
		{
			var grant = new Mock<IProtectedGrantContext>();
			grant.SetupGet(g => g.GrantToken).Returns("grant-token");
			return grant;
		}

		// ---------------------------------------------------------------- Work orders (shared)

		private static readonly string OrderId = Guid.Parse("6f9c1f8e-2a51-4f0e-9a43-6f1f0c2d9b11").ToString("D");
		private WorkOrder _order;
		private WorkOrderContent _fields;
		private Mock<IWorkOrderRepository> _orders;
		private Mock<IWorkOrderAuthorizationService> _woAuth;
		private Mock<IReadinessAccessService> _readiness;

		private void StoreFields() => _order.Content = JsonConvert.SerializeObject(new { Fields = _fields });

		private void WorkOrderMocks()
		{
			_orders = new Mock<IWorkOrderRepository>();
			_orders.Setup(o => o.GetAsync<WorkOrder>(Dept, OrderId, It.IsAny<bool>())).ReturnsAsync(() => _order);
			_woAuth = new Mock<IWorkOrderAuthorizationService>();
			_woAuth.Setup(a => a.ScopeAsync(It.IsAny<ChecklistActor>())).ReturnsAsync(new WorkOrderReadScope { All = true });
			_woAuth.Setup(a => a.CanManageAsync(It.Is<ChecklistActor>(x => x.UserId == "manager" || x.UserId == "tech"), 5)).ReturnsAsync(true);
			_readiness = new Mock<IReadinessAccessService>();
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(true);
		}

		// ---------------------------------------------------------------- Work order spend approval (L2)

		private Mock<IWorkOrderOperationsService> _operations;

		private WorkOrderSpendApprovalSignatureSource SpendSource()
		{
			WorkOrderMocks();
			_fields = new WorkOrderContent
			{
				Title = "Replace pump seal", Currency = "USD",
				Approval = new WorkOrderApproval { State = WorkOrderApprovalState.Requested, Amount = 1250.50m, Currency = "USD", RequestedBy = "requester", RequestedOn = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc) }
			};
			_order = new WorkOrder { Id = OrderId, DepartmentId = Dept, Status = (int)WorkOrderStatus.InProgress, Revision = 7, TargetGroupId = 5, DisplayNumber = "WO-2026-000042", CreatedBy = "requester" };
			StoreFields();
			_operations = new Mock<IWorkOrderOperationsService>();
			return new WorkOrderSpendApprovalSignatureSource(_orders.Object, Lazy(_woAuth), Lazy(_readiness), Lazy(_operations), Grant().Object);
		}

		[Test]
		public async Task SpendApproval_manager_can_sign_an_open_request()
		{
			var source = SpendSource();
			var subject = await source.DescribeAsync(Dept, "manager", OrderId);
			subject.CanSign.Should().BeTrue();
			subject.Hidden.Should().BeFalse();
			subject.Title.Should().Contain("WO-2026-000042");
		}

		[Test]
		public async Task SpendApproval_requester_cannot_approve_their_own_request()
		{
			var source = SpendSource();
			var subject = await source.DescribeAsync(Dept, "requester", OrderId);
			subject.CanSign.Should().BeFalse();
			subject.CannotSignReason.Should().Be(SharedReason("Separation"));
			subject.Hidden.Should().BeFalse();
		}

		[Test]
		public async Task SpendApproval_member_who_does_not_manage_the_group_does_not_see_the_panel()
		{
			var source = SpendSource();
			var subject = await source.DescribeAsync(Dept, "member", OrderId);
			subject.CanSign.Should().BeFalse();
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task SpendApproval_no_request_is_no_point()
		{
			var source = SpendSource();
			_fields.Approval = null;
			StoreFields();
			(await source.DescribeAsync(Dept, "manager", OrderId)).Should().BeNull();
		}

		[Test]
		public async Task SpendApproval_artifact_is_unchanged_by_the_decision()
		{
			var source = SpendSource();
			var before = await source.DescribeAsync(Dept, null, OrderId);

			_fields.Approval.State = WorkOrderApprovalState.Approved;
			_fields.Approval.DecidedBy = "manager";
			_fields.Approval.DecidedOn = SignedOn;
			_fields.Approval.Reason = "I approve this as shown.";
			_fields.ApprovedCost = 1250.50m;
			_order.Revision = 8;
			StoreFields();

			var after = await source.DescribeAsync(Dept, null, OrderId);
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
			var decided = await source.DescribeAsync(Dept, "manager", OrderId);
			decided.CanSign.Should().BeFalse();
			decided.CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		[Test]
		public async Task SpendApproval_a_new_amount_is_a_new_revision()
		{
			var source = SpendSource();
			var before = await source.DescribeAsync(Dept, null, OrderId);
			_fields.Approval.Amount = 2000m;
			StoreFields();
			(await source.DescribeAsync(Dept, null, OrderId)).RevisionId.Should().NotBe(before.RevisionId);
		}

		[Test]
		public async Task SpendApproval_signature_records_the_approval_with_the_statement_as_reason()
		{
			var source = SpendSource();
			var subject = await source.DescribeAsync(Dept, "manager", OrderId);
			await source.OnSignedAsync(Dept, "manager", OrderId, SignedOver(subject));

			_operations.Verify(o => o.DecideApprovalAsync(It.Is<ChecklistActor>(a => a.DepartmentId == Dept && a.UserId == "manager" && a.GrantToken == "grant-token"), OrderId,
				It.Is<WorkOrderApprovalInput>(i => i.Approve && i.Amount == 1250.50m && i.Revision == 7 && i.Reason == "I approve this as shown.")), Times.Once);
		}

		[Test]
		public async Task SpendApproval_changed_request_after_signing_is_refused()
		{
			var source = SpendSource();
			var subject = await source.DescribeAsync(Dept, "manager", OrderId);
			_fields.Approval.Amount = 9999m;
			StoreFields();

			Func<Task> act = () => source.OnSignedAsync(Dept, "manager", OrderId, SignedOver(subject));
			await act.Should().ThrowAsync<InvalidOperationException>();
			_operations.Verify(o => o.DecideApprovalAsync(It.IsAny<ChecklistActor>(), It.IsAny<string>(), It.IsAny<WorkOrderApprovalInput>()), Times.Never);
		}

		[Test]
		public async Task SpendApproval_module_refusal_surfaces_the_module_text()
		{
			var source = SpendSource();
			var subject = await source.DescribeAsync(Dept, "manager", OrderId);
			_operations.Setup(o => o.DecideApprovalAsync(It.IsAny<ChecklistActor>(), OrderId, It.IsAny<WorkOrderApprovalInput>())).ThrowsAsync(new WorkOrderException(409, "Conflict"));

			Func<Task> act = () => source.OnSignedAsync(Dept, "manager", OrderId, SignedOver(subject));
			(await act.Should().ThrowAsync<InvalidOperationException>()).Which.InnerException.Should().BeOfType<WorkOrderException>();
		}

		// ---------------------------------------------------------------- Work order verification (L2)

		private Mock<IWorkOrdersService> _workOrders;

		private WorkOrderVerificationSignatureSource VerificationSource(bool safetyCritical = true)
		{
			WorkOrderMocks();
			_fields = new WorkOrderContent
			{
				Title = "Replace pump seal", Currency = "USD", SafetyCritical = safetyCritical,
				Steps = new List<WorkOrderTaskStep> { new WorkOrderTaskStep { Text = "Isolate pump", Completed = true }, new WorkOrderTaskStep { Text = "Replace seal", Completed = true } }
			};
			_order = new WorkOrder
			{
				Id = OrderId, DepartmentId = Dept, Status = (int)WorkOrderStatus.Completed, Revision = 11, TargetGroupId = 5, TargetUnitId = 9, DisplayNumber = "WO-2026-000042",
				CompletedBy = "tech", CompletedOn = new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc)
			};
			StoreFields();
			_orders.Setup(o => o.ChildrenAsync<WorkOrderLabor>(Dept, OrderId, It.IsAny<int>())).ReturnsAsync(new List<WorkOrderLabor>
			{
				new WorkOrderLabor { Id = "lab-1", DepartmentId = Dept, WorkOrderId = OrderId, UserId = "tech", Content = JsonConvert.SerializeObject(new WorkOrderLaborContent { Hours = 2.5m }) }
			});
			_orders.Setup(o => o.ChildrenAsync<WorkOrderPart>(Dept, OrderId, It.IsAny<int>())).ReturnsAsync(new List<WorkOrderPart>
			{
				new WorkOrderPart { Id = "part-1", DepartmentId = Dept, WorkOrderId = OrderId, InventoryItemId = "seal-kit", IssuedQuantity = 1, ConsumedQuantity = 1 }
			});
			_workOrders = new Mock<IWorkOrdersService>();
			return new WorkOrderVerificationSignatureSource(_orders.Object, Lazy(_woAuth), Lazy(_readiness), Lazy(_workOrders), Grant().Object);
		}

		[Test]
		public async Task Verification_manager_can_sign_completed_work()
		{
			var source = VerificationSource();
			var subject = await source.DescribeAsync(Dept, "manager", OrderId);
			subject.CanSign.Should().BeTrue();
			subject.Artifact.Should().Contain("laborHours=2.5").And.Contain("step=1|Isolate pump").And.Contain("part=part-1|seal-kit|1|1|0");
		}

		[Test]
		public async Task Verification_safety_critical_work_needs_someone_other_than_who_completed_it()
		{
			var source = VerificationSource();
			var subject = await source.DescribeAsync(Dept, "tech", OrderId);
			subject.CanSign.Should().BeFalse();
			subject.CannotSignReason.Should().Be(SharedReason("Separation"));
			subject.Hidden.Should().BeFalse();
		}

		[Test]
		public async Task Verification_routine_work_may_be_verified_by_who_completed_it()
		{
			var source = VerificationSource(safetyCritical: false);
			(await source.DescribeAsync(Dept, "tech", OrderId)).CanSign.Should().BeTrue();
		}

		[Test]
		public async Task Verification_member_who_does_not_manage_the_group_does_not_see_the_panel()
		{
			var source = VerificationSource();
			var subject = await source.DescribeAsync(Dept, "member", OrderId);
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task Verification_work_not_yet_completed_is_no_point()
		{
			var source = VerificationSource();
			_order.Status = (int)WorkOrderStatus.InProgress;
			_order.CompletedOn = null;
			(await source.DescribeAsync(Dept, "manager", OrderId)).Should().BeNull();
		}

		[Test]
		public async Task Verification_artifact_is_unchanged_by_closing()
		{
			var source = VerificationSource();
			var before = await source.DescribeAsync(Dept, null, OrderId);

			_order.Status = (int)WorkOrderStatus.Closed;
			_order.ClosedOn = SignedOn;
			_order.VerifiedBy = "manager";
			_order.Revision = 12;
			_fields.VerificationEvidence = "I approve this as shown.";
			StoreFields();

			var after = await source.DescribeAsync(Dept, null, OrderId);
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
			(await source.DescribeAsync(Dept, "manager", OrderId)).CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		[Test]
		public async Task Verification_signature_closes_the_order_with_the_statement_as_evidence()
		{
			var source = VerificationSource();
			var subject = await source.DescribeAsync(Dept, "manager", OrderId);
			await source.OnSignedAsync(Dept, "manager", OrderId, SignedOver(subject));

			_workOrders.Verify(w => w.TransitionAsync(It.Is<ChecklistActor>(a => a.UserId == "manager" && a.DepartmentId == Dept), OrderId,
				It.Is<WorkOrderTransition>(t => t.Status == WorkOrderStatus.Closed && t.Revision == 11 && t.VerificationEvidence == "I approve this as shown.")), Times.Once);
		}

		// ---------------------------------------------------------------- Inventory count witness (L2)

		private static readonly string RequestId = Guid.Parse("0b3d2a4c-77e1-4a8f-b1d5-3c9e8f7a6b55").ToString("D");
		private InventoryOperation _operation;
		private InventoryOperationContent _operationContent;
		private List<InventoryCountItem> _lines;
		private Mock<IInventoryStockService> _stock;

		private void StoreOperation() => _operation.Content = JsonConvert.SerializeObject(_operationContent);

		private InventoryCountWitnessSignatureSource WitnessSource()
		{
			_operationContent = new InventoryOperationContent
			{
				PerformerId = "counter", PendingKind = "count", PendingCount = new InventoryCountComplete { CountId = "count-1", Revision = 3, RequestId = RequestId }
			};
			_operation = new InventoryOperation { Id = "op-1", DepartmentId = Dept, State = 1, RequestId = RequestId };
			StoreOperation();
			var count = new InventoryCount { Id = "count-1", DepartmentId = Dept, LocationId = "loc-1", Status = 1, OperationId = "op-1", Content = JsonConvert.SerializeObject(new InventoryCountContent { Name = "Drug box A" }) };
			_lines = new List<InventoryCountItem>
			{
				new InventoryCountItem { Id = "line-2", DepartmentId = Dept, CountId = "count-1", ItemId = "morphine", LocationId = "loc-1", LotId = "lot-9", ExpectedQuantity = 4, CountedQuantity = 4 },
				new InventoryCountItem { Id = "line-1", DepartmentId = Dept, CountId = "count-1", ItemId = "fentanyl", LocationId = "loc-1", ExpectedQuantity = 2, CountedQuantity = 1 }
			};

			var store = new Mock<IInventoryStore>();
			store.Setup(s => s.RequestAsync(Dept, RequestId)).ReturnsAsync(() => _operation);
			store.Setup(s => s.GetAsync<InventoryCount>(Dept, "count-1")).ReturnsAsync(count);
			store.Setup(s => s.RelatedAsync<InventoryCountItem>(Dept, "CountId", "count-1")).ReturnsAsync(() => _lines);
			var auth = new Mock<IInventoryAuthorizationService>();
			auth.Setup(a => a.RequireAsync(It.Is<InventoryActor>(x => x.UserId == "member"), It.IsAny<bool>(), It.IsAny<PermissionTypes?>(), It.IsAny<int?>()))
				.ThrowsAsync(new InventoryException(403, "PermissionRequired"));
			_stock = new Mock<IInventoryStockService>();
			return new InventoryCountWitnessSignatureSource(store.Object, Lazy(auth), Lazy(_stock), Grant().Object);
		}

		[Test]
		public async Task CountWitness_controlled_substance_manager_can_witness()
		{
			var source = WitnessSource();
			var subject = await source.DescribeAsync(Dept, "witness", RequestId);
			subject.CanSign.Should().BeTrue();
			subject.Title.Should().Contain("Drug box A");
			subject.Artifact.IndexOf("line=line-1", StringComparison.Ordinal).Should().BeLessThan(subject.Artifact.IndexOf("line=line-2", StringComparison.Ordinal));
		}

		[Test]
		public async Task CountWitness_who_counted_cannot_witness()
		{
			var source = WitnessSource();
			var subject = await source.DescribeAsync(Dept, "counter", RequestId);
			subject.CanSign.Should().BeFalse();
			subject.CannotSignReason.Should().Be(SharedReason("Separation"));
			subject.Hidden.Should().BeFalse();
		}

		[Test]
		public async Task CountWitness_member_without_the_permission_does_not_see_the_panel()
		{
			var source = WitnessSource();
			var subject = await source.DescribeAsync(Dept, "member", RequestId);
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task CountWitness_operation_that_is_not_a_count_is_no_point()
		{
			var source = WitnessSource();
			_operationContent.PendingCount = null;
			StoreOperation();
			(await source.DescribeAsync(Dept, "witness", RequestId)).Should().BeNull();
		}

		[Test]
		public async Task CountWitness_artifact_is_unchanged_by_witnessing()
		{
			var source = WitnessSource();
			var before = await source.DescribeAsync(Dept, null, RequestId);

			_operation.State = 2;
			_operation.WitnessUserId = "witness";
			_operationContent.WitnessId = "witness";
			_operationContent.WitnessedOn = SignedOn;
			_operationContent.Attestation = "I approve this as shown.";
			_operationContent.PendingKind = null;
			_operationContent.Result = new InventoryResult();
			StoreOperation();
			foreach (var line in _lines) line.TransactionId = "tx-" + line.Id;

			var after = await source.DescribeAsync(Dept, null, RequestId);
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
			(await source.DescribeAsync(Dept, "witness", RequestId)).CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		[Test]
		public async Task CountWitness_a_changed_counted_quantity_is_a_new_revision()
		{
			var source = WitnessSource();
			var before = await source.DescribeAsync(Dept, null, RequestId);
			_lines[1].CountedQuantity = 2;
			(await source.DescribeAsync(Dept, null, RequestId)).RevisionId.Should().NotBe(before.RevisionId);
		}

		[Test]
		public async Task CountWitness_signature_witnesses_with_the_statement_as_attestation()
		{
			var source = WitnessSource();
			var subject = await source.DescribeAsync(Dept, "witness", RequestId);
			await source.OnSignedAsync(Dept, "witness", RequestId, SignedOver(subject));

			_stock.Verify(s => s.WitnessAsync(It.Is<InventoryActor>(a => a.UserId == "witness" && a.DepartmentId == Dept && a.GrantToken == "grant-token"), RequestId,
				"I approve this as shown."), Times.Once);
		}

		// ---------------------------------------------------------------- Business Ops permissions

		/// <summary>"admin" is a department administrator; everyone else holds no Business Ops permission (no permission rows, no roles).</summary>
		private static BusinessOpsSignerPermissions Permissions()
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>()))
				.ReturnsAsync((string userId, int departmentId, bool _) => new DepartmentMember { UserId = userId, DepartmentId = departmentId, IsAdmin = userId == "admin" });
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = "owner" });
			var permissions = new Mock<IPermissionsService>();
			var groups = new Mock<IDepartmentGroupsService>();
			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
			return new BusinessOpsSignerPermissions(departments.Object, permissions.Object, groups.Object, roles.Object);
		}

		[Test]
		public async Task Permissions_administrator_holds_and_plain_member_does_not()
		{
			var permissions = Permissions();
			(await permissions.HoldsAsync("admin", Dept, PermissionTypes.ManageContracts)).Should().BeTrue();
			(await permissions.HoldsAsync("member", Dept, PermissionTypes.ManageContracts)).Should().BeFalse();
			(await permissions.HoldsAsync(null, Dept, PermissionTypes.ManageContracts)).Should().BeFalse();
		}

		// ---------------------------------------------------------------- Time report contractor signature (L2)

		private DeploymentTimeReport _report;
		private Mock<ITimeTrackingService> _timeTracking;
		private List<SignatureRecord> _timeReportSignatures;

		private TimeReportContractorSignatureSource TimeReportSource()
		{
			_report = new DeploymentTimeReport
			{
				DeploymentTimeReportId = "dtr-1", DeploymentId = "dep-1", DepartmentId = Dept, ReportNumber = 12, ReportDate = new DateTime(2026, 12, 5), DeploymentUnitId = "du-1",
				Status = (int)DeploymentTimeReportStatuses.Submitted, IncidentNumber = "CA-XYZ-001",
				Entries = new List<DeploymentTimeEntry>
				{
					new DeploymentTimeEntry { DeploymentTimeEntryId = "e-2", DeploymentUnitId = "du-1", SortOrder = 2, StartTime = new DateTime(2026, 12, 5, 13, 0, 0), EndTime = new DateTime(2026, 12, 5, 19, 0, 0) },
					new DeploymentTimeEntry { DeploymentTimeEntryId = "e-1", DeploymentUnitId = "du-1", SortOrder = 1, StartTime = new DateTime(2026, 12, 5, 6, 0, 0), EndTime = new DateTime(2026, 12, 5, 12, 0, 0), UnpaidBreakMinutes = 30 }
				}
			};
			_timeTracking = new Mock<ITimeTrackingService>();
			_timeTracking.Setup(t => t.GetTimeReportByIdAsync("dtr-1", Dept)).ReturnsAsync(() => _report);
			var deployment = new Deployment { DeploymentId = "dep-1", DepartmentId = Dept };
			var deployments = new Mock<IDeploymentService>();
			deployments.Setup(d => d.GetDeploymentByIdAsync("dep-1", Dept)).ReturnsAsync(deployment);
			deployments.Setup(d => d.GetTimeAccessAsync(deployment, It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync((Deployment _, string userId, bool canManage) => userId switch
			{
				"crew" => new DeploymentTimeAccess { IsRostered = true, CrewUnitIds = new List<string> { "du-1" } },
				"rostered" => new DeploymentTimeAccess { IsRostered = true },
				_ => new DeploymentTimeAccess { CanManage = canManage }
			});
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.Deployments, Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);
			_timeReportSignatures = new List<SignatureRecord>();
			var signatures = new Mock<ISignatureRecordsRepository>();
			signatures.Setup(s => s.GetForSubjectAsync(Dept, (int)SignatureSubjectKinds.TimeReportContractorSignature, "dtr-1")).ReturnsAsync(() => _timeReportSignatures);
			return new TimeReportContractorSignatureSource(Lazy(_timeTracking), Lazy(deployments), Lazy(flags), Permissions(), signatures.Object);
		}

		[Test]
		public async Task TimeReport_crew_member_can_sign_as_contractor()
		{
			var source = TimeReportSource();
			var subject = await source.DescribeAsync(Dept, "crew", "dtr-1");
			subject.CanSign.Should().BeTrue();
			subject.Artifact.Should().Contain("totalHours=11.5");
			subject.Artifact.IndexOf("entry=e-1", StringComparison.Ordinal).Should().BeLessThan(subject.Artifact.IndexOf("entry=e-2", StringComparison.Ordinal));
		}

		[Test]
		public async Task TimeReport_manager_can_sign()
		{
			var source = TimeReportSource();
			(await source.DescribeAsync(Dept, "admin", "dtr-1")).CanSign.Should().BeTrue();
		}

		[Test]
		public async Task TimeReport_rostered_member_who_cannot_act_on_the_whole_report_does_not_see_the_panel()
		{
			var source = TimeReportSource();
			var subject = await source.DescribeAsync(Dept, "rostered", "dtr-1");
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task TimeReport_member_off_the_deployment_gets_no_point()
		{
			var source = TimeReportSource();
			(await source.DescribeAsync(Dept, "outsider", "dtr-1")).Should().BeNull();
		}

		[Test]
		public async Task TimeReport_billed_report_cannot_be_signed()
		{
			var source = TimeReportSource();
			_report.Status = (int)DeploymentTimeReportStatuses.Billed;
			var subject = await source.DescribeAsync(Dept, "crew", "dtr-1");
			subject.CannotSignReason.Should().Be(SharedReason("NotReady"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task TimeReport_artifact_is_unchanged_by_signing_approval_and_billing()
		{
			var source = TimeReportSource();
			var before = await source.DescribeAsync(Dept, null, "dtr-1");

			_report.ContractorSignedByUserId = "crew";
			_report.ContractorSignedOn = SignedOn;
			_report.CustomerSignerName = "Pat Customer";
			_report.CustomerSignedOn = SignedOn;
			_report.Status = (int)DeploymentTimeReportStatuses.Billed;
			_report.ApprovedByUserId = "admin";
			_report.ApprovedOn = SignedOn;
			_report.InvoiceId = "inv-1";
			_report.Notes = "Billed on invoice 1";

			var after = await source.DescribeAsync(Dept, null, "dtr-1");
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
		}

		[Test]
		public async Task TimeReport_once_signed_on_this_revision_the_point_is_decided_until_an_entry_changes()
		{
			var source = TimeReportSource();
			var subject = await source.DescribeAsync(Dept, "crew", "dtr-1");
			_timeReportSignatures.Add(SignedOver(subject));

			var signed = await source.DescribeAsync(Dept, "crew", "dtr-1");
			signed.CannotSignReason.Should().Be(SharedReason("Decided"));

			_report.Entries[0].EndTime = _report.Entries[0].EndTime.AddHours(1);
			var edited = await source.DescribeAsync(Dept, "crew", "dtr-1");
			edited.RevisionId.Should().NotBe(subject.RevisionId);
			edited.CanSign.Should().BeTrue();
		}

		[Test]
		public async Task TimeReport_signature_records_the_contractor_and_leaves_the_customer()
		{
			var source = TimeReportSource();
			var subject = await source.DescribeAsync(Dept, "crew", "dtr-1");
			await source.OnSignedAsync(Dept, "crew", "dtr-1", SignedOver(subject));

			_timeTracking.Verify(t => t.SignTimeReportAsync("dtr-1", Dept, true, null, "crew", "10.0.0.7", "test-agent", It.IsAny<CancellationToken>()), Times.Once);
		}

		// ---------------------------------------------------------------- Compliance document attestation (L1)

		private DepartmentComplianceDocument _document;

		private ComplianceDocumentAttestationSignatureSource ComplianceSource()
		{
			_document = new DepartmentComplianceDocument
			{
				DepartmentComplianceDocumentId = 31, DepartmentId = Dept, DocumentType = 1, Name = "Workers comp certificate", DocumentNumber = "WC-7781", Issuer = "State Fund",
				EffectiveOn = DateTime.UtcNow.Date.AddMonths(-1), ExpiresOn = DateTime.UtcNow.Date.AddMonths(11), FileName = "wc.pdf", FileSize = 3, Data = new byte[] { 1, 2, 3 }
			};
			var contracts = new Mock<IServiceContractService>();
			contracts.Setup(c => c.GetComplianceDocumentAsync(31, Dept, true)).ReturnsAsync(() => _document);
			var access = new Mock<IBusinessOperationsAccessService>();
			access.Setup(a => a.CanUseContractorBillingAsync(Dept)).ReturnsAsync(true);
			return new ComplianceDocumentAttestationSignatureSource(Lazy(contracts), Lazy(access), Permissions());
		}

		[Test]
		public async Task Compliance_contract_manager_can_attest()
		{
			var source = ComplianceSource();
			var subject = await source.DescribeAsync(Dept, "admin", "31");
			subject.CanSign.Should().BeTrue();
			subject.Artifact.Should().Contain("sha256=");
		}

		[Test]
		public async Task Compliance_member_without_contract_permission_does_not_see_the_panel()
		{
			var source = ComplianceSource();
			var subject = await source.DescribeAsync(Dept, "member", "31");
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task Compliance_expired_document_cannot_be_attested_but_shows_why()
		{
			var source = ComplianceSource();
			_document.ExpiresOn = DateTime.UtcNow.Date.AddDays(-1);
			var subject = await source.DescribeAsync(Dept, "admin", "31");
			subject.CannotSignReason.Should().Be(SharedReason("NotReady"));
			subject.Hidden.Should().BeFalse();
		}

		[Test]
		public async Task Compliance_artifact_binds_the_file_not_the_bookkeeping()
		{
			var source = ComplianceSource();
			var before = await source.DescribeAsync(Dept, null, "31");

			_document.AlertLeadDays = 60;
			_document.EditedOn = SignedOn;
			_document.EditedByUserId = "admin";
			(await source.DescribeAsync(Dept, null, "31")).ArtifactSha256.Should().Be(before.ArtifactSha256);

			_document.Data = new byte[] { 9, 9, 9 };
			(await source.DescribeAsync(Dept, null, "31")).RevisionId.Should().NotBe(before.RevisionId);
		}

		[Test]
		public async Task Compliance_non_numeric_subject_is_no_point()
		{
			var source = ComplianceSource();
			(await source.DescribeAsync(Dept, "admin", "abc")).Should().BeNull();
		}

		[Test]
		public async Task Compliance_attestation_records_no_module_decision()
		{
			var source = ComplianceSource();
			var subject = await source.DescribeAsync(Dept, "admin", "31");
			Func<Task> act = () => source.OnSignedAsync(Dept, "admin", "31", SignedOver(subject));
			await act.Should().NotThrowAsync();
		}

		// ---------------------------------------------------------------- Cal OES rate profile signature (L2)

		private CalOesMarsRateProfile _profile;
		private Mock<ICalOesMarsService> _mars;

		private CalOesRateProfileSignatureSource RateSource()
		{
			_profile = new CalOesMarsRateProfile
			{
				CalOesMarsRateProfileId = "rp-1", DepartmentId = Dept, SubmissionYear = 2026, SubmissionType = (int)CalOesMarsSubmissionTypes.SalarySurvey,
				Status = (int)CalOesMarsRateProfileStatuses.Reviewed, RowVersion = 4, AuthorityProfileCode = "CALOES-2026",
				Lines = new List<CalOesMarsRateLine>
				{
					new CalOesMarsRateLine { CalOesMarsRateLineId = "l-2", ClassificationCode = "FF", StraightRate = 41.25m, OvertimeRate = 61.88m, SortOrder = 2 },
					new CalOesMarsRateLine { CalOesMarsRateLineId = "l-1", ClassificationCode = "CAPT", StraightRate = 52.10m, OvertimeRate = 78.15m, SortOrder = 1 },
					new CalOesMarsRateLine { CalOesMarsRateLineId = "l-3", ClassificationCode = "OLD", StraightRate = 1m, SortOrder = 3, IsDeleted = true }
				}
			};
			_mars = new Mock<ICalOesMarsService>();
			_mars.Setup(m => m.GetRateProfileAsync("rp-1", Dept)).ReturnsAsync(() => _profile);
			var access = new Mock<IBusinessOperationsAccessService>();
			access.Setup(a => a.CanUseCostRecoveryAsync(Dept)).ReturnsAsync(true);
			return new CalOesRateProfileSignatureSource(Lazy(_mars), Lazy(access), Permissions(), Lazy(new Mock<IUserProfileService>()));
		}

		[Test]
		public async Task RateProfile_reimbursement_manager_can_sign_a_reviewed_profile()
		{
			var source = RateSource();
			var subject = await source.DescribeAsync(Dept, "admin", "rp-1");
			subject.CanSign.Should().BeTrue();
			subject.Artifact.Should().NotContain("OLD");
			subject.Artifact.IndexOf("line=l-1", StringComparison.Ordinal).Should().BeLessThan(subject.Artifact.IndexOf("line=l-2", StringComparison.Ordinal));
		}

		[Test]
		public async Task RateProfile_member_without_the_permission_does_not_see_the_panel()
		{
			var source = RateSource();
			var subject = await source.DescribeAsync(Dept, "member", "rp-1");
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task RateProfile_draft_is_not_ready()
		{
			var source = RateSource();
			_profile.Status = (int)CalOesMarsRateProfileStatuses.Draft;
			var subject = await source.DescribeAsync(Dept, "admin", "rp-1");
			subject.CannotSignReason.Should().Be(SharedReason("NotReady"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task RateProfile_artifact_is_unchanged_by_signing_and_submitting()
		{
			var source = RateSource();
			var before = await source.DescribeAsync(Dept, null, "rp-1");

			_profile.Status = (int)CalOesMarsRateProfileStatuses.SubmittedExternal;
			_profile.SignedOn = SignedOn;
			_profile.SignedByName = "Sam Signer";
			_profile.RowVersion = 6;
			_profile.ObservedExternalStatus = "Submitted";
			_profile.ObservedOn = SignedOn;

			var after = await source.DescribeAsync(Dept, null, "rp-1");
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);
			(await source.DescribeAsync(Dept, "admin", "rp-1")).CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		[Test]
		public async Task RateProfile_a_changed_rate_is_a_new_revision()
		{
			var source = RateSource();
			var before = await source.DescribeAsync(Dept, null, "rp-1");
			_profile.Lines[0].StraightRate = 42m;
			(await source.DescribeAsync(Dept, null, "rp-1")).RevisionId.Should().NotBe(before.RevisionId);
		}

		[Test]
		public async Task RateProfile_signature_signs_locally_in_the_signers_name()
		{
			var source = RateSource();
			var subject = await source.DescribeAsync(Dept, "admin", "rp-1");
			await source.OnSignedAsync(Dept, "admin", "rp-1", SignedOver(subject));

			_mars.Verify(m => m.SetRateProfileStatusAsync("rp-1", Dept, CalOesMarsRateProfileStatuses.SignedLocally, "Sam Signer", "admin", "10.0.0.7", "test-agent",
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task RateProfile_module_refusal_surfaces_the_module_text()
		{
			var source = RateSource();
			var subject = await source.DescribeAsync(Dept, "admin", "rp-1");
			_mars.Setup(m => m.SetRateProfileStatusAsync("rp-1", Dept, It.IsAny<CalOesMarsRateProfileStatuses>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("calmars_rate_transition_invalid"));

			Func<Task> act = () => source.OnSignedAsync(Dept, "admin", "rp-1", SignedOver(subject));
			var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
			thrown.Which.Message.Should().NotBe("calmars_rate_transition_invalid");
			thrown.Which.InnerException.Should().NotBeNull();
		}

		// ---------------------------------------------------------------- Cal OES F-42 responding signer (L2)

		private CalOesMarsWorkItem _workItem;
		private CalOesMarsF42Snapshot _f42;
		private List<SignatureRecord> _f42Signatures;

		private void StoreF42() => _workItem.SnapshotJson = JsonConvert.SerializeObject(_f42);

		private CalOesF42ResponderSignatureSource F42Source()
		{
			_f42 = new CalOesMarsF42Snapshot
			{
				AgencyName = "Valley FPD", IncidentName = "Ridge Fire", IncidentNumber = "CA-RRU-012345", OrderNumber = "O-77", RequestNumber = "E-12",
				CommittedOn = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), Comments = "No damage", StrikeTeamOrTaskForce = "ST 2041A",
				Vehicles = new List<CalOesMarsF42Vehicle> { new CalOesMarsF42Vehicle { DeploymentUnitId = "du-1", Kind = "Engine", Designator = "E41", CommittedHours = 72, CommittedDays = 3 } },
				Personnel = new List<CalOesMarsF42Person>
				{
					new CalOesMarsF42Person
					{
						DeploymentPersonnelId = "dp-1", UserId = "u-1", Name = "Alex Firefighter", ClassificationCode = "FF", CommittedOn = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
						ReleasedOn = new DateTime(2026, 12, 4, 8, 0, 0, DateTimeKind.Utc), CommittedHours = 72,
						ActualHours = new List<CalOesMarsDailyHours> { new CalOesMarsDailyHours { Date = new DateTime(2026, 12, 1), Hours = 16 } }
					}
				},
				IncidentAuthorizerName = null
			};
			_workItem = new CalOesMarsWorkItem
			{
				CalOesMarsWorkItemId = "wi-1", DepartmentId = Dept, DeploymentId = "dep-1", RecordType = (int)CalOesMarsRecordTypes.F42, LocalState = (int)CalOesMarsLocalStates.NeedsReview
			};
			StoreF42();
			_mars = new Mock<ICalOesMarsService>();
			_mars.Setup(m => m.GetWorkItemAsync("wi-1", Dept)).ReturnsAsync(() => _workItem);
			_mars.Setup(m => m.IsRosteredForWorkItemAsync("wi-1", Dept, "rostered")).ReturnsAsync(true);
			var access = new Mock<IBusinessOperationsAccessService>();
			access.Setup(a => a.CanUseCostRecoveryAsync(Dept)).ReturnsAsync(true);
			_f42Signatures = new List<SignatureRecord>();
			var signatures = new Mock<ISignatureRecordsRepository>();
			signatures.Setup(s => s.GetForSubjectAsync(Dept, (int)SignatureSubjectKinds.CalOesF42ResponderSignature, "wi-1")).ReturnsAsync(() => _f42Signatures);
			return new CalOesF42ResponderSignatureSource(Lazy(_mars), Lazy(access), Permissions(), Lazy(new Mock<IUserProfileService>()), signatures.Object);
		}

		[Test]
		public async Task F42_rostered_member_can_sign()
		{
			var source = F42Source();
			var subject = await source.DescribeAsync(Dept, "rostered", "wi-1");
			subject.CanSign.Should().BeTrue();
			subject.Title.Should().Contain("E-12");
		}

		[Test]
		public async Task F42_manager_can_sign()
		{
			var source = F42Source();
			(await source.DescribeAsync(Dept, "admin", "wi-1")).CanSign.Should().BeTrue();
		}

		[Test]
		public async Task F42_member_neither_managing_nor_rostered_does_not_see_the_panel()
		{
			var source = F42Source();
			var subject = await source.DescribeAsync(Dept, "member", "wi-1");
			subject.CannotSignReason.Should().Be(SharedReason("NotAllowed"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task F42_handed_off_record_is_not_ready()
		{
			var source = F42Source();
			_workItem.LocalState = (int)CalOesMarsLocalStates.SubmittedExternal;
			var subject = await source.DescribeAsync(Dept, "rostered", "wi-1");
			subject.CannotSignReason.Should().Be(SharedReason("NotReady"));
			subject.Hidden.Should().BeTrue();
		}

		[Test]
		public async Task F42_other_record_types_are_no_point()
		{
			var source = F42Source();
			_workItem.RecordType = (int)CalOesMarsRecordTypes.SalarySurvey;
			(await source.DescribeAsync(Dept, "rostered", "wi-1")).Should().BeNull();
		}

		[Test]
		public async Task F42_artifact_is_unchanged_by_the_signer_fields_and_the_authorizer()
		{
			var source = F42Source();
			var before = await source.DescribeAsync(Dept, null, "wi-1");

			_f42.RespondingSignerName = "Sam Signer";
			_f42.RespondingSignedOn = SignedOn;
			_f42.IncidentAuthorizerName = "Incident Finance";
			_f42.IncidentAuthorizedOn = SignedOn;
			_f42.AttachmentIds = new List<int> { 5 };
			_f42.Personnel[0].CommittedHours = 71;
			_f42.Vehicles[0].CommittedDays = 4;
			StoreF42();
			_workItem.LocalState = (int)CalOesMarsLocalStates.ReadyForPortal;

			var after = await source.DescribeAsync(Dept, null, "wi-1");
			after.ArtifactSha256.Should().Be(before.ArtifactSha256);
			after.RevisionId.Should().Be(before.RevisionId);

			_f42.Comments = "Minor damage to hose";
			StoreF42();
			(await source.DescribeAsync(Dept, null, "wi-1")).RevisionId.Should().NotBe(before.RevisionId);
		}

		[Test]
		public async Task F42_once_signed_on_this_revision_the_point_is_decided()
		{
			var source = F42Source();
			var subject = await source.DescribeAsync(Dept, "rostered", "wi-1");
			_f42Signatures.Add(SignedOver(subject));
			(await source.DescribeAsync(Dept, "admin", "wi-1")).CannotSignReason.Should().Be(SharedReason("Decided"));
		}

		[Test]
		public async Task F42_signature_writes_the_responding_signer_and_keeps_the_local_boxes()
		{
			var source = F42Source();
			var subject = await source.DescribeAsync(Dept, "rostered", "wi-1");
			await source.OnSignedAsync(Dept, "rostered", "wi-1", SignedOver(subject));

			_mars.Verify(m => m.SaveF42SnapshotAsync("wi-1", Dept, It.Is<CalOesMarsF42Snapshot>(s =>
					s.RespondingSignerName == "Sam Signer" && s.RespondingSignedOn == SignedOn && s.Comments == "No damage" && s.StrikeTeamOrTaskForce == "ST 2041A" &&
					s.IncidentAuthorizerName == null && s.Personnel.Count == 0 && s.Vehicles.Count == 0),
				"rostered", "10.0.0.7", "test-agent", It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task F42_edit_after_signing_is_refused()
		{
			var source = F42Source();
			var subject = await source.DescribeAsync(Dept, "rostered", "wi-1");
			_f42.Comments = "Changed";
			StoreF42();

			Func<Task> act = () => source.OnSignedAsync(Dept, "rostered", "wi-1", SignedOver(subject));
			await act.Should().ThrowAsync<InvalidOperationException>();
			_mars.Verify(m => m.SaveF42SnapshotAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CalOesMarsF42Snapshot>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}
	}
}
