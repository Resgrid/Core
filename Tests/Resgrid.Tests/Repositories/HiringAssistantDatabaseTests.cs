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
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Model.Vacancies;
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
	/// Real-database proof for the Workforce Pro SM6 hiring assistant repositories (M0463) on both engines: the list's version-checked update and
	/// the reset claim decide once under parallel writers; member and ledger user reads match any case (citext on PostgreSQL); parallel ledger
	/// appends build one gap-free chain that verifies (the unique sequence retry), and the ledger refuses update, delete and plain insert; a
	/// snapshot read back keeps its millisecond so its hash verifies; ranks read in rank order (sort weight ascending, then name); the new
	/// campaign and offer columns round-trip; and the migration goes down and up again. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class HiringAssistantDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "sm6_hiring_repos_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 12, 8, 14, 0, 0, DateTimeKind.Utc);
		private static readonly string[] OwnTables =
		{
			"CallbackListSnapshots", "CallbackChargeChainCheckpoints", "CallbackListCharges", "CallbackListMembers", "CallbackLists", "VacancyOffers",
			"VacancyCampaigns", "StaffingVacancies", "Ranks", "DepartmentMembers"
		};

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private T Repo<T>(Func<IConnectionProvider, SqlConfiguration, IUnitOfWork, QueryFactory, T> create)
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

		// A new repository (and connection provider) per call, so parallel writers never share a unit of work.
		private CallbackListsRepository Lists() => Repo((a, b, c, d) => new CallbackListsRepository(a, b, c, d));
		private CallbackListMembersRepository Members() => Repo((a, b, c, d) => new CallbackListMembersRepository(a, b, c, d));
		private CallbackListChargesRepository Ledger() => Repo((a, b, c, d) => new CallbackListChargesRepository(a, b, c, d));
		private CallbackChargeChainCheckpointsRepository Checkpoints() => Repo((a, b, c, d) => new CallbackChargeChainCheckpointsRepository(a, b, c, d));
		private CallbackListSnapshotsRepository Snapshots() => Repo((a, b, c, d) => new CallbackListSnapshotsRepository(a, b, c, d));
		private RankWeightsRepository Ranks() => Repo((a, b, c, d) => new RankWeightsRepository(a, b, c, d));
		private StaffingVacanciesRepository Vacancies() => Repo((a, b, c, d) => new StaffingVacanciesRepository(a, b, c, d));
		private VacancyCampaignsRepository Campaigns() => Repo((a, b, c, d) => new VacancyCampaignsRepository(a, b, c, d));
		private VacancyOffersRepository Offers() => Repo((a, b, c, d) => new VacancyOffersRepository(a, b, c, d));

		private IMigration[] Migrations() => IsPostgres
			? new IMigration[] { new M0452_AddVacanciesPg(), new M0463_AddCallbackListsPg() }
			: new IMigration[] { new M0452_AddVacancies(), new M0463_AddCallbackLists() };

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

				// Stand-ins for the feature flag tables the migrations seed and clean, and for the rank tables the rank reads use (only the columns
				// they touch; user ids as the real schema types them).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var user = IsPostgres ? "citext" : "nvarchar(128)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Table("FeatureFlagId")} {identity}, {Table("FlagKey")} {text} NOT NULL, {Table("Name")} {text} NOT NULL, " +
					$"{Table("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Table("Category")} {text} NULL, {Table("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Table(dependent)} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlagPrerequisites")} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL, {Table("RequiredFeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("Ranks")} ({Table("RankId")} {identity}, {Table("DepartmentId")} int NOT NULL, {Table("Name")} {text} NULL, " +
					$"{Table("SortWeight")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("DepartmentMembers")} ({Table("DepartmentMemberId")} {identity}, {Table("DepartmentId")} int NOT NULL, " +
					$"{Table("UserId")} {user} NOT NULL, {Table("RankId")} int NULL, {Table("IsDeleted")} {flag} NOT NULL DEFAULT {(IsPostgres ? "false" : "0")})");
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
			foreach (var table in OwnTables)
				await database.ExecuteAsync("DELETE FROM " + Table(table));
		}

		private async Task<CallbackList> AddList(int departmentId = DepartmentId, string name = "Overtime", int priority = 0, bool active = true,
			DateTime? nextReset = null) =>
			await Lists().InsertAsync(new CallbackList
			{
				DepartmentId = departmentId,
				Name = name,
				Style = (int)CallbackListStyles.Rotating,
				SeedSource = (int)CallbackSeedSources.MostSeniorFirst,
				FillKinds = (int)CallbackFillKinds.Voluntary,
				Priority = priority,
				IsActive = active,
				Version = 1,
				Policy = new CallbackListPolicy().ToJson(),
				NextResetOnUtc = nextReset,
				CreatedOn = Now,
				CreatedByUserId = "Admin"
			}, CancellationToken.None);

		private static CallbackListCharge Charge(int listId, string userId, CallbackChargeKinds kind = CallbackChargeKinds.Declined, int departmentId = DepartmentId,
			int second = 0, int? vacancyId = null, int? campaignId = null) => new CallbackListCharge
		{
			DepartmentId = departmentId,
			CallbackListId = listId,
			ListVersion = 1,
			UserId = userId,
			Kind = (int)kind,
			Moves = true,
			Hours = 12.345m,
			SortValue = 4567890123L,
			Flags = (int)CallbackChargeFlags.Posting,
			StaffingVacancyId = vacancyId,
			VacancyCampaignId = campaignId,
			ReasonCode = 3,
			ActorUserId = "Admin",
			OccurredUtc = Now.AddSeconds(second).AddTicks(1234)
		};

		// ---------------------------------------------------------------- lists

		[Test]
		public async Task List_updates_check_the_version_once_and_reads_stay_in_their_department()
		{
			var list = await AddList(name: "B list", priority: 1);
			var first = await AddList(name: "A list", priority: 1);
			var top = await AddList(name: "Z list", priority: 0);
			var archived = await AddList(name: "Old", active: false);
			var theirs = await AddList(OtherDepartmentId);

			(await Lists().GetByIdForDepartmentAsync(DepartmentId, list.CallbackListId)).Name.Should().Be("B list");
			(await Lists().GetByIdForDepartmentAsync(OtherDepartmentId, list.CallbackListId)).Should().BeNull();
			(await Lists().GetForDepartmentAsync(DepartmentId, false)).Select(l => l.CallbackListId)
				.Should().Equal(new[] { top.CallbackListId, first.CallbackListId, list.CallbackListId }, "by priority, then name");
			(await Lists().GetForDepartmentAsync(DepartmentId, true)).Select(l => l.CallbackListId).Should().Contain(archived.CallbackListId).And.HaveCount(4);
			(await Lists().GetDepartmentIdsWithActiveListsAsync()).Should().Equal(DepartmentId, OtherDepartmentId);

			var edits = Enumerable.Range(0, 8).Select(i =>
			{
				var copy = Lists().GetByIdForDepartmentAsync(DepartmentId, list.CallbackListId).Result;
				copy.Name = "Edit " + i;
				copy.Priority = i;
				copy.Style = (int)CallbackListStyles.HoursBased;
				copy.Policy = new CallbackListPolicy { Style = (int)CallbackListStyles.HoursBased }.ToJson();
				copy.NextResetOnUtc = Now.AddDays(i).AddTicks(5555);
				copy.UpdatedOn = Now;
				copy.UpdatedByUserId = "editor" + i;
				copy.IsActive = i % 2 == 0;
				return copy;
			}).ToList();
			var results = await Task.WhenAll(edits.Select(e => Task.Run(() => Lists().TryUpdateAsync(e, 1))));

			results.Count(r => r).Should().Be(1, "the update is conditional on the version read");
			var winner = edits[Array.IndexOf(results, true)];
			winner.Version.Should().Be(2);
			var stored = await Lists().GetByIdForDepartmentAsync(DepartmentId, list.CallbackListId);
			stored.Version.Should().Be(2);
			stored.Name.Should().Be(winner.Name);
			stored.Priority.Should().Be(winner.Priority);
			stored.Style.Should().Be((int)CallbackListStyles.HoursBased);
			stored.Policy.Should().Be(winner.Policy);
			stored.IsActive.Should().Be(winner.IsActive);
			stored.UpdatedByUserId.Should().Be(winner.UpdatedByUserId);
			stored.NextResetOnUtc.Should().BeCloseTo(winner.NextResetOnUtc.Value, TimeSpan.FromMilliseconds(1));
			edits.Where(e => e != winner).Should().OnlyContain(e => e.Version == 1, "a lost update leaves the caller's copy alone");
			(await Lists().TryUpdateAsync(edits.First(e => e != winner), 1)).Should().BeFalse();
			theirs.Name = "Taken";
			theirs.DepartmentId = DepartmentId;
			(await Lists().TryUpdateAsync(theirs, 1)).Should().BeFalse("an update is scoped to the list's department");
			(await Lists().GetByIdForDepartmentAsync(OtherDepartmentId, theirs.CallbackListId)).Name.Should().Be("Overtime");
		}

		[Test]
		public async Task A_due_reset_is_claimed_by_one_host_and_moves_to_the_next()
		{
			var due = await AddList(nextReset: Now.AddMinutes(-5).AddTicks(1234));
			var later = await AddList(name: "Later", nextReset: Now.AddDays(3));
			await AddList(name: "Never");
			await AddList(name: "Archived", active: false, nextReset: Now.AddDays(-3));
			var theirs = await AddList(OtherDepartmentId, nextReset: Now.AddDays(-1));

			var found = await Lists().GetResetDueAsync(Now);
			found.Select(l => l.CallbackListId).Should().Equal(due.CallbackListId, theirs.CallbackListId);
			var read = found[0];

			var next = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
				Lists().TryClaimResetAsync(DepartmentId, due.CallbackListId, read.NextResetOnUtc, next, Now))));

			claims.Count(c => c).Should().Be(1, "two worker hosts never reset a list twice");
			var stored = await Lists().GetByIdForDepartmentAsync(DepartmentId, due.CallbackListId);
			stored.NextResetOnUtc.Should().Be(next);
			stored.LastResetOn.Should().Be(Now);
			(await Lists().GetResetDueAsync(Now)).Select(l => l.CallbackListId).Should().Equal(theirs.CallbackListId);
			(await Lists().TryClaimResetAsync(OtherDepartmentId, later.CallbackListId, later.NextResetOnUtc, next, Now)).Should().BeFalse("scoped to the department");

			// A list with no scheduled reset is claimed against NULL (a manual schedule change racing the worker).
			var never = (await Lists().GetForDepartmentAsync(DepartmentId, false)).Single(l => l.Name == "Never");
			(await Lists().TryClaimResetAsync(DepartmentId, never.CallbackListId, null, next, Now)).Should().BeTrue();
			(await Lists().TryClaimResetAsync(DepartmentId, never.CallbackListId, null, next, Now)).Should().BeFalse();
			(await Lists().TryClaimResetAsync(DepartmentId, never.CallbackListId, next, null, Now)).Should().BeTrue("and back to none");
			(await Lists().GetByIdForDepartmentAsync(DepartmentId, never.CallbackListId)).NextResetOnUtc.Should().BeNull();
		}

		// ---------------------------------------------------------------- members

		[Test]
		public async Task Member_rows_are_one_per_list_and_user_and_match_the_user_in_any_case()
		{
			var list = await AddList();
			var other = await AddList(name: "Other");
			var row = await Members().InsertAsync(new CallbackListMember
			{
				DepartmentId = DepartmentId, CallbackListId = list.CallbackListId, UserId = "Member-ABC", Tier = 2, IsExempt = true,
				ExemptReasonCode = (int)CallbackExemptReasons.Training, UpdatedOn = Now, UpdatedByUserId = "Admin"
			}, CancellationToken.None);
			await Members().InsertAsync(new CallbackListMember { DepartmentId = DepartmentId, CallbackListId = other.CallbackListId, UserId = "member-abc", Tier = 1 },
				CancellationToken.None);
			await Members().InsertAsync(new CallbackListMember { DepartmentId = OtherDepartmentId, CallbackListId = list.CallbackListId, UserId = "member-abc", Tier = 1 },
				CancellationToken.None);

			await FluentActions.Awaiting(() => Members().InsertAsync(new CallbackListMember
			{
				DepartmentId = DepartmentId, CallbackListId = list.CallbackListId, UserId = IsPostgres ? "MEMBER-abc" : "Member-ABC", Tier = 1
			}, CancellationToken.None)).Should().ThrowAsync<Exception>("one row per member and list");

			var stored = await Members().GetForListAndUserAsync(DepartmentId, list.CallbackListId, "member-abc");
			stored.Should().NotBeNull("the user id matches in any case");
			stored.CallbackListMemberId.Should().Be(row.CallbackListMemberId);
			stored.Tier.Should().Be(2);
			stored.IsExempt.Should().BeTrue();
			stored.ExemptReasonCode.Should().Be((int)CallbackExemptReasons.Training);
			(await Members().GetForUserAsync(DepartmentId, "MEMBER-ABC")).Should().HaveCount(2);
			(await Members().GetForListAsync(DepartmentId, list.CallbackListId)).Should().ContainSingle();
			(await Members().GetForListAndUserAsync(OtherDepartmentId, other.CallbackListId, "member-abc")).Should().BeNull();

			stored.Tier = 3;
			stored.IsExempt = false;
			await Members().UpdateAsync(stored, CancellationToken.None);
			(await Members().GetForListAndUserAsync(DepartmentId, list.CallbackListId, "Member-ABC")).Tier.Should().Be(3);
		}

		// ---------------------------------------------------------------- the ledger

		[Test]
		public async Task Twenty_parallel_appends_build_one_gap_free_chain_that_verifies_after_read_back()
		{
			var list = await AddList();
			await Ledger().AppendAsync(Charge(list.CallbackListId, "theirs", departmentId: OtherDepartmentId));

			var appended = await Task.WhenAll(Enumerable.Range(1, 20).Select(i => Task.Run(() => Ledger().AppendAsync(Charge(list.CallbackListId, "member" + i, second: i)))));

			appended.Select(r => r.Sequence).OrderBy(s => s).Should().Equal(Enumerable.Range(1, 20).Select(i => (long)i), "the unique sequence index retries a lost race");
			appended.Should().OnlyContain(r => r.CallbackListChargeId > 0);
			appended.Select(r => r.EventId).Should().OnlyHaveUniqueItems();
			var rows = await Ledger().ReadAsync(DepartmentId, 0, 100);
			rows.Select(r => r.Sequence).Should().Equal(Enumerable.Range(1, 20).Select(i => (long)i));
			CallbackChargeChain.VerifySegment(rows, DepartmentId, 0, CallbackChargeChain.Genesis, out var tailSequence, out var tailHash).Should().BeNull(
				"hours (two places) and the instant (to the millisecond) read back exactly as they were linked");
			tailSequence.Should().Be(20);
			tailHash.Should().Be(rows[19].Hash);
			rows[0].Hours.Should().Be(12.35m);
			rows[0].SortValue.Should().Be(4567890123L);
			rows[0].Flags.Should().Be((int)CallbackChargeFlags.Posting);
			rows[0].ReasonCode.Should().Be(3);
			rows[0].Moves.Should().BeTrue();

			var verdict = new VacancyChainVerdict { TailSequence = 0, TailHash = CallbackChargeChain.Genesis };
			CallbackChargeChain.VerifyPage(DepartmentId, await Ledger().ReadAsync(DepartmentId, 0, 7), null, verdict).Should().BeTrue();
			CallbackChargeChain.VerifyPage(DepartmentId, await Ledger().ReadAsync(DepartmentId, 7, 100), null, verdict).Should().BeTrue("a page continues from its anchor");
			verdict.RowsChecked.Should().Be(20);

			(await Ledger().GetTailAsync(DepartmentId)).Sequence.Should().Be(20);
			(await Ledger().GetAtSequenceAsync(DepartmentId, 4)).Hash.Should().Be(rows[3].Hash);
			(await Ledger().GetTailAsync(OtherDepartmentId)).Sequence.Should().Be(1, "each department has its own chain");
			(await Ledger().GetDepartmentIdsAsync()).Should().Equal(DepartmentId, OtherDepartmentId);

			// A row changed by SQL is found.
			await using (var database = Connect(_connection))
				await database.ExecuteAsync($"UPDATE {Table("CallbackListCharges")} SET {Table("Hours")} = 1 WHERE {Table("DepartmentId")} = @DepartmentId AND {Table("Sequence")} = 3",
					new { DepartmentId });
			CallbackChargeChain.VerifySegment(await Ledger().ReadAsync(DepartmentId, 0, 100), DepartmentId, 0, CallbackChargeChain.Genesis, out _, out _).Should().Be(3);
		}

		[Test]
		public async Task Ledger_reads_filter_by_list_user_vacancy_campaign_and_time_and_match_the_user_in_any_case()
		{
			var list = await AddList();
			var other = await AddList(name: "Other");
			await Ledger().AppendAsync(Charge(list.CallbackListId, "Member-ABC", CallbackChargeKinds.Placed, second: 1));
			await Ledger().AppendAsync(Charge(list.CallbackListId, "member-xyz", CallbackChargeKinds.Placed, second: 2));
			var offered = await Ledger().AppendAsync(Charge(list.CallbackListId, "Member-ABC", CallbackChargeKinds.Offered, second: 3, vacancyId: 50, campaignId: 60));
			await Ledger().AppendAsync(Charge(list.CallbackListId, "Member-ABC", CallbackChargeKinds.Declined, second: 4, vacancyId: 50, campaignId: 60));
			await Ledger().AppendAsync(Charge(other.CallbackListId, "Member-ABC", CallbackChargeKinds.Accepted, second: 5, vacancyId: 51, campaignId: 61));
			await Ledger().AppendAsync(Charge(list.CallbackListId, null, CallbackChargeKinds.Reset, second: 6));
			await Ledger().AppendAsync(Charge(list.CallbackListId, "member-abc", CallbackChargeKinds.Offered, OtherDepartmentId, 7, 50, 60));

			(await Ledger().GetForListAsync(DepartmentId, list.CallbackListId)).Select(r => r.Sequence).Should().Equal(1L, 2L, 3L, 4L, 6L);
			(await Ledger().GetPageForListAsync(DepartmentId, list.CallbackListId, null, 0, 2)).Select(r => r.Sequence).Should().Equal(6L, 4L);
			(await Ledger().GetPageForListAsync(DepartmentId, list.CallbackListId, null, 2, 2)).Select(r => r.Sequence).Should().Equal(3L, 2L);
			(await Ledger().GetPageForListAsync(DepartmentId, list.CallbackListId, "member-abc", 0, 50)).Select(r => r.Sequence)
				.Should().Equal(new[] { 4L, 3L, 1L }, "the member filter matches the user in any case");
			(await Ledger().GetForUserAsync(DepartmentId, "MEMBER-ABC", 50)).Select(r => r.Sequence).Should().Equal(5L, 4L, 3L, 1L);
			(await Ledger().GetForUserAsync(DepartmentId, "member-abc", 2)).Select(r => r.Sequence).Should().Equal(5L, 4L);
			(await Ledger().GetForVacancyAsync(DepartmentId, 50)).Select(r => r.CallbackListChargeId).Should().Equal(offered.CallbackListChargeId, offered.CallbackListChargeId + 1);
			(await Ledger().GetForCampaignAsync(DepartmentId, 61)).Select(r => r.Sequence).Should().Equal(5L);
			(await Ledger().GetOccurredBetweenAsync(DepartmentId, Now.AddSeconds(3), Now.AddSeconds(5))).Select(r => r.Sequence).Should().Equal(3L, 4L);
			(await Ledger().GetByIdForDepartmentAsync(DepartmentId, offered.CallbackListChargeId)).UserId.Should().Be("Member-ABC");
			(await Ledger().GetByIdForDepartmentAsync(OtherDepartmentId, offered.CallbackListChargeId)).Should().BeNull();
		}

		[Test]
		public async Task The_ledger_refuses_update_delete_and_plain_insert_and_a_row_needs_a_list()
		{
			var list = await AddList();
			var row = await Ledger().AppendAsync(Charge(list.CallbackListId, "member1"));

			await FluentActions.Awaiting(async () => await Ledger().UpdateAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Ledger().DeleteAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Ledger().SaveOrUpdateAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Ledger().InsertAsync(Charge(list.CallbackListId, "member2"), CancellationToken.None))
				.Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Ledger().AppendAsync(Charge(0, "member2"))).Should().ThrowAsync<ArgumentException>();
			(await Ledger().ReadAsync(DepartmentId, 0, 100)).Should().ContainSingle().Which.Hash.Should().Be(row.Hash);
		}

		[Test]
		public async Task The_checkpoint_upserts_and_reads_back()
		{
			(await Checkpoints().GetAsync(DepartmentId)).Should().BeNull();
			await Checkpoints().UpsertAsync(new CallbackChargeChainCheckpoint { DepartmentId = DepartmentId, Sequence = 4, Hash = new string('a', 64), VerifiedOn = Now });
			await Checkpoints().UpsertAsync(new CallbackChargeChainCheckpoint { DepartmentId = OtherDepartmentId, Sequence = 1, Hash = null, VerifiedOn = Now });

			var stored = await Checkpoints().GetAsync(DepartmentId);
			stored.Sequence.Should().Be(4);
			stored.Hash.Should().Be(new string('a', 64));
			stored.VerifiedOn.Should().Be(Now);
			stored.IsBroken.Should().BeFalse();
			(await Checkpoints().GetAsync(OtherDepartmentId)).Hash.Should().Be(CallbackChargeChain.Genesis);

			await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => Checkpoints().UpsertAsync(new CallbackChargeChainCheckpoint
			{
				DepartmentId = DepartmentId, Sequence = 9, Hash = new string('b', 64), VerifiedOn = Now.AddDays(1), IsBroken = true
			}))));
			stored = await Checkpoints().GetAsync(DepartmentId);
			stored.Sequence.Should().Be(9);
			stored.IsBroken.Should().BeTrue();
			stored.VerifiedOn.Should().Be(Now.AddDays(1));
		}

		// ---------------------------------------------------------------- PR #602 review fixes (fork C1)

		[Test]
		public async Task Pr602C1_a_claim_moves_the_version_a_lease_keeps_the_last_reset_and_a_manual_reset_date_only_moves_forward()
		{
			var list = await AddList(nextReset: Now.AddMinutes(-5));
			var lease = Now.AddMinutes(15);

			(await Lists().TryClaimResetAsync(DepartmentId, list.CallbackListId, list.NextResetOnUtc, lease, null)).Should().BeTrue();
			var leased = await Lists().GetByIdForDepartmentAsync(DepartmentId, list.CallbackListId);
			leased.Version.Should().Be(2, "an edit read before the claim no longer matches");
			leased.LastResetOn.Should().BeNull("a lease is not a reset");
			leased.NextResetOnUtc.Should().Be(lease);
			var stale = await Lists().GetByIdForDepartmentAsync(DepartmentId, list.CallbackListId);
			stale.Version = 1;
			stale.Name = "Stale edit";
			(await Lists().TryUpdateAsync(stale, 1)).Should().BeFalse();

			var next = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			(await Lists().TryClaimResetAsync(DepartmentId, list.CallbackListId, lease, next, Now.AddMinutes(1))).Should().BeTrue();
			var done = await Lists().GetByIdForDepartmentAsync(DepartmentId, list.CallbackListId);
			done.Version.Should().Be(3);
			done.LastResetOn.Should().Be(Now.AddMinutes(1));

			await Lists().SetLastResetAsync(DepartmentId, list.CallbackListId, Now.AddMinutes(30));
			await Lists().SetLastResetAsync(DepartmentId, list.CallbackListId, Now);
			await Lists().SetLastResetAsync(OtherDepartmentId, list.CallbackListId, Now.AddDays(1));
			var manual = await Lists().GetByIdForDepartmentAsync(DepartmentId, list.CallbackListId);
			manual.LastResetOn.Should().Be(Now.AddMinutes(30), "never moved back, and scoped to the department");
			manual.Version.Should().Be(3, "the date alone moves no version");
			manual.NextResetOnUtc.Should().Be(next);
		}

		[Test]
		public async Task Pr602C1_an_append_after_the_list_tail_commits_only_while_that_tail_is_the_last_row()
		{
			var list = await AddList();
			var other = await AddList(name: "Other");
			var empty = await AddList(name: "Empty");
			var first = await Ledger().AppendAsync(Charge(list.CallbackListId, "member1"));
			await Ledger().AppendAsync(Charge(other.CallbackListId, "member2", second: 1));

			var after = await Ledger().AppendAfterAsync(Charge(list.CallbackListId, "member3", second: 2), first.Sequence);
			after.Should().NotBeNull("rows on another list do not move this list's tail");
			after.Sequence.Should().Be(3);
			(await Ledger().AppendAfterAsync(Charge(list.CallbackListId, "member4", second: 3), first.Sequence)).Should().BeNull("the list's tail moved");
			(await Ledger().AppendAfterAsync(Charge(empty.CallbackListId, "member5", second: 4), 0)).Should().NotBeNull("an empty list's tail is zero");

			var racers = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() =>
				Ledger().AppendAfterAsync(Charge(list.CallbackListId, "racer" + i, second: 10 + i), after.Sequence))));
			racers.Count(r => r != null).Should().Be(1, "one writer decided against the tail commits; the rest decide again");

			var rows = await Ledger().ReadAsync(DepartmentId, 0, 100);
			rows.Select(r => r.Sequence).Should().Equal(Enumerable.Range(1, 5).Select(i => (long)i));
			CallbackChargeChain.VerifySegment(rows, DepartmentId, 0, CallbackChargeChain.Genesis, out _, out _).Should().BeNull();
		}

		[Test]
		public async Task Pr602C1_corrections_for_a_page_read_only_the_corrections_of_its_rows()
		{
			var list = await AddList();
			var a = await Ledger().AppendAsync(Charge(list.CallbackListId, "member1", CallbackChargeKinds.Accepted));
			var b = await Ledger().AppendAsync(Charge(list.CallbackListId, "member2", CallbackChargeKinds.Accepted, second: 1));
			CallbackListCharge Correct(CallbackListCharge charge, int departmentId = DepartmentId, CallbackChargeKinds kind = CallbackChargeKinds.Correction)
			{
				var row = Charge(list.CallbackListId, charge.UserId, kind, departmentId, 5);
				row.CorrectsChargeId = charge.CallbackListChargeId;
				return row;
			}
			var forA = await Ledger().AppendAsync(Correct(a));
			var forB = await Ledger().AppendAsync(Correct(b));
			await Ledger().AppendAsync(Correct(a, OtherDepartmentId));
			await Ledger().AppendAsync(Correct(a, kind: CallbackChargeKinds.Declined));

			(await Ledger().GetCorrectionsForAsync(DepartmentId, new[] { a.CallbackListChargeId })).Select(r => r.CallbackListChargeId)
				.Should().Equal(new[] { forA.CallbackListChargeId }, "only corrections, only this department");
			var many = Enumerable.Range(100000, 1500).Append(b.CallbackListChargeId).Append(a.CallbackListChargeId).ToList();
			(await Ledger().GetCorrectionsForAsync(DepartmentId, many)).Select(r => r.CallbackListChargeId)
				.Should().BeEquivalentTo(new[] { forA.CallbackListChargeId, forB.CallbackListChargeId }, "ids are read in chunks");
			(await Ledger().GetCorrectionsForAsync(DepartmentId, Array.Empty<int>())).Should().BeEmpty();
		}

		[Test]
		public async Task Pr602C1_a_checkpoint_is_written_only_over_the_one_its_verify_read()
		{
			var first = new CallbackChargeChainCheckpoint { DepartmentId = DepartmentId, Sequence = 4, Hash = new string('a', 64), VerifiedOn = Now };
			(await Checkpoints().TryUpsertAsync(first, null)).Should().BeTrue();
			(await Checkpoints().TryUpsertAsync(first, null)).Should().BeFalse("another verify wrote the first checkpoint");

			var read = await Checkpoints().GetAsync(DepartmentId);
			var next = new CallbackChargeChainCheckpoint { DepartmentId = DepartmentId, Sequence = 9, Hash = new string('b', 64), VerifiedOn = Now.AddDays(1) };
			var writes = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => Checkpoints().TryUpsertAsync(next, read))));
			writes.Count(w => w).Should().Be(1);
			var stale = new CallbackChargeChainCheckpoint { DepartmentId = DepartmentId, Sequence = 5, Hash = new string('c', 64), VerifiedOn = Now.AddDays(2) };
			(await Checkpoints().TryUpsertAsync(stale, read)).Should().BeFalse("a slower verify never moves the mark back");
			var stored = await Checkpoints().GetAsync(DepartmentId);
			stored.Sequence.Should().Be(9);
			stored.VerifiedOn.Should().Be(Now.AddDays(1));

			var broken = new CallbackChargeChainCheckpoint { DepartmentId = DepartmentId, Sequence = 9, Hash = new string('b', 64), VerifiedOn = Now.AddDays(3), IsBroken = true };
			(await Checkpoints().TryUpsertAsync(broken, stored)).Should().BeTrue();
			(await Checkpoints().TryUpsertAsync(next, stored)).Should().BeFalse("the stored one is broken now");
			await Checkpoints().UpsertAsync(new CallbackChargeChainCheckpoint { DepartmentId = OtherDepartmentId, Sequence = 1, VerifiedOn = Now });
			(await Checkpoints().GetDepartmentIdsAsync()).Should().Equal(DepartmentId, OtherDepartmentId);
		}

		[Test]
		public async Task Pr602C1_member_ranks_read_only_live_memberships()
		{
			await using (var database = Connect(_connection))
			{
				foreach (var (name, weight) in new[] { ("Chief", 10), ("Captain", 50) })
					await database.ExecuteAsync($"INSERT INTO {Table("Ranks")} ({Table("DepartmentId")}, {Table("Name")}, {Table("SortWeight")}) VALUES (@dept, @name, @weight)",
						new { dept = DepartmentId, name, weight });
			}
			var ranks = await Ranks().GetRanksAsync(DepartmentId);
			var chief = ranks.Single(r => r.Name == "Chief").RankId;
			var captain = ranks.Single(r => r.Name == "Captain").RankId;
			await using (var database = Connect(_connection))
			{
				// member-a left as chief and rejoined as captain (a new membership); member-b left and is gone.
				foreach (var (userId, rankId, deleted) in new[] { ("Member-A", chief, true), ("member-a", captain, false), ("member-b", chief, true) })
					await database.ExecuteAsync($"INSERT INTO {Table("DepartmentMembers")} ({Table("DepartmentId")}, {Table("UserId")}, {Table("RankId")}, {Table("IsDeleted")}) " +
						"VALUES (@dept, @userId, @rankId, @deleted)", new { dept = DepartmentId, userId, rankId, deleted });
			}

			var members = await Ranks().GetMemberRanksAsync(DepartmentId);

			members.Should().ContainSingle();
			members["member-a"].Should().Be(captain, "a removed membership's rank never counts");
		}

		// ---------------------------------------------------------------- snapshots

		[Test]
		public async Task A_snapshot_read_back_keeps_its_millisecond_and_its_hash_verifies()
		{
			var list = await AddList();
			var policy = CallbackListPresets.Get(CallbackListPresets.LowestHours).Policy;
			var entries = new List<CallbackRankedEntry>
			{
				new CallbackRankedEntry { UserId = "Member-A", Position = 1, SeedKey = 1, RankHours = 0m, ChargedHours = 0m, Tier = 1, FoldIndex = 0 },
				new CallbackRankedEntry { UserId = "member-b", Position = 2, SeedKey = 2, RankHours = 12.5m, ChargedHours = 12.5m, Tier = 1, FoldIndex = 1 }
			};
			var built = CallbackSnapshots.Build(list, policy, entries, CallbackSnapshotPurposes.CampaignStart, 0, Now.AddTicks(98765), "Admin", 50, 60);
			var added = await Snapshots().AddAsync(built);
			added.CallbackListSnapshotId.Should().BeGreaterThan(0);
			await Snapshots().AddAsync(CallbackSnapshots.Build(list, policy, entries, CallbackSnapshotPurposes.Reset, 0, Now.AddMinutes(1), null, null, null));
			await Snapshots().AddAsync(CallbackSnapshots.Build(new CallbackList { DepartmentId = OtherDepartmentId, CallbackListId = list.CallbackListId, Version = 1 },
				policy, entries, CallbackSnapshotPurposes.ForcedHire, 0, Now, null, 50, null));

			var read = await Snapshots().GetByIdForDepartmentAsync(DepartmentId, added.CallbackListSnapshotId);

			read.TakenOn.Should().Be(built.TakenOn);
			read.Entries.Should().Be(built.Entries);
			read.Policy.Should().Be(built.Policy);
			read.Hash.Should().Be(built.Hash);
			var replay = CallbackSnapshots.Replay(read);
			replay.HashMatches.Should().BeTrue("the stored instant keeps the millisecond the hash covers");
			replay.OrderMatches.Should().BeTrue();
			(await Snapshots().GetByIdForDepartmentAsync(OtherDepartmentId, added.CallbackListSnapshotId)).Should().BeNull();
			(await Snapshots().GetForVacancyAsync(DepartmentId, 50)).Select(s => s.CallbackListSnapshotId).Should().Equal(added.CallbackListSnapshotId);
			(await Snapshots().GetForListAsync(DepartmentId, list.CallbackListId, 1)).Single().Purpose.Should().Be((int)CallbackSnapshotPurposes.Reset);
			(await Snapshots().GetForListAsync(DepartmentId, list.CallbackListId, 10)).Should().HaveCount(2);
			await FluentActions.Awaiting(async () => await Snapshots().UpdateAsync(read, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Snapshots().DeleteAsync(read, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
		}

		// ---------------------------------------------------------------- ranks, campaigns and offers

		[Test]
		public async Task Ranks_read_by_sort_weight_and_member_ranks_skip_members_without_one()
		{
			await using (var database = Connect(_connection))
			{
				foreach (var (dept, name, weight) in new[] { (DepartmentId, "Captain", 50), (DepartmentId, "Chief", 10), (DepartmentId, "Battalion", 50), (OtherDepartmentId, "Theirs", 1) })
					await database.ExecuteAsync($"INSERT INTO {Table("Ranks")} ({Table("DepartmentId")}, {Table("Name")}, {Table("SortWeight")}) VALUES (@dept, @name, @weight)",
						new { dept, name, weight });
			}
			var ranks = await Ranks().GetRanksAsync(DepartmentId);
			// The rank order (D11, SM8): sort weight ascending, lower is the higher rank; equal weights by name.
			ranks.Select(r => r.Name).Should().Equal("Chief", "Battalion", "Captain");
			ranks.Select(r => r.SortWeight).Should().Equal(10, 50, 50);
			var chief = ranks[0].RankId;
			await using (var database = Connect(_connection))
			{
				foreach (var (dept, userId, rankId) in new[] { (DepartmentId, "Member-A", (int?)chief), (DepartmentId, "member-b", null), (OtherDepartmentId, "member-c", chief) })
					await database.ExecuteAsync($"INSERT INTO {Table("DepartmentMembers")} ({Table("DepartmentId")}, {Table("UserId")}, {Table("RankId")}) VALUES (@dept, @userId, @rankId)",
						new { dept, userId, rankId });
			}

			var members = await Ranks().GetMemberRanksAsync(DepartmentId);

			members.Should().ContainSingle();
			members["member-a"].Should().Be(chief, "the map matches the user in any case");
		}

		[Test]
		public async Task Campaign_and_offer_list_columns_round_trip_and_a_batch_reads_together()
		{
			var vacancy = await Vacancies().InsertAsync(new StaffingVacancy
			{
				DepartmentId = DepartmentId, ShiftId = 30, StartsOnUtc = Now.AddDays(1), EndsOnUtc = Now.AddDays(1).AddHours(12), Cause = (int)VacancyCauses.Absence,
				Source = (int)VacancySources.Manual, Status = (int)VacancyStatuses.Offering, CreatedOn = Now
			}, CancellationToken.None);
			VacancyCampaign Campaign(string batch, int departmentId = DepartmentId) => new VacancyCampaign
			{
				DepartmentId = departmentId, StaffingVacancyId = vacancy.StaffingVacancyId, Mode = (int)VacancyCampaignModes.Posting, Status = (int)VacancyCampaignStatuses.Running,
				Channels = (int)OutreachChannels.Push, WaveSize = 1, WaveMinutes = 10, OfferMinutes = 30, StartedOn = Now, StartedByUserId = "Admin",
				CallbackListId = 11, CallbackListSnapshotId = 12, BatchKey = batch, FillKind = (int)CallbackFillKinds.Mandatory, PostingClosesOnUtc = Now.AddHours(4).AddTicks(777)
			};
			var first = await Campaigns().InsertAsync(Campaign("batch-1"), CancellationToken.None);
			var second = await Campaigns().InsertAsync(Campaign("batch-1"), CancellationToken.None);
			await Campaigns().InsertAsync(Campaign("batch-2"), CancellationToken.None);
			await Campaigns().InsertAsync(Campaign("batch-1", OtherDepartmentId), CancellationToken.None);
			await Campaigns().InsertAsync(Campaign(null), CancellationToken.None);

			(await Campaigns().GetForBatchAsync(DepartmentId, "batch-1")).Select(c => c.VacancyCampaignId).Should().BeEquivalentTo(new[] { first.VacancyCampaignId, second.VacancyCampaignId });
			(await Campaigns().GetForBatchAsync(DepartmentId, null)).Should().BeEmpty();
			var stored = await Campaigns().GetByIdForDepartmentAsync(DepartmentId, first.VacancyCampaignId);
			stored.CallbackListId.Should().Be(11);
			stored.CallbackListSnapshotId.Should().Be(12);
			stored.BatchKey.Should().Be("batch-1");
			stored.FillKind.Should().Be((int)CallbackFillKinds.Mandatory);
			stored.Mode.Should().Be((int)VacancyCampaignModes.Posting);
			stored.PostingClosesOnUtc.Should().BeCloseTo(Now.AddHours(4), TimeSpan.FromMilliseconds(1));

			var offer = await Offers().InsertAsync(new VacancyOffer
			{
				DepartmentId = DepartmentId, VacancyCampaignId = first.VacancyCampaignId, StaffingVacancyId = vacancy.StaffingVacancyId, UserId = "member1", Wave = 1,
				ListPosition = 3, Status = (int)VacancyOfferStatuses.Queued, Token = VacancyCampaignRules.NewToken(), CallbackListId = 11, CallbackListSnapshotId = 12, ListRank = 3
			}, CancellationToken.None);
			var read = (await Offers().GetForCampaignAsync(DepartmentId, first.VacancyCampaignId)).Single();
			read.VacancyOfferId.Should().Be(offer.VacancyOfferId);
			read.CallbackListId.Should().Be(11);
			read.CallbackListSnapshotId.Should().Be(12);
			read.ListRank.Should().Be(3);
		}

		// ---------------------------------------------------------------- the migration

		[Test]
		public async Task The_migration_goes_down_and_up_again()
		{
			async Task<bool> Exists(string table, string column = null)
			{
				await using var database = Connect(_connection);
				var sql = IsPostgres
					? "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = @table" + (column == null ? "" : " AND column_name = @column")
					: "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = @table" + (column == null ? "" : " AND COLUMN_NAME = @column");
				return await database.ExecuteScalarAsync<int>(sql, new { table = Table(table), column = column == null ? null : Table(column) }) > 0;
			}
			async Task<int> Flags()
			{
				await using var database = Connect(_connection);
				return await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("FeatureFlags")} WHERE {Table("FlagKey")} = @key",
					new { key = FeatureFlagKeys.WorkforceHiringAssistant });
			}

			(await Flags()).Should().Be(1, "the flag is seeded once");
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(452);

				foreach (var table in new[] { "CallbackLists", "CallbackListMembers", "CallbackListCharges", "CallbackChargeChainCheckpoints", "CallbackListSnapshots" })
					(await Exists(table)).Should().BeFalse(table);
				foreach (var column in new[] { "CallbackListId", "CallbackListSnapshotId", "BatchKey", "FillKind", "PostingClosesOnUtc" })
					(await Exists("VacancyCampaigns", column)).Should().BeFalse(column);
				foreach (var column in new[] { "CallbackListId", "CallbackListSnapshotId", "ListRank" })
					(await Exists("VacancyOffers", column)).Should().BeFalse(column);
				(await Exists("VacancyCampaigns")).Should().BeTrue("the SM5 tables stay");
				(await Flags()).Should().Be(0);
			}
			finally
			{
				runner.MigrateUp();
			}
			(await Exists("CallbackListCharges", "Hash")).Should().BeTrue();
			(await Exists("VacancyOffers", "ListRank")).Should().BeTrue();
			(await Flags()).Should().Be(1);
		}
	}
}
