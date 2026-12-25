using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Resgrid.Model.Announcements;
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
	/// Real-database proof for the announcements repository (M0511) on both engines: what a member still has to close, one acknowledgement
	/// per member and revision however often it is sent, edits that show again, a push claimed once, and withdrawal. Set
	/// RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class DepartmentAnnouncementsDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "announcements_";
		private const int DepartmentId = 7;
		private static readonly DateTime Now = new DateTime(2026, 7, 4, 14, 0, 0, DateTimeKind.Utc);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		/// <summary>A repository with its own real unit of work, as one request has.</summary>
		private DepartmentAnnouncementsRepository Repository()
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

			return new DepartmentAnnouncementsRepository(connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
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
				await using var setup = Connect(_connection);
				await setup.OpenAsync();
				await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");

				// The data source loaded its types before citext existed; without a reload a citext column cannot be read back.
				await ((NpgsqlConnection)setup).ReloadTypesAsync();
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres
				? new IMigration[] { new M0511_AddDepartmentAnnouncementsPg() }
				: new IMigration[] { new M0511_AddDepartmentAnnouncements() });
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
		public async Task Empty_tables()
		{
			await using var connection = Connect(_connection);
			foreach (var table in new[] { "DepartmentAnnouncementAcks", "DepartmentAnnouncementAudiences", "DepartmentAnnouncements" })
				await connection.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private static DepartmentAnnouncement New(string title, DateTime startsOn, DateTime? endsOn = null, int departmentId = DepartmentId, bool push = false) => new DepartmentAnnouncement
		{
			DepartmentId = departmentId, Title = title, Body = "Line one\nЛінія дві", StartsOn = startsOn, EndsOn = endsOn, Revision = 1, SendPush = push,
			CreatedOn = Now.AddDays(-1), CreatedByUserId = "chief", UpdatedOn = Now.AddDays(-1), UpdatedByUserId = "chief",
			Audience = new List<DepartmentAnnouncementAudience>
			{
				new DepartmentAnnouncementAudience { Kind = (int)ContentAudienceKinds.Group, RefId = "12" },
				new DepartmentAnnouncementAudience { Kind = (int)ContentAudienceKinds.Role, RefId = "3" }
			}
		};

		private static DepartmentAnnouncementAck Ack(DepartmentAnnouncement a, string userId, int revision = 1, DateTime? at = null) => new DepartmentAnnouncementAck
		{
			DepartmentAnnouncementId = a.DepartmentAnnouncementId, DepartmentId = a.DepartmentId, UserId = userId, Revision = revision, AcknowledgedOn = at ?? Now, ReceivedOn = Now
		};

		[Test]
		public async Task An_announcement_comes_back_whole_and_only_to_its_department()
		{
			var saved = await Repository().CreateAsync(New("Radio change", Now.AddHours(-1), Now.AddDays(2), push: true));

			var read = await Repository().GetAsync(DepartmentId, saved.DepartmentAnnouncementId);

			read.Title.Should().Be("Radio change");
			read.Body.Should().Be("Line one\nЛінія дві");
			read.StartsOn.Should().Be(Now.AddHours(-1));
			read.StartsOn.Kind.Should().Be(DateTimeKind.Utc);
			read.EndsOn.Should().Be(Now.AddDays(2));
			read.SendPush.Should().BeTrue();
			read.Audience.Select(r => (r.Kind, r.RefId)).Should().BeEquivalentTo(new[] { (1, "12"), (2, "3") });
			(await Repository().GetAsync(DepartmentId + 1, saved.DepartmentAnnouncementId)).Should().BeNull();
		}

		[Test]
		public async Task A_long_history_is_listed_with_every_audience()
		{
			await Repository().CreateAsync(New("a", Now.AddHours(-1)));
			await using (var connection = Connect(_connection))
			{
				const string columns = "DepartmentId, Title, Body, StartsOn, EndsOn, Revision, SendPush, CreatedOn, CreatedByUserId, UpdatedOn, UpdatedByUserId";
				var (announcements, audiences) = (Table("DepartmentAnnouncements"), Table("DepartmentAnnouncementAudiences"));
				for (var i = 0; i < 12; i++) // doubled to 4,096, over SQL Server's 2,100 parameters
					await connection.ExecuteAsync($"INSERT INTO {announcements} ({columns}) SELECT {columns} FROM {announcements}");
				await connection.ExecuteAsync($"DELETE FROM {audiences}");
				await connection.ExecuteAsync($"INSERT INTO {audiences} (DepartmentAnnouncementId, Kind, RefId, DepartmentId) SELECT DepartmentAnnouncementId, 1, '12', DepartmentId FROM {announcements}");
			}

			var all = await Repository().GetForDepartmentAsync(DepartmentId);

			all.Should().HaveCount(4096).And.OnlyContain(a => a.Audience.Count == 1 && a.Audience[0].DepartmentAnnouncementId == a.DepartmentAnnouncementId);
		}

		[Test]
		public async Task A_member_is_given_what_is_showing_and_not_closed_oldest_first()
		{
			var second = await Repository().CreateAsync(New("second", Now.AddHours(-1)));
			var first = await Repository().CreateAsync(New("first", Now.AddHours(-2), Now.AddHours(1)));
			await Repository().CreateAsync(New("scheduled", Now.AddHours(1)));
			await Repository().CreateAsync(New("ended", Now.AddHours(-3), Now));
			await Repository().CreateAsync(New("other department", Now.AddHours(-3), departmentId: DepartmentId + 1));
			var withdrawn = await Repository().CreateAsync(New("withdrawn", Now.AddHours(-3)));
			(await Repository().WithdrawAsync(DepartmentId, withdrawn.DepartmentAnnouncementId, "chief", Now)).Should().BeTrue();
			(await Repository().WithdrawAsync(DepartmentId, withdrawn.DepartmentAnnouncementId, "chief", Now)).Should().BeFalse("it is already withdrawn");

			(await Repository().GetUnacknowledgedAsync(DepartmentId, "medic", Now)).Select(a => a.Title).Should().Equal("first", "second");
			(await Repository().CountOpenAsync(DepartmentId, Now)).Should().Be(3, "scheduled ones count too");

			await Repository().AcknowledgeAsync(Ack(first, "medic"));

			(await Repository().GetUnacknowledgedAsync(DepartmentId, "medic", Now)).Select(a => a.Title).Should().Equal("second");
			(await Repository().GetUnacknowledgedAsync(DepartmentId, "driver", Now)).Should().HaveCount(2, "another member still has both");
			second.DepartmentAnnouncementId.Should().NotBe(0);
		}

		[Test]
		public async Task Closing_twice_or_from_two_devices_at_once_keeps_one_acknowledgement_with_the_first_time()
		{
			var saved = await Repository().CreateAsync(New("a", Now.AddHours(-1)));
			await Repository().AcknowledgeAsync(Ack(saved, "medic", at: Now.AddMinutes(-30)));

			await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Repository().AcknowledgeAsync(Ack(saved, "medic", at: Now.AddMinutes(i)))));
			await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Repository().AcknowledgeAsync(Ack(saved, "driver"))));

			var acks = await Repository().GetAcksAsync(DepartmentId, saved.DepartmentAnnouncementId, 1);
			acks.Should().HaveCount(2);
			acks.Single(a => a.UserId == "medic").AcknowledgedOn.Should().Be(Now.AddMinutes(-30));
			(await Repository().GetAckCountsAsync(DepartmentId)).Should().Equal(new Dictionary<int, int> { [saved.DepartmentAnnouncementId] = 2 });
		}

		[Test]
		public async Task An_edit_shows_again_only_when_asked_and_replaces_the_audience()
		{
			var saved = await Repository().CreateAsync(New("a", Now.AddHours(-1)));
			await Repository().AcknowledgeAsync(Ack(saved, "medic"));

			saved.Title = "corrected";
			saved.Audience = new List<DepartmentAnnouncementAudience> { new DepartmentAnnouncementAudience { Kind = 0, RefId = string.Empty } };
			(await Repository().UpdateContentAsync(saved, showAgain: false, Now)).Should().BeTrue();
			(await Repository().GetUnacknowledgedAsync(DepartmentId, "medic", Now)).Should().BeEmpty();

			(await Repository().UpdateContentAsync(saved, showAgain: true, Now)).Should().BeTrue();
			var again = (await Repository().GetUnacknowledgedAsync(DepartmentId, "medic", Now)).Should().ContainSingle().Which;
			again.Revision.Should().Be(2);
			again.Title.Should().Be("corrected");
			again.Audience.Should().ContainSingle().Which.Kind.Should().Be(0);
			(await Repository().GetAckCountsAsync(DepartmentId)).Should().BeEmpty("nobody has closed the new revision");
		}

		[Test]
		public async Task An_ended_or_withdrawn_announcement_cannot_be_edited()
		{
			var ended = await Repository().CreateAsync(New("a", Now.AddHours(-2), Now.AddHours(-1)));

			(await Repository().UpdateContentAsync(ended, true, Now)).Should().BeFalse();

			(await Repository().GetAsync(DepartmentId, ended.DepartmentAnnouncementId)).Audience.Should().HaveCount(2, "a refused edit leaves the audience alone");
		}

		[Test]
		public async Task A_push_is_due_from_the_start_and_claimed_once()
		{
			var due = await Repository().CreateAsync(New("due", Now, push: true));
			var later = await Repository().CreateAsync(New("later", Now.AddMinutes(1), push: true));
			await Repository().CreateAsync(New("no push", Now));

			(await Repository().GetPushDueAsync(Now, 10)).Select(a => a.Title).Should().Equal("due");
			(await Repository().TryClaimPushAsync(later.DepartmentAnnouncementId, Now)).Should().BeFalse("it has not started");
			var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Repository().TryClaimPushAsync(due.DepartmentAnnouncementId, Now)));
			claims.Count(c => c).Should().Be(1);
			(await Repository().GetPushDueAsync(Now, 10)).Should().BeEmpty();

			// An edit without the box keeps the record of the push that went out; with it, another is due.
			due.SendPush = false;
			await Repository().UpdateContentAsync(due, false, Now);
			(await Repository().GetAsync(DepartmentId, due.DepartmentAnnouncementId)).PushedOn.Should().Be(Now);
			due.SendPush = true;
			await Repository().UpdateContentAsync(due, false, Now);
			(await Repository().GetPushDueAsync(Now, 10)).Should().ContainSingle();

			// And one not sent yet is called off.
			due.SendPush = false;
			await Repository().UpdateContentAsync(due, false, Now);
			(await Repository().GetPushDueAsync(Now, 10)).Should().BeEmpty();
		}
	}
}
