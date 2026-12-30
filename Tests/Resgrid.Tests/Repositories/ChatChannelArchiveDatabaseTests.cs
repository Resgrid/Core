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
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof (PR #598 round 3) that the chat archive writes check the call or command in the same statement, on both
	/// engines: a call's channels are archived only while the call is closed, deleted or gone, and a thaw restores only its call-wide
	/// Incident channel and only while the call is live; a command's channels are archived only while the command is not active and
	/// thawed only while it is; a command-scoped channel is rebound only onto an active command. So a close or reopen handled late
	/// (on another host) cannot undo a later one. ChatChannels comes from M0104; Calls and IncidentCommands are minimal stand-ins.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ChatChannelArchiveDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "chat_channel_archive_";
		private const int Dept = 7;
		private static readonly DateTime EarlierArchive = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private ChatChannelRepository Repository()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(new ConcurrentDictionary<Type, IQuery>());
			return new ChatChannelRepository(connections.Object, configuration, Mock.Of<IUnitOfWork>(), new QueryFactory(list.Object));
		}

		[OneTimeSetUp]
		public async Task Create_isolated_database()
		{
			_master = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(_master)) Assert.Ignore("Set a test connection to run real database checks.");

			// As the API host runs (Startup): UTC DateTimes go into timestamp columns as written.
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
				// The Calls and IncidentCommands columns the writes check (types as M0001 / M0077 create them).
				if (IsPostgres)
				{
					await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)setup).ReloadTypesAsync();
					await setup.ExecuteAsync("CREATE TABLE calls (callid int PRIMARY KEY, departmentid int NOT NULL, state int NOT NULL, isdeleted boolean NOT NULL);" +
						"CREATE TABLE incidentcommands (incidentcommandid citext PRIMARY KEY, departmentid int NOT NULL, callid int NOT NULL, status int NOT NULL DEFAULT 0);");
				}
				else
				{
					await setup.ExecuteAsync("CREATE TABLE [Calls] ([CallId] int PRIMARY KEY, [DepartmentId] int NOT NULL, [State] int NOT NULL, [IsDeleted] bit NOT NULL);" +
						"CREATE TABLE [IncidentCommands] ([IncidentCommandId] nvarchar(128) PRIMARY KEY, [DepartmentId] int NOT NULL, [CallId] int NOT NULL, [Status] int NOT NULL DEFAULT 0);");
				}
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres ? new IMigration[] { new M0104_AddChatChannelsPg() } : new IMigration[] { new M0104_AddChatChannels() });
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
			foreach (var table in new[] { "ChatChannels", "Calls", "IncidentCommands" })
				await database.ExecuteAsync("DELETE FROM " + (IsPostgres ? table.ToLowerInvariant() : "[" + table + "]"));
		}

		private async Task AddCallAsync(int callId, CallStates state, bool deleted = false)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(IsPostgres
				? "INSERT INTO calls (callid, departmentid, state, isdeleted) VALUES (@CallId, @Dept, @State, @Deleted)"
				: "INSERT INTO [Calls] ([CallId], [DepartmentId], [State], [IsDeleted]) VALUES (@CallId, @Dept, @State, @Deleted)",
				new { CallId = callId, Dept, State = (int)state, Deleted = deleted });
		}

		private async Task SetCallStateAsync(int callId, CallStates state)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(IsPostgres ? "UPDATE calls SET state = @State WHERE callid = @CallId" : "UPDATE [Calls] SET [State] = @State WHERE [CallId] = @CallId",
				new { CallId = callId, State = (int)state });
		}

		private async Task AddCommandAsync(string incidentCommandId, int callId, IncidentCommandStatus status)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(IsPostgres
				? "INSERT INTO incidentcommands (incidentcommandid, departmentid, callid, status) VALUES (@Id, @Dept, @CallId, @Status)"
				: "INSERT INTO [IncidentCommands] ([IncidentCommandId], [DepartmentId], [CallId], [Status]) VALUES (@Id, @Dept, @CallId, @Status)",
				new { Id = incidentCommandId, Dept, CallId = callId, Status = (int)status });
		}

		private async Task SetCommandStatusAsync(string incidentCommandId, IncidentCommandStatus status)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(IsPostgres
				? "UPDATE incidentcommands SET status = @Status WHERE incidentcommandid = @Id::citext"
				: "UPDATE [IncidentCommands] SET [Status] = @Status WHERE [IncidentCommandId] = @Id",
				new { Id = incidentCommandId, Status = (int)status });
		}

		private async Task AddChannelAsync(string chatChannelId, ChatChannelType channelType, int callId, string incidentCommandId = null, bool archived = false)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(IsPostgres
				? "INSERT INTO chatchannels (chatchannelid, departmentid, channeltype, name, callid, incidentcommandid, isarchived, archivedon, createdon) " +
				  "VALUES (@Id, @Dept, @Type, @Id, @CallId, @CommandId, @Archived, @ArchivedOn, @CreatedOn)"
				: "INSERT INTO [ChatChannels] ([ChatChannelId], [DepartmentId], [ChannelType], [Name], [CallId], [IncidentCommandId], [IsArchived], [ArchivedOn], [CreatedOn]) " +
				  "VALUES (@Id, @Dept, @Type, @Id, @CallId, @CommandId, @Archived, @ArchivedOn, @CreatedOn)",
				new { Id = chatChannelId, Dept, Type = (int)channelType, CallId = callId, CommandId = incidentCommandId, Archived = archived,
					ArchivedOn = archived ? EarlierArchive : (DateTime?)null, CreatedOn = EarlierArchive.AddHours(-1) });
		}

		private async Task<(bool IsArchived, DateTime? ArchivedOn, string IncidentCommandId)> ReadAsync(string chatChannelId)
		{
			await using var database = Connect(_connection);
			var row = await database.QuerySingleAsync(IsPostgres
				? "SELECT isarchived, archivedon, incidentcommandid::text AS incidentcommandid FROM chatchannels WHERE chatchannelid = @Id::citext"
				: "SELECT [IsArchived] AS isarchived, [ArchivedOn] AS archivedon, [IncidentCommandId] AS incidentcommandid FROM [ChatChannels] WHERE [ChatChannelId] = @Id",
				new { Id = chatChannelId });
			return ((bool)row.isarchived, (DateTime?)row.archivedon, (string)row.incidentcommandid);
		}

		private static DateTime Now => new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

		[Test]
		public async Task Creators_racing_on_one_dm_key_all_get_the_same_channel_without_a_duplicate_key_error()
		{
			// The Unit app's opening requests each provision the unit's dispatch line; the losers used to hit the unique
			// (DepartmentId, DmKey) index, which the repository logged as a fatal error before the service adopted the winner.
			const int creators = 12;
			for (var round = 0; round < 25; round++)
			{
				var dmKey = $"unitdispatch:{round}";
				using var gate = new ManualResetEventSlim();
				var tasks = Enumerable.Range(0, creators).Select(_ => Task.Run(async () =>
				{
					var channel = new ChatChannel
					{
						ChatChannelId = Guid.NewGuid().ToString(), DepartmentId = Dept, ChannelType = (int)ChatChannelType.UnitDispatch,
						Name = "Engine 6 Dispatch", CreatedOn = Now, DmKey = dmKey
					};
					var member = new ChatChannelMember
					{
						ChatChannelMemberId = Guid.NewGuid().ToString(), ChatChannelId = channel.ChatChannelId, DepartmentId = Dept,
						ParticipantType = (int)ChatParticipantType.Unit, UnitId = 7, JoinedOn = Now
					};
					var repository = Repository();
					gate.Wait();
					return await repository.CreateDirectMessageChannelAsync(channel, new[] { member }, CancellationToken.None);
				})).ToArray();
				gate.Set();

				var results = await Task.WhenAll(tasks);
				results.Select(c => c?.ChatChannelId).Distinct().Should().ContainSingle().Which.Should().NotBeNull();

				await using var database = Connect(_connection);
				(await database.ExecuteScalarAsync<int>(IsPostgres
					? "SELECT COUNT(*) FROM chatchannelmembers m JOIN chatchannels c ON c.chatchannelid = m.chatchannelid WHERE c.dmkey = @DmKey::citext"
					: "SELECT COUNT(*) FROM [ChatChannelMembers] m JOIN [ChatChannels] c ON c.[ChatChannelId] = m.[ChatChannelId] WHERE c.[DmKey] = @DmKey",
					new { DmKey = dmKey })).Should().Be(1, "only the winner writes its member row");
			}
		}

		[Test]
		public async Task A_call_archive_applies_only_while_the_call_is_over_and_writes_only_live_rows()
		{
			var repository = Repository();
			await AddCallAsync(101, CallStates.Active);
			await AddChannelAsync("inc-101", ChatChannelType.Incident, 101);
			await AddChannelAsync("lane-101", ChatChannelType.IncidentLane, 101, "cmd-a", archived: true);
			await AddChannelAsync("cmd-101", ChatChannelType.IncidentCommand, 101, "cmd-b");

			(await repository.SetArchivedByCallIdAsync(101, true, Now)).Should().BeEmpty("a close handled after the call was reopened archives nothing");
			(await ReadAsync("inc-101")).IsArchived.Should().BeFalse();

			await SetCallStateAsync(101, CallStates.Closed);
			(await repository.SetArchivedByCallIdAsync(101, true, Now)).Should().BeEquivalentTo(new[] { "inc-101", "cmd-101" });
			(await ReadAsync("inc-101")).Should().Be((true, (DateTime?)Now, (string)null));
			(await ReadAsync("lane-101")).ArchivedOn.Should().Be(EarlierArchive, "a channel already archived keeps the time it was frozen");

			(await repository.SetArchivedByCallIdAsync(101, true, Now.AddMinutes(1))).Should().BeEmpty("nothing moves the second time");
			(await repository.SetArchivedByCallIdAsync(101, false, null)).Should().BeEmpty("a thaw handled after the call closed again restores nothing");
		}

		[Test]
		public async Task A_call_thaw_restores_only_the_call_wide_channel_and_only_while_the_call_is_live()
		{
			var repository = Repository();
			await AddCallAsync(102, CallStates.Closed);
			await AddChannelAsync("inc-102", ChatChannelType.Incident, 102, archived: true);
			await AddChannelAsync("lane-102", ChatChannelType.IncidentLane, 102, "cmd-a", archived: true);
			await AddChannelAsync("leads-102", ChatChannelType.IncidentLeads, 102, "cmd-a", archived: true);

			(await repository.SetArchivedByCallIdAsync(102, false, null)).Should().BeEmpty();

			await SetCallStateAsync(102, CallStates.Active);
			(await repository.SetArchivedByCallIdAsync(102, false, null)).Should().BeEquivalentTo(new[] { "inc-102" });
			(await ReadAsync("inc-102")).Should().Be((false, (DateTime?)null, (string)null));
			(await ReadAsync("lane-102")).IsArchived.Should().BeTrue("a closed command's lanes stay frozen when the call reopens");
			(await ReadAsync("leads-102")).IsArchived.Should().BeTrue();

			(await repository.SetArchivedByCallIdAsync(102, false, null)).Should().BeEmpty("a live channel is not written again on every call update");
		}

		[TestCase(CallStates.Closed, false, true)]
		[TestCase(CallStates.FalseAlarm, false, true)]
		[TestCase(CallStates.Active, true, true)]
		[TestCase(CallStates.Pending, false, false)]
		public async Task Deleted_and_closing_calls_count_as_over_and_a_pending_call_as_live(CallStates state, bool deleted, bool archives)
		{
			var repository = Repository();
			await AddCallAsync(103, state, deleted);
			await AddChannelAsync("inc-103", ChatChannelType.Incident, 103);

			(await repository.SetArchivedByCallIdAsync(103, true, Now)).Any().Should().Be(archives);
		}

		[Test]
		public async Task A_call_wide_only_archive_leaves_every_commands_channels_live()
		{
			// PR #598 round 4 (N1): a command's late close archives the call's own channel only; a later command on the same closed
			// call keeps its channels.
			var repository = Repository();
			await AddCallAsync(106, CallStates.Closed);
			await AddChannelAsync("inc-106", ChatChannelType.Incident, 106);
			await AddChannelAsync("lane-106", ChatChannelType.IncidentLane, 106, "cmd-b");
			await AddChannelAsync("cmd-106", ChatChannelType.IncidentCommand, 106, "cmd-b");

			(await repository.SetArchivedByCallIdAsync(106, true, Now, callWideOnly: true)).Should().BeEquivalentTo(new[] { "inc-106" });
			(await ReadAsync("lane-106")).IsArchived.Should().BeFalse();
			(await ReadAsync("cmd-106")).IsArchived.Should().BeFalse();
		}

		[Test]
		public async Task A_call_wide_only_archive_still_checks_the_call()
		{
			var repository = Repository();
			await AddCallAsync(108, CallStates.Active);
			await AddChannelAsync("inc-108", ChatChannelType.Incident, 108);

			(await repository.SetArchivedByCallIdAsync(108, true, Now, callWideOnly: true)).Should().BeEmpty("a call reopened since keeps its channel");
		}

		[Test]
		public async Task A_call_that_is_gone_counts_as_over()
		{
			var repository = Repository();
			await AddChannelAsync("inc-199", ChatChannelType.Incident, 199);

			(await repository.SetArchivedByCallIdAsync(199, true, Now)).Should().BeEquivalentTo(new[] { "inc-199" });
			(await repository.SetArchivedByCallIdAsync(199, false, null)).Should().BeEmpty();
		}

		[Test]
		public async Task A_command_archive_and_thaw_follow_the_command_as_it_is_when_written()
		{
			var repository = Repository();
			await AddCallAsync(105, CallStates.Active);
			await AddCommandAsync("cmd-c", 105, IncidentCommandStatus.Active);
			await AddChannelAsync("lane-105", ChatChannelType.IncidentLane, 105, "cmd-c");
			await AddChannelAsync("cmd-105", ChatChannelType.IncidentCommand, 105, "cmd-c");
			await AddChannelAsync("inc-105", ChatChannelType.Incident, 105);

			(await repository.SetArchivedByIncidentCommandIdAsync("cmd-c", true, Now)).Should().BeEmpty("a close handled after the reopen archives nothing");

			await SetCommandStatusAsync("cmd-c", IncidentCommandStatus.Closed);
			(await repository.SetArchivedByIncidentCommandIdAsync("cmd-c", true, Now)).Should().BeEquivalentTo(new[] { "lane-105", "cmd-105" });
			(await ReadAsync("inc-105")).IsArchived.Should().BeFalse("the call-wide channel is not the command's");
			(await repository.SetArchivedByIncidentCommandIdAsync("cmd-c", true, Now)).Should().BeEmpty();
			(await repository.SetArchivedByIncidentCommandIdAsync("cmd-c", false, null)).Should().BeEmpty("a thaw handled after the command closed again restores nothing");

			await SetCommandStatusAsync("cmd-c", IncidentCommandStatus.Active);
			(await repository.SetArchivedByIncidentCommandIdAsync("cmd-c", false, null)).Should().BeEquivalentTo(new[] { "lane-105", "cmd-105" });
			(await ReadAsync("lane-105")).Should().Be((false, (DateTime?)null, "cmd-c"));
		}

		[Test]
		public async Task A_command_that_is_gone_has_its_channels_archived()
		{
			var repository = Repository();
			await AddChannelAsync("lane-106", ChatChannelType.IncidentLane, 106, "cmd-gone");

			(await repository.SetArchivedByIncidentCommandIdAsync("cmd-gone", true, Now)).Should().BeEquivalentTo(new[] { "lane-106" });
			(await repository.SetArchivedByIncidentCommandIdAsync("cmd-gone", false, null)).Should().BeEmpty();
		}

		[Test]
		public async Task A_shared_channel_is_rebound_only_onto_an_active_command()
		{
			// A superseded command's late provisioning must not take the shared channels back from the command that followed it.
			var repository = Repository();
			await AddCallAsync(107, CallStates.Active);
			await AddCommandAsync("cmd-old", 107, IncidentCommandStatus.Closed);
			await AddCommandAsync("cmd-new", 107, IncidentCommandStatus.Active);
			await AddChannelAsync("leads-107", ChatChannelType.IncidentLeads, 107, "cmd-new");

			(await repository.RebindToIncidentCommandAsync("leads-107", "cmd-old", Now, CancellationToken.None)).Should().BeFalse();
			(await ReadAsync("leads-107")).Should().Be((false, (DateTime?)null, "cmd-new"));

			await SetCommandStatusAsync("cmd-new", IncidentCommandStatus.Closed);
			await AddCommandAsync("cmd-next", 107, IncidentCommandStatus.Active);
			(await repository.SetArchivedByIncidentCommandIdAsync("cmd-new", true, Now)).Should().BeEquivalentTo(new[] { "leads-107" });

			(await repository.RebindToIncidentCommandAsync("leads-107", "cmd-next", Now, CancellationToken.None)).Should().BeTrue();
			(await ReadAsync("leads-107")).Should().Be((false, (DateTime?)null, "cmd-next"));
		}
	}
}
