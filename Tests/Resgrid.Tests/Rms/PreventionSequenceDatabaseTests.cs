using System;
using System.Data.Common;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Moq;
using Npgsql;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Rms
{
	/// <summary>
	/// <see cref="RmsPreventionSequencesRepository"/> against a real server: the numbers of occupancies, inspections, permits and
	/// investigations count up per department, kind and year, and a requested minimum is honored. Disposable database, skipped
	/// unless the checklist test connection for the dialect is set (the <c>InventoryDatabaseTests</c> convention).
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class PreventionSequenceDatabaseTests
	{
		private const string DatabasePrefix = "prevention_sequence_verification_";
		private const int Dept = 77;
		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;

		public PreventionSequenceDatabaseTests(DatabaseTypes type) { _type = type; }

		private DbConnection Connect(string connection) => _type == DatabaseTypes.Postgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private SqlConfiguration Configuration() => _type == DatabaseTypes.Postgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();

		private RmsPreventionSequencesRepository Repository()
		{
			var provider = new Mock<IConnectionProvider>();
			provider.Setup(p => p.Create()).Returns(() => Connect(_connection));
			return new RmsPreventionSequencesRepository(provider.Object, Configuration(), new UnitOfWork(provider.Object), Mock.Of<IQueryFactory>());
		}

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(_type == DatabaseTypes.Postgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist test connection for " + _type + " to enable the disposable prevention sequence database tests.");
			if (_type == DatabaseTypes.Postgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("Prevention sequence tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Prevention sequence tests require a SQL Server master connection.");
				builder.InitialCatalog = "master"; _master = builder.ConnectionString;
			}
			_previous = DataConfig.DatabaseType; _configured = true; DataConfig.DatabaseType = _type;
			_database = DatabasePrefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master)) { await master.ExecuteAsync("CREATE DATABASE " + _database); _created = true; }
			_connection = _type == DatabaseTypes.Postgres ? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;

			// The M0186 table, with the unique key the upsert relies on.
			await using var db = Connect(_connection);
			await db.ExecuteAsync(_type == DatabaseTypes.Postgres
				? "CREATE TABLE public.rmspreventionsequences (rmspreventionsequenceid varchar(36) NOT NULL PRIMARY KEY, departmentid integer NOT NULL, kind varchar(32) NOT NULL, year integer NOT NULL, lastvalue integer NOT NULL, modifiedon timestamp NOT NULL, UNIQUE (departmentid, kind, year))"
				: "CREATE TABLE [dbo].[RmsPreventionSequences] ([RmsPreventionSequenceId] nvarchar(36) NOT NULL PRIMARY KEY, [DepartmentId] int NOT NULL, [Kind] nvarchar(32) NOT NULL, [Year] int NOT NULL, [LastValue] int NOT NULL, [ModifiedOn] datetime2 NOT NULL, UNIQUE ([DepartmentId], [Kind], [Year]))");
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected prevention sequence fixture database name.");
			if (_type == DatabaseTypes.Postgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(_type == DatabaseTypes.Postgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		[Test]
		public async Task Numbers_count_up_separately_per_department_kind_and_year()
		{
			var repository = Repository();

			(await repository.NextAsync(Dept, "occupancy", 2026)).Should().Be(1);
			(await repository.NextAsync(Dept, "occupancy", 2026)).Should().Be(2);
			(await repository.NextAsync(Dept, "permit", 2026)).Should().Be(1);
			(await repository.NextAsync(Dept, "occupancy", 2027)).Should().Be(1);
			(await repository.NextAsync(Dept + 1, "occupancy", 2026)).Should().Be(1);
		}

		[Test]
		public async Task A_minimum_raises_the_next_number_and_never_lowers_it()
		{
			var repository = Repository();

			(await repository.TakeNextAtLeastAsync(Dept, "inspection", 2026, 40)).Should().Be(40, "a new sequence starts at the minimum");
			(await repository.TakeNextAtLeastAsync(Dept, "inspection", 2026, 5)).Should().Be(41);
			(await repository.TakeNextAtLeastAsync(Dept, "inspection", 2026, 100)).Should().Be(100);
		}
	}
}
