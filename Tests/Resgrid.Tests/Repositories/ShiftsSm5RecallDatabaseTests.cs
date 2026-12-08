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
using Resgrid.Model.Invoicing;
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
	/// Real-database proof for the Shifts SM5 recall repositories (M0453) on both engines: one response per recall and member and one per
	/// token (the unique indexes the start's retry relies on); answers written at once by many members count exactly; the close is a single
	/// conditional update only one closer wins; a response is claimed for sending once; nothing delivered reads not reached without
	/// overwriting a fast answer; pending answers turn to no answer at the close; one hold per department and deployment roster row; and the
	/// worker's hold-sync set is every department with an active or demobilizing deployment or an unreleased hold.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftsSm5RecallDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "sm5_recall_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);
		private static readonly string[] OwnTables = { "RecallResponses", "Recalls", "ShiftDeploymentHolds" };
		private static readonly string[] StandInTables = { "Deployments", "StaffingVacancies" };

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private T Repository<T>(Func<IConnectionProvider, SqlConfiguration, IUnitOfWork, IQueryFactory, T> create)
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
			return create(connections.Object, configuration, new UnitOfWork(connections.Object), new QueryFactory(list.Object));
		}

		private RecallsRepository Recalls() => Repository((c, s, u, q) => new RecallsRepository(c, s, u, q));

		private RecallResponsesRepository Responses() => Repository((c, s, u, q) => new RecallResponsesRepository(c, s, u, q));

		private ShiftDeploymentHoldsRepository Holds() => Repository((c, s, u, q) => new ShiftDeploymentHoldsRepository(c, s, u, q));

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0453_AddRecallsPg() }
			: new IMigration[] { new M0453_AddRecalls() };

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

				// Stand-ins for the feature flag tables the migration seeds and cleans, and for the deployments the hold sync's starting set reads
				// (only the columns it uses).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Table("FeatureFlagId")} {identity}, {Table("FlagKey")} {text} NOT NULL, {Table("Name")} {text} NOT NULL, " +
					$"{Table("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Table("Category")} {text} NULL, {Table("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Table(dependent)} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlagPrerequisites")} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL, {Table("RequiredFeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("Deployments")} ({Table("DeploymentId")} {text} PRIMARY KEY, {Table("DepartmentId")} int NOT NULL, " +
					$"{Table("Status")} int NOT NULL, {Table("IsDeleted")} {flag} NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("StaffingVacancies")} ({Table("StaffingVacancyId")} {identity}, {Table("DepartmentId")} int NOT NULL, " +
					$"{Table("Source")} int NOT NULL, {Table("Status")} int NOT NULL)");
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
			foreach (var table in OwnTables.Concat(StandInTables))
				await database.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private async Task<Recall> NewRecallAsync(int departmentId = DepartmentId, DateTime? closesOn = null, int kind = (int)RecallKinds.Emergency) =>
			await Recalls().InsertAsync(new Recall
			{
				DepartmentId = departmentId, Kind = kind, Status = (int)RecallStatuses.Open, Message = "Structure fire", ReportTo = "Station 1",
				DepartmentGroupId = 100, RoleIds = "5,6", NeededCount = 4, Channels = 7, Recipients = 0, StartedOn = Now, StartedByUserId = "admin",
				ClosesOn = closesOn
			}, CancellationToken.None);

		// Many writers at once, but at most 16 connections in flight so a shared server's connection limit (Postgres 100) is never the failure.
		private static async Task<T[]> AtOnceAsync<T>(System.Collections.Generic.IEnumerable<Func<Task<T>>> writes)
		{
			using var gate = new SemaphoreSlim(16);
			return await Task.WhenAll(writes.Select(write => Task.Run(async () =>
			{
				await gate.WaitAsync();
				try { return await write(); }
				finally { gate.Release(); }
			})));
		}

		private async Task<RecallResponse> NewResponseAsync(Recall recall, string userId, string token = null) =>
			await Responses().InsertAsync(new RecallResponse
			{
				RecallId = recall.RecallId, DepartmentId = recall.DepartmentId, UserId = userId, Answer = (int)RecallAnswers.Pending,
				Token = token ?? RecallRules.NewToken()
			}, CancellationToken.None);

		[Test]
		public async Task Responses_are_unique_per_recall_and_member_and_per_token()
		{
			var recall = await NewRecallAsync();
			var token = RecallRules.NewToken();
			var stored = await NewResponseAsync(recall, "member-a", token);
			stored.RecallResponseId.Should().BePositive();

			await FluentActions.Awaiting(() => NewResponseAsync(recall, "member-b", token)).Should().ThrowAsync<Exception>("a token is unique");
			await FluentActions.Awaiting(() => NewResponseAsync(recall, "member-a")).Should().ThrowAsync<Exception>("one response per recall and member");
			var other = await NewRecallAsync();
			(await NewResponseAsync(other, "member-a")).RecallResponseId.Should().BePositive("the same member answers another recall");

			var byToken = await Responses().GetByTokenAsync(token);
			byToken.RecallResponseId.Should().Be(stored.RecallResponseId);
			byToken.Answer.Should().Be((int)RecallAnswers.Pending);
			(await Responses().GetForRecallAndUserAsync(DepartmentId, recall.RecallId, "MEMBER-A")).RecallResponseId.Should().Be(stored.RecallResponseId,
				"user ids compare case-insensitively");
			(await Responses().GetForRecallAndUserAsync(OtherDepartmentId, recall.RecallId, "member-a")).Should().BeNull("never across departments");

			var read = await Recalls().GetByIdForDepartmentAsync(DepartmentId, recall.RecallId);
			read.Message.Should().Be("Structure fire");
			read.RoleIds.Should().Be("5,6");
			read.NeededCount.Should().Be(4);
			read.StartedOn.Should().Be(Now);
			read.IsOpen.Should().BeTrue();
			(await Recalls().GetByIdForDepartmentAsync(OtherDepartmentId, recall.RecallId)).Should().BeNull();
		}

		[Test]
		public async Task Answers_written_at_once_count_exactly()
		{
			var recall = await NewRecallAsync();
			var rows = await AtOnceAsync(Enumerable.Range(0, 200).Select(i => (Func<Task<RecallResponse>>)(() => NewResponseAsync(recall, "m" + i.ToString("D3")))));

			var written = await AtOnceAsync(rows.Select((row, i) => (Func<Task<bool>>)(() => Responses().SetAnswerAsync(DepartmentId, row.RecallResponseId,
				i % 4 == 0 ? (int)RecallAnswers.Cant : (int)RecallAnswers.Coming, i % 4 == 0 ? (int?)null : i % 60, (int)OutreachResponseChannels.Push, Now.AddMinutes(1)))));
			written.Should().OnlyContain(w => w);

			var counts = await Responses().CountByAnswerAsync(DepartmentId, recall.RecallId);
			counts[(int)RecallAnswers.Coming].Should().Be(150);
			counts[(int)RecallAnswers.Cant].Should().Be(50);
			counts.ContainsKey((int)RecallAnswers.Pending).Should().BeFalse();

			// Changing answers at once: 25 who could not now come.
			await AtOnceAsync(rows.Where((row, i) => i % 4 == 0).Take(25).Select(row => (Func<Task<bool>>)(() => Responses().SetAnswerAsync(DepartmentId,
				row.RecallResponseId, (int)RecallAnswers.Coming, 30, (int)OutreachResponseChannels.Sms, Now.AddMinutes(2)))));
			counts = await Responses().CountByAnswerAsync(DepartmentId, recall.RecallId);
			counts[(int)RecallAnswers.Coming].Should().Be(175);
			counts[(int)RecallAnswers.Cant].Should().Be(25);

			var one = await Responses().GetForRecallAndUserAsync(DepartmentId, recall.RecallId, "m004");
			one.EtaMinutes.Should().Be(30);
			one.ResponseChannel.Should().Be((int)OutreachResponseChannels.Sms);
			one.RespondedOn.Should().Be(Now.AddMinutes(2));
			(await Responses().SetAnswerAsync(OtherDepartmentId, one.RecallResponseId, (int)RecallAnswers.Cant, null, 0, Now)).Should().BeFalse();
		}

		[Test]
		public async Task Only_one_closer_wins_and_pending_answers_read_no_answer()
		{
			var recall = await NewRecallAsync(closesOn: Now.AddMinutes(30));
			var later = await NewRecallAsync(closesOn: Now.AddHours(5));
			await NewRecallAsync(OtherDepartmentId, Now.AddMinutes(10));
			var answered = await NewResponseAsync(recall, "a");
			await NewResponseAsync(recall, "b");
			await NewResponseAsync(recall, "c");
			await Responses().SetAnswerAsync(DepartmentId, answered.RecallResponseId, (int)RecallAnswers.Coming, 5, 0, Now);

			(await Recalls().GetOpenClosingBeforeAsync(Now.AddHours(1))).Select(r => r.RecallId).Should().HaveCount(2).And.Contain(recall.RecallId)
				.And.NotContain(later.RecallId);

			var closes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
				Recalls().TryCloseAsync(DepartmentId, recall.RecallId, "closer" + i, Now.AddMinutes(31)))));
			closes.Count(c => c).Should().Be(1, "the close is one conditional update");
			(await Recalls().TryCloseAsync(OtherDepartmentId, later.RecallId, "x", Now)).Should().BeFalse("never across departments");

			var closed = await Recalls().GetByIdForDepartmentAsync(DepartmentId, recall.RecallId);
			closed.Status.Should().Be((int)RecallStatuses.Closed);
			closed.ClosedOn.Should().Be(Now.AddMinutes(31));
			closed.ClosedByUserId.Should().StartWith("closer");
			(await Recalls().GetOpenAsync(DepartmentId)).Select(r => r.RecallId).Should().Equal(later.RecallId);

			(await Responses().MarkNoAnswerAsync(DepartmentId, recall.RecallId)).Should().Be(2);
			var counts = await Responses().CountByAnswerAsync(DepartmentId, recall.RecallId);
			counts[(int)RecallAnswers.NoAnswer].Should().Be(2);
			counts[(int)RecallAnswers.Coming].Should().Be(1);
			(await Responses().GetOpenForUserAsync(DepartmentId, "a")).Should().BeEmpty("the recall is closed");
		}

		[Test]
		public async Task A_response_is_claimed_for_sending_once_and_nothing_delivered_reads_not_reached()
		{
			var recall = await NewRecallAsync();
			var closedRecall = await NewRecallAsync();
			var first = await NewResponseAsync(recall, "a");
			var second = await NewResponseAsync(recall, "b");
			var fast = await NewResponseAsync(recall, "c");
			await NewResponseAsync(closedRecall, "a");
			await Recalls().TryCloseAsync(DepartmentId, closedRecall.RecallId, null, Now);

			(await Responses().GetUnsentAsync(0, 10, Now)).Select(r => r.RecallResponseId).Should().Equal(first.RecallResponseId, second.RecallResponseId, fast.RecallResponseId);

			var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Responses().TryClaimSendAsync(DepartmentId, first.RecallResponseId, Now))));
			claims.Count(c => c).Should().Be(1, "the request and the worker never send one response twice");
			(await Responses().GetUnsentAsync(0, 10, Now)).Select(r => r.RecallResponseId).Should().Equal(second.RecallResponseId, fast.RecallResponseId);
			(await Responses().GetUnsentAsync(0, 1, Now)).Should().HaveCount(1);

			(await Responses().MarkSentAsync(DepartmentId, first.RecallResponseId, (int)OutreachChannels.Push, Now.AddSeconds(2))).Should().BeTrue();
			(await Responses().MarkSentAsync(DepartmentId, second.RecallResponseId, 0, Now.AddSeconds(2))).Should().BeTrue();
			await Responses().SetAnswerAsync(DepartmentId, fast.RecallResponseId, (int)RecallAnswers.Cant, null, (int)OutreachResponseChannels.Sms, Now);
			(await Responses().MarkSentAsync(DepartmentId, fast.RecallResponseId, 0, Now.AddSeconds(3))).Should().BeTrue();

			var rows = (await Responses().GetForRecallAsync(DepartmentId, recall.RecallId)).ToDictionary(r => r.UserId);
			rows["a"].ChannelsSent.Should().Be((int)OutreachChannels.Push);
			rows["a"].Answer.Should().Be((int)RecallAnswers.Pending);
			rows["b"].Answer.Should().Be((int)RecallAnswers.Bounced, "nothing delivered reads not reached");
			rows["c"].Answer.Should().Be((int)RecallAnswers.Cant, "an answer already in is never overwritten");
			rows["b"].SentOn.Should().Be(Now.AddSeconds(2));
			(await Responses().GetUnsentAsync(0, 10, Now.AddHours(1))).Should().BeEmpty("finished sends are never claimed again, however old");

			await Recalls().AddCountsAsync(DepartmentId, recall.RecallId, 3, 2, 1);
			await Recalls().AddCountsAsync(DepartmentId, recall.RecallId, 0, 1, 0);
			var usage = await Recalls().GetUsageSinceAsync(DepartmentId, Now.AddDays(-1));
			usage.Sms.Should().Be(3);
			usage.Voice.Should().Be(1);
			(await Recalls().GetByIdForDepartmentAsync(DepartmentId, recall.RecallId)).Recipients.Should().Be(3);
		}

		[Test]
		public async Task Claims_and_answers_need_an_open_recall_and_a_stale_claim_is_claimed_again()
		{
			var recall = await NewRecallAsync();
			var due = await NewRecallAsync(closesOn: Now.AddMinutes(-1));
			var stale = await NewResponseAsync(recall, "a");
			var fresh = await NewResponseAsync(recall, "b");
			var delivered = await NewResponseAsync(recall, "c");
			var late = await NewResponseAsync(due, "a");

			// a: claimed 15 minutes ago with nothing recorded since (the sender stopped); b: claimed a minute ago (still sending); c: delivered.
			(await Responses().TryClaimSendAsync(DepartmentId, stale.RecallResponseId, Now.AddMinutes(-15))).Should().BeTrue();
			(await Responses().TryClaimSendAsync(DepartmentId, fresh.RecallResponseId, Now.AddMinutes(-1))).Should().BeTrue();
			(await Responses().TryClaimSendAsync(DepartmentId, delivered.RecallResponseId, Now.AddMinutes(-20))).Should().BeTrue();
			await Responses().MarkSentAsync(DepartmentId, delivered.RecallResponseId, (int)OutreachChannels.Push, Now.AddMinutes(-20));

			(await Responses().GetUnsentAsync(0, 10, Now)).Select(r => r.RecallResponseId).Should().Equal(stale.RecallResponseId);
			(await Responses().GetUnsentAsync(stale.RecallResponseId, 10, Now)).Should().BeEmpty("the cursor moves past it");
			(await Responses().TryClaimSendAsync(DepartmentId, fresh.RecallResponseId, Now)).Should().BeFalse("a claim still inside its lease");
			(await Responses().TryClaimSendAsync(DepartmentId, delivered.RecallResponseId, Now)).Should().BeFalse("a finished send");
			var reclaims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Responses().TryClaimSendAsync(DepartmentId, stale.RecallResponseId, Now))));
			reclaims.Count(c => c).Should().Be(1, "a stale claim is claimed again once");

			(await Responses().TryClaimSendAsync(DepartmentId, late.RecallResponseId, Now)).Should().BeFalse("its close time passed");
			(await Responses().SetAnswerAsync(DepartmentId, late.RecallResponseId, (int)RecallAnswers.Coming, 5, 0, Now)).Should().BeFalse("its close time passed");
			(await Responses().GetUnsentAsync(0, 10, Now)).Should().BeEmpty();

			// Closed: no claim, no answer, and No answer stands.
			var other = await NewResponseAsync(recall, "d");
			await Recalls().TryCloseAsync(DepartmentId, recall.RecallId, null, Now);
			await Responses().MarkNoAnswerAsync(DepartmentId, recall.RecallId);
			(await Responses().TryClaimSendAsync(DepartmentId, other.RecallResponseId, Now)).Should().BeFalse();
			(await Responses().SetAnswerAsync(DepartmentId, other.RecallResponseId, (int)RecallAnswers.Coming, 5, 0, Now)).Should().BeFalse();
			(await Responses().GetForRecallAndUserAsync(DepartmentId, recall.RecallId, "d")).Answer.Should().Be((int)RecallAnswers.NoAnswer);
		}

		[Test]
		public async Task Holds_are_unique_per_roster_row_and_the_sync_set_reads_deployments_and_open_holds()
		{
			ShiftDeploymentHold Hold(int departmentId, string personnelId, DateTime? releasedOn = null) => new ShiftDeploymentHold
			{
				DepartmentId = departmentId, DeploymentId = "dep-1", DeploymentPersonnelId = personnelId, UserId = "member-" + personnelId,
				StartsOnUtc = Now.AddDays(-1), EndsOnUtc = releasedOn, MemberLeavePeriodId = 12, CreatedOn = Now, ReleasedOn = releasedOn
			};

			var stored = await Holds().InsertAsync(Hold(DepartmentId, "p1"), CancellationToken.None);
			stored.ShiftDeploymentHoldId.Should().BePositive();
			await FluentActions.Awaiting(() => Holds().InsertAsync(Hold(DepartmentId, "p1"), CancellationToken.None)).Should().ThrowAsync<Exception>(
				"one hold per department and deployment roster row");
			await Holds().InsertAsync(Hold(OtherDepartmentId, "p1", Now), CancellationToken.None);
			await Holds().InsertAsync(Hold(DepartmentId, "p2", Now), CancellationToken.None);

			(await Holds().GetForDepartmentAsync(DepartmentId, true)).Select(h => h.DeploymentPersonnelId).Should().Equal("p1");
			(await Holds().GetForDepartmentAsync(DepartmentId, false)).Should().HaveCount(2);
			var read = await Holds().GetByPersonnelAsync(DepartmentId, "p1");
			read.UserId.Should().Be("member-p1");
			read.StartsOnUtc.Should().Be(Now.AddDays(-1));
			read.EndsOnUtc.Should().BeNull();
			read.MemberLeavePeriodId.Should().Be(12);
			(await Holds().GetForDeploymentAsync(DepartmentId, "dep-1")).Should().HaveCount(2);

			read.ReleasedOn = Now;
			read.EndsOnUtc = Now;
			await Holds().UpdateAsync(read, CancellationToken.None);
			(await Holds().GetForDepartmentAsync(DepartmentId, true)).Should().BeEmpty();

			await Holds().InsertAsync(Hold(11, "p9"), CancellationToken.None);
			await using (var database = Connect(_connection))
			{
				var no = IsPostgres ? "FALSE" : "0";
				var yes = IsPostgres ? "TRUE" : "1";
				await database.ExecuteAsync($"INSERT INTO {Table("Deployments")} ({Table("DeploymentId")}, {Table("DepartmentId")}, {Table("Status")}, {Table("IsDeleted")}) VALUES " +
					$"('d-a', {DepartmentId}, {(int)DeploymentStatuses.Active}, {no}), ('d-b', {DepartmentId}, {(int)DeploymentStatuses.Demobilizing}, {no}), " +
					$"('d-c', {OtherDepartmentId}, {(int)DeploymentStatuses.Completed}, {no}), ('d-d', 12, {(int)DeploymentStatuses.Active}, {yes}), " +
					$"('d-e', 13, {(int)DeploymentStatuses.Demobilizing}, {no}), ('d-f', 14, {(int)DeploymentStatuses.Planned}, {no})");
				// An open backfill vacancy keeps its department in the sync (a released hold's cancel is retried); filled ones and other sources do not.
				await database.ExecuteAsync($"INSERT INTO {Table("StaffingVacancies")} ({Table("DepartmentId")}, {Table("Source")}, {Table("Status")}) VALUES " +
					$"(15, {(int)VacancySources.Deployment}, {(int)VacancyStatuses.Open}), (16, {(int)VacancySources.Deployment}, {(int)VacancyStatuses.Filled}), " +
					$"(17, {(int)VacancySources.TimeOff}, {(int)VacancyStatuses.Open})");
			}

			(await Holds().GetDepartmentsToSyncAsync()).Should().Equal(DepartmentId, 11, 13, 15);
		}
	}
}
