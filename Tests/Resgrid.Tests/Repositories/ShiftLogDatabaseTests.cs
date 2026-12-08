using System;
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
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database checks of M0430 (Workforce Pro SM12 shift log anchors and links) on SQL Server and PostgreSQL (disposable databases;
	/// skipped unless RESGRID_CHECKLIST_SQLSERVER/POSTGRES_TEST_CONNECTION, or RESGRID_ADP_SQLSERVER/POSTGRES_TEST_CONNECTION, is set to a
	/// server-level connection): the flag seeded off, exactly one link per anchor window when two connections race, the sweep's
	/// cross-department work list, citext member ids, and the generic Workforce Pro store's round trip once WorkforceTables lists the tables.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftLogDatabaseTests
	{
		private const string DatabasePrefix = "shift_logs_";
		private const string UserA = "7a1c8b52-6f3e-4d5b-9c1a-1b2c3d4e5f60";
		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;
		private ServiceProvider _runner;

		public ShiftLogDatabaseTests(DatabaseTypes type) { _type = type; }
		private bool IsPostgres => _type == DatabaseTypes.Postgres;
		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";
		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private SqlConfiguration Configuration() => IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured))
				configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist or ADP test connection for " + _type + " to enable disposable shift log database tests.");
			if (IsPostgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("Shift log tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Shift log tests require a SQL Server master connection.");
				builder.InitialCatalog = "master"; _master = builder.ConnectionString;
			}
			_previous = DataConfig.DatabaseType; _configured = true; DataConfig.DatabaseType = _type;
			_database = DatabasePrefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master)) { await master.ExecuteAsync("CREATE DATABASE " + _database); _created = true; }
			_connection = IsPostgres ? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;
			await using (var db = Connect(_connection))
			{
				var text = IsPostgres ? "varchar" : "nvarchar";
				var boolean = IsPostgres ? "boolean" : "bit";
				if (IsPostgres)
				{
					await db.OpenAsync(); await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)db).ReloadTypesAsync();
				}
				// The department lock reads Departments and M0430 seeds a feature flag: minimal stand-ins so the migration applies on its own.
				await db.ExecuteAsync($@"CREATE TABLE {Q("Departments")} ({Q("DepartmentId")} int PRIMARY KEY);
INSERT INTO {Q("Departments")} VALUES(77),(88),(99);
CREATE TABLE {Q("FeatureFlags")} ({Q("FeatureFlagId")} int {(IsPostgres ? "GENERATED BY DEFAULT AS IDENTITY" : "IDENTITY(1,1)")} PRIMARY KEY, {Q("FlagKey")} {text}(256) NOT NULL, {Q("Name")} {text}(256), {Q("Description")} {text}(1000), {Q("Category")} {text}(128), {Q("IsEnabledGlobally")} {boolean} NOT NULL);");
			}
			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(new IMigration[]
			{
				IsPostgres ? new M0430_AddShiftLogsPg() : new M0430_AddShiftLogs(),
				IsPostgres ? new M0457_AddWorkforceCrewAnchorsPg() : new M0457_AddWorkforceCrewAnchors()
			});
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer(); r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		[SetUp]
		public async Task ClearRows()
		{
			if (_connection == null) return;
			await using var db = Connect(_connection);
			await db.ExecuteAsync("DELETE FROM " + Q("ShiftLogLinks"));
			await db.ExecuteAsync("DELETE FROM " + Q("ShiftLogAnchors"));
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			_runner?.Dispose(); if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected shift log fixture database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private static readonly DateTime WindowStart = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

		private object Ts(DateTime value) => IsPostgres ? DateTime.SpecifyKind(value, DateTimeKind.Unspecified) : value;

		private string InsertLinkSql => $"INSERT INTO {Q("ShiftLogLinks")} ({Q("Id")}, {Q("DepartmentId")}, {Q("CreatedOn")}, {Q("CreatedBy")}, {Q("RecordId")}, {Q("AnchorId")}, {Q("GroupId")}, " +
			$"{Q("WindowStartUtc")}, {Q("WindowEndUtc")}, {Q("HandoverSignedByUserId")}, {Q("UpdatedOn")}, {Q("Revision")}) VALUES (@Id, @DepartmentId, @At, @By, @RecordId, @AnchorId, 4, @Start, @End, @Signer, @At, 1)";

		private object Link(int department, string anchorId, DateTime start, string signer = null) => new
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = department, At = Ts(start), By = UserA, RecordId = ShiftLogRules.RecordIdFor(department, anchorId, start), AnchorId = anchorId,
			Start = Ts(start), End = Ts(start.AddHours(24)), Signer = signer
		};

		[Test]
		public async Task The_flag_is_seeded_off_once()
		{
			await using var db = Connect(_connection);
			var flags = (await db.QueryAsync<bool>($"SELECT {Q("IsEnabledGlobally")} FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = @Key", new { Key = FeatureFlagKeys.WorkforceShiftLog })).ToList();
			flags.Should().Equal(false);
			M0430_AddShiftLogs.FlagKey.Should().Be(FeatureFlagKeys.WorkforceShiftLog);
			M0430_AddShiftLogsPg.FlagKey.Should().Be(FeatureFlagKeys.WorkforceShiftLog);
		}

		[Test]
		public async Task Two_connections_racing_for_one_anchor_window_leave_exactly_one_link()
		{
			var anchorId = Guid.NewGuid().ToString("D");
			await using var first = Connect(_connection);
			await using var second = Connect(_connection);
			await first.OpenAsync(); await second.OpenAsync();
			var results = await Task.WhenAll(
				TryInsertAsync(first, Link(77, anchorId, WindowStart)),
				TryInsertAsync(second, Link(77, anchorId, WindowStart)));
			results.Count(r => r).Should().Be(1, "the unique index on (DepartmentId, AnchorId, WindowStartUtc) keeps one");
			// Another window, another department: both allowed.
			(await TryInsertAsync(first, Link(77, anchorId, WindowStart.AddDays(1)))).Should().BeTrue();
			(await TryInsertAsync(first, Link(88, anchorId, WindowStart))).Should().BeTrue();
			(await first.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("ShiftLogLinks")}")).Should().Be(3);
		}

		private async Task<bool> TryInsertAsync(DbConnection connection, object row)
		{
			try { await connection.ExecuteAsync(InsertLinkSql, row); return true; }
			catch (DbException ex) when (IsUnique(ex)) { return false; }
		}

		private static bool IsUnique(DbException ex) =>
			ex is PostgresException postgres ? postgres.SqlState == "23505" : ex is SqlException sql && (sql.Number == 2601 || sql.Number == 2627);

		[Test]
		public async Task The_sweep_lists_only_departments_with_an_active_anchor_in_order()
		{
			await using (var db = Connect(_connection))
			{
				foreach (var (department, active) in new[] { (99, true), (77, true), (77, true), (88, false) })
					await db.ExecuteAsync($"INSERT INTO {Q("ShiftLogAnchors")} ({Q("Id")}, {Q("DepartmentId")}, {Q("CreatedOn")}, {Q("Kind")}, {Q("GroupId")}, {Q("IsActive")}, {Q("OpensFromUtc")}, {Q("UpdatedOn")}) " +
						"VALUES (@Id, @D, @At, 1, 4, @Active, @At, @At)", new { Id = Guid.NewGuid().ToString("D"), D = department, At = Ts(WindowStart), Active = active });
			}
			var repository = new ShiftLogRepository(Connections(), Configuration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
			(await repository.DepartmentsWithActiveAnchorsAsync(0)).Should().Equal(77, 99);
			(await repository.DepartmentsWithActiveAnchorsAsync(77)).Should().Equal(99);
			(await repository.DepartmentsWithActiveAnchorsAsync(0, 1)).Should().Equal(77);
		}

		[Test]
		public async Task Member_ids_compare_case_insensitively_on_postgres_as_on_sql_server()
		{
			await using var db = Connect(_connection);
			await db.ExecuteAsync(InsertLinkSql, Link(77, Guid.NewGuid().ToString("D"), WindowStart, UserA.ToUpperInvariant()));
			var sql = $"SELECT COUNT(1) FROM {Q("ShiftLogLinks")} WHERE {Q("HandoverSignedByUserId")} = " + (IsPostgres ? "CAST(@U AS citext)" : "@U");
			(await db.ExecuteScalarAsync<int>(sql, new { U = UserA })).Should().Be(1);
		}

		[Test]
		public async Task The_generic_workforce_store_round_trips_anchors_and_links_once_the_tables_are_registered()
		{
			if (!WorkforceTables.All.ContainsKey(typeof(ShiftLogAnchor)) || !WorkforceTables.All.ContainsKey(typeof(ShiftLogLink)))
				Assert.Ignore("WorkforceTables does not list ShiftLogAnchors/ShiftLogLinks yet (added by the Workforce Pro lead).");
			var anchor = new ShiftLogAnchor
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = WindowStart, CreatedBy = UserA, Kind = (int)ShiftLogAnchorKinds.DailyGroup, GroupId = 4,
				DailyStartMinute = 420, TimeZoneId = "Eastern Standard Time", OpensFromUtc = WindowStart, UpdatedOn = WindowStart
			};
			var link = new ShiftLogLink
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = WindowStart, CreatedBy = UserA, RecordId = ShiftLogRules.RecordIdFor(77, anchor.Id, WindowStart),
				AnchorId = anchor.Id, GroupId = 4, WindowStartUtc = WindowStart, WindowEndUtc = WindowStart.AddHours(24), RosterUserIdsJson = ShiftLogRules.WriteIds(new[] { UserA }), UpdatedOn = WindowStart
			};
			using (var uow = new UnitOfWork(Connections()))
			{
				var repository = new WorkforceRowRepository(Connections(), Configuration(), uow, Mock.Of<IQueryFactory>());
				await uow.CreateOrGetConnectionAsync(); await repository.LockDepartmentAsync(77);
				await repository.InsertAsync(anchor); await repository.InsertAsync(link);
				uow.CommitChanges();
			}
			var reader = new WorkforceRowRepository(Connections(), Configuration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
			var found = (await reader.ListAsync<ShiftLogLink>(77, new { AnchorId = anchor.Id, WindowStartUtc = WindowStart })).Single();
			found.RecordId.Should().Be(link.RecordId);
			found.RosterUserIds.Should().Equal(UserA);
			(await reader.ListAsync<ShiftLogLink>(88, new { AnchorId = anchor.Id })).Should().BeEmpty("department isolation");
			(await reader.ListAsync<ShiftLogAnchor>(77, new { IsActive = true })).Single().DailyStartMinute.Should().Be(420);
			found.HandoverSignedOn = WindowStart.AddHours(23); found.HandoverSignedByUserId = UserA; found.HandoverSignatureId = 12; found.Revision = 2;
			(await reader.UpdateAsync(found, 1)).Should().BeTrue();
			(await reader.UpdateAsync(found, 1)).Should().BeFalse("optimistic revision");

			// The supervisor review columns round-trip, and the reviewer is a citext member id like the other member columns.
			found.FinalizedOn = WindowStart.AddHours(24); found.FinalizedByUserId = "lead-2"; found.ReviewedByUserId = UserA.ToUpperInvariant();
			found.ReviewedOn = WindowStart.AddHours(26); found.Revision = 3;
			(await reader.UpdateAsync(found, 2)).Should().BeTrue();
			var reviewed = (await reader.ListAsync<ShiftLogLink>(77, new { ReviewedByUserId = UserA })).Single();
			reviewed.ReviewedOn.Should().Be(WindowStart.AddHours(26));
			reviewed.ReviewedByUserId.Should().Be(UserA.ToUpperInvariant());
			reviewed.FinalizedByUserId.Should().Be("lead-2");
		}

		[Test]
		public async Task A_crew_anchor_keeps_its_crew_label_and_matches_it_case_insensitively()
		{
			if (!WorkforceTables.All.ContainsKey(typeof(ShiftLogAnchor))) Assert.Ignore("WorkforceTables does not list ShiftLogAnchors yet.");
			var crew = new ShiftLogAnchor
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = WindowStart, CreatedBy = UserA, Kind = (int)ShiftLogAnchorKinds.Crew, GroupId = 4, Crew = "B",
				TimeZoneId = "UTC", OpensFromUtc = WindowStart, UpdatedOn = WindowStart, IsActive = true
			};
			using (var uow = new UnitOfWork(Connections()))
			{
				var repository = new WorkforceRowRepository(Connections(), Configuration(), uow, Mock.Of<IQueryFactory>());
				await uow.CreateOrGetConnectionAsync(); await repository.LockDepartmentAsync(77);
				await repository.InsertAsync(crew);
				uow.CommitChanges();
			}
			var reader = new WorkforceRowRepository(Connections(), Configuration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
			var found = (await reader.ListAsync<ShiftLogAnchor>(77, new { IsActive = true, Kind = (int)ShiftLogAnchorKinds.Crew, GroupId = 4 })).Single();
			found.Crew.Should().Be("B");
			found.ShiftId.Should().BeNull();
			(await reader.ListAsync<ShiftLogAnchor>(77, new { Crew = "b" })).Should().ContainSingle("a crew label compares like the rotation's");

			await using var db = Connect(_connection);
			(await db.ExecuteScalarAsync<int>(IsPostgres
				? "SELECT COUNT(1) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'shiftloganchors' AND column_name = 'crew' AND udt_name = 'citext'"
				: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'ShiftLogAnchors' AND COLUMN_NAME = 'Crew' AND CHARACTER_MAXIMUM_LENGTH = 16")).Should().Be(1);
		}

		[Test]
		public async Task The_review_queue_reads_finalized_unreviewed_links_in_scope_oldest_first_and_never_the_members_own()
		{
			string Insert(int department, int group, DateTime? finalizedOn, string finalizedBy = "lead-2", string signer = null, DateTime? reviewedOn = null)
			{
				var id = Guid.NewGuid().ToString("D");
				using var db = Connect(_connection);
				var start = WindowStart.AddMinutes(db.ExecuteScalar<int>($"SELECT COUNT(1) FROM {Q("ShiftLogLinks")}"));
				db.Execute($"INSERT INTO {Q("ShiftLogLinks")} ({Q("Id")}, {Q("DepartmentId")}, {Q("CreatedOn")}, {Q("RecordId")}, {Q("AnchorId")}, {Q("GroupId")}, {Q("WindowStartUtc")}, " +
					$"{Q("WindowEndUtc")}, {Q("HandoverSignedByUserId")}, {Q("FinalizedOn")}, {Q("FinalizedByUserId")}, {Q("ReviewedByUserId")}, {Q("ReviewedOn")}, {Q("UpdatedOn")}, {Q("Revision")}) " +
					"VALUES (@Id, @D, @At, @Record, @Anchor, @G, @At, @End, @Signer, @Finalized, @By, @Reviewer, @Reviewed, @At, 1)", new
					{
						Id = id, D = department, At = Ts(start), Record = Guid.NewGuid().ToString("D"), Anchor = Guid.NewGuid().ToString("D"), G = group, End = Ts(start.AddHours(24)),
						Signer = signer, Finalized = finalizedOn.HasValue ? Ts(finalizedOn.Value) : null, By = finalizedOn.HasValue ? finalizedBy : null,
						Reviewer = reviewedOn.HasValue ? "chief-1" : null, Reviewed = reviewedOn.HasValue ? Ts(reviewedOn.Value) : null
					});
				return id;
			}

			var a = Insert(77, 4, WindowStart.AddHours(1));
			var finalizedByMe = Insert(77, 4, WindowStart.AddHours(2), UserA.ToUpperInvariant());
			Insert(77, 5, WindowStart.AddHours(3), signer: UserA.ToUpperInvariant());
			var d = Insert(77, 5, WindowStart.AddMinutes(30));
			Insert(77, 4, WindowStart.AddDays(-15));
			Insert(77, 4, WindowStart.AddHours(4), reviewedOn: WindowStart.AddHours(5));
			Insert(77, 4, null);
			Insert(88, 4, WindowStart.AddHours(1));

			var repository = new ShiftLogRepository(Connections(), Configuration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
			var since = WindowStart.AddDays(-14);

			var all = await repository.AwaitingReviewAsync(77, since, null, UserA, 10);
			all.Items.Select(l => l.Id).Should().Equal(new[] { d, a }, "every group, oldest finalized first, never a link the member finalized or signed off (any case)");
			all.Total.Should().Be(2);
			var row = all.Items.Single(l => l.Id == a);
			row.FinalizedByUserId.Should().Be("lead-2");
			row.ReviewedOn.Should().BeNull();
			row.GroupId.Should().Be(4);

			var group = await repository.AwaitingReviewAsync(77, since, new[] { 4 }, null, 10);
			group.Items.Select(l => l.Id).Should().Equal(new[] { a, finalizedByMe }, "one group; no member to exclude");
			(await repository.AwaitingReviewAsync(77, since, new[] { 4 }, UserA, 10)).Items.Select(l => l.Id).Should().Equal(a);

			var page = await repository.AwaitingReviewAsync(77, since, null, UserA, 1);
			page.Items.Select(l => l.Id).Should().Equal(d);
			page.Total.Should().Be(2, "the true count");

			(await repository.AwaitingReviewAsync(77, since, Array.Empty<int>(), null, 10)).Total.Should().Be(0, "no group in scope reads nothing");
			(await repository.AwaitingReviewAsync(99, since, null, null, 10)).Items.Should().BeEmpty("department isolation");
		}
	}
}
