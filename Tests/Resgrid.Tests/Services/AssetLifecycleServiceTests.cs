using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Inventories;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public class AssetLifecycleServiceTests
	{
		private const int Department = 77;
		private static readonly string Item = "11111111-1111-1111-1111-111111111111";
		private static readonly string AssetA = "aaaaaaaa-0000-0000-0000-000000000001";
		private static readonly string AssetB = "aaaaaaaa-0000-0000-0000-000000000002";
		private InMemoryReadinessRows _rows;
		private Mock<IReadinessAccessService> _access;
		private Mock<IWorkOrderAuthorizationService> _authorization;
		private Mock<IInventoryCatalogService> _catalog;
		private Mock<IDomainEventOutboxService> _outbox;
		private Mock<IWorkOrdersService> _orders;
		/// <summary>The inventory rows the due sweep checks (no member, so not the catalog): every asset exists unless a test says otherwise.</summary>
		private Mock<IInventoryStore> _store;
		private List<DomainEventEnvelope> _events;
		private DateTime _now;

		private sealed class Clock : TimeProvider { public DateTimeOffset Now; public override DateTimeOffset GetUtcNow() => Now; }
		private Clock _clock;
		private string _zone;

		private static InventoryAsset Asset(string id, string tag, string serial) => new InventoryAsset
		{
			Id = id, DepartmentId = Department, ItemId = Item, Status = (int)InventoryAssetStatus.InService,
			Content = JsonConvert.SerializeObject(new InventoryAssetContent { AssetTag = tag, SerialNumber = serial })
		};

		[SetUp]
		public void SetUp()
		{
			_rows = new InMemoryReadinessRows();
			_zone = null;
			_now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
			_clock = new Clock { Now = new DateTimeOffset(_now) };
			_access = new Mock<IReadinessAccessService>();
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(true);
			_authorization = new Mock<IWorkOrderAuthorizationService>();
			_authorization.Setup(a => a.CanManageAsync(It.Is<ChecklistActor>(x => x.UserId == "manager"), null)).ReturnsAsync(true);
			_catalog = new Mock<IInventoryCatalogService>();
			_catalog.Setup(c => c.GetAsync<InventoryItem>(It.IsAny<InventoryActor>(), Item)).ReturnsAsync(new InventoryItem { Id = Item, DepartmentId = Department, Content = JsonConvert.SerializeObject(new InventoryItemContent { Name = "5 lb ABC" }) });
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), 0))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset> { Asset(AssetA, "EXT-001", "S-1"), Asset(AssetB, "EXT-002", "S-2") } });
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetA)).ReturnsAsync(Asset(AssetA, "EXT-001", "S-1"));
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetB)).ReturnsAsync(Asset(AssetB, "EXT-002", "S-2"));
			_events = new List<DomainEventEnvelope>();
			_outbox = new Mock<IDomainEventOutboxService>();
			_outbox.Setup(o => o.EnqueueAsync(Department, AssetLifecycleWorkflowPayload.Producer, It.IsAny<DomainEventEnvelope>(), It.IsAny<CancellationToken>()))
				.Callback((int _, string _, DomainEventEnvelope e, CancellationToken _) => _events.Add(e)).ReturnsAsync(() => new DomainEventOutboxEntry { DomainEventOutboxId = _events.Count });
			_orders = new Mock<IWorkOrdersService>();
			_store = new Mock<IInventoryStore>();
			_store.Setup(s => s.GetAsync<InventoryAsset>(Department, It.IsAny<string>())).ReturnsAsync((int _, string id) => Asset(id, null, null));
		}

		/// <summary>Runs a callback when the department lock is taken (a change that commits after a check, before the write) and can replace the department pages.</summary>
		private sealed class HookRows : IReadinessRowRepository
		{
			private readonly InMemoryReadinessRows _inner;
			public Action OnLock;
			public Func<int, Task<List<int>>> DepartmentPages;
			public int DepartmentPageReads;
			public HookRows(InMemoryReadinessRows inner) { _inner = inner; }
			public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.GetAsync<T>(departmentId, id);
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow => _inner.ListAsync<T>(departmentId, filter, skip, take, newestFirst);
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow => _inner.CountAsync<T>(departmentId, filter);
			public Task InsertAsync<T>(T row) where T : ReadinessRow => _inner.InsertAsync(row);
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow => _inner.UpdateAsync(row, expectedRevision);
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow => _inner.DeleteAsync<T>(departmentId, id);
			public Task LockDepartmentAsync(int departmentId) { var hook = OnLock; OnLock = null; hook?.Invoke(); return _inner.LockDepartmentAsync(departmentId); }
			public Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500) => _inner.OpenFireProtectionDepartmentsAsync(afterDepartmentId, take);
			public Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500) =>
				DepartmentPages == null ? _inner.AssetDueDepartmentsAsync(horizon, afterDepartmentId, take) : DepartmentPages(++DepartmentPageReads);
			public Task<ReadinessLabel> LabelByCodeAsync(string code) => _inner.LabelByCodeAsync(code);
		}

		private AssetLifecycleService Service(IUnitOfWork uow = null, Mock<IAuditLogsRepository> audit = null, IReadinessRowRepository rows = null)
		{
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.MaintenanceWorkOrders, Department)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
			var inventory = new Mock<IInventoryAuthorizationService>();
			inventory.Setup(i => i.RequireAsync(It.Is<InventoryActor>(a => a.UserId == "keeper"), true, PermissionTypes.AdjustInventory, null)).Returns(Task.CompletedTask);
			inventory.Setup(i => i.RequireAsync(It.Is<InventoryActor>(a => a.UserId == "member"), true, PermissionTypes.AdjustInventory, null)).ThrowsAsync(new InventoryException(403, "PermissionRequired"));
			if (audit == null)
			{
				audit = new Mock<IAuditLogsRepository>();
				audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((AuditLog l, CancellationToken _, bool _) => l);
			}
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Department, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>());
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Department, It.IsAny<bool>())).ReturnsAsync(() => new Resgrid.Model.Department { DepartmentId = Department, TimeZone = _zone });
			return new AssetLifecycleService(rows ?? _rows, _access.Object, _authorization.Object, _catalog.Object, inventory.Object, uow ?? Mock.Of<IUnitOfWork>(), audit.Object, _outbox.Object,
				profiles.Object, new Lazy<IWorkOrdersService>(() => _orders.Object), flags.Object, departments.Object, _store.Object, _clock);
		}

		private static ChecklistActor As(string user) => new ChecklistActor { DepartmentId = Department, UserId = user };

		private async Task<(string ClassId, Dictionary<string, AssetServiceRequirement> Requirements)> ExtinguishersAsync(AssetLifecycleService service)
		{
			var id = await service.AddPresetAsync(As("manager"), AssetClassKind.Extinguisher, new List<string> { Item });
			return (id, _rows.Rows.OfType<AssetServiceRequirement>().ToDictionary(r => r.Code));
		}

		[Test]
		public void Due_dates_step_from_the_last_service_or_on_a_fixed_cycle_from_the_anchor()
		{
			var annual = new AssetServiceRequirement { IntervalUnit = (int)AssetIntervalUnit.Years, Interval = 1, Basis = (int)AssetDueBasis.FromLastService };
			AssetDue.Next(annual, new AssetRequirementState { Applies = true, LastServiceOn = new DateTime(2026, 3, 1) }).Should().Be(new DateTime(2027, 3, 1));
			AssetDue.Next(annual, new AssetRequirementState { Applies = true }).Should().BeNull("nothing is inferred without a date");
			AssetDue.Next(annual, new AssetRequirementState { Applies = false, LastServiceOn = new DateTime(2026, 3, 1) }).Should().BeNull();
			var hydro = new AssetServiceRequirement { IntervalUnit = (int)AssetIntervalUnit.Years, Interval = 5, Basis = (int)AssetDueBasis.FromAnchor, LeadDays = 60 };
			AssetDue.Next(hydro, new AssetRequirementState { Applies = true, AnchorOn = new DateTime(2020, 6, 1) }).Should().Be(new DateTime(2025, 6, 1));
			AssetDue.Next(hydro, new AssetRequirementState { Applies = true, AnchorOn = new DateTime(2020, 6, 1), LastServiceOn = new DateTime(2025, 5, 20) }).Should().Be(new DateTime(2030, 6, 1), "a test 12 days early counts for the 2025 date");
			AssetDue.Next(hydro, new AssetRequirementState { Applies = true, AnchorOn = new DateTime(2020, 6, 1), LastServiceOn = new DateTime(2024, 1, 10) }).Should().Be(new DateTime(2025, 6, 1), "a service long before the window does not move the cycle");
			var state = new AssetRequirementState { Applies = true, NextDueOn = new DateTime(2026, 12, 10) };
			AssetDue.Status(new AssetServiceRequirement { LeadDays = 30 }, state, new DateTime(2026, 11, 28)).Should().Be(AssetDueStatus.DueSoon);
			AssetDue.Status(new AssetServiceRequirement { LeadDays = 5 }, state, new DateTime(2026, 11, 28)).Should().Be(AssetDueStatus.Ok);
			AssetDue.Status(new AssetServiceRequirement { LeadDays = 5 }, state, new DateTime(2026, 12, 11)).Should().Be(AssetDueStatus.Overdue);
			AssetDue.Status(null, new AssetRequirementState { Applies = true, LastResult = (int)AssetServiceResult.Missing }, _now()).Should().Be(AssetDueStatus.Failed);
			static DateTime _now() => DateTime.UtcNow;
		}

		[Test]
		public async Task A_requirement_applies_only_after_confirmation_and_never_to_assets_outside_the_class()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			requirements.Keys.Should().Contain(new[] { "monthly", "annual", "6-year", "hydro-5", "hydro-12" });
			(await service.DueAsync(As("member"))).Should().BeEmpty("unconfirmed requirements never show as due");
			(await FluentActions.Awaiting(() => service.ConfirmAsync(As("manager"), new AssetConfirmInput { RequirementId = requirements["annual"].Id, AssetIds = new List<string> { "bbbbbbbb-0000-0000-0000-000000000009" } }))
				.Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("AssetNotInClass");
			(await FluentActions.Awaiting(() => service.ConfirmAsync(As("member"), new AssetConfirmInput { RequirementId = requirements["annual"].Id, AssetIds = new List<string> { AssetA } }))
				.Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("PermissionRequired");
			await service.ConfirmAsync(As("manager"), new AssetConfirmInput { RequirementId = requirements["annual"].Id, AssetIds = new List<string> { AssetA }, LastServiceOn = _now.AddMonths(-11).AddDays(-20) });
			var due = await service.DueAsync(As("member"));
			due.Should().ContainSingle(d => d.Asset.AssetId == AssetA && d.Requirement.Code == "annual" && d.Status == AssetDueStatus.DueSoon);
			var view = await service.ClassAsync(As("member"), classId);
			view.Assets.Select(a => a.Tag).Should().BeEquivalentTo(new[] { "EXT-001", "EXT-002" });
		}

		[Test]
		public async Task Requirement_dates_are_the_departments_calendar_dates()
		{
			_zone = "Pacific Standard Time";
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			// 17:30 on 3 November in California is already 4 November in UTC: the service date is the department's date.
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = new DateTime(2026, 11, 4, 1, 30, 0, DateTimeKind.Utc) });
			var state = _rows.Rows.OfType<AssetRequirementState>().Single();
			state.LastServiceOn.Should().Be(new DateTime(2026, 11, 3));
			state.NextDueOn.Should().Be(new DateTime(2026, 12, 3));
			// 22:00 on 2 December in California (06:00 UTC on 3 December): due today is not overdue yet; the next morning it is.
			_clock.Now = new DateTimeOffset(new DateTime(2026, 12, 3, 6, 0, 0, DateTimeKind.Utc));
			(await service.ClassAsync(As("member"), classId)).Due.Single(d => d.Asset.AssetId == AssetA && d.Requirement.Id == requirements["monthly"].Id).Status.Should().Be(AssetDueStatus.DueSoon);
			_clock.Now = new DateTimeOffset(new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc));
			(await service.ClassAsync(As("member"), classId)).Due.Single(d => d.Asset.AssetId == AssetA && d.Requirement.Id == requirements["monthly"].Id).Status.Should().Be(AssetDueStatus.Overdue);
		}

		[Test]
		public async Task A_contractor_date_is_the_departments_date()
		{
			_zone = "Pacific Standard Time";
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var result = await service.ImportAsync(As("keeper"), classId, "asset,service,date,result\nEXT-001,annual,2026-01-14,serviced", true);
			result.Rows.Single().Error.Should().BeNull();
			_rows.Rows.OfType<AssetServiceEvent>().Single().PerformedOn.Should().Be(new DateTime(2026, 1, 14, 8, 0, 0, DateTimeKind.Utc), "midnight in California");
			_rows.Rows.OfType<AssetRequirementState>().Single().LastServiceOn.Should().Be(new DateTime(2026, 1, 14));
		}

		[Test]
		public async Task A_route_at_one_location_walks_only_the_assets_there()
		{
			const string bay = "dddddddd-0000-0000-0000-000000000001", office = "dddddddd-0000-0000-0000-000000000002";
			var atBay = Asset(AssetA, "EXT-001", "S-1"); atBay.CurrentLocationId = bay;
			var atOffice = Asset(AssetB, "EXT-002", "S-2"); atOffice.CurrentLocationId = office;
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item && q.LocationId == null), 0))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset> { atBay, atOffice } });
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, bay);
			var route = await service.RouteAsync(As("keeper"), runId);
			route.Assets.Select(a => a.Asset.AssetId).Should().Equal(AssetA);
			_rows.Rows.OfType<AssetRouteRun>().Single().Assets.Should().Be(1);
		}

		[Test]
		public async Task A_failed_service_raises_trigger_306_and_creates_the_work_order_first()
		{
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			_orders.Setup(o => o.CreateAsync(It.IsAny<ChecklistActor>(), It.Is<WorkOrderInput>(i => i.InventoryAssetId == AssetA && i.Type == WorkOrderType.Corrective)))
				.ReturnsAsync(new WorkOrderDetail { Order = new WorkOrderSummary { Id = "cccccccc-0000-0000-0000-000000000001" } });
			var record = await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Fail, CreateWorkOrder = true, TagNumber = "T-44" });
			record.WorkOrderId.Should().Be("cccccccc-0000-0000-0000-000000000001");
			_rows.Rows.OfType<AssetServiceEvent>().Single().WorkOrderId.Should().Be(record.WorkOrderId);
			var state = _rows.Rows.OfType<AssetRequirementState>().Single();
			state.Applies.Should().BeTrue(); state.LastResult.Should().Be((int)AssetServiceResult.Fail); state.LastServiceOn.Should().BeNull("a failure is not a completed service");
			var payload = JObject.Parse(AssetLifecycleWorkflowPayload.Routing(JObject.FromObject(_events.Single(e => e.Trigger == WorkflowTriggerEventType.AssetServiceFailed).Payload)));
			payload["AssetId"].Value<string>().Should().Be(AssetA); payload["Result"].Value<int>().Should().Be((int)AssetServiceResult.Fail); payload["RequirementCode"].Value<string>().Should().Be("monthly");
			payload.ToString().Should().NotContain("T-44").And.NotContain("EXT-001");
			(await FluentActions.Awaiting(() => service.RecordAsync(As("member"), new AssetServiceInput { AssetId = AssetA, Result = AssetServiceResult.Pass })).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("PermissionRequired");
		}

		[Test]
		public async Task A_pass_moves_the_next_due_and_the_sweep_raises_due_once_per_cycle()
		{
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = _now.AddDays(-28) });
			_rows.Rows.OfType<AssetRequirementState>().Single().NextDueOn.Should().Be(_now.AddDays(-28).Date.AddMonths(1), "requirement dates are calendar dates");
			var first = await service.SweepAsync(_now);
			first.DueRaised.Should().Be(1);
			(await service.SweepAsync(_now.AddHours(1))).DueRaised.Should().Be(0);
			_events.Count(e => e.Trigger == WorkflowTriggerEventType.AssetServiceDue).Should().Be(1);
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(false);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = _now })
				.ContinueWith(t => t.Exception.InnerException.Should().BeOfType<WorkOrderException>());
		}

		[Test]
		public async Task A_route_records_each_asset_once_and_counts_results()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, null);
			await service.RecordRouteAsync(As("keeper"), runId, AssetA, AssetServiceResult.Pass);
			await service.RecordRouteAsync(As("keeper"), runId, AssetA, AssetServiceResult.Fail);
			await service.RecordRouteAsync(As("keeper"), runId, AssetB, AssetServiceResult.Missing);
			var view = await service.RouteAsync(As("member"), runId);
			view.RecordedAssetIds.Should().BeEquivalentTo(new[] { AssetA, AssetB });
			view.Run.Recorded.Should().Be(2); view.Run.Missing.Should().Be(1); view.Run.Failed.Should().Be(0);
			await service.CompleteRouteAsync(As("keeper"), runId);
			(await FluentActions.Awaiting(() => service.RecordRouteAsync(As("keeper"), runId, AssetB, AssetServiceResult.Pass)).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("RouteCompleted");
			_rows.Rows.OfType<AssetServiceEvent>().Should().OnlyContain(e => e.Source == (int)AssetServiceSource.Route && e.RouteRunId == runId);
		}

		[Test]
		public async Task The_contractor_import_previews_every_row_and_commits_only_valid_ones()
		{
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			var csv = "Asset,Service,Date,Result,Vendor,Technician,Tag number\n" +
				"EXT-001,annual,2026-11-02,serviced,\"Acme Fire, Ltd\",J. Ortiz,A-1001\n" +
				"S-2,hydro-5,2026-11-02,pass,Acme,J. Ortiz,A-1002\n" +
				"EXT-999,annual,2026-11-02,pass,,,\n" +
				"EXT-001,weekly,2026-11-02,pass,,,\n" +
				"EXT-002,annual,02/11/2026,pass,,,\n" +
				"EXT-002,annual,2026-11-02,exploded,,,";
			var preview = await service.ImportAsync(As("keeper"), classId, csv, false);
			preview.Valid.Should().Be(2); preview.Invalid.Should().Be(4);
			preview.Rows.Select(r => r.Error).Should().Equal(null, null, "AssetNotFound", "RequirementNotFound", "PerformedOnInvalid", "ResultInvalid");
			preview.Rows[0].Vendor.Should().Be("Acme Fire, Ltd");
			_rows.Rows.OfType<AssetServiceEvent>().Should().BeEmpty("a preview writes nothing");
			var committed = await service.ImportAsync(As("keeper"), classId, csv, true);
			committed.Committed.Should().BeTrue();
			_rows.Rows.OfType<AssetServiceEvent>().Should().HaveCount(2).And.OnlyContain(e => e.Source == (int)AssetServiceSource.CsvImport && e.ImportBatchId == committed.BatchId);
			(await FluentActions.Awaiting(() => service.ImportAsync(As("keeper"), classId, "Tag,When\nEXT-001,2026-11-02", false)).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("ImportHeaderInvalid");
		}

		[Test]
		public async Task The_register_escapes_spreadsheet_formulas()
		{
			var service = Service();
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), 0))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset> { Asset(AssetA, "=HYPERLINK(\"x\")", "S-1") } });
			var (classId, _) = await ExtinguishersAsync(service);
			var csv = await service.RegisterCsvAsync(As("member"), classId);
			csv.Should().Contain("\"'=HYPERLINK(\"\"x\"\")\"").And.NotContain(",=HYPERLINK");
			csv.Split('\n')[0].Should().StartWith("Item,Asset tag,Serial");
		}

		// ---------------------------------------------------------------- PR #595 review

		[Test]
		public async Task A_route_at_one_location_refuses_an_asset_elsewhere_and_records_in_one_write()
		{
			const string bay = "dddddddd-0000-0000-0000-000000000001", office = "dddddddd-0000-0000-0000-000000000002";
			var atBay = Asset(AssetA, "EXT-001", "S-1"); atBay.CurrentLocationId = bay;
			var atOffice = Asset(AssetB, "EXT-002", "S-2"); atOffice.CurrentLocationId = office;
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), 0))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset> { atBay, atOffice } });
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetA)).ReturnsAsync(atBay);
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetB)).ReturnsAsync(atOffice);
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, bay);
			(await FluentActions.Awaiting(() => service.RecordRouteAsync(As("keeper"), runId, AssetB, AssetServiceResult.Pass)).Should().ThrowAsync<WorkOrderException>())
				.Which.Code.Should().Be("AssetNotOnRoute");
			_rows.Rows.OfType<AssetServiceEvent>().Should().BeEmpty();
			var locks = _rows.Locks;
			await service.RecordRouteAsync(As("keeper"), runId, AssetA, AssetServiceResult.Pass);
			(_rows.Locks - locks).Should().Be(1, "the duplicate check, the event and the progress count are one write");
			_rows.Rows.OfType<AssetRouteRun>().Single().Recorded.Should().Be(1);
			_rows.Rows.OfType<AssetServiceEvent>().Should().ContainSingle(e => e.AssetId == AssetA && e.RouteRunId == runId);
		}

		[Test]
		public async Task An_older_imported_failure_joins_the_history_without_replacing_the_latest_result()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["annual"].Id, Result = AssetServiceResult.Pass, PerformedOn = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc) });
			var import = await service.ImportAsync(As("keeper"), classId, "asset,service,date,result\nEXT-001,annual,2026-06-01,fail", true);
			import.Rows.Single().Error.Should().BeNull();
			_rows.Rows.OfType<AssetServiceEvent>().Should().HaveCount(2, "the older event is kept in the history");
			var state = _rows.Rows.OfType<AssetRequirementState>().Single();
			state.LastServiceOn.Should().Be(new DateTime(2026, 6, 10));
			state.LastResult.Should().Be((int)AssetServiceResult.Pass, "the June 10 pass is still the latest observation");
			_events.Should().NotContain(e => e.Trigger == WorkflowTriggerEventType.AssetServiceFailed, "a superseded failure raises no alert");
		}

		[Test]
		public async Task A_successful_service_restores_applicability_but_an_older_not_applicable_does_not_remove_it()
		{
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			var monthly = requirements["monthly"].Id;
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = monthly, Result = AssetServiceResult.NotApplicable, PerformedOn = _now.AddDays(-20) });
			_rows.Rows.OfType<AssetRequirementState>().Single().Applies.Should().BeFalse();
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = monthly, Result = AssetServiceResult.Pass, PerformedOn = _now.AddDays(-10) });
			var state = _rows.Rows.OfType<AssetRequirementState>().Single();
			state.Applies.Should().BeTrue("a passed service shows the requirement applies");
			state.NextDueOn.Should().Be(_now.AddDays(-10).Date.AddMonths(1));
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = monthly, Result = AssetServiceResult.NotApplicable, PerformedOn = _now.AddDays(-15) });
			_rows.Rows.OfType<AssetRequirementState>().Single().Applies.Should().BeTrue("an older not-applicable record does not override the later pass");
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = monthly, Result = AssetServiceResult.NotApplicable, PerformedOn = _now });
			_rows.Rows.OfType<AssetRequirementState>().Single().Applies.Should().BeFalse("a current not-applicable still turns it off");
		}

		[Test]
		public async Task An_asset_in_two_classes_shows_the_requirements_of_both()
		{
			var service = Service();
			var (_, extinguisher) = await ExtinguishersAsync(service);
			var otherId = await service.SaveClassAsync(As("manager"), new AssetClassInput { Name = "Site check", Kind = AssetClassKind.Other, ItemIds = new List<string> { Item }, IsActive = true });
			var site = await service.SaveRequirementAsync(As("manager"), new AssetRequirementInput
			{
				AssetClassId = otherId, Name = "Site walk", Code = "site", IntervalUnit = AssetIntervalUnit.Months, Interval = 3, Basis = AssetDueBasis.FromLastService,
				Performer = AssetServicePerformer.Member, LeadDays = 7, IsActive = true
			});
			var view = await service.AssetAsync(As("member"), AssetA);
			view.Requirements.Select(r => r.Requirement.Id).Should().Contain(site).And.Contain(extinguisher["annual"].Id);
		}

		[Test]
		public async Task The_import_applies_the_recording_date_bounds_and_refuses_more_rows_than_the_limit()
		{
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			var preview = await service.ImportAsync(As("keeper"), classId, "asset,service,date,result\nEXT-001,annual,2026-11-02,pass\nEXT-002,annual,1900-01-01,pass", false);
			preview.Rows.Select(r => r.Error).Should().Equal(null, "PerformedOnInvalid");
			var committed = await service.ImportAsync(As("keeper"), classId, "asset,service,date,result\nEXT-001,annual,2026-11-02,pass\nEXT-002,annual,1900-01-01,pass", true);
			committed.Committed.Should().BeTrue();
			_rows.Rows.OfType<AssetServiceEvent>().Should().ContainSingle("the out-of-range row is excluded before the commit loop");
			var csv = "asset,service,date\n" + string.Join("\n", Enumerable.Repeat("EXT-001,annual,2026-11-02", AssetLifecycleService.ImportLimit + 1));
			(await FluentActions.Awaiting(() => service.ImportAsync(As("keeper"), classId, csv, false)).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("ImportTooManyRows");
		}

		[Test]
		public async Task A_class_reads_every_page_of_requirement_states()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var annual = requirements["annual"];
			for (var i = 0; i < 5000; i++)
				_rows.Rows.Add(new AssetRequirementState
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.AddDays(-30), AssetId = Guid.NewGuid().ToString("D"), ItemId = Item,
					AssetClassId = classId, RequirementId = annual.Id, Applies = true
				});
			await service.ConfirmAsync(As("manager"), new AssetConfirmInput { RequirementId = annual.Id, AssetIds = new List<string> { AssetA }, Applies = true, LastServiceOn = _now.AddMonths(-11).AddDays(-20) });
			var view = await service.ClassAsync(As("member"), classId);
			view.Due.Single(d => d.Asset.AssetId == AssetA && d.Requirement.Id == annual.Id).State.Should().NotBeNull("the confirmation is on the second page of states");
		}

		[Test]
		public async Task The_sweep_uses_the_departments_date_and_skips_inactive_classes_and_requirements()
		{
			_zone = "Pacific Standard Time";
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			// 1 November in California: monthly (5 lead days) is due 1 December, so it is due soon from 26 November, California date.
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = new DateTime(2026, 11, 1, 20, 0, 0, DateTimeKind.Utc) });
			_rows.Rows.OfType<AssetRequirementState>().Single().NextDueOn.Should().Be(new DateTime(2026, 12, 1));
			(await service.SweepAsync(new DateTime(2026, 11, 26, 3, 0, 0, DateTimeKind.Utc))).DueRaised.Should().Be(0, "it is still 25 November in California");
			var @class = _rows.Rows.OfType<AssetClass>().Single(c => c.Id == classId);
			@class.IsActive = false;
			(await service.SweepAsync(new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc))).DueRaised.Should().Be(0, "the due list hides an inactive class");
			@class.IsActive = true;
			(await service.SweepAsync(new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc))).DueRaised.Should().Be(1);
			_events.Should().ContainSingle(e => e.Trigger == WorkflowTriggerEventType.AssetServiceDue);
		}

		// ---------------------------------------------------------------- PR #595 review, round 3

		[Test]
		public async Task A_resubmitted_recording_records_once_and_a_retry_reuses_the_corrective_order()
		{
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			var requests = new List<string>();
			_orders.Setup(o => o.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>()))
				.Callback((ChecklistActor _, WorkOrderInput i) => requests.Add(i.RequestId))
				.ReturnsAsync(new WorkOrderDetail { Order = new WorkOrderSummary { Id = "cccccccc-0000-0000-0000-000000000002" } });
			var input = new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Fail, CreateWorkOrder = true, RequestId = "eeeeeeee-0000-0000-0000-000000000001" };
			var first = await service.RecordAsync(As("keeper"), input);
			var again = await service.RecordAsync(As("keeper"), input);
			again.Id.Should().Be(first.Id);
			_rows.Rows.OfType<AssetServiceEvent>().Should().ContainSingle();
			_events.Count(e => e.Trigger == WorkflowTriggerEventType.AssetServiceFailed).Should().Be(1);
			requests.Should().ContainSingle("the resubmission finds its event and opens no second order");
			// The order committed but the event write failed (nothing stored): the retry asks for the same order, which CreateAsync returns.
			_rows.Rows.RemoveAll(r => r is AssetServiceEvent);
			await service.RecordAsync(As("keeper"), input);
			requests.Should().HaveCount(2).And.OnlyContain(r => r == requests[0]);
			// Without a request id each call is its own recording.
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass });
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass });
			_rows.Rows.OfType<AssetServiceEvent>().Should().HaveCount(3);
		}

		[Test]
		public async Task A_repeated_or_retried_import_records_each_contractor_row_once()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var csv = "asset,service,date,result\nEXT-001,annual,2026-11-02,pass\nEXT-001,annual,2026-11-02,pass\nEXT-002,annual,2026-11-02,pass";
			var preview = await service.ImportAsync(As("keeper"), classId, csv, false);
			preview.Rows.Select(r => r.Error).Should().Equal(null, "AlreadyRecorded", null);
			await service.ImportAsync(As("keeper"), classId, csv, true);
			_rows.Rows.OfType<AssetServiceEvent>().Should().HaveCount(2);
			var retry = await service.ImportAsync(As("keeper"), classId, csv, false);
			retry.Valid.Should().Be(0);
			retry.Rows.Should().OnlyContain(r => r.Error == "AlreadyRecorded");
			await service.ImportAsync(As("keeper"), classId, csv, true);
			_rows.Rows.OfType<AssetServiceEvent>().Should().HaveCount(2, "a second commit of the same file records nothing new");
			// Two commits racing past their previews: the row is checked again under the department lock.
			var row = _rows.Rows.OfType<AssetServiceEvent>().First();
			var duplicate = await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = row.AssetId, RequirementId = row.RequirementId, PerformedOn = row.PerformedOn, Result = (AssetServiceResult)row.Result },
				AssetServiceSource.CsvImport, null, Guid.NewGuid().ToString("D"));
			duplicate.Id.Should().Be(row.Id);
			_rows.Rows.OfType<AssetServiceEvent>().Should().HaveCount(2);
		}

		[Test]
		public async Task The_sweep_raises_no_due_event_for_an_item_the_class_no_longer_holds()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = _now.AddDays(-28) });
			await service.SaveClassAsync(As("manager"), new AssetClassInput { Id = classId, Name = "Extinguishers", Kind = AssetClassKind.Extinguisher, ItemIds = new List<string>(), IsActive = true });
			(await service.SweepAsync(_now)).DueRaised.Should().Be(0, "the due list no longer lists the item's assets");
			_rows.Rows.OfType<AssetRequirementState>().Should().ContainSingle("the state and history are kept");
			_events.Should().NotContain(e => e.Trigger == WorkflowTriggerEventType.AssetServiceDue);
		}

		[Test]
		public async Task An_asset_history_shows_the_latest_recordings_past_the_first_2000()
		{
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			for (var i = 0; i < 2000; i++)
				_rows.Rows.Add(new AssetServiceEvent
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.AddYears(-1), AssetId = AssetA, ItemId = Item, PerformedOn = _now.AddYears(-1).AddMinutes(i), Result = (int)AssetServiceResult.Pass
				});
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass });
			var view = await service.AssetAsync(As("member"), AssetA);
			view.History.Should().HaveCount(2000);
			view.History[0].PerformedOn.Should().Be(_now, "the 2001st recording is the newest");
		}

		[Test]
		public async Task The_register_and_report_refuse_to_present_a_class_past_the_export_limit_as_complete()
		{
			var many = Enumerable.Range(0, AssetLifecycleService.ExportAssetLimit + 1).Select(i => Asset(Guid.NewGuid().ToString("D"), "EXT-" + i, null)).ToList();
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), 0))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = many });
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			(await FluentActions.Awaiting(() => service.RegisterCsvAsync(As("member"), classId)).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("RegisterTooLarge");
			(await service.DueReportAsync(As("member"))).Complete.Should().BeFalse();
			many.RemoveAt(0);
			(await service.RegisterCsvAsync(As("member"), classId)).Split('\n').Length.Should().BeGreaterThan(AssetLifecycleService.AssetLimit, "the register reads past the page limit");
			(await service.DueReportAsync(As("member"))).Complete.Should().BeTrue();
		}

		[Test]
		public async Task The_due_list_report_and_asset_page_read_classes_past_the_first_500()
		{
			for (var i = 0; i < 500; i++)
				_rows.Rows.Add(new AssetClass
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.AddDays(-1), Name = "Filler " + i, Kind = (int)AssetClassKind.Extinguisher, ItemIdsJson = "[]", IsActive = true
				});
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			await service.ConfirmAsync(As("manager"), new AssetConfirmInput { RequirementId = requirements["annual"].Id, AssetIds = new List<string> { AssetA }, LastServiceOn = _now.AddYears(-2) });
			(await service.ClassesAsync(As("member"))).Should().HaveCount(501);
			var (rows, complete) = await service.DueReportAsync(As("member"));
			complete.Should().BeTrue();
			rows.Should().ContainSingle(d => d.Asset.AssetId == AssetA && d.Status == AssetDueStatus.Overdue, "the 501st class is part of the report");
			(await service.AssetAsync(As("member"), AssetA)).Requirements.Should().NotBeEmpty("the asset's class is found past the first page");
		}

		[Test]
		public async Task A_preset_saves_its_class_and_requirements_in_one_transaction()
		{
			var uow = new Mock<IUnitOfWork>();
			await Service(uow.Object).AddPresetAsync(As("manager"), AssetClassKind.Extinguisher, new List<string> { Item });
			uow.Verify(u => u.CommitChanges(), Times.Once(), "the class and its five requirements commit together");
			_rows.Rows.Clear();
			var failing = new Mock<IUnitOfWork>();
			var audit = new Mock<IAuditLogsRepository>(); var created = 0;
			audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((AuditLog l, CancellationToken _, bool _) => l.Data.Contains("RequirementCreated") && ++created == 2 ? throw new InvalidOperationException("audit store down") : l);
			await FluentActions.Awaiting(() => Service(failing.Object, audit).AddPresetAsync(As("manager"), AssetClassKind.Extinguisher, new List<string> { Item })).Should().ThrowAsync<InvalidOperationException>();
			failing.Verify(u => u.DiscardChanges(), Times.Once(), "a failed requirement write rolls the class back with it");
			failing.Verify(u => u.CommitChanges(), Times.Never());
		}

		[Test]
		public async Task A_live_route_counts_an_asset_that_moved_onto_its_location()
		{
			var here = "cccccccc-0000-0000-0000-00000000000a"; var elsewhere = "cccccccc-0000-0000-0000-00000000000b";
			var a = Asset(AssetA, "EXT-001", "S-1"); a.CurrentLocationId = here;
			var b = Asset(AssetB, "EXT-002", "S-2"); b.CurrentLocationId = elsewhere;
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), 0)).ReturnsAsync(() => new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset> { a, b } });
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetA)).ReturnsAsync(() => a);
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetB)).ReturnsAsync(() => b);
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, here);
			_rows.Rows.OfType<AssetRouteRun>().Single().Assets.Should().Be(1);
			await service.RecordRouteAsync(As("keeper"), runId, AssetA, AssetServiceResult.Pass);
			b.CurrentLocationId = here;
			var view = await service.RouteAsync(As("keeper"), runId);
			view.Total.Should().Be(2, "the route's size and its list are the same live set");
			view.Assets.Select(r => r.Asset.AssetId).Should().Contain(AssetB);
			await service.RecordRouteAsync(As("keeper"), runId, AssetB, AssetServiceResult.Pass);
			var run = _rows.Rows.OfType<AssetRouteRun>().Single();
			run.Recorded.Should().Be(2); run.Assets.Should().Be(2, "progress never passes the route's size");
			a.CurrentLocationId = elsewhere;
			await service.CompleteRouteAsync(As("keeper"), runId);
			_rows.Rows.OfType<AssetRouteRun>().Single().Assets.Should().Be(2, "an asset the route recorded stays part of it after it moved away");
		}

		[Test]
		public async Task Route_commands_are_offered_only_to_members_who_can_record()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, null);
			(await service.RouteAsync(As("member"), runId)).CanRecord.Should().BeFalse("a member without Manage work orders or Adjust inventory only reads the route");
			(await service.RouteAsync(As("keeper"), runId)).CanRecord.Should().BeTrue();
			(await service.RouteAsync(As("manager"), runId)).CanRecord.Should().BeTrue();
		}

		[Test]
		public async Task An_import_matches_tags_against_the_whole_class_and_refuses_an_inventory_it_cannot_read_whole()
		{
			var many = Enumerable.Range(0, AssetLifecycleService.AssetLimit + 1).Select(i => Asset(Guid.NewGuid().ToString("D"), i == 0 || i == AssetLifecycleService.AssetLimit ? "DUP" : "EXT-" + i, null)).ToList();
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), 0)).ReturnsAsync(() => new InventoryPage<InventoryAsset> { Items = many });
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			var preview = await service.ImportAsync(As("keeper"), classId, "asset,service,date,result\nDUP,annual,2026-11-02,pass", false);
			preview.Rows.Single().Error.Should().Be("AssetAmbiguous", "the second asset with the tag is past the class page's 2,000 rows");
			many.AddRange(Enumerable.Range(0, AssetLifecycleService.ExportAssetLimit).Select(i => Asset(Guid.NewGuid().ToString("D"), "MORE-" + i, null)));
			(await FluentActions.Awaiting(() => service.ImportAsync(As("keeper"), classId, "asset,service,date,result\nEXT-5,annual,2026-11-02,pass", false))
				.Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("ImportInventoryTooLarge");
		}

		[Test]
		public void Csv_records_keep_quoted_line_breaks_and_mark_an_open_quote()
		{
			var records = AssetLifecycleService.ParseCsvRecords("a,b\r\n\r\n\"x,\"\"y\"\"\",z\n\"line one\nline two\",w\n\"open");
			records.Select(r => r.Line).Should().Equal(1, 3, 4, 6);
			records[1].Cells.Should().Equal("x,\"y\"", "z");
			records[2].Cells.Should().Equal("line one\nline two", "w");
			records[2].Unterminated.Should().BeFalse();
			records[3].Unterminated.Should().BeTrue();
		}

		[Test]
		public async Task An_import_keeps_a_quoted_line_break_in_its_field_and_never_commits_an_open_quote()
		{
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			var csv = "asset,service,date,result,vendor\nEXT-001,annual,2026-11-02,pass,\"Acme\nFire\"\nEXT-002,annual,2026-11-02,pass,\"Open";
			var preview = await service.ImportAsync(As("keeper"), classId, csv, false);
			preview.Rows.Should().HaveCount(2, "the quoted line break does not split the row");
			preview.Rows[0].Line.Should().Be(2); preview.Rows[0].Vendor.Should().Be("Acme\nFire"); preview.Rows[0].Error.Should().BeNull();
			preview.Rows[1].Line.Should().Be(4); preview.Rows[1].Error.Should().Be("CsvUnterminated");
			await service.ImportAsync(As("keeper"), classId, csv, true);
			_rows.Rows.OfType<AssetServiceEvent>().Should().ContainSingle().Which.Vendor.Should().Be("Acme\nFire");
		}

		[Test]
		public async Task A_cancelled_sweep_starts_no_further_writes()
		{
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = _now.AddDays(-28) });
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetB, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = _now.AddDays(-28) });
			using var cancellation = new CancellationTokenSource();
			_outbox.Setup(o => o.EnqueueAsync(Department, AssetLifecycleWorkflowPayload.Producer, It.IsAny<DomainEventEnvelope>(), It.IsAny<CancellationToken>()))
				.Callback((int _, string _, DomainEventEnvelope e, CancellationToken _) => { _events.Add(e); if (e.Trigger == WorkflowTriggerEventType.AssetServiceDue) cancellation.Cancel(); })
				.ReturnsAsync(() => new DomainEventOutboxEntry { DomainEventOutboxId = _events.Count });
			var result = await service.SweepAsync(_now, cancellation.Token);
			result.DueRaised.Should().Be(1, "the write in flight commits; the next state is not started");
			_rows.Rows.OfType<AssetRequirementState>().Count(s => s.DueEmittedFor.HasValue).Should().Be(1);
		}

		[Test]
		public async Task An_inventory_read_that_runs_out_of_pages_is_incomplete_and_the_due_list_says_so()
		{
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			// Every page is full of rows this actor cannot see: the page budget runs out with pages left.
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), It.IsAny<int>()))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset>(), HasMore = true });
			(await service.ClassAsync(As("member"), classId)).Truncated.Should().BeTrue("running out of pages with more left is not a complete read");
			var (due, complete) = await service.DueListAsync(As("member"));
			due.Should().BeEmpty();
			complete.Should().BeFalse("the landing page must not say nothing is due after a partial read");
			(await service.DueReportAsync(As("member"))).Complete.Should().BeFalse();
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), It.IsAny<int>()))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset>(), HasMore = false });
			(await service.DueListAsync(As("member"))).Complete.Should().BeTrue("reaching the last page is a complete read");
		}

		[Test]
		public async Task Confirmation_and_recording_check_class_membership_again_under_the_lock()
		{
			var rows = new HookRows(_rows);
			var service = Service(rows: rows);
			var (classId, requirements) = await ExtinguishersAsync(service);
			void Hold(bool holds) => _rows.Rows.OfType<AssetClass>().Single(c => c.Id == classId).ItemIdsJson = JsonConvert.SerializeObject(holds ? new List<string> { Item } : new List<string>());
			// A manager removes the item from the class after the asset was validated, before the write takes the lock.
			rows.OnLock = () => Hold(false);
			(await FluentActions.Awaiting(() => service.ConfirmAsync(As("manager"), new AssetConfirmInput { RequirementId = requirements["annual"].Id, AssetIds = new List<string> { AssetA }, LastServiceOn = _now.AddMonths(-1) }))
				.Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("AssetNotInClass");
			_rows.Rows.OfType<AssetRequirementState>().Should().BeEmpty("no state is saved for an asset the class no longer holds");
			Hold(true);
			rows.OnLock = () => Hold(false);
			(await FluentActions.Awaiting(() => service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["annual"].Id, Result = AssetServiceResult.Pass }))
				.Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("AssetNotInClass");
			_rows.Rows.OfType<AssetServiceEvent>().Should().BeEmpty();
			Hold(true);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["annual"].Id, Result = AssetServiceResult.Pass });
			_rows.Rows.OfType<AssetServiceEvent>().Should().ContainSingle("an unchanged class still accepts the asset");
		}

		[Test]
		public async Task An_import_commit_writes_only_the_preview_its_rows_resolved_to()
		{
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			const string csv = "asset,service,date,result\nEXT-001,annual,2026-11-02,pass";
			var preview = await service.ImportAsync(As("keeper"), classId, csv, false);
			preview.Rows.Single().AssetId.Should().Be(AssetA);
			preview.Digest.Should().NotBeNullOrWhiteSpace();
			// The tags were swapped after the preview: the same text now names the other asset.
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), 0))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset> { Asset(AssetA, "EXT-002", "S-1"), Asset(AssetB, "EXT-001", "S-2") } });
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetA)).ReturnsAsync(Asset(AssetA, "EXT-002", "S-1"));
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetB)).ReturnsAsync(Asset(AssetB, "EXT-001", "S-2"));
			var stale = await service.CommitImportAsync(As("keeper"), classId, csv, preview.Digest);
			stale.PreviewChanged.Should().BeTrue();
			stale.Committed.Should().BeFalse();
			stale.Rows.Single().AssetId.Should().Be(AssetB, "the result is the new preview to review");
			_rows.Rows.OfType<AssetServiceEvent>().Should().BeEmpty("nothing is written against an asset the user did not review");
			(await service.CommitImportAsync(As("keeper"), classId, csv, null)).PreviewChanged.Should().BeTrue("a commit names the preview it writes");
			(await service.CommitImportAsync(As("keeper"), classId, csv.Replace("pass", "fail"), stale.Digest)).PreviewChanged.Should().BeTrue("an edited text is another preview");
			// The textarea posts CRLF and drops a leading line break: still the same preview.
			var committed = await service.CommitImportAsync(As("keeper"), classId, "\r\n" + csv.Replace("\n", "\r\n"), stale.Digest);
			committed.PreviewChanged.Should().BeFalse();
			committed.Committed.Should().BeTrue();
			_rows.Rows.OfType<AssetServiceEvent>().Should().ContainSingle(e => e.AssetId == AssetB);
		}

		[Test]
		public async Task A_row_a_concurrent_import_recorded_first_counts_as_already_recorded()
		{
			var rows = new HookRows(_rows);
			var service = Service(rows: rows);
			var (classId, requirements) = await ExtinguishersAsync(service);
			const string csv = "asset,service,date,result\nEXT-001,annual,2026-11-02,pass";
			var preview = await service.ImportAsync(As("keeper"), classId, csv, false);
			var performed = preview.Rows.Single().PerformedOn.Value;
			// Another submission of the same file commits the row after this one's duplicate check, before its write takes the lock.
			rows.OnLock = () =>
			{
				_rows.Rows.Add(new AssetServiceEvent
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now, AssetId = AssetA, ItemId = Item, AssetClassId = classId, RequirementId = requirements["annual"].Id,
					PerformedOn = performed, Result = (int)AssetServiceResult.Pass, Source = (int)AssetServiceSource.CsvImport, ImportBatchId = "other-batch"
				});
				_rows.Rows.Add(new AssetRequirementState { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now, AssetId = AssetA, ItemId = Item, AssetClassId = classId, RequirementId = requirements["annual"].Id, Applies = true });
			};
			var committed = await service.CommitImportAsync(As("keeper"), classId, csv, preview.Digest);
			committed.Committed.Should().BeTrue();
			committed.Rows.Single().Error.Should().Be("AlreadyRecorded", "this batch wrote nothing for the row");
			committed.Valid.Should().Be(0);
			_rows.Rows.OfType<AssetServiceEvent>().Should().ContainSingle("the row is recorded once");
		}

		[Test]
		public async Task A_tag_column_beside_an_asset_column_is_the_service_tag()
		{
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			var preview = await service.ImportAsync(As("keeper"), classId, "asset,service,date,result,tag\nEXT-001,annual,2026-11-02,pass,T-778", false);
			preview.Rows.Single().AssetId.Should().Be(AssetA);
			preview.Rows.Single().TagNumber.Should().Be("T-778", "the documented tag column is the contractor's service tag");
			var alone = await service.ImportAsync(As("keeper"), classId, "tag,service,date\nEXT-002,annual,2026-11-02", false);
			alone.Rows.Single().AssetId.Should().Be(AssetB, "a tag column alone still names the asset");
			alone.Rows.Single().TagNumber.Should().BeNull();
		}

		[Test]
		public async Task A_class_reads_every_page_of_its_requirements()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			for (var i = 0; i < 500; i++)
				_rows.Rows.Add(new AssetServiceRequirement { Id = Guid.NewGuid().ToString("D"), DepartmentId = Department, CreatedOn = _now.AddYears(-1), AssetClassId = classId, Name = "R" + i, IntervalUnit = (int)AssetIntervalUnit.Years, Interval = 1, IsActive = true });
			var view = await service.ClassAsync(As("member"), classId);
			view.Requirements.Should().HaveCount(500 + requirements.Count);
			view.Requirements.Select(r => r.Id).Should().Contain(requirements["annual"].Id, "a requirement past the first page still counts");
		}

		[Test]
		public async Task The_asset_page_offers_the_recording_form_only_to_members_who_can_record()
		{
			var service = Service();
			await ExtinguishersAsync(service);
			(await service.AssetAsync(As("member"), AssetA)).CanRecord.Should().BeFalse("a reader without Manage work orders or Adjust inventory sees the history only");
			(await service.AssetAsync(As("keeper"), AssetA)).CanRecord.Should().BeTrue();
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(false);
			(await service.AssetAsync(As("keeper"), AssetA)).CanRecord.Should().BeFalse("without Readiness Pro every recording is refused");
		}

		[Test]
		public async Task A_completed_route_lists_the_results_it_recorded_not_the_location_now()
		{
			var here = "cccccccc-0000-0000-0000-00000000000a"; var elsewhere = "cccccccc-0000-0000-0000-00000000000b";
			var a = Asset(AssetA, "EXT-001", "S-1"); a.CurrentLocationId = here;
			var b = Asset(AssetB, "EXT-002", "S-2"); b.CurrentLocationId = elsewhere;
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), 0)).ReturnsAsync(() => new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset> { a, b } });
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetA)).ReturnsAsync(() => a);
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetB)).ReturnsAsync(() => b);
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, here);
			await service.RecordRouteAsync(As("keeper"), runId, AssetA, AssetServiceResult.Fail);
			await service.CompleteRouteAsync(As("keeper"), runId);
			// After the route: A moved away and B moved in.
			a.CurrentLocationId = elsewhere; b.CurrentLocationId = here;
			var view = await service.RouteAsync(As("member"), runId);
			view.Assets.Select(r => r.Asset.AssetId).Should().Equal(new[] { AssetA }, "a completed route shows what it recorded, not who is at the location now");
			view.Assets.Single().Asset.Tag.Should().Be("EXT-001", "an asset no longer at the location is read from inventory");
			view.Results[AssetA].Should().Be(AssetServiceResult.Fail);
			view.Total.Should().Be(1);
		}

		[Test]
		public async Task A_failed_department_page_keeps_the_work_the_sweep_already_did()
		{
			var rows = new HookRows(_rows);
			var service = Service(rows: rows);
			var (_, requirements) = await ExtinguishersAsync(service);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = _now.AddDays(-28) });
			// A full first page (this department and 199 it cannot use), then the next page read fails.
			rows.DepartmentPages = read => read == 1 ? Task.FromResult(new[] { Department }.Concat(Enumerable.Range(1000, 199)).ToList()) : throw new InvalidOperationException("page read failed");
			var result = await service.SweepAsync(_now);
			result.Departments.Should().Be(1, "the department swept before the failure is still counted");
			result.DueRaised.Should().Be(1);
			result.Failures.Should().Be(1);
			rows.DepartmentPageReads.Should().Be(2);
		}

		[Test]
		public void Asset_payloads_route_through_the_readiness_boundary()
		{
			var payload = JObject.FromObject(new { StateId = Guid.NewGuid().ToString("D"), AssetId = AssetA, RequirementId = Guid.NewGuid().ToString("D"), RequirementCode = "annual", Result = 2, DueOn = "2026-12-15T00:00:00Z", Vendor = "Acme" });
			var routed = JObject.Parse(Resgrid.Model.Checklists.ChecklistWorkflowPayload.Routing(payload.ToString(), "x"));
			routed["StateId"].Should().NotBeNull(); routed["Vendor"].Should().BeNull();
			Resgrid.Model.Checklists.ChecklistWorkflowPayload.IsReadinessProducer(AssetLifecycleWorkflowPayload.Producer).Should().BeTrue();
			Resgrid.Model.Checklists.ChecklistWorkflowPayload.IsChecklist((int)WorkflowTriggerEventType.AssetServiceDue).Should().BeTrue();
			WorkflowTemplateVariableCatalog.GetVariableCatalog(WorkflowTriggerEventType.AssetServiceFailed).Select(v => v.Name).Should().Contain("asset_service.requirement_code");
		}

		[Test]
		public async Task A_request_id_reused_with_other_content_is_refused_before_any_corrective_order()
		{
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			var created = 0;
			_orders.Setup(o => o.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>())).Callback(() => created++)
				.ReturnsAsync(new WorkOrderDetail { Order = new WorkOrderSummary { Id = "cccccccc-0000-0000-0000-000000000003" } });
			var performed = _now.AddHours(-1);
			var pass = new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = performed, CreateWorkOrder = true, RequestId = "eeeeeeee-0000-0000-0000-000000000009" };
			var first = await service.RecordAsync(As("keeper"), pass);
			// The page still shows the same form: Fail chosen on it is a different recording, not a retry of the saved Pass.
			var fail = new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Fail, PerformedOn = performed, CreateWorkOrder = true, RequestId = pass.RequestId };
			(await FluentActions.Awaiting(() => service.RecordAsync(As("keeper"), fail)).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("RecordingChanged");
			created.Should().Be(0, "the refusal comes before the corrective order");
			(await FluentActions.Awaiting(() => service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = performed, Vendor = "Other", RequestId = pass.RequestId }))
				.Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("RecordingChanged");
			// An exact retry is still the same recording.
			(await service.RecordAsync(As("keeper"), pass)).Id.Should().Be(first.Id);
			_rows.Rows.OfType<AssetServiceEvent>().Should().ContainSingle();
		}

		[Test]
		public async Task A_route_that_cannot_be_read_whole_is_neither_started_nor_completed()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, null);
			// The location grew past what one read covers (the page budget runs out with pages left).
			_catalog.Setup(c => c.QueryAsync<InventoryAsset>(It.IsAny<InventoryActor>(), It.Is<InventoryQuery>(q => q.ItemId == Item), It.IsAny<int>()))
				.ReturnsAsync(new InventoryPage<InventoryAsset> { Items = new List<InventoryAsset>(), HasMore = true });
			(await service.RouteAsync(As("keeper"), runId)).Truncated.Should().BeTrue("the open route shows its list as partial");
			(await FluentActions.Awaiting(() => service.CompleteRouteAsync(As("keeper"), runId)).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("RouteTooLarge");
			_rows.Rows.OfType<AssetRouteRun>().Single().CompletedOn.Should().BeNull("a partial read never freezes the route's total");
			(await FluentActions.Awaiting(() => service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, null)).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("RouteTooLarge");
		}

		[Test]
		public async Task A_route_location_that_is_not_an_id_is_refused_instead_of_covering_every_location()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			(await FluentActions.Awaiting(() => service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, "not-a-location")).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("InvalidInput");
			_rows.Rows.OfType<AssetRouteRun>().Should().BeEmpty();
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, " ");
			_rows.Rows.OfType<AssetRouteRun>().Single(r => r.Id == runId).LocationId.Should().BeNull("a blank choice is every location");
		}

		[Test]
		public async Task Completing_a_route_counts_only_assets_the_class_still_holds_under_the_lock()
		{
			var rows = new HookRows(_rows);
			var service = Service(rows: rows);
			var (classId, requirements) = await ExtinguishersAsync(service);
			var runId = await service.StartRouteAsync(As("keeper"), classId, requirements["monthly"].Id, null);
			await service.RecordRouteAsync(As("keeper"), runId, AssetA, AssetServiceResult.Pass);
			// The manager removes the item from the class after the completion read its assets, before the completion takes the lock.
			rows.OnLock = () => { var c = _rows.Rows.OfType<AssetClass>().Single(); c.ItemIdsJson = JsonConvert.SerializeObject(new List<string>()); };
			await service.CompleteRouteAsync(As("keeper"), runId);
			_rows.Rows.OfType<AssetRouteRun>().Single().Assets.Should().Be(1, "the unrecorded asset left the class; the recorded one stays part of the route");
		}

		[Test]
		public void Csv_quotes_only_open_or_close_a_whole_field()
		{
			var records = AssetLifecycleService.ParseCsvRecords("asset,vendor\nP\"01\",x\n\"P0\"1,x\n \"EXT-001\" , \"Acme \"\"North\"\"\"\n\"\",y");
			records[1].Malformed.Should().BeTrue("a quote inside an unquoted value would read P\"01\" as P01");
			records[2].Malformed.Should().BeTrue("text after a closing quote");
			records[3].Malformed.Should().BeFalse("spaces around a quoted field and doubled quotes inside it are valid");
			records[3].Cells.Should().Equal("EXT-001", "Acme \"North\"");
			records[4].Malformed.Should().BeFalse();
			records[4].Cells.Should().Equal("", "y");
		}

		[Test]
		public async Task An_import_refuses_a_misplaced_quote_and_a_tag_that_moved_before_the_write()
		{
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			var malformed = await service.ImportAsync(As("keeper"), classId, "asset,service,date,result\nEXT-00\"1\",annual,2026-11-02,pass", false);
			malformed.Rows.Single().Error.Should().Be("CsvMalformed");
			(await FluentActions.Awaiting(() => service.ImportAsync(As("keeper"), classId, "as\"set\",service,date\nEXT-001,annual,2026-11-02", false)).Should().ThrowAsync<WorkOrderException>()).Which.Code.Should().Be("ImportHeaderInvalid");
			const string csv = "asset,service,date,result\nEXT-001,annual,2026-11-02,pass";
			var preview = await service.ImportAsync(As("keeper"), classId, csv, false);
			// The tag moves to another asset after the digest check (here: the asset read at write time no longer carries it).
			_catalog.Setup(c => c.GetAsync<InventoryAsset>(It.IsAny<InventoryActor>(), AssetA)).ReturnsAsync(Asset(AssetA, "EXT-009", "S-1"));
			var result = await service.CommitImportAsync(As("keeper"), classId, csv, preview.Digest);
			result.PreviewChanged.Should().BeFalse();
			result.Rows.Single().Error.Should().Be("AssetChanged");
			_rows.Rows.OfType<AssetServiceEvent>().Should().BeEmpty("the row is not written against the asset the tag used to name");
		}

		[Test]
		public void The_register_neutralizes_every_formula_trigger_the_shared_writers_do()
		{
			AssetLifecycleService.RegisterCell("\t=HYPERLINK(\"x\")").Should().StartWith("\"'");
			AssetLifecycleService.RegisterCell("\r=1+1").Should().StartWith("\"'");
			AssetLifecycleService.RegisterCell(" =1+1").Should().StartWith("\"'");
			AssetLifecycleService.RegisterCell("@SUM(A1)").Should().Be("\"'@SUM(A1)\"");
			AssetLifecycleService.RegisterCell("Bay 4, north").Should().Be("\"Bay 4, north\"");
			AssetLifecycleService.RegisterCell("EXT-001").Should().Be("EXT-001");
			AssetLifecycleService.RegisterCell(null).Should().Be(string.Empty);
		}

		[Test]
		public async Task The_sweep_raises_no_due_event_for_a_deleted_asset()
		{
			var service = Service();
			var (_, requirements) = await ExtinguishersAsync(service);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["monthly"].Id, Result = AssetServiceResult.Pass, PerformedOn = _now.AddDays(-28) });
			var deleted = Asset(AssetA, "EXT-001", "S-1"); deleted.IsDeleted = true;
			_store.Setup(s => s.GetAsync<InventoryAsset>(Department, AssetA)).ReturnsAsync(deleted);
			(await service.SweepAsync(_now)).DueRaised.Should().Be(0, "inventory deletion keeps the requirement state, but the due list no longer lists the asset");
			_rows.Rows.OfType<AssetRequirementState>().Single().DueEmittedFor.Should().BeNull();
			_store.Setup(s => s.GetAsync<InventoryAsset>(Department, AssetA)).ReturnsAsync(Asset(AssetA, "EXT-001", "S-1"));
			(await service.SweepAsync(_now)).DueRaised.Should().Be(1, "an asset still in inventory is due as before");
		}

		[Test]
		public async Task An_asset_history_names_the_requirement_of_a_class_the_asset_has_left()
		{
			var service = Service();
			var (classId, requirements) = await ExtinguishersAsync(service);
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, RequirementId = requirements["annual"].Id, Result = AssetServiceResult.Pass, PerformedOn = _now.AddDays(-2) });
			await service.RecordAsync(As("keeper"), new AssetServiceInput { AssetId = AssetA, Result = AssetServiceResult.Serviced, PerformedOn = _now.AddDays(-1) });
			await service.SaveClassAsync(As("manager"), new AssetClassInput { Id = classId, Name = "Extinguishers", Kind = AssetClassKind.Extinguisher, ItemIds = new List<string>(), IsActive = true });
			var view = await service.AssetAsync(As("member"), AssetA);
			view.Requirements.Should().BeEmpty("the asset is no longer in the class");
			view.RequirementNames[requirements["annual"].Id].Should().Be(requirements["annual"].Name, "its history still names the requirement it recorded");
		}

		[Test]
		public async Task Class_and_landing_commands_follow_the_gates_the_service_applies()
		{
			var service = Service();
			var (classId, _) = await ExtinguishersAsync(service);
			var asKeeper = await service.ClassAsync(As("keeper"), classId);
			asKeeper.CanRecord.Should().BeTrue("Adjust inventory records service without management");
			asKeeper.CanManage.Should().BeFalse();
			var asMember = await service.ClassAsync(As("member"), classId);
			asMember.CanRecord.Should().BeFalse("a reader sees no import or route form every submission of which fails");
			(await service.ClassAsync(As("manager"), classId)).CanManage.Should().BeTrue();
			(await service.CanManageAsync(As("manager"))).Should().BeTrue();
			// Without Readiness Pro the manager's permission alone does not make a change possible.
			_access.Setup(a => a.CanUseMaintenanceAsync(Department)).ReturnsAsync(false);
			(await service.ClassAsync(As("manager"), classId)).CanManage.Should().BeFalse();
			(await service.CanManageAsync(As("manager"))).Should().BeFalse();
			(await service.ClassAsync(As("manager"), classId)).CanRecord.Should().BeFalse();
		}
	}
}
