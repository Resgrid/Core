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
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// PR #602 review fixes (fork D2), on a real database for both engines: M0461's filtered unique index allows one reversal per credit
	/// (whoever writes it, whatever its source reference) while credits that reverse nothing stay unconstrained, and the Workforce store's
	/// ranged read narrows rows to a date range in SQL before the page is taken (oldest created first, half-open range). Set
	/// RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ActivityPointsLedgerPr602D2DatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "ap_ledger_pr602d2_";
		private const int Dept = 93;

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Name(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private SqlConfiguration Configuration() => IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();

		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}

		private WorkforceRowRepository Repository() => new WorkforceRowRepository(Connections(), Configuration(), Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());

		private IMigration[] Migrations() => IsPostgres ? new IMigration[] { new M0461_AddShiftSegmentPacksPg() } : new IMigration[] { new M0461_AddShiftSegmentPacks() };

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

				// Stand-ins for the flag tables M0461 seeds (only the columns it uses).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlags")} ({Name("FeatureFlagId")} {identity}, {Name("FlagKey")} {text} NOT NULL, {Name("Name")} {text} NOT NULL, " +
					$"{Name("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Name("Category")} {text} NULL, {Name("IsEnabledGlobally")} {flag} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Name("FeatureFlagPrerequisites")} ({Name("Id")} {identity}, {Name("FeatureFlagId")} int NOT NULL, {Name("RequiredFeatureFlagId")} int NOT NULL, " +
					$"{Name("RequiredValue")} {text} NULL)");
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

		private static ActivityCreditEntry Entry(string user, DateTime occurred, decimal quantity, string sourceRef = null, string reverses = null, DateTime? created = null) =>
			new ActivityCreditEntry
			{
				Id = Guid.NewGuid().ToString(), DepartmentId = Dept, CreatedOn = created ?? occurred, UserId = user, CategoryKey = "drills", OccurredOn = occurred,
				Quantity = quantity, SourceKind = (int)ActivityCreditSourceKinds.Manual, SourceRef = sourceRef, ReversesEntryId = reverses, Label = "Drill"
			};

		[Test]
		public async Task A_credit_is_reversed_at_most_once_whatever_the_source_reference()
		{
			var repository = Repository();
			var credit = Entry("UserR", new DateTime(2026, 3, 2), 10m);
			await repository.InsertAsync(credit);
			await repository.InsertAsync(Entry("UserR", new DateTime(2026, 3, 2), -10m, "reversal:" + credit.Id, credit.Id));

			Func<Task> second = () => repository.InsertAsync(Entry("UserR", new DateTime(2026, 3, 2), -10m, "correction:c1:r", credit.Id));

			await second.Should().ThrowAsync<DbException>("an approved correction cannot reverse a credit a manager already reversed");
			(await repository.ListAsync<ActivityCreditEntry>(Dept, new { ReversesEntryId = credit.Id })).Should().ContainSingle();

			// Credits that reverse nothing are not constrained by the index, and another department's ids never collide.
			await repository.InsertAsync(Entry("UserR", new DateTime(2026, 3, 3), 1m));
			await repository.InsertAsync(Entry("UserR", new DateTime(2026, 3, 3), 1m));
			var other = Entry("UserR", new DateTime(2026, 3, 2), -10m, "reversal:" + credit.Id, credit.Id);
			other.DepartmentId = Dept + 1;
			await repository.InsertAsync(other);
		}

		[Test]
		public async Task The_ranged_read_filters_by_the_date_in_sql_before_the_page()
		{
			var repository = Repository();
			const string user = "UserRange";
			// Older years written first (oldest created first is the store's order): a plain capped read would fill with them.
			for (var i = 0; i < 6; i++)
				await repository.InsertAsync(Entry(user, new DateTime(2025, 6, 1).AddDays(i), 1m, created: new DateTime(2025, 6, 1).AddDays(i)));
			await repository.InsertAsync(Entry(user, new DateTime(2026, 1, 1), 2m, created: new DateTime(2026, 1, 1, 8, 0, 0)));
			await repository.InsertAsync(Entry(user, new DateTime(2026, 12, 31), 3m, created: new DateTime(2026, 12, 31, 8, 0, 0)));
			await repository.InsertAsync(Entry(user, new DateTime(2027, 1, 1), 4m, created: new DateTime(2027, 1, 1, 8, 0, 0)));

			var year = await repository.ListInRangeAsync<ActivityCreditEntry>(Dept, new { UserId = user }, nameof(ActivityCreditEntry.OccurredOn),
				new DateTime(2026, 1, 1), new DateTime(2027, 1, 1), 0, 5000);
			var firstPage = await repository.ListInRangeAsync<ActivityCreditEntry>(Dept, new { UserId = user }, nameof(ActivityCreditEntry.OccurredOn),
				new DateTime(2026, 1, 1), new DateTime(2027, 1, 1), 0, 1);
			var secondPage = await repository.ListInRangeAsync<ActivityCreditEntry>(Dept, new { UserId = user }, nameof(ActivityCreditEntry.OccurredOn),
				new DateTime(2026, 1, 1), new DateTime(2027, 1, 1), 1, 1);

			year.Select(e => e.Quantity).Should().Equal(2m, 3m);
			firstPage.Single().Quantity.Should().Be(2m, "the range applies before the page");
			secondPage.Single().Quantity.Should().Be(3m);
			Func<Task> unknown = () => repository.ListInRangeAsync<ActivityCreditEntry>(Dept, null, "Label; DROP TABLE x", new DateTime(2026, 1, 1), new DateTime(2027, 1, 1), 0, 10);
			await unknown.Should().ThrowAsync<ArgumentException>("only a mapped date column of the row type is accepted");
		}
	}
}
