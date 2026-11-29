using System;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.WorkOrders;
using Resgrid.Repositories.DataRepository.Transactions;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
    public partial class WorkOrderDatabaseTests
    {
        [Test, Order(10)]
        public async Task Multiple_assignees_persist_and_scope_lists_and_reports_before_paging()
        {
            using var uow = new UnitOfWork(Connections()); var store = Orders(uow);
            await uow.CreateOrGetConnectionAsync();
            var row = await Insert(store);
            row.AssignedToUserIds = new() { "first", "backup" }; row.AssignedToRoleIds = new() { 801, 802 };
            await store.WriteAsync(row); uow.CommitChanges();
            var loaded = await store.GetAsync<WorkOrder>(77, row.Id);
            loaded.AssignedToUserIds.Should().Equal("first", "backup"); loaded.AssignedToRoleIds.Should().Equal(801, 802);
            foreach (var scope in new[] { new WorkOrderReadScope { UserId = "backup" }, new WorkOrderReadScope { UserId = "role-backup", RoleIds = new[] { 802 } } })
            {
                (await store.ListAsync(77, scope, new WorkOrderFilter { AssignedToMe = true })).Should().Contain(o => o.Id == row.Id);
                (await store.ReportOrdersAsync(77, scope, new WorkOrderReportQuery(), 500)).Should().Contain(o => o.Id == row.Id);
                (await store.ListAsync(88, scope, new WorkOrderFilter())).Should().NotContain(o => o.Id == row.Id);
            }
            (await store.ListAsync(77, new WorkOrderReadScope { UserId = "outsider" }, new WorkOrderFilter())).Should().NotContain(o => o.Id == row.Id);
            await uow.CreateOrGetConnectionAsync(); row.AssignedToUserIdsJson = row.AssignedToRoleIdsJson = null; await store.WriteAsync(row); uow.CommitChanges();
        }

        [Test, Order(1)]
        public async Task Recurrence_rollback_refuses_to_destroy_a_manual_orders_original_due()
        {
            using var uow=new UnitOfWork(Connections()); var store=Orders(uow);
            await uow.CreateOrGetConnectionAsync(); var order=await Insert(store);
            order.OriginalDueOn=DateTime.UtcNow.Date; order.DueOn=order.OriginalDueOn.Value.AddDays(2); await store.WriteAsync(order); uow.CommitChanges();
            var runner=_runner.GetRequiredService<IMigrationRunner>();
            FluentActions.Invoking(()=>runner.MigrateDown(203)).Should().Throw<Exception>();
            _runner.GetRequiredService<IVersionLoader>().LoadVersionInfo(); runner.MigrateUp();
            var retained=await store.GetAsync<WorkOrder>(77,order.Id);
            retained.OriginalDueOn.Should().Be(order.OriginalDueOn); retained.DueOn.Should().Be(order.DueOn);
        }
        [Test, Order(10)]
        public async Task Maintenance_schema_stores_every_model_column_and_catalog_versions_are_separate()
        {
            await using var db = Connect(_connection);
            foreach (var pair in WorkOrderTables.All)
            {
                var columns = (await db.QueryAsync<string>("SELECT LOWER(column_name) FROM information_schema.columns WHERE LOWER(table_name)=@table", new { table = pair.Value.ToLowerInvariant() })).ToHashSet();
                columns.Should().Contain(pair.Key.GetProperties().Where(p => p.CanWrite && !Attribute.IsDefined(p, typeof(NotMappedAttribute))).Select(p => p.Name.ToLowerInvariant()), pair.Value);
            }
            var catalog = new ProtectedFieldCatalog();
            catalog.GetForTable("WorkOrderSafetyHolds").Single().AddedInCatalogVersion.Should().Be(23);
            // A recurrence's name is configuration (2026-10-17); the other three seal only their private members (review §8).
            catalog.GetForTable("WorkOrderRecurrences").Should().BeEmpty();
            foreach (var table in new[] { "WorkOrderRecurrenceVersions", "WorkOrderMeterReadings", "WorkOrderRecurrenceChanges" })
                catalog.GetForTable(table).Single().Should().Match<Resgrid.Model.ProtectedFieldDefinition>(f => f.AddedInCatalogVersion == 24 && f.ColumnName == "ProtectedContent");
            catalog.GetForTable("WorkOrders").Should().OnlyContain(f => f.AddedInCatalogVersion == 18);
        }
        [Test, Order(10)]
        public async Task Maintenance_state_lock_serializes_an_ordinary_unit_state_insert_until_commit()
        {
            using var owner = new UnitOfWork(Connections()); var repository = Orders(owner);
            await owner.CreateOrGetConnectionAsync();
            await repository.AppendUnitStateAsync(77, 10, (int)UnitStateTypes.Available, DateTime.UtcNow.AddMinutes(-1));
            owner.CommitChanges();
            await owner.CreateOrGetConnectionAsync(); var before = await repository.LatestUnitStateAsync(77, 10); before.Should().NotBeNull();
            await using var dispatch = Connect(_connection); await dispatch.OpenAsync();
            // This is an ordinary dispatch INSERT: it does not call the maintenance lock.
            var writer = dispatch.ExecuteAsync($"INSERT INTO {Q("UnitStates")} ({Q("UnitId")},{Q("State")},{Q("Timestamp")},{Q("IsProtected")}) VALUES(10,2,@now,@protect)", new { now = DateTime.UtcNow.AddMinutes(1), protect = false }, commandTimeout: 10);
            await Task.Delay(200); writer.IsCompleted.Should().BeFalse("the immediate PostgreSQL FK / SQL Server range lock must protect restoration from a concurrent ordinary dispatch insert");
            await repository.AppendUnitStateAsync(77, 10, (int)UnitStateTypes.OutOfService, DateTime.UtcNow);
            owner.CommitChanges(); (await writer).Should().Be(1);
            await owner.CreateOrGetConnectionAsync();
            (await repository.LatestUnitStateAsync(77,10)).State.Should().Be((int)UnitStateTypes.Unavailable);
            owner.DiscardChanges();
        }
        [Test, Order(10)]
        public async Task Failed_source_identity_is_unique_and_inventory_part_backlink_is_tenant_bound()
        {
            using var owner = new UnitOfWork(Connections()); var repository = Orders(owner);
            await owner.CreateOrGetConnectionAsync(); var order = await Insert(repository);
            var intent = new WorkOrderFailureIntent { DepartmentId = 77, CompletionId = Guid.NewGuid().ToString("D"), ItemId = Guid.NewGuid().ToString("D"), CreatedBy = "actor", CreatedOn = DateTime.UtcNow, UpdatedOn = DateTime.UtcNow, WorkOrderId = order.Id };
            await repository.AllocateAsync(intent);
            var part = new WorkOrderPart { DepartmentId=77, WorkOrderId=order.Id, CreatedBy="actor", CreatedOn=DateTime.UtcNow, UpdatedOn=DateTime.UtcNow };
            await repository.AllocateAsync(part); owner.CommitChanges();
            await owner.CreateOrGetConnectionAsync(); intent.Id=null;
            await FluentActions.Awaiting(() => repository.AllocateAsync(intent)).Should().ThrowAsync<DbException>(); owner.DiscardChanges();
            await using var db = Connect(_connection);
            await FluentActions.Awaiting(() => db.ExecuteAsync($"INSERT INTO {Q("InventoryTransactions")} ({Q("Id")},{Q("DepartmentId")},{Q("WorkOrderPartId")}) VALUES(@id,88,@part)",new {id=Guid.NewGuid().ToString("D"),part=part.Id})).Should().ThrowAsync<DbException>();
            (await repository.QueryMaintenanceAsync<WorkOrderFailureIntent>(88)).Should().BeEmpty();
        }
        [Test, Order(10)]
        public async Task Late_escalation_candidates_are_filtered_before_the_500_row_page()
        {
            using var owner=new UnitOfWork(Connections()); var repository=Orders(owner); await owner.CreateOrGetConnectionAsync();
            for(var i=0;i<501;i++) { var order=await Insert(repository); order.DueOn=DateTime.UtcNow.AddMinutes(-10); order.EscalateAfterMinutes=60; await repository.WriteAsync(order); }
            var ready=await Insert(repository); ready.DueOn=DateTime.UtcNow.AddMinutes(-1); await repository.WriteAsync(ready); owner.CommitChanges();
            (await repository.OverdueAsync(77,DateTime.UtcNow)).Should().Contain(o=>o.Id==ready.Id);
        }
        [Test, Order(10)]
        public async Task Maintenance_sweep_lists_only_departments_holding_maintenance_work()
        {
            using var owner = new UnitOfWork(Connections()); var repository = Orders(owner); await owner.CreateOrGetConnectionAsync();
            await repository.AllocateAsync(new WorkOrderFailureIntent { DepartmentId = 77, CompletionId = Guid.NewGuid().ToString("D"), ItemId = Guid.NewGuid().ToString("D"), CreatedBy = "actor", CreatedOn = DateTime.UtcNow, UpdatedOn = DateTime.UtcNow });
            owner.CommitChanges();
            (await repository.MaintenanceDepartmentsAsync(0)).Should().Contain(77).And.NotContain(88, "a department without schedules, failure intents or open orders must not cost each sweep a billing call");
            (await repository.MaintenanceDepartmentsAsync(77)).Should().NotContain(77);
        }
        [Test, Order(11)]
        public async Task RF4_a_department_holding_only_stale_failure_intents_is_not_swept()
        {
            // ERT-D5: stale intents wait for the attended review queue; they must not keep a free-tier department in both sweeps.
            using var owner = new UnitOfWork(Connections()); var repository = Orders(owner); await owner.CreateOrGetConnectionAsync();
            var old = DateTime.UtcNow.AddHours(-(Resgrid.Config.ReadinessProConfig.FailureIntentMaxAgeHours + 5));
            var stale = new WorkOrderFailureIntent { DepartmentId = 88, CompletionId = Guid.NewGuid().ToString("D"), ItemId = Guid.NewGuid().ToString("D"), CreatedBy = "actor", CreatedOn = old, UpdatedOn = old };
            await repository.AllocateAsync(stale); owner.CommitChanges();
            (await repository.MaintenanceDepartmentsAsync(0)).Should().NotContain(88);
            (await repository.QueryMaintenanceAsync<WorkOrderFailureIntent>(88, pendingOnly: true)).Should().ContainSingle(i => i.Id == stale.Id, "the review queue still reads it");
            await owner.CreateOrGetConnectionAsync();
            var fresh = new WorkOrderFailureIntent { DepartmentId = 88, CompletionId = Guid.NewGuid().ToString("D"), ItemId = Guid.NewGuid().ToString("D"), CreatedBy = "actor", CreatedOn = DateTime.UtcNow, UpdatedOn = DateTime.UtcNow };
            await repository.AllocateAsync(fresh); owner.CommitChanges();
            (await repository.MaintenanceDepartmentsAsync(0)).Should().Contain(88);
            await owner.CreateOrGetConnectionAsync();
            foreach (var intent in new[] { stale, fresh }) { intent.ProcessedOn = DateTime.UtcNow; await repository.WriteAsync(intent); }
            owner.CommitChanges();
            (await repository.MaintenanceDepartmentsAsync(0)).Should().NotContain(88);
        }
        [Test, Order(11)]
        public async Task RF4_the_review_queue_pages_stale_intents_newest_first_in_the_query()
        {
            // PR #595: the review page read every pending intent and sorted the backlog in memory; the predicate, order and page are SQL now.
            using var owner = new UnitOfWork(Connections()); var repository = Orders(owner); await owner.CreateOrGetConnectionAsync();
            var cutoff = DateTime.UtcNow.AddHours(-1);
            WorkOrderFailureIntent Intent(DateTime createdOn) => new() { DepartmentId = 99, CompletionId = Guid.NewGuid().ToString("D"), ItemId = Guid.NewGuid().ToString("D"), CreatedBy = "actor", CreatedOn = createdOn, UpdatedOn = createdOn };
            var stale = Enumerable.Range(1, 5).Select(i => Intent(cutoff.AddMinutes(-i))).ToList();
            var processed = Intent(cutoff.AddMinutes(-30)); processed.ProcessedOn = DateTime.UtcNow;
            foreach (var intent in stale.Append(processed).Append(Intent(DateTime.UtcNow))) await repository.AllocateAsync(intent);
            await repository.AllocateAsync(new WorkOrderFailureIntent { DepartmentId = 77, CompletionId = Guid.NewGuid().ToString("D"), ItemId = Guid.NewGuid().ToString("D"), CreatedBy = "actor", CreatedOn = cutoff.AddDays(-1), UpdatedOn = cutoff });
            owner.CommitChanges();
            (await repository.CountStaleFailureIntentsAsync(99, cutoff)).Should().Be(5, "fresh, processed and other departments' intents are not in the queue");
            (await repository.StaleFailureIntentsAsync(99, cutoff, 0, 3)).Select(i => i.Id).Should().Equal(stale.Take(3).Select(i => i.Id), "newest first");
            (await repository.StaleFailureIntentsAsync(99, cutoff, 3, 3)).Select(i => i.Id).Should().Equal(stale.Skip(3).Select(i => i.Id));
            await FluentActions.Awaiting(() => repository.StaleFailureIntentsAsync(99, cutoff, 0, 501)).Should().ThrowAsync<ArgumentException>();
        }
    }
}
