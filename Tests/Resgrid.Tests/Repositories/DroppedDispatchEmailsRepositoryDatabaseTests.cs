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

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for M0503 (dispatch emails that did not become a call) on both engines: rows insert with the base
	/// insert, a department reads back only its own newest page, newest first, a capped body round-trips, and the retention purge
	/// removes only older rows. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level
	/// connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class DroppedDispatchEmailsRepositoryDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "dropped_dispatch_emails_";
		private const int Dept = 14910;
		private const int OtherDept = 77;
		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private DroppedDispatchEmailsRepository Repository()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			queries[typeof(SelectByIdQuery)] = new SelectByIdQuery(configuration);
			queries[typeof(SelectByDepartmentIdQuery)] = new SelectByDepartmentIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return new DroppedDispatchEmailsRepository(connections.Object, configuration, Mock.Of<IUnitOfWork>(), new QueryFactory(list.Object));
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

			if (IsPostgres)
			{
				await using var setup = (NpgsqlConnection)Connect(_connection);
				await setup.OpenAsync();
				await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
				await setup.ReloadTypesAsync();
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres ? new IMigration[] { new M0503_AddDroppedDispatchEmailsPg() } : new IMigration[] { new M0503_AddDroppedDispatchEmails() });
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
		public async Task Empty_the_table()
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync("DELETE FROM " + (IsPostgres ? "droppeddispatchemails" : "[DroppedDispatchEmails]"));
		}

		private static DroppedDispatchEmail Row(int departmentId, DateTime receivedOn, string subject = "Dispatch 9-1-1", string body = "CALL: Fire",
			int? groupId = null) => new DroppedDispatchEmail
		{
			DroppedDispatchEmailId = Guid.NewGuid().ToString(),
			DepartmentId = departmentId,
			DepartmentGroupId = groupId,
			Source = groupId.HasValue ? (int)CallEmailUpdateSources.GroupDispatchAddress : (int)CallEmailUpdateSources.DispatchAddress,
			ReceivedOn = receivedOn,
			Sender = "cad@county.example",
			Subject = subject,
			Body = body,
			BodyState = body == null ? (int)DroppedDispatchEmailBodyStates.Withheld : (int)DroppedDispatchEmailBodyStates.Kept,
			FormatType = (int)CallEmailTypes.Active911,
			Reason = (int)DroppedDispatchEmailReasons.FormatFoundNoCall,
			ProviderMessageId = "pm-" + Guid.NewGuid().ToString("N")
		};

		[Test]
		public async Task A_department_reads_its_own_newest_rows_first()
		{
			var repository = Repository();
			var now = new DateTime(2026, 12, 13, 15, 0, 0, DateTimeKind.Utc);
			await repository.InsertAsync(Row(Dept, now.AddMinutes(-30), "oldest"), CancellationToken.None);
			await repository.InsertAsync(Row(Dept, now, "newest", groupId: 5), CancellationToken.None);
			await repository.InsertAsync(Row(Dept, now.AddMinutes(-10), "middle", body: null), CancellationToken.None);
			await repository.InsertAsync(Row(OtherDept, now.AddMinutes(5), "elsewhere"), CancellationToken.None);

			var rows = (await repository.GetRecentForDepartmentAsync(Dept, 2)).ToList();

			rows.Select(r => r.Subject).Should().Equal("newest", "middle");
			rows[0].DepartmentGroupId.Should().Be(5);
			rows[0].Source.Should().Be((int)CallEmailUpdateSources.GroupDispatchAddress);
			rows[0].ReceivedOn.Should().Be(now);
			rows[0].Sender.Should().Be("cad@county.example");
			rows[0].Body.Should().Be("CALL: Fire");
			rows[0].ProviderMessageId.Should().StartWith("pm-");
			rows[1].Body.Should().BeNull();
			rows[1].BodyState.Should().Be((int)DroppedDispatchEmailBodyStates.Withheld);
			rows[1].DepartmentGroupId.Should().BeNull();
		}

		[Test]
		public async Task A_full_length_body_and_subject_round_trip()
		{
			var repository = Repository();
			// Non-Latin text and an emoji: SQL Server must store them as Unicode at the full capped length.
			var body = string.Concat(Enumerable.Repeat("Пожежа 🔥 ", DroppedDispatchEmail.BodyMaxLength)).Substring(0, DroppedDispatchEmail.BodyMaxLength);
			var subject = new string('S', DroppedDispatchEmail.SubjectMaxLength);
			await repository.InsertAsync(Row(Dept, DateTime.UtcNow, subject, body), CancellationToken.None);

			var row = (await repository.GetRecentForDepartmentAsync(Dept, 25)).Single();

			row.Body.Should().Be(body);
			row.Subject.Should().Be(subject);
		}

		[Test]
		public async Task The_purge_removes_only_rows_received_before_the_cutoff()
		{
			var repository = Repository();
			var cutoff = new DateTime(2026, 11, 29, 15, 0, 0, DateTimeKind.Utc);
			await repository.InsertAsync(Row(Dept, cutoff.AddSeconds(-1), "expired"), CancellationToken.None);
			await repository.InsertAsync(Row(OtherDept, cutoff.AddDays(-3), "expired too"), CancellationToken.None);
			await repository.InsertAsync(Row(Dept, cutoff.AddSeconds(1), "kept"), CancellationToken.None);

			(await repository.PurgeReceivedBeforeAsync(cutoff)).Should().Be(2);

			(await repository.GetRecentForDepartmentAsync(Dept, 25)).Select(r => r.Subject).Should().Equal("kept");
			(await repository.GetRecentForDepartmentAsync(OtherDept, 25)).Should().BeEmpty();
		}
	}
}
