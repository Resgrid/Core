using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Linq;
using System.Threading;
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
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for the Shifts SM4 trade ledger repositories (M0444, shifts plan §4.9) on both engines: a row is recorded once per
	/// department and entry key (a repeat returns the stored row); the ledger has no update or delete path; member queries match the user id
	/// without regard to case and never cross departments; the sweep finds only departments with a due debt that is not reversed or already
	/// noticed, and departments with trades or worked rows in its window; one trade rules row per department; and the M0444 rollback removes
	/// both tables and the flag's dependent rows. The tables the sweep reads but M0444 does not own are stand-ins. Set
	/// RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftTradeLedgerRepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "trade_ledger_repos_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private const int ThirdDepartmentId = 9;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private (IConnectionProvider Connections, SqlConfiguration Configuration, IUnitOfWork UnitOfWork, QueryFactory Queries) Parts()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));

			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			queries[typeof(SelectByIdQuery)] = new SelectByIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return (connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private ShiftTradeLedgerEntriesRepository Entries()
		{
			var p = Parts();
			return new ShiftTradeLedgerEntriesRepository(p.Connections, p.Configuration, p.UnitOfWork, p.Queries);
		}

		private ShiftTradePoliciesRepository Policies()
		{
			var p = Parts();
			return new ShiftTradePoliciesRepository(p.Connections, p.Configuration, p.UnitOfWork, p.Queries);
		}

		private IMigration[] Migrations() => IsPostgres ? new IMigration[] { new M0444_AddShiftTradeLedgerPg() } : new IMigration[] { new M0444_AddShiftTradeLedger() };

		[OneTimeSetUp]
		public async Task Create_isolated_database()
		{
			_master = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(_master)) Assert.Ignore("Set a test connection to run real database checks.");

			if (IsPostgres) AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

			_previous = DataConfig.DatabaseType;
			DataConfig.DatabaseType = type;
			_configured = true;
			var database = Prefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master))
				await master.ExecuteAsync("CREATE DATABASE " + database);
			_database = database;
			_connection = IsPostgres
				? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;

			await using (var setup = Connect(_connection))
			{
				await setup.OpenAsync();
				if (IsPostgres)
				{
					await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)setup).ReloadTypesAsync();
				}

				// Stand-ins for the tables M0444 and the sweep queries read but do not own (only the columns they use).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				var timestamp = IsPostgres ? "timestamp" : "datetime2";
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Table("FeatureFlagId")} {identity}, {Table("FlagKey")} {text} NOT NULL, {Table("Name")} {text} NOT NULL, " +
					$"{Table("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Table("Category")} {text} NULL, {Table("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Table(dependent)} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlagPrerequisites")} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL, {Table("RequiredFeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("Shifts")} ({Table("ShiftId")} int PRIMARY KEY, {Table("DepartmentId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftSignups")} ({Table("ShiftSignupId")} int PRIMARY KEY, {Table("ShiftId")} int NOT NULL, {Table("ShiftDay")} {timestamp} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftSignupTrades")} ({Table("ShiftSignupTradeId")} {identity}, {Table("SourceShiftSignupId")} int NULL, " +
					$"{Table("TargetShiftSignupId")} int NULL, {Table("DepartmentId")} int NULL, {Table("SourceDay")} {timestamp} NULL)");
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(Migrations);
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer();
				r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		[OneTimeTearDown]
		public async Task Remove_only_this_fixture_database()
		{
			_runner?.Dispose();
			if (_configured) DataConfig.DatabaseType = _previous;
			// Only a database this fixture created is ever dropped.
			if (_database == null) return;
			if (!_database.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(Prefix.Length), "N", out _))
				throw new InvalidOperationException("Unexpected test database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		[SetUp]
		public async Task Empty_the_tables()
		{
			await using var database = Connect(_connection);
			foreach (var table in new[] { "ShiftTradeLedgerEntries", "ShiftTradePolicies", "ShiftSignupTrades", "ShiftSignups", "Shifts" })
				await database.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private static ShiftTradeLedgerEntry Worked(string key, int departmentId = DepartmentId, string owedBy = "requester", string owedTo = "taker",
			DateTime? workDate = null, DateTime? dueOn = null, int? tradeId = 41) => new ShiftTradeLedgerEntry
		{
			DepartmentId = departmentId, EntryKey = key, Kind = (int)ShiftTradeLedgerEntryKinds.Worked, ShiftSignupTradeId = tradeId, Leg = (int)ShiftTradeLedgerLegs.Source,
			OwedByUserId = owedBy, OwedToUserId = owedTo, ShiftId = 3, ShiftSignupId = 12, WorkDate = workDate ?? new DateTime(2026, 11, 10),
			StartsOnUtc = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc), EndsOnUtc = new DateTime(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc), Hours = 24.5m,
			DueOn = dueOn, ActorUserId = "admin", OccurredOn = Now
		};

		private static ShiftTradeLedgerEntry Related(string key, ShiftTradeLedgerEntryKinds kind, ShiftTradeLedgerEntry debt, decimal hours = 0m) => new ShiftTradeLedgerEntry
		{
			DepartmentId = debt.DepartmentId, EntryKey = key, Kind = (int)kind, ShiftSignupTradeId = debt.ShiftSignupTradeId, OwedByUserId = debt.OwedByUserId,
			OwedToUserId = debt.OwedToUserId, RelatedEntryId = debt.ShiftTradeLedgerEntryId, Hours = hours, OccurredOn = Now
		};

		[Test]
		public async Task A_row_is_recorded_once_per_department_and_key_and_round_trips()
		{
			var first = await Entries().AppendAsync(Worked("w:41:1:0", dueOn: new DateTime(2026, 12, 10)));
			first.Inserted.Should().BeTrue();
			first.Entry.ShiftTradeLedgerEntryId.Should().BePositive();

			var again = await Entries().AppendAsync(Worked("w:41:1:0", owedBy: "someone-else"));
			again.Inserted.Should().BeFalse("a retried write records once");
			again.Entry.ShiftTradeLedgerEntryId.Should().Be(first.Entry.ShiftTradeLedgerEntryId);
			again.Entry.OwedByUserId.Should().Be("requester", "the stored row is returned, not the repeat");

			var otherDepartment = await Entries().AppendAsync(Worked("w:41:1:0", OtherDepartmentId));
			otherDepartment.Inserted.Should().BeTrue("the key is unique per department");

			var stored = await Entries().GetByIdForDepartmentAsync(DepartmentId, first.Entry.ShiftTradeLedgerEntryId);
			stored.EntryKey.Should().Be("w:41:1:0");
			stored.Kind.Should().Be((int)ShiftTradeLedgerEntryKinds.Worked);
			stored.Leg.Should().Be((int)ShiftTradeLedgerLegs.Source);
			stored.ShiftSignupTradeId.Should().Be(41);
			stored.ShiftId.Should().Be(3);
			stored.ShiftSignupId.Should().Be(12);
			stored.Hours.Should().Be(24.5m);
			stored.WorkDate.Should().Be(new DateTime(2026, 11, 10));
			stored.DueOn.Should().Be(new DateTime(2026, 12, 10));
			stored.StartsOnUtc.Should().Be(new DateTime(2026, 11, 10, 12, 0, 0));
			stored.EndsOnUtc.Should().Be(new DateTime(2026, 11, 11, 12, 0, 0));
			stored.ActorUserId.Should().Be("admin");
			stored.OccurredOn.Should().Be(new DateTime(2026, 12, 7, 14, 0, 0));
			stored.RelatedEntryId.Should().BeNull();
			stored.ReasonCode.Should().BeNull();

			(await Entries().GetByIdForDepartmentAsync(OtherDepartmentId, first.Entry.ShiftTradeLedgerEntryId)).Should().BeNull("an id never crosses departments");
		}

		[Test]
		public async Task The_ledger_has_no_update_or_delete_path()
		{
			var row = (await Entries().AppendAsync(Worked("w:41:1:0"))).Entry;

			await FluentActions.Awaiting(() => Entries().UpdateAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(() => Entries().DeleteAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(() => Entries().SaveOrUpdateAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(() => Entries().AppendAsync(Worked(new string('k', ShiftTradeLedgerEntry.MaxEntryKeyLength + 1)))).Should().ThrowAsync<ArgumentException>();

			(await Entries().GetForDepartmentAsync(DepartmentId)).Should().ContainSingle();
		}

		[Test]
		public async Task Member_and_trade_queries_match_the_user_without_regard_to_case_and_stay_in_the_department()
		{
			var owes = (await Entries().AppendAsync(Worked("w:41:1:0", owedBy: "Requester", owedTo: "taker"))).Entry;
			var owed = (await Entries().AppendAsync(Worked("w:42:1:0", owedBy: "taker", owedTo: "requester", tradeId: 42))).Entry;
			await Entries().AppendAsync(Worked("w:43:1:0", owedBy: "other", owedTo: "taker", tradeId: 43));
			await Entries().AppendAsync(Worked("w:41:1:0", OtherDepartmentId, owedBy: "requester"));
			var forgiven = (await Entries().AppendAsync(Related("f:" + owes.ShiftTradeLedgerEntryId + ":1", ShiftTradeLedgerEntryKinds.Forgiven, owes, 4m))).Entry;

			(await Entries().GetForMemberAsync(DepartmentId, "REQUESTER")).Select(e => e.ShiftTradeLedgerEntryId)
				.Should().Equal(owes.ShiftTradeLedgerEntryId, owed.ShiftTradeLedgerEntryId, forgiven.ShiftTradeLedgerEntryId);
			(await Entries().GetForTradeAsync(DepartmentId, 41)).Select(e => e.ShiftTradeLedgerEntryId)
				.Should().Equal(owes.ShiftTradeLedgerEntryId, forgiven.ShiftTradeLedgerEntryId);
			(await Entries().GetForDepartmentAsync(DepartmentId)).Should().HaveCount(4);
			(await Entries().GetForDepartmentAsync(OtherDepartmentId)).Should().ContainSingle();
		}

		[Test]
		public async Task The_sweep_finds_departments_with_a_due_debt_that_is_not_reversed_or_noticed()
		{
			var since = new DateTime(2026, 9, 1);
			var before = new DateTime(2026, 12, 7);

			// Department 7: one debt due and open.
			await Entries().AppendAsync(Worked("w:1:1:0", DepartmentId, dueOn: new DateTime(2026, 12, 1)));
			// Department 8: its due debt was reversed, its other one already noticed, a third is not due yet and a fourth fell due before the window.
			var reversed = (await Entries().AppendAsync(Worked("w:2:1:0", OtherDepartmentId, dueOn: new DateTime(2026, 11, 1)))).Entry;
			await Entries().AppendAsync(Related("r:" + reversed.ShiftTradeLedgerEntryId, ShiftTradeLedgerEntryKinds.Reversed, reversed));
			var noticed = (await Entries().AppendAsync(Worked("w:3:1:0", OtherDepartmentId, dueOn: new DateTime(2026, 11, 2)))).Entry;
			await Entries().AppendAsync(Related("o:" + noticed.ShiftTradeLedgerEntryId, ShiftTradeLedgerEntryKinds.OverdueNotified, noticed));
			await Entries().AppendAsync(Worked("w:4:1:0", OtherDepartmentId, dueOn: new DateTime(2026, 12, 7)));
			await Entries().AppendAsync(Worked("w:5:1:0", OtherDepartmentId, dueOn: new DateTime(2026, 8, 31)));
			// Department 9: an adjustment counts as a debt; a row without a due date never does.
			var adjusted = Worked("a:9", ThirdDepartmentId, dueOn: new DateTime(2026, 10, 1), tradeId: null);
			adjusted.Kind = (int)ShiftTradeLedgerEntryKinds.Adjusted;
			adjusted.ReasonCode = (int)ShiftTradeAdjustmentReasons.Correction;
			await Entries().AppendAsync(adjusted);
			await Entries().AppendAsync(Worked("w:6:1:0", ThirdDepartmentId));

			(await Entries().GetDepartmentsWithDueDebtsAsync(since, before)).Should().BeEquivalentTo(new[] { DepartmentId, ThirdDepartmentId });
		}

		[Test]
		public async Task The_sweep_finds_departments_with_worked_rows_and_trades_in_its_window()
		{
			var from = new DateTime(2026, 11, 1);
			await Entries().AppendAsync(Worked("w:1:1:0", DepartmentId, workDate: new DateTime(2026, 11, 1)));
			await Entries().AppendAsync(Worked("w:2:1:0", OtherDepartmentId, workDate: new DateTime(2026, 10, 31)));
			var adjusted = Worked("a:3", ThirdDepartmentId, workDate: new DateTime(2026, 11, 20), tradeId: null);
			adjusted.Kind = (int)ShiftTradeLedgerEntryKinds.Adjusted;
			await Entries().AppendAsync(adjusted);
			(await Entries().GetDepartmentsWithWorkedSinceAsync(from)).Should().BeEquivalentTo(new[] { DepartmentId });

			await using (var database = Connect(_connection))
			{
				await database.ExecuteAsync($"INSERT INTO {Table("Shifts")} ({Table("ShiftId")}, {Table("DepartmentId")}) VALUES (1, {OtherDepartmentId}), (2, {ThirdDepartmentId})");
				await database.ExecuteAsync($"INSERT INTO {Table("ShiftSignups")} ({Table("ShiftSignupId")}, {Table("ShiftId")}, {Table("ShiftDay")}) VALUES (10, 1, @In), (11, 2, @Out), (12, 2, @In)",
					new { In = new DateTime(2026, 11, 5), Out = new DateTime(2026, 10, 5) });
				// Department 7 through its own columns; department 8 through an older trade's signup; department 9's own day and source signup are
				// before the window, so it is found only by its swap-back signup inside it (a trade that carries its department too).
				await database.ExecuteAsync($"INSERT INTO {Table("ShiftSignupTrades")} ({Table("SourceShiftSignupId")}, {Table("TargetShiftSignupId")}, {Table("DepartmentId")}, {Table("SourceDay")}) " +
					"VALUES (NULL, NULL, @Dept, @In), (10, NULL, NULL, NULL), (11, NULL, NULL, NULL), (NULL, NULL, @Third, @Out)",
					new { Dept = DepartmentId, Third = ThirdDepartmentId, In = new DateTime(2026, 11, 2), Out = new DateTime(2026, 10, 30) });
				(await Policies().GetDepartmentsWithTradesSinceAsync(from)).Should().BeEquivalentTo(new[] { DepartmentId, OtherDepartmentId });

				await database.ExecuteAsync($"INSERT INTO {Table("ShiftSignupTrades")} ({Table("SourceShiftSignupId")}, {Table("TargetShiftSignupId")}, {Table("DepartmentId")}, {Table("SourceDay")}) " +
					"VALUES (11, 12, @Third, @Out)", new { Third = ThirdDepartmentId, Out = new DateTime(2026, 10, 30) });
			}

			(await Policies().GetDepartmentsWithTradesSinceAsync(from)).Should().BeEquivalentTo(new[] { DepartmentId, OtherDepartmentId, ThirdDepartmentId });
		}

		[Test]
		public async Task A_department_has_one_trade_rules_row()
		{
			(await Policies().GetForDepartmentAsync(DepartmentId)).Should().BeNull("no row: the defaults apply");

			await Policies().InsertAsync(new ShiftTradePolicy
			{
				DepartmentId = DepartmentId, ApprovalMode = (int)ShiftTradeApprovalModes.Always, ApprovalAboveHoursOwed = 48.5m, MaxOpenRequests = 3, MaxHoursOwed = 96m,
				LeadTimeHours = 72, RepaymentDays = 30, NotifyOverdue = false, CreatedOn = Now, UpdatedByUserId = "admin"
			}, CancellationToken.None);

			var stored = await Policies().GetForDepartmentAsync(DepartmentId);
			stored.ApprovalMode.Should().Be((int)ShiftTradeApprovalModes.Always);
			stored.ApprovalAboveHoursOwed.Should().Be(48.5m);
			stored.MaxOpenRequests.Should().Be(3);
			stored.MaxHoursOwed.Should().Be(96m);
			stored.LeadTimeHours.Should().Be(72);
			stored.RepaymentDays.Should().Be(30);
			stored.NotifyOverdue.Should().BeFalse();
			(await Policies().GetForDepartmentAsync(OtherDepartmentId)).Should().BeNull();

			await FluentActions.Awaiting(() => Policies().InsertAsync(new ShiftTradePolicy { DepartmentId = DepartmentId, CreatedOn = Now }, CancellationToken.None))
				.Should().ThrowAsync<Exception>("the department index is unique");
		}

		[Test]
		public async Task Rolling_back_M0444_removes_the_ledger_tables_and_the_flags_dependents()
		{
			await using (var database = Connect(_connection))
			{
				var flagId = await database.ExecuteScalarAsync<int>($"SELECT {Table("FeatureFlagId")} FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.TradeLedger'");
				flagId.Should().BePositive("M0444 seeds the flag");
				(await database.ExecuteScalarAsync<bool>($"SELECT {Table("IsEnabledGlobally")} FROM {Table("FeatureFlags")} WHERE {Table("FeatureFlagId")} = @Id", new { Id = flagId }))
					.Should().BeTrue("the flag is seeded on");
				var otherFlag = await database.ExecuteScalarAsync<int>(
					$"INSERT INTO {Table("FeatureFlags")} ({Table("FlagKey")}, {Table("Name")}, {Table("IsEnabledGlobally")}) VALUES ('Other.Flag', 'Other', @Yes)" +
					(IsPostgres ? $" RETURNING {Table("FeatureFlagId")}" : "; SELECT CAST(SCOPE_IDENTITY() AS int)"), new { Yes = true });
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await database.ExecuteAsync($"INSERT INTO {Table(dependent)} ({Table("FeatureFlagId")}) VALUES (@A), (@B)", new { A = flagId, B = otherFlag });
				await database.ExecuteAsync($"INSERT INTO {Table("FeatureFlagPrerequisites")} ({Table("FeatureFlagId")}, {Table("RequiredFeatureFlagId")}) VALUES (@A, @B), (@B, @A), (@B, @B)",
					new { A = flagId, B = otherFlag });
			}

			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(0);

				await using var database = Connect(_connection);
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Shifts.TradeLedger'")).Should().Be(0);
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table(dependent)}")).Should().Be(1, dependent + " keeps the other flag's row");
				(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlagPrerequisites")}")).Should().Be(1, "only the edge between other flags stays");
				foreach (var table in new[] { "ShiftTradeLedgerEntries", "ShiftTradePolicies" })
					(await database.ExecuteScalarAsync<int>(IsPostgres
						? "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = @Name"
						: "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = @Name", new { Name = Table(table) })).Should().Be(0, table + " is dropped");
			}
			finally
			{
				runner.MigrateUp();
				await using var database = Connect(_connection);
				await database.ExecuteAsync($"DELETE FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = 'Other.Flag'");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules", "FeatureFlagPrerequisites" })
					await database.ExecuteAsync("DELETE FROM " + Table(dependent));
			}
		}
	}
}
