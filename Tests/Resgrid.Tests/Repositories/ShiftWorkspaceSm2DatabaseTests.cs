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
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Queries.Shifts;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for the Shifts SM2 data of M0455 on both engines: the effective-dated standing roster columns
	/// (ShiftPersons.EffectiveFrom / EffectiveTo, date, null = open) written and read through <see cref="ShiftPersonRepository"/>, and
	/// <see cref="ShiftTemplatesRepository"/> (department reads newest first, by kind, soft-deleted rows only when asked, by id within the
	/// department), plus a safe re-run of M0455's Up over an existing schema. FeatureFlags and ShiftPersons are stand-ins with only the columns
	/// M0455 and the repository use. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftWorkspaceSm2DatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "shifts_sm2_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private const int ShiftId = 3;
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
			queries[typeof(SelectShiftPersonByShiftIdQuery)] = new SelectShiftPersonByShiftIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return (connections.Object, configuration, new QueryFactory(list.Object));
		}

		private ShiftTemplatesRepository Templates()
		{
			var (connections, configuration, queries) = Parts();
			return new ShiftTemplatesRepository(connections, configuration, new UnitOfWork(connections), queries);
		}

		private ShiftPersonRepository People()
		{
			var (connections, configuration, queries) = Parts();
			return new ShiftPersonRepository(connections, configuration, new UnitOfWork(connections), queries);
		}

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0455_AddShiftWorkspacePg() }
			: new IMigration[] { new M0455_AddShiftWorkspace() };

		private ServiceProvider BuildRunner()
		{
			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(Migrations);
			return new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer();
				r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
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

				// Stand-ins for the tables M0455 touches, as they are before it (ShiftPersons without the dated columns).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(512)" : "nvarchar(512)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Q("FeatureFlagId")} {identity}, {Q("FlagKey")} {text} NOT NULL, {Q("Name")} {text} NULL, " +
					$"{Q("Description")} {text} NULL, {Q("Category")} {text} NULL, {Q("IsEnabledGlobally")} {flag} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftPersons")} ({Q("ShiftPersonId")} {identity}, {Q("ShiftId")} int NOT NULL, " +
					$"{Q("UserId")} {text} NOT NULL, {Q("GroupId")} int NULL)");
			}

			_runner = BuildRunner();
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
			await using var db = Connect(_connection);
			await db.ExecuteAsync("DELETE FROM " + Table("ShiftTemplates"));
			await db.ExecuteAsync("DELETE FROM " + Table("ShiftPersons"));
		}

		private static ShiftTemplate Template(string name, int kind = (int)ShiftTemplateKinds.DayRoster, int departmentId = DepartmentId, DateTime? updatedOnUtc = null,
			bool deleted = false) => new ShiftTemplate
		{
			DepartmentId = departmentId,
			Kind = kind,
			Name = name,
			ShiftId = kind == (int)ShiftTemplateKinds.DayRoster ? ShiftId : (int?)null,
			DepartmentGroupId = 40,
			PayloadJson = "{\"Entries\":[{\"UserId\":\"member-a\",\"GroupId\":40,\"RoleIds\":[1]}]}",
			CreatedByUserId = "manager",
			CreatedOnUtc = Base,
			UpdatedByUserId = "manager",
			UpdatedOnUtc = updatedOnUtc ?? Base,
			IsDeleted = deleted
		};

		[Test]
		public async Task M0455_adds_the_dated_columns_as_nullable_dates()
		{
			await using var db = Connect(_connection);
			var columns = (await db.QueryAsync<(string Name, string Type, string Nullable)>(IsPostgres
				? "SELECT column_name, data_type, is_nullable FROM information_schema.columns WHERE table_name = 'shiftpersons'"
				: "SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'ShiftPersons'")).ToList();

			foreach (var name in new[] { "effectivefrom", "effectiveto" })
			{
				var column = columns.Single(c => c.Name.ToLowerInvariant() == name);
				column.Type.ToLowerInvariant().Should().Be("date");
				column.Nullable.Should().Be("YES");
			}
		}

		[Test]
		public async Task Standing_rows_keep_their_effective_dates_through_the_repository()
		{
			var day = new DateTime(2026, 12, 10);
			var people = People();
			var open = await people.SaveOrUpdateAsync(new ShiftPerson { ShiftId = ShiftId, UserId = "open", GroupId = 40 }, CancellationToken.None, true);
			var ended = await people.SaveOrUpdateAsync(new ShiftPerson { ShiftId = ShiftId, UserId = "ended", GroupId = 40, EffectiveTo = day.AddDays(-1) },
				CancellationToken.None, true);
			var starts = await People().SaveOrUpdateAsync(new ShiftPerson { ShiftId = ShiftId, UserId = "starts", GroupId = 41, EffectiveFrom = day },
				CancellationToken.None, true);
			await People().SaveOrUpdateAsync(new ShiftPerson { ShiftId = ShiftId + 1, UserId = "elsewhere", EffectiveFrom = day }, CancellationToken.None, true);

			var rows = (await People().GetAllShiftPersonsByShiftIdAsync(ShiftId)).ToList();

			rows.Should().HaveCount(3);
			rows.Single(r => r.ShiftPersonId == open.ShiftPersonId).EffectiveFrom.Should().BeNull();
			rows.Single(r => r.ShiftPersonId == open.ShiftPersonId).EffectiveTo.Should().BeNull();
			rows.Single(r => r.ShiftPersonId == ended.ShiftPersonId).EffectiveTo.Should().Be(day.AddDays(-1));
			rows.Single(r => r.ShiftPersonId == starts.ShiftPersonId).EffectiveFrom.Should().Be(day);
			rows.Where(r => r.IsEffectiveOn(day)).Select(r => r.UserId).Should().BeEquivalentTo("open", "starts");
			rows.Where(r => r.IsEffectiveOn(day.AddDays(-1))).Select(r => r.UserId).Should().BeEquivalentTo("open", "ended");

			// "From this day on" ends a row the day before: an update that sets only the end.
			var row = rows.Single(r => r.ShiftPersonId == open.ShiftPersonId);
			row.EffectiveTo = day.AddDays(4);
			await People().SaveOrUpdateAsync(row, CancellationToken.None, true);
			(await People().GetAllShiftPersonsByShiftIdAsync(ShiftId)).Single(r => r.ShiftPersonId == open.ShiftPersonId).EffectiveTo.Should().Be(day.AddDays(4));
		}

		[Test]
		public async Task A_date_column_keeps_the_day_and_drops_any_time()
		{
			var saved = await People().SaveOrUpdateAsync(new ShiftPerson { ShiftId = ShiftId, UserId = "timed", EffectiveFrom = new DateTime(2026, 12, 10, 18, 30, 0) },
				CancellationToken.None, true);

			(await People().GetAllShiftPersonsByShiftIdAsync(ShiftId)).Single(r => r.ShiftPersonId == saved.ShiftPersonId).EffectiveFrom
				.Should().Be(new DateTime(2026, 12, 10));
		}

		[Test]
		public async Task Department_templates_read_newest_first_by_kind_without_deleted_ones_unless_asked()
		{
			var templates = Templates();
			var older = await templates.SaveOrUpdateAsync(Template("Older", updatedOnUtc: Base.AddDays(-2)), CancellationToken.None, true);
			var newer = await templates.SaveOrUpdateAsync(Template("Newer", updatedOnUtc: Base), CancellationToken.None, true);
			var definition = await templates.SaveOrUpdateAsync(Template("Definition", (int)ShiftTemplateKinds.ShiftDefinition, updatedOnUtc: Base.AddDays(-1)),
				CancellationToken.None, true);
			var deleted = await templates.SaveOrUpdateAsync(Template("Deleted", updatedOnUtc: Base.AddDays(1), deleted: true), CancellationToken.None, true);
			await templates.SaveOrUpdateAsync(Template("Other department", departmentId: OtherDepartmentId), CancellationToken.None, true);

			older.ShiftTemplateId.Should().BePositive();
			(await Templates().GetForDepartmentAsync(DepartmentId, null)).Select(t => t.Name).Should().Equal("Newer", "Definition", "Older");
			(await Templates().GetForDepartmentAsync(DepartmentId, (int)ShiftTemplateKinds.DayRoster)).Select(t => t.ShiftTemplateId)
				.Should().Equal(newer.ShiftTemplateId, older.ShiftTemplateId);
			(await Templates().GetForDepartmentAsync(DepartmentId, (int)ShiftTemplateKinds.ShiftDefinition)).Should().ContainSingle()
				.Which.ShiftId.Should().BeNull();
			(await Templates().GetForDepartmentAsync(DepartmentId, null, includeDeleted: true)).Select(t => t.ShiftTemplateId).Should()
				.Equal(deleted.ShiftTemplateId, newer.ShiftTemplateId, definition.ShiftTemplateId, older.ShiftTemplateId);
		}

		[Test]
		public async Task A_template_reads_back_whole_by_id_only_in_its_department_and_its_rename_and_soft_delete_persist()
		{
			var saved = await Templates().SaveOrUpdateAsync(Template("Weekday crew"), CancellationToken.None, true);

			var read = await Templates().GetByIdForDepartmentAsync(DepartmentId, saved.ShiftTemplateId);
			read.Should().NotBeNull();
			read.Name.Should().Be("Weekday crew");
			read.Kind.Should().Be((int)ShiftTemplateKinds.DayRoster);
			read.ShiftId.Should().Be(ShiftId);
			read.DepartmentGroupId.Should().Be(40);
			read.CreatedByUserId.Should().Be("manager");
			read.CreatedOnUtc.Should().Be(Base);
			ShiftTemplatePayloads.ReadDayRoster(read).Entries.Should().ContainSingle().Which.RoleIds.Should().Equal(1);
			(await Templates().GetByIdForDepartmentAsync(OtherDepartmentId, saved.ShiftTemplateId)).Should().BeNull();

			read.Name = "Weekend crew";
			read.IsDeleted = true;
			read.UpdatedOnUtc = Base.AddHours(1);
			await Templates().SaveOrUpdateAsync(read, CancellationToken.None, true);

			var after = await Templates().GetByIdForDepartmentAsync(DepartmentId, saved.ShiftTemplateId);
			after.Name.Should().Be("Weekend crew");
			after.IsDeleted.Should().BeTrue("the row stays: the caller sees it is deleted");
			(await Templates().GetForDepartmentAsync(DepartmentId, null)).Should().BeEmpty();
		}

		[Test]
		public async Task Rerunning_M0455_over_an_existing_schema_changes_nothing()
		{
			await Templates().SaveOrUpdateAsync(Template("Kept"), CancellationToken.None, true);
			await using (var db = Connect(_connection))
				await db.ExecuteAsync(IsPostgres ? "DELETE FROM public.\"VersionInfo\" WHERE \"Version\" = 455" : "DELETE FROM VersionInfo WHERE Version = 455");

			using (var runner = BuildRunner())
				runner.GetRequiredService<IMigrationRunner>().MigrateUp();

			await using var check = Connect(_connection);
			(await check.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Table("FeatureFlags")} WHERE {Q("FlagKey")} = 'Shifts.Workspace'")).Should().Be(1);
			(await Templates().GetForDepartmentAsync(DepartmentId, null)).Select(t => t.Name).Should().Equal("Kept");
		}
	}
}
