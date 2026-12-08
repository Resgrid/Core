using System;
using System.Collections.Concurrent;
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
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Model.ShiftSharing;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for the Shifts SM1 tables of M0454 on both engines: notification preferences (one row per member, case-insensitive),
	/// the notification queue (due reads limited in the query, oldest first; deletes), roster share tokens (unique hash, department and member
	/// reads, touch), UTC kinds on every read, and M0454's Down (tables gone, static-crew windows removed before the old window key returns)
	/// and a clean re-run of Up. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftsSm1RepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "shifts_sm1_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Base = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private (IConnectionProvider Connections, SqlConfiguration Configuration, IQueryFactory Queries) Parts()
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
			return (connections.Object, configuration, new QueryFactory(list.Object));
		}

		private ShiftNotificationPreferencesRepository Preferences()
		{
			var (connections, configuration, queries) = Parts();
			return new ShiftNotificationPreferencesRepository(connections, configuration, new UnitOfWork(connections), queries);
		}

		private ShiftNotificationQueueRepository Queue()
		{
			var (connections, configuration, queries) = Parts();
			return new ShiftNotificationQueueRepository(connections, configuration, new UnitOfWork(connections), queries);
		}

		private RosterShareTokensRepository Tokens()
		{
			var (connections, configuration, queries) = Parts();
			return new RosterShareTokensRepository(connections, configuration, new UnitOfWork(connections), queries);
		}

		private ShiftDutyStaffingChangesRepository Windows()
		{
			var (connections, configuration, queries) = Parts();
			return new ShiftDutyStaffingChangesRepository(connections, configuration, new UnitOfWork(connections), queries);
		}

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
			}

			// M0454 alters the M0440 window table, so both run, in order.
			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres
				? new IMigration[] { new M0440_AddShiftDutyStaffingChangesPg(), new M0454_AddShiftNotificationsAndShareTokensPg() }
				: new IMigration[] { new M0440_AddShiftDutyStaffingChanges(), new M0454_AddShiftNotificationsAndShareTokens() });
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
			foreach (var table in new[] { "ShiftNotificationPreferences", "ShiftNotificationQueue", "RosterShareTokens", "ShiftDutyStaffingChanges" })
				await database.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private static ShiftNotificationQueueEntry Entry(string userId, DateTime dueOnUtc, int departmentId = DepartmentId, DateTime? createdOnUtc = null) =>
			new ShiftNotificationQueueEntry
			{
				DepartmentId = departmentId, UserId = userId, Category = 1, Decision = 2, Title = "Shift", Message = "Your shift changed", EventCode = "SH:1",
				ShiftId = 3, ShiftDayId = 30, CreatedOnUtc = createdOnUtc ?? dueOnUtc.AddHours(-1), DueOnUtc = dueOnUtc
			};

		private static RosterShareToken Token(string hash, int kind, string userId = null, int departmentId = DepartmentId, DateTime? createdOnUtc = null) =>
			new RosterShareToken
			{
				DepartmentId = departmentId, Kind = kind, UserId = userId, TokenHash = hash, TokenPrefix = hash.Substring(0, 6), Name = "Feed " + hash.Substring(0, 4),
				CreatedByUserId = "manager", CreatedOnUtc = createdOnUtc ?? Base, ExpiresOnUtc = Base.AddDays(365)
			};

		private static string Hash(char c) => new string(c, 64);

		[Test]
		public async Task A_members_preferences_are_one_row_read_without_case_and_kept_per_department()
		{
			var saved = await Preferences().InsertAsync(new ShiftNotificationPreference
			{
				DepartmentId = DepartmentId, UserId = "member-a", OptOutCategories = 6, Digest = true, UpdatedOnUtc = Base
			}, default);
			await Preferences().InsertAsync(new ShiftNotificationPreference { DepartmentId = OtherDepartmentId, UserId = "member-a", UpdatedOnUtc = Base }, default);

			saved.ShiftNotificationPreferenceId.Should().BePositive();
			var read = await Preferences().GetForUserAsync(DepartmentId, "MEMBER-A");
			read.Should().NotBeNull("member ids compare without case");
			read.OptOutCategories.Should().Be(6);
			read.Digest.Should().BeTrue();
			read.UpdatedOnUtc.Should().Be(Base);
			read.UpdatedOnUtc.Kind.Should().Be(DateTimeKind.Utc);
			(await Preferences().GetForUserAsync(DepartmentId, "member-b")).Should().BeNull();
			(await Preferences().GetForDepartmentAsync(DepartmentId)).Should().ContainSingle().Which.UpdatedOnUtc.Kind.Should().Be(DateTimeKind.Utc);

			await FluentActions.Awaiting(() => Preferences().InsertAsync(new ShiftNotificationPreference { DepartmentId = DepartmentId, UserId = "Member-A", UpdatedOnUtc = Base }, default))
				.Should().ThrowAsync<Exception>("one preference row per member and department, whatever the case");

			read.OptOutCategories = 0;
			read.UpdatedOnUtc = Base.AddMinutes(5);
			await Preferences().UpdateAsync(read, default);
			(await Preferences().GetForUserAsync(DepartmentId, "member-a")).OptOutCategories.Should().Be(0);
		}

		[Test]
		public async Task Due_notices_are_read_oldest_first_and_limited_in_the_query()
		{
			var queue = Queue();
			await queue.InsertAsync(Entry("a", Base.AddMinutes(-30)), default);
			await queue.InsertAsync(Entry("b", Base.AddMinutes(-60)), default);
			await queue.InsertAsync(Entry("c", Base.AddMinutes(-10), OtherDepartmentId), default);
			await queue.InsertAsync(Entry("d", Base.AddMinutes(30)), default);

			var due = await Queue().GetDueAsync(Base, 2);
			due.Select(x => x.UserId).Should().Equal("b", "a");
			due.Should().OnlyContain(x => x.DueOnUtc.Kind == DateTimeKind.Utc && x.CreatedOnUtc.Kind == DateTimeKind.Utc);
			due[0].DueOnUtc.Should().Be(Base.AddMinutes(-60));
			due[0].Message.Should().Be("Your shift changed");
			due[0].ShiftDayId.Should().Be(30);

			(await Queue().GetDueAsync(Base, 10)).Select(x => x.UserId).Should().Equal("b", "a", "c");
			(await Queue().GetDueAsync(Base, 0)).Should().ContainSingle("at least one is read");
			(await Queue().GetForUserAsync(DepartmentId, "A")).Should().ContainSingle(x => x.UserId == "a");
			(await Queue().GetForUserAsync(OtherDepartmentId, "a")).Should().BeEmpty();
		}

		[Test]
		public async Task Notices_are_deleted_by_id_and_by_age()
		{
			var queue = Queue();
			var a = await queue.InsertAsync(Entry("a", Base, createdOnUtc: Base.AddDays(-10)), default);
			var b = await queue.InsertAsync(Entry("b", Base, createdOnUtc: Base.AddDays(-1)), default);
			var c = await queue.InsertAsync(Entry("c", Base, createdOnUtc: Base), default);

			(await Queue().DeleteByIdsAsync(Array.Empty<int>())).Should().Be(0);
			(await Queue().DeleteByIdsAsync(new[] { c.ShiftNotificationQueueEntryId, c.ShiftNotificationQueueEntryId })).Should().Be(1);
			(await Queue().DeleteOlderThanAsync(Base.AddDays(-7))).Should().Be(1);

			(await Queue().GetDueAsync(Base.AddDays(1), 10)).Select(x => x.ShiftNotificationQueueEntryId).Should().Equal(b.ShiftNotificationQueueEntryId);
			a.ShiftNotificationQueueEntryId.Should().BePositive();
		}

		[Test]
		public async Task Share_tokens_are_found_by_hash_kept_per_department_and_touched()
		{
			var tokens = Tokens();
			var feed = await tokens.InsertAsync(Token(Hash('a'), 1, "member-a", createdOnUtc: Base.AddDays(-2)), default);
			var newer = await tokens.InsertAsync(Token(Hash('b'), 1, "member-a", createdOnUtc: Base.AddDays(-1)), default);
			var display = await tokens.InsertAsync(Token(Hash('c'), 2), default);
			await tokens.InsertAsync(Token(Hash('d'), 1, "member-a", OtherDepartmentId), default);

			var found = await Tokens().GetByHashAsync(Hash('a'));
			found.RosterShareTokenId.Should().Be(feed.RosterShareTokenId);
			found.TokenPrefix.Should().Be("aaaaaa");
			found.CreatedOnUtc.Kind.Should().Be(DateTimeKind.Utc);
			found.ExpiresOnUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
			found.ExpiresOnUtc.Should().Be(Base.AddDays(365));
			found.UseCount.Should().Be(0);
			(await Tokens().GetByHashAsync(Hash('z'))).Should().BeNull();
			(await Tokens().GetByHashAsync(" ")).Should().BeNull();

			(await Tokens().GetByIdForDepartmentAsync(DepartmentId, display.RosterShareTokenId)).Should().NotBeNull();
			(await Tokens().GetByIdForDepartmentAsync(OtherDepartmentId, display.RosterShareTokenId)).Should().BeNull("department isolation");
			(await Tokens().GetForDepartmentAsync(DepartmentId, 1)).Select(x => x.RosterShareTokenId).Should()
				.Equal(newer.RosterShareTokenId, feed.RosterShareTokenId);
			(await Tokens().GetForUserAsync(DepartmentId, "MEMBER-A", 1)).Should().HaveCount(2, "member ids compare without case");
			(await Tokens().GetForUserAsync(DepartmentId, "member-a", 2)).Should().BeEmpty();

			await FluentActions.Awaiting(() => Tokens().InsertAsync(Token(Hash('a'), 2), default))
				.Should().ThrowAsync<Exception>("a token hash is unique");

			(await Tokens().TouchAsync(feed.RosterShareTokenId, Base.AddMinutes(1))).Should().Be(1);
			(await Tokens().TouchAsync(feed.RosterShareTokenId, Base.AddMinutes(2))).Should().Be(1);
			var touched = await Tokens().GetByHashAsync(Hash('a'));
			touched.UseCount.Should().Be(2);
			touched.LastUsedOnUtc.Should().Be(Base.AddMinutes(2));
			touched.LastUsedOnUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);

			touched.RevokedOnUtc = Base.AddMinutes(3);
			touched.RevokedByUserId = "manager";
			await Tokens().UpdateAsync(touched, default);
			var revoked = await Tokens().GetByHashAsync(Hash('a'));
			revoked.RevokedOnUtc.Should().Be(Base.AddMinutes(3));
			revoked.IsActiveAt(Base.AddMinutes(4)).Should().BeFalse();
		}

		private async Task<bool> TableExistsAsync(DbConnection db, string table) =>
			await db.ExecuteScalarAsync<int>(
				"SELECT COUNT(1) FROM information_schema.tables WHERE table_name = @Name" + (IsPostgres ? " AND table_schema = 'public'" : ""),
				new { Name = Table(table) }) == 1;

		private async Task<bool> ColumnExistsAsync(DbConnection db, string table, string column) =>
			await db.ExecuteScalarAsync<int>(
				"SELECT COUNT(1) FROM information_schema.columns WHERE table_name = @Name AND column_name = @Column" + (IsPostgres ? " AND table_schema = 'public'" : ""),
				new { Name = Table(table), Column = IsPostgres ? column.ToLowerInvariant() : column }) == 1;

		[Test]
		public async Task Down_drops_the_tables_and_static_windows_and_up_runs_again_cleanly()
		{
			var windows = Windows();
			var shiftDayWindow = new ShiftDutyStaffingChange
			{
				DepartmentId = DepartmentId, SourceKind = (int)DutyWindowSourceKinds.ShiftDay, SourceId = 9, ShiftId = 1, UserId = "crew", WindowStartsOnUtc = Base,
				WindowEndsOnUtc = Base.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Pending, StartDueOnUtc = Base, UpdatedOnUtc = Base
			};
			(await windows.TryInsertAsync(shiftDayWindow)).Should().NotBeNull();
			(await Windows().TryInsertAsync(new ShiftDutyStaffingChange
			{
				DepartmentId = DepartmentId, SourceKind = (int)DutyWindowSourceKinds.StaticShiftDay, SourceId = 0, SourceKey = "wsd-1", UserId = "crew",
				WindowStartsOnUtc = Base, WindowEndsOnUtc = Base.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Pending, StartDueOnUtc = Base, UpdatedOnUtc = Base
			})).Should().NotBeNull();
			await Tokens().InsertAsync(Token(Hash('a'), 1), default);

			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(453);

				await using (var db = Connect(_connection))
				{
					foreach (var table in new[] { "ShiftNotificationPreferences", "ShiftNotificationQueue", "RosterShareTokens" })
						(await TableExistsAsync(db, table)).Should().BeFalse(table + " is dropped");
					(await ColumnExistsAsync(db, "ShiftDutyStaffingChanges", "SourceKey")).Should().BeFalse();
					(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Table("ShiftDutyStaffingChanges")} WHERE {Q("SourceKind")} = 2")).Should()
						.Be(0, "static-crew windows cannot be keyed without SourceKey");
					(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Table("ShiftDutyStaffingChanges")} WHERE {Q("SourceKind")} = 1")).Should()
						.Be(1, "shift-day windows stay");

					// The old window key is back: the same shift-day start is refused.
					var duplicate = $"INSERT INTO {Table("ShiftDutyStaffingChanges")} ({Q("DepartmentId")}, {Q("SourceKind")}, {Q("SourceId")}, {Q("ShiftId")}, {Q("UserId")}, " +
						$"{Q("WindowStartsOnUtc")}, {Q("WindowEndsOnUtc")}, {Q("StartOutcome")}, {Q("StartDueOnUtc")}, {Q("Attempts")}, {Q("UpdatedOnUtc")}) " +
						"VALUES (@D, 1, 9, 1, 'crew', @S, @E, 0, @S, 0, @S)";
					var stamp = IsPostgres ? DateTime.SpecifyKind(Base, DateTimeKind.Unspecified) : Base;
					await FluentActions.Awaiting(() => db.ExecuteAsync(duplicate, new { D = DepartmentId, S = stamp, E = stamp.AddHours(12) }))
						.Should().ThrowAsync<Exception>();
				}
			}
			finally
			{
				// Up again: a re-run on the rolled-back schema restores everything (and the fixture's other tests keep their tables).
				runner.MigrateUp();
			}

			await using (var db = Connect(_connection))
			{
				foreach (var table in new[] { "ShiftNotificationPreferences", "ShiftNotificationQueue", "RosterShareTokens" })
					(await TableExistsAsync(db, table)).Should().BeTrue(table + " is back");
				(await ColumnExistsAsync(db, "ShiftDutyStaffingChanges", "SourceKey")).Should().BeTrue();
			}

			(await Windows().GetOpenAndRecentAsync(DepartmentId, Base.AddDays(-1))).Should().ContainSingle()
				.Which.SourceKey.Should().BeEmpty("existing shift-day rows get ''");
			(await Windows().TryInsertAsync(new ShiftDutyStaffingChange
			{
				DepartmentId = DepartmentId, SourceKind = (int)DutyWindowSourceKinds.StaticShiftDay, SourceId = 0, SourceKey = "wsd-1", UserId = "crew",
				WindowStartsOnUtc = Base, WindowEndsOnUtc = Base.AddHours(12), StartOutcome = (int)ShiftDutyStaffingOutcomes.Pending, StartDueOnUtc = Base, UpdatedOnUtc = Base
			})).Should().NotBeNull("the new window key takes static windows again");
		}
	}
}
