using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using FluentMigrator;
using FluentMigrator.Runner;
using FluentMigrator.Runner.Initialization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Npgsql;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Real-database checks of M0424-M0426 and ReadinessRowRepository on SQL Server and PostgreSQL (disposable databases; skipped unless
	/// RESGRID_CHECKLIST_SQLSERVER/POSTGRES_TEST_CONNECTION is set): generic filters, optimistic revisions, append-only rows, department
	/// isolation, the worker's department list, the unique label code and the hot-work permit columns.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ReadinessRegisterDatabaseTests
	{
		private const string DatabasePrefix = "readiness_register_";
		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;
		private ServiceProvider _runner;

		public ReadinessRegisterDatabaseTests(DatabaseTypes type) { _type = type; }
		private string Q(string name) => _type == DatabaseTypes.Postgres ? name.ToLowerInvariant() : "[" + name + "]";
		private DbConnection Connect(string connection) => _type == DatabaseTypes.Postgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private SqlConfiguration Configuration() => _type == DatabaseTypes.Postgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}
		private ReadinessRowRepository Repository(IUnitOfWork uow) => new(Connections(), Configuration(), uow, Mock.Of<IQueryFactory>());

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(_type == DatabaseTypes.Postgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist test connection for " + _type + " to enable disposable readiness register database tests.");
			if (_type == DatabaseTypes.Postgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("Readiness register tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Readiness register tests require a SQL Server master connection.");
				builder.InitialCatalog = "master"; _master = builder.ConnectionString;
			}
			_previous = DataConfig.DatabaseType; _configured = true; DataConfig.DatabaseType = _type;
			_database = DatabasePrefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master)) { await master.ExecuteAsync("CREATE DATABASE " + _database); _created = true; }
			_connection = _type == DatabaseTypes.Postgres ? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;
			await using (var db = Connect(_connection))
			{
				var text = _type == DatabaseTypes.Postgres ? "varchar" : "nvarchar";
				var boolean = _type == DatabaseTypes.Postgres ? "boolean" : "bit";
				if (_type == DatabaseTypes.Postgres)
				{
					await db.OpenAsync(); await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)db).ReloadTypesAsync();
				}
				// M0424 seeds a feature flag and M0425 alters the Records Prevention permit tables: minimal stand-ins so both apply.
				await db.ExecuteAsync($@"CREATE TABLE {Q("Departments")} ({Q("DepartmentId")} int PRIMARY KEY);
INSERT INTO {Q("Departments")} VALUES(77),(88),(99);
CREATE TABLE {Q("FeatureFlags")} ({Q("FeatureFlagId")} int {(_type == DatabaseTypes.Postgres ? "GENERATED BY DEFAULT AS IDENTITY" : "IDENTITY(1,1)")} PRIMARY KEY, {Q("FlagKey")} {text}(200) NOT NULL, {Q("Name")} {text}(200), {Q("Description")} {text}(2000), {Q("Category")} {text}(100), {Q("IsEnabledGlobally")} {boolean} NOT NULL);
CREATE TABLE {Q("RmsPermitTypes")} ({Q("RmsPermitTypeId")} {text}(36) PRIMARY KEY, {Q("DepartmentId")} int NOT NULL);
CREATE TABLE {Q("RmsPermits")} ({Q("RmsPermitId")} {text}(36) PRIMARY KEY, {Q("DepartmentId")} int NOT NULL);");
			}
			var source = new Mock<IMigrationSource>(); source.Setup(s => s.GetMigrations()).Returns(new IMigration[]
			{
				_type == DatabaseTypes.Postgres ? new M0424_AddFireImpairmentsPg() : new M0424_AddFireImpairments(),
				_type == DatabaseTypes.Postgres ? new M0425_AddFireWatchesPg() : new M0425_AddFireWatches(),
				_type == DatabaseTypes.Postgres ? new M0426_AddReadinessLabelsPg() : new M0426_AddReadinessLabels(),
				_type == DatabaseTypes.Postgres ? new M0427_AddAssetLifecyclePg() : new M0427_AddAssetLifecycle()
			});
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (_type == DatabaseTypes.Postgres) r.AddPostgres(); else r.AddSqlServer(); r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		[SetUp]
		public async Task ClearRows()
		{
			if (_connection == null) return;
			await using var db = Connect(_connection);
			foreach (var table in ReadinessTables.All.Values)
				await db.ExecuteAsync("DELETE FROM " + Q(table));
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			_runner?.Dispose(); if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected readiness register fixture database name.");
			if (_type == DatabaseTypes.Postgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(_type == DatabaseTypes.Postgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private async Task WriteAsync(Func<ReadinessRowRepository, Task> work, int department = 77)
		{
			using var uow = new UnitOfWork(Connections()); var repository = Repository(uow);
			await uow.CreateOrGetConnectionAsync(); await repository.LockDepartmentAsync(department);
			try { await work(repository); uow.CommitChanges(); } catch { uow.DiscardChanges(); throw; }
		}

		private static DateTime At(int minutes) => new DateTime(2026, 11, 28, 8, 0, 0, DateTimeKind.Utc).AddMinutes(minutes);

		private static FireImpairment Impairment(int department, FireImpairmentState state, int minute) => new FireImpairment
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(minute), CreatedBy = "author", Title = "Riser " + minute, Kind = (int)FireImpairmentKind.Planned,
			State = (int)state, ThresholdMinutes = 600, UpdatedOn = At(minute), StartedOn = state == FireImpairmentState.Active ? At(minute) : null, TagNumber = "RT-" + minute
		};

		[Test]
		public async Task The_flag_is_seeded_off_and_the_permit_columns_exist()
		{
			await using var db = Connect(_connection);
			(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Readiness.FireWatch' AND {Q("IsEnabledGlobally")} = {(_type == DatabaseTypes.Postgres ? "false" : "0")}")).Should().Be(1);
			await db.ExecuteAsync($"INSERT INTO {Q("RmsPermits")} ({Q("RmsPermitId")}, {Q("DepartmentId")}, {Q("WorkArea")}, {Q("OperatorUserId")}, {Q("AuthorizedByUserId")}, {Q("WorkCompletedOn")}, {Q("FireWatchId")}) VALUES ('p1', 77, 'Bay 4', 'op', 'pai', @On, 'w1')", new { On = At(0) });
			await db.ExecuteAsync($"INSERT INTO {Q("RmsPermitTypes")} ({Q("RmsPermitTypeId")}, {Q("DepartmentId")}, {Q("FireWatchTypeId")}) VALUES ('t1', 77, 'wt1')");
			(await db.ExecuteScalarAsync<string>($"SELECT {Q("WorkArea")} FROM {Q("RmsPermits")} WHERE {Q("RmsPermitId")} = 'p1'")).Should().Be("Bay 4");
		}

		[Test]
		public async Task Rows_round_trip_with_equality_null_and_in_filters_inside_one_department()
		{
			var active = Impairment(77, FireImpairmentState.Active, 1);
			var planned = Impairment(77, FireImpairmentState.Planned, 2);
			var restored = Impairment(77, FireImpairmentState.Restored, 3);
			var other = Impairment(88, FireImpairmentState.Active, 4);
			await WriteAsync(async r => { await r.InsertAsync(active); await r.InsertAsync(planned); await r.InsertAsync(restored); });
			await WriteAsync(r => r.InsertAsync(other), 88);
			await WriteAsync(async r =>
			{
				(await r.GetAsync<FireImpairment>(77, active.Id)).TagNumber.Should().Be("RT-1");
				(await r.GetAsync<FireImpairment>(77, other.Id)).Should().BeNull("another department's row never reads");
				(await r.ListAsync<FireImpairment>(77, new { State = new[] { (int)FireImpairmentState.Active, (int)FireImpairmentState.Planned } })).Select(i => i.Id).Should().BeEquivalentTo(new[] { active.Id, planned.Id });
				(await r.ListAsync<FireImpairment>(77, new { StartedOn = (DateTime?)null })).Select(i => i.Id).Should().BeEquivalentTo(new[] { planned.Id, restored.Id });
				(await r.ListAsync<FireImpairment>(77, null, 0, 500, newestFirst: true)).First().Id.Should().Be(restored.Id);
				(await r.ListAsync<FireImpairment>(77, null, 1, 1)).Single().Id.Should().Be(planned.Id);
				(await r.CountAsync<FireImpairment>(77, new { State = (int)FireImpairmentState.Active })).Should().Be(1);
				(await r.ListAsync<FireImpairment>(77, new { State = Array.Empty<int>() })).Should().BeEmpty();
				FluentActions.Awaiting(() => r.ListAsync<FireImpairment>(77, new { DropTable = 1 })).Should().ThrowAsync<ArgumentException>();
			});
		}

		[Test]
		public async Task Revisions_guard_updates_and_append_only_rows_refuse_them()
		{
			var row = Impairment(77, FireImpairmentState.Planned, 1);
			await WriteAsync(r => r.InsertAsync(row));
			row.Revision = 2; row.State = (int)FireImpairmentState.Active;
			await WriteAsync(async r => (await r.UpdateAsync(row, 1)).Should().BeTrue());
			row.Revision = 3;
			await WriteAsync(async r => (await r.UpdateAsync(row, 1)).Should().BeFalse("the stored revision is 2"));
			await WriteAsync(async r => (await r.GetAsync<FireImpairment>(77, row.Id)).Revision.Should().Be(2));
			var round = new FireWatchRound { Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(5), FireWatchId = "w", Sequence = 1, PerformedOn = At(5), Method = 3, Observation = 1, Latitude = 43.6532123m, Longitude = -79.3831987m, CheckpointIdsJson = "[]" };
			await WriteAsync(r => r.InsertAsync(round));
			await WriteAsync(async r =>
			{
				var stored = await r.GetAsync<FireWatchRound>(77, round.Id);
				stored.Latitude.Should().Be(43.6532123m); stored.PerformedOn.Should().Be(At(5));
				await FluentActions.Awaiting(() => r.UpdateAsync(stored)).Should().ThrowAsync<InvalidOperationException>();
				await FluentActions.Awaiting(() => r.DeleteAsync<FireWatchRound>(77, round.Id)).Should().ThrowAsync<InvalidOperationException>();
			});
		}

		[Test]
		public async Task The_worker_lists_only_departments_with_open_impairments_or_active_watches()
		{
			await WriteAsync(r => r.InsertAsync(Impairment(77, FireImpairmentState.Suspended, 1)));
			await WriteAsync(r => r.InsertAsync(Impairment(88, FireImpairmentState.Restored, 2)), 88);
			await WriteAsync(r => r.InsertAsync(new FireWatch { Id = Guid.NewGuid().ToString("D"), DepartmentId = 99, CreatedOn = At(3), Title = "Weld", State = (int)FireWatchState.Active, StartedOn = At(3), RoundIntervalMinutes = 15, UpdatedOn = At(3) }), 99);
			await WriteAsync(async r =>
			{
				(await r.OpenFireProtectionDepartmentsAsync(0)).Should().Equal(77, 99);
				(await r.OpenFireProtectionDepartmentsAsync(77)).Should().Equal(99);
				(await r.OpenFireProtectionDepartmentsAsync(0, 1)).Should().Equal(77);
			});
		}

		[Test]
		public async Task Label_codes_are_unique_across_departments_and_found_by_code()
		{
			var label = new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(1), Code = "7KQ2M9XZ4P", TargetType = (int)ReadinessLabelTarget.FireWatchCheckpoint, Caption = "Boiler door" };
			await WriteAsync(r => r.InsertAsync(label));
			var clash = new ReadinessLabel { Id = Guid.NewGuid().ToString("D"), DepartmentId = 88, CreatedOn = At(2), Code = "7KQ2M9XZ4P", TargetType = (int)ReadinessLabelTarget.Unit, TargetId = "12" };
			await FluentActions.Awaiting(() => WriteAsync(r => r.InsertAsync(clash), 88)).Should().ThrowAsync<DbException>();
			await WriteAsync(async r =>
			{
				(await r.LabelByCodeAsync("7KQ2M9XZ4P")).DepartmentId.Should().Be(77);
				(await r.LabelByCodeAsync("NOPE")).Should().BeNull();
				(await r.ListAsync<ReadinessLabel>(77, new { TargetType = (int)ReadinessLabelTarget.FireWatchCheckpoint, RetiredOn = (DateTime?)null })).Should().ContainSingle();
			});
		}

		[Test]
		public async Task Asset_states_are_unique_per_asset_and_requirement_and_feed_the_due_sweep()
		{
			AssetRequirementState State(int department, string asset, DateTime? due, DateTime? emitted) => new AssetRequirementState
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(1), AssetId = asset, AssetClassId = "c", RequirementId = "r", Applies = true,
				NextDueOn = due, DueEmittedFor = emitted, UpdatedOn = At(1)
			};
			await WriteAsync(async r => { await r.InsertAsync(State(77, "a1", At(60), null)); await r.InsertAsync(State(77, "a2", At(60), At(60))); });
			await WriteAsync(r => r.InsertAsync(State(88, "a3", At(60 * 24 * 400), null)), 88);
			await FluentActions.Awaiting(() => WriteAsync(r => r.InsertAsync(State(77, "a1", At(90), null)))).Should().ThrowAsync<DbException>("one state per asset and requirement");
			await WriteAsync(async r =>
			{
				(await r.AssetDueDepartmentsAsync(At(120), 0)).Should().Equal(77);
				(await r.AssetDueDepartmentsAsync(At(60 * 24 * 500), 0)).Should().Equal(77, 88);
				(await r.AssetDueDepartmentsAsync(At(60 * 24 * 500), 77)).Should().Equal(88);
			});
			var serviceEvent = new AssetServiceEvent { Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(2), AssetId = "a1", PerformedOn = At(2), Result = 1, Source = 3, Vendor = "Acme", ImportBatchId = Guid.NewGuid().ToString("D") };
			await WriteAsync(r => r.InsertAsync(serviceEvent));
			await WriteAsync(async r => await FluentActions.Awaiting(() => r.UpdateAsync(serviceEvent)).Should().ThrowAsync<InvalidOperationException>());
		}

		[Test]
		public async Task Migrations_are_safe_to_run_again()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			runner.Up(_type == DatabaseTypes.Postgres ? new M0424_AddFireImpairmentsPg() : new M0424_AddFireImpairments());
			runner.Up(_type == DatabaseTypes.Postgres ? new M0425_AddFireWatchesPg() : new M0425_AddFireWatches());
			runner.Up(_type == DatabaseTypes.Postgres ? new M0426_AddReadinessLabelsPg() : new M0426_AddReadinessLabels());
			runner.Up(_type == DatabaseTypes.Postgres ? new M0427_AddAssetLifecyclePg() : new M0427_AddAssetLifecycle());
			await using var db = Connect(_connection);
			(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Readiness.FireWatch'")).Should().Be(1);
		}
	}
}
