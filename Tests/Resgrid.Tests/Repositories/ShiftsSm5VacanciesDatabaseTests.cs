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
	/// Real-database proof for the Shifts SM5 vacancy repositories (M0452) on both engines: the fill is a conditional write so parallel accepts
	/// fill once; parallel offer log appends build one gap-free chain that verifies, and a row changed (or removed from the end) by SQL is
	/// found; the offer log refuses update, delete and plain insert; an automatic vacancy never opens twice for one dedupe key; the offer,
	/// wave and unfilled-notice writes are conditional; and the source, channel and sent-since reads stay in their department.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftsSm5VacanciesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "sm5_vacancy_repos_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);
		private static readonly string[] OwnTables =
			{ "VacancyOfferChainCheckpoints", "VacancyOfferEvents", "VacancyOffers", "VacancyCampaigns", "StaffingVacancies" };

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

		private T Repo<T>(Func<IConnectionProvider, SqlConfiguration, IUnitOfWork, QueryFactory, T> create)
		{
			var p = Parts();
			return create(p.Connections, p.Configuration, p.UnitOfWork, p.Queries);
		}

		// A new repository (and connection provider) per call, so parallel writers never share a unit of work.
		private StaffingVacanciesRepository Vacancies() => Repo((a, b, c, d) => new StaffingVacanciesRepository(a, b, c, d));
		private VacancyCampaignsRepository Campaigns() => Repo((a, b, c, d) => new VacancyCampaignsRepository(a, b, c, d));
		private VacancyOffersRepository Offers() => Repo((a, b, c, d) => new VacancyOffersRepository(a, b, c, d));
		private VacancyOfferEventsRepository Log() => Repo((a, b, c, d) => new VacancyOfferEventsRepository(a, b, c, d));
		private VacancyOfferChainCheckpointsRepository Checkpoints() => Repo((a, b, c, d) => new VacancyOfferChainCheckpointsRepository(a, b, c, d));

		// M0463 (SM6 hiring assistant) adds the campaign and offer list, batch and snapshot columns the repositories now read and write.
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

				// Stand-ins for the feature flag tables the migration seeds and cleans (only the columns it uses).
				var identity = IsPostgres ? "serial PRIMARY KEY" : "int IDENTITY(1,1) PRIMARY KEY";
				var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
				var flag = IsPostgres ? "boolean" : "bit";
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlags")} ({Table("FeatureFlagId")} {identity}, {Table("FlagKey")} {text} NOT NULL, {Table("Name")} {text} NOT NULL, " +
					$"{Table("Description")} {(IsPostgres ? "text" : "nvarchar(max)")} NULL, {Table("Category")} {text} NULL, {Table("IsEnabledGlobally")} {flag} NOT NULL)");
				foreach (var dependent in new[] { "FeatureFlagOverrides", "FeatureFlagUsages", "FeatureFlagTargetingRules" })
					await setup.ExecuteAsync($"CREATE TABLE {Table(dependent)} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL)");
				await setup.ExecuteAsync($"CREATE TABLE {Table("FeatureFlagPrerequisites")} ({Table("Id")} {identity}, {Table("FeatureFlagId")} int NOT NULL, {Table("RequiredFeatureFlagId")} int NOT NULL)");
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

		private static StaffingVacancy Vacancy(int departmentId = DepartmentId, string dedupeKey = null, VacancySources source = VacancySources.Manual,
			string sourceId = null, VacancyStatuses status = VacancyStatuses.Open, int startsInHours = 24) => new StaffingVacancy
		{
			DepartmentId = departmentId,
			ShiftId = 30,
			ShiftDayId = 300,
			DepartmentGroupId = 40,
			StartsOnUtc = Now.AddHours(startsInHours),
			EndsOnUtc = Now.AddHours(startsInHours + 24),
			Cause = (int)VacancyCauses.Absence,
			Source = (int)source,
			SourceId = sourceId,
			DedupeKey = dedupeKey,
			ReplacesUserId = "absent",
			Status = (int)status,
			CreatedOn = Now,
			CreatedByUserId = "admin"
		};

		private async Task<StaffingVacancy> AddVacancy(StaffingVacancy vacancy) => await Vacancies().InsertAsync(vacancy, CancellationToken.None);

		private async Task<VacancyCampaign> AddCampaign(StaffingVacancy vacancy) => await Campaigns().InsertAsync(new VacancyCampaign
		{
			DepartmentId = vacancy.DepartmentId,
			StaffingVacancyId = vacancy.StaffingVacancyId,
			Mode = (int)VacancyCampaignModes.FirstValidAccept,
			Status = (int)VacancyCampaignStatuses.Running,
			Channels = (int)(OutreachChannels.Push | OutreachChannels.Sms),
			WaveSize = 5,
			WaveMinutes = 10,
			OfferMinutes = 30,
			CurrentWave = 0,
			NextWaveOnUtc = Now,
			RespectQuietHours = true,
			StartedOn = Now,
			StartedByUserId = "admin"
		}, CancellationToken.None);

		private async Task<VacancyOffer> AddOffer(VacancyCampaign campaign, string userId, int position = 1) => await Offers().InsertAsync(new VacancyOffer
		{
			DepartmentId = campaign.DepartmentId,
			VacancyCampaignId = campaign.VacancyCampaignId,
			StaffingVacancyId = campaign.StaffingVacancyId,
			UserId = userId,
			Wave = 1,
			ListPosition = position,
			Status = (int)VacancyOfferStatuses.Queued,
			Token = VacancyCampaignRules.NewToken()
		}, CancellationToken.None);

		private static VacancyOfferEvent Row(int departmentId, int staffingVacancyId, VacancyOfferActions action, int second, string userId = null) => new VacancyOfferEvent
		{
			DepartmentId = departmentId,
			StaffingVacancyId = staffingVacancyId,
			UserId = userId,
			Action = (int)action,
			ActorUserId = "admin",
			OccurredUtc = Now.AddSeconds(second).AddTicks(1234)
		};

		private static VacancyChainVerdict Verify(int departmentId, IReadOnlyList<VacancyOfferEvent> rows, VacancyOfferChainCheckpoint checkpoint = null) =>
			VacancyCampaignRules.Verify(departmentId, new[] { rows }, checkpoint);

		[Test]
		public async Task Parallel_fills_let_exactly_one_writer_take_the_seat()
		{
			var vacancy = await AddVacancy(Vacancy(status: VacancyStatuses.Offering));

			var users = Enumerable.Range(1, 10).Select(i => "member" + i).ToList();
			var results = await Task.WhenAll(users.Select(u => Task.Run(() =>
				Vacancies().TryFillAsync(DepartmentId, vacancy.StaffingVacancyId, u, (int)VacancyFillMethods.Offer, Now, u))));

			results.Count(r => r).Should().Be(1, "the fill is a conditional Open/Offering to Filled write");
			var winner = users[Array.IndexOf(results, true)];
			var stored = await Vacancies().GetByIdForDepartmentAsync(DepartmentId, vacancy.StaffingVacancyId);
			stored.Status.Should().Be((int)VacancyStatuses.Filled);
			stored.FilledByUserId.Should().Be(winner);
			stored.FilledVia.Should().Be((int)VacancyFillMethods.Offer);
			stored.FilledOn.Should().Be(Now);
			(await Vacancies().TryFillAsync(DepartmentId, vacancy.StaffingVacancyId, "late", (int)VacancyFillMethods.Manual, Now, "admin"))
				.Should().BeFalse("a filled seat is never filled again");

			var other = await AddVacancy(Vacancy());
			(await Vacancies().TryFillAsync(OtherDepartmentId, other.StaffingVacancyId, "member1", (int)VacancyFillMethods.Manual, Now, "admin"))
				.Should().BeFalse("a fill is scoped to the vacancy's department");
			(await Vacancies().TryTransitionAsync(DepartmentId, other.StaffingVacancyId, (int)VacancyStatuses.Offering, (int)VacancyStatuses.Open, null, null, "admin", Now))
				.Should().BeFalse("a transition needs the expected current status");
			(await Vacancies().TryTransitionAsync(DepartmentId, other.StaffingVacancyId, (int)VacancyStatuses.Open, (int)VacancyStatuses.Cancelled, null,
				(int)VacancyReasonCodes.NoLongerNeeded, "admin", Now)).Should().BeTrue();
			var cancelled = await Vacancies().GetByIdForDepartmentAsync(DepartmentId, other.StaffingVacancyId);
			cancelled.Status.Should().Be((int)VacancyStatuses.Cancelled);
			cancelled.ReasonCode.Should().Be((int)VacancyReasonCodes.NoLongerNeeded);
		}

		[Test]
		public async Task Twenty_parallel_appends_build_one_gap_free_chain_that_verifies()
		{
			var vacancy = await AddVacancy(Vacancy());
			var theirs = await AddVacancy(Vacancy(OtherDepartmentId));
			await Log().AppendAsync(Row(OtherDepartmentId, theirs.StaffingVacancyId, VacancyOfferActions.VacancyOpened, 0));

			var appended = await Task.WhenAll(Enumerable.Range(1, 20).Select(i => Task.Run(() =>
				Log().AppendAsync(Row(DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Offered, i, "member" + i)))));

			appended.Select(r => r.Sequence).OrderBy(s => s).Should().Equal(Enumerable.Range(1, 20).Select(i => (long)i));
			var rows = await Log().ReadAsync(DepartmentId, 0, 100);
			rows.Select(r => r.Sequence).Should().Equal(Enumerable.Range(1, 20).Select(i => (long)i), "the department's chain has no gaps and no repeats");
			rows.Should().OnlyContain(r => r.DepartmentId == DepartmentId);

			var verdict = Verify(DepartmentId, rows);
			verdict.IsBroken.Should().BeFalse();
			verdict.TailSequence.Should().Be(20);
			verdict.RowsChecked.Should().Be(20);
			VacancyOfferChain.VerifySegment(rows, DepartmentId, 0, VacancyOfferChain.Genesis, out var tailSequence, out var tailHash).Should().BeNull();
			tailSequence.Should().Be(20);
			tailHash.Should().Be(rows[19].Hash);

			// Paged reads continue from an anchor.
			var first = await Log().ReadAsync(DepartmentId, 0, 7);
			var rest = await Log().ReadAsync(DepartmentId, 7, 100);
			first.Should().HaveCount(7);
			rest.Should().HaveCount(13);
			VacancyCampaignRules.Verify(DepartmentId, new IReadOnlyList<VacancyOfferEvent>[] { first, rest }, null).IsBroken.Should().BeFalse();

			(await Log().GetTailAsync(DepartmentId)).Sequence.Should().Be(20);
			(await Log().GetAtSequenceAsync(DepartmentId, 4)).Hash.Should().Be(rows[3].Hash);
			(await Log().GetForVacancyAsync(DepartmentId, vacancy.StaffingVacancyId)).Should().HaveCount(20);
			(await Log().GetTailAsync(OtherDepartmentId)).Sequence.Should().Be(1, "each department has its own chain");
			(await Log().GetDepartmentIdsAsync()).Should().Equal(DepartmentId, OtherDepartmentId);
		}

		[Test]
		public async Task A_row_changed_or_removed_by_sql_is_detected()
		{
			var vacancy = await AddVacancy(Vacancy());
			for (var i = 1; i <= 5; i++)
				await Log().AppendAsync(Row(DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Offered, i, "member" + i));
			var intact = await Log().ReadAsync(DepartmentId, 0, 100);
			Verify(DepartmentId, intact).IsBroken.Should().BeFalse();
			await Checkpoints().UpsertAsync(new VacancyOfferChainCheckpoint { DepartmentId = DepartmentId, Sequence = 5, Hash = intact[4].Hash, VerifiedOn = Now });
			(await Checkpoints().GetAsync(DepartmentId)).Sequence.Should().Be(5);

			await using (var database = Connect(_connection))
				await database.ExecuteAsync($"UPDATE {Table("VacancyOfferEvents")} SET {Table("ReasonCode")} = 9 WHERE {Table("DepartmentId")} = @DepartmentId AND {Table("Sequence")} = 3",
					new { DepartmentId });
			var changed = Verify(DepartmentId, await Log().ReadAsync(DepartmentId, 0, 100));
			changed.IsBroken.Should().BeTrue();
			changed.BrokenAtSequence.Should().Be(3);

			// Put the row back, then cut the last row off: the checkpoint finds a chain shorter than it.
			await using (var database = Connect(_connection))
			{
				await database.ExecuteAsync($"UPDATE {Table("VacancyOfferEvents")} SET {Table("ReasonCode")} = NULL WHERE {Table("DepartmentId")} = @DepartmentId AND {Table("Sequence")} = 3",
					new { DepartmentId });
				await database.ExecuteAsync($"DELETE FROM {Table("VacancyOfferEvents")} WHERE {Table("DepartmentId")} = @DepartmentId AND {Table("Sequence")} = 5", new { DepartmentId });
			}
			var shortened = await Log().ReadAsync(DepartmentId, 0, 100);
			Verify(DepartmentId, shortened).IsBroken.Should().BeFalse("four intact rows are a valid chain on their own");
			var cut = Verify(DepartmentId, shortened, await Checkpoints().GetAsync(DepartmentId));
			cut.IsBroken.Should().BeTrue();
			cut.BrokenAtSequence.Should().Be(5);

			// The next append re-links at the tail it reads.
			var next = await Log().AppendAsync(Row(DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Correction, 9));
			next.Sequence.Should().Be(5);
			next.PreviousHash.Should().Be(shortened[3].Hash);
		}

		[Test]
		public async Task The_offer_log_refuses_update_delete_and_plain_insert()
		{
			var vacancy = await AddVacancy(Vacancy());
			var row = await Log().AppendAsync(Row(DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.VacancyOpened, 1));

			await FluentActions.Awaiting(async () => await Log().UpdateAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Log().DeleteAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Log().SaveOrUpdateAsync(row, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Log().InsertAsync(Row(DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Correction, 2), CancellationToken.None))
				.Should().ThrowAsync<InvalidOperationException>();
			await FluentActions.Awaiting(async () => await Log().AppendAsync(Row(DepartmentId, 0, VacancyOfferActions.Correction, 2)))
				.Should().ThrowAsync<ArgumentException>("a row needs a vacancy");

			var rows = await Log().ReadAsync(DepartmentId, 0, 100);
			rows.Should().ContainSingle().Which.Hash.Should().Be(row.Hash);
		}

		[Test]
		public async Task The_dedupe_index_refuses_a_second_vacancy_with_the_same_key()
		{
			var key = VacancyCampaignRules.TimeOffKey(11, 300, 40, null);
			var first = await AddVacancy(Vacancy(dedupeKey: key, source: VacancySources.TimeOff, sourceId: "11"));

			await FluentActions.Awaiting(() => AddVacancy(Vacancy(dedupeKey: key, source: VacancySources.TimeOff, sourceId: "11")))
				.Should().ThrowAsync<Exception>("one shortage opens one automatic vacancy");
			await AddVacancy(Vacancy(OtherDepartmentId, dedupeKey: key, source: VacancySources.TimeOff, sourceId: "11"));
			await AddVacancy(Vacancy());
			await AddVacancy(Vacancy());

			(await Vacancies().GetByDedupeKeyAsync(DepartmentId, key)).StaffingVacancyId.Should().Be(first.StaffingVacancyId);
			(await Vacancies().GetForDepartmentAsync(DepartmentId, Now, Now.AddDays(5), openOnly: true)).Should().HaveCount(3, "manual vacancies carry no key and never collide");
		}

		[Test]
		public async Task Offer_sent_marks_and_transitions_are_conditional()
		{
			var vacancy = await AddVacancy(Vacancy(status: VacancyStatuses.Offering));
			var campaign = await AddCampaign(vacancy);
			var offer = await AddOffer(campaign, "Member1");
			var other = await AddOffer(campaign, "member2", 2);

			await FluentActions.Awaiting(() => AddOffer(campaign, "Member1", 3)).Should().ThrowAsync<Exception>("one offer per member per campaign");

			(await Offers().TryMarkSentAsync(DepartmentId, offer.VacancyOfferId, (int)OutreachChannels.Push, Now, Now.AddMinutes(30))).Should().BeTrue();
			(await Offers().TryMarkSentAsync(DepartmentId, offer.VacancyOfferId, (int)OutreachChannels.Sms, Now, Now.AddMinutes(30)))
				.Should().BeFalse("only a queued offer is sent");
			(await Offers().TryMarkSentAsync(OtherDepartmentId, other.VacancyOfferId, (int)OutreachChannels.Push, Now, Now.AddMinutes(30)))
				.Should().BeFalse("a send is scoped to the offer's department");

			var open = await Offers().GetOpenForUserAsync(DepartmentId, "member1", Now.AddMinutes(1));
			open.Select(o => o.VacancyOfferId).Should().Equal(offer.VacancyOfferId);
			(await Offers().GetOpenForUserAsync(DepartmentId, "member1", Now.AddMinutes(31))).Should().BeEmpty("an expired offer is not open");
			(await Offers().GetSentExpiredAsync(Now.AddMinutes(31))).Select(o => o.VacancyOfferId).Should().Equal(offer.VacancyOfferId);
			(await Offers().GetByTokenAsync(offer.Token)).VacancyOfferId.Should().Be(offer.VacancyOfferId);

			// SM6 overtime posting: an offer in Bid status is the member's standing bid (user matched case-insensitively), and is no longer open.
			(await Offers().GetBidsForUserAsync(DepartmentId, "member1")).Should().BeEmpty("a sent offer is not a bid");
			(await Offers().TryTransitionAsync(DepartmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Bid, Now.AddMinutes(1),
				(int)OutreachResponseChannels.Api)).Should().BeTrue();
			(await Offers().GetBidsForUserAsync(DepartmentId, "MEMBER1")).Select(o => o.VacancyOfferId).Should().Equal(offer.VacancyOfferId);
			(await Offers().GetBidsForUserAsync(OtherDepartmentId, "member1")).Should().BeEmpty("bids are scoped to the department");
			(await Offers().GetOpenForUserAsync(DepartmentId, "member1", Now.AddMinutes(1))).Should().BeEmpty("a bid is answered");
			(await Offers().TryTransitionAsync(DepartmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Bid, (int)VacancyOfferStatuses.Sent, Now.AddMinutes(1),
				(int)OutreachResponseChannels.Api)).Should().BeTrue();

			var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
				Offers().TryTransitionAsync(DepartmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Accepted, Now.AddMinutes(2),
					(int)OutreachResponseChannels.Api))));
			answers.Count(a => a).Should().Be(1, "an offer is answered once");
			var accepted = (await Offers().GetForCampaignAsync(DepartmentId, campaign.VacancyCampaignId)).Single(o => o.VacancyOfferId == offer.VacancyOfferId);
			accepted.Status.Should().Be((int)VacancyOfferStatuses.Accepted);
			accepted.RespondedOn.Should().Be(Now.AddMinutes(2));
			accepted.ResponseChannel.Should().Be((int)OutreachResponseChannels.Api);
			accepted.SentOn.Should().Be(Now);
			accepted.ExpiresOn.Should().Be(Now.AddMinutes(30));

			(await Offers().WithdrawOpenAsync(DepartmentId, campaign.VacancyCampaignId, Now)).Should().Be(1, "only the queued offer is still open");
			(await Offers().GetForVacancyAsync(DepartmentId, vacancy.StaffingVacancyId)).Single(o => o.VacancyOfferId == other.VacancyOfferId)
				.Status.Should().Be((int)VacancyOfferStatuses.Withdrawn);
			(await Offers().TryTransitionAsync(DepartmentId, other.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Accepted, Now, null))
				.Should().BeFalse("a withdrawn offer cannot be accepted");
		}

		[Test]
		public async Task A_campaign_wave_is_claimed_once()
		{
			var vacancy = await AddVacancy(Vacancy(status: VacancyStatuses.Offering));
			var campaign = await AddCampaign(vacancy);
			(await Campaigns().GetDueAsync(Now)).Select(c => c.VacancyCampaignId).Should().Equal(campaign.VacancyCampaignId);

			var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
				Campaigns().TryClaimWaveAsync(DepartmentId, campaign.VacancyCampaignId, 0, 1, Now.AddMinutes(10)))));
			claims.Count(c => c).Should().Be(1, "two worker hosts never send the same wave");
			var stored = await Campaigns().GetByIdForDepartmentAsync(DepartmentId, campaign.VacancyCampaignId);
			stored.CurrentWave.Should().Be(1);
			stored.NextWaveOnUtc.Should().Be(Now.AddMinutes(10));
			(await Campaigns().GetDueAsync(Now)).Should().BeEmpty("the next wave is not due yet");

			(await Campaigns().TryEndAsync(DepartmentId, campaign.VacancyCampaignId, (int)VacancyCampaignStatuses.Stopped, "admin",
				(int)VacancyReasonCodes.CoveredAnotherWay, Now)).Should().BeTrue();
			(await Campaigns().TryClaimWaveAsync(DepartmentId, campaign.VacancyCampaignId, 1, 2, null)).Should().BeFalse("a stopped campaign sends no wave");
			(await Campaigns().TryEndAsync(DepartmentId, campaign.VacancyCampaignId, (int)VacancyCampaignStatuses.Filled, "admin", null, Now))
				.Should().BeFalse("a campaign ends once");
			(await Campaigns().GetRunningAsync()).Should().BeEmpty();
		}

		[Test]
		public async Task Source_reads_and_the_unfilled_notice_stay_in_their_department()
		{
			var early = await AddVacancy(Vacancy(dedupeKey: "TO:11:300:40:0", source: VacancySources.TimeOff, sourceId: "11", startsInHours: 10));
			var late = await AddVacancy(Vacancy(dedupeKey: "TO:11:301:40:0", source: VacancySources.TimeOff, sourceId: "11", status: VacancyStatuses.Offering, startsInHours: 30));
			var filled = await AddVacancy(Vacancy(dedupeKey: "TO:12:300:40:0", source: VacancySources.TimeOff, sourceId: "12", status: VacancyStatuses.Filled));
			await AddVacancy(Vacancy(dedupeKey: "AN:5:1", source: VacancySources.Analyzer, sourceId: "5"));
			await AddVacancy(Vacancy(OtherDepartmentId, dedupeKey: "TO:11:300:40:0", source: VacancySources.TimeOff, sourceId: "11"));

			(await Vacancies().GetBySourceAsync(DepartmentId, (int)VacancySources.TimeOff, "11")).Select(v => v.StaffingVacancyId)
				.Should().Equal(early.StaffingVacancyId, late.StaffingVacancyId);
			(await Vacancies().GetBySourceAsync(DepartmentId, (int)VacancySources.TimeOff, "12")).Select(v => v.StaffingVacancyId).Should().Equal(filled.StaffingVacancyId);
			(await Vacancies().GetOpenBySourceAsync(DepartmentId, (int)VacancySources.TimeOff)).Select(v => v.StaffingVacancyId)
				.Should().Equal(new[] { early.StaffingVacancyId, late.StaffingVacancyId }, "open and offering only, soonest first");

			(await Vacancies().TryMarkUnfilledNotifiedAsync(OtherDepartmentId, early.StaffingVacancyId, Now)).Should().BeFalse();
			(await Vacancies().TryMarkUnfilledNotifiedAsync(DepartmentId, early.StaffingVacancyId, Now)).Should().BeTrue();
			(await Vacancies().TryMarkUnfilledNotifiedAsync(DepartmentId, early.StaffingVacancyId, Now.AddHours(1))).Should().BeFalse("the unfilled notice goes once");
			(await Vacancies().GetByIdForDepartmentAsync(DepartmentId, early.StaffingVacancyId)).UnfilledNotifiedOn.Should().Be(Now);
			(await Vacancies().GetOpenStartingBeforeAsync(Now.AddHours(20))).Select(v => v.StaffingVacancyId).Should().Contain(early.StaffingVacancyId)
				.And.NotContain(late.StaffingVacancyId);

			var campaign = await AddCampaign(late);
			var sentEarly = await AddOffer(campaign, "member1");
			var sentLate = await AddOffer(campaign, "member2", 2);
			var queued = await AddOffer(campaign, "member3", 3);
			(await Offers().TryMarkSentAsync(DepartmentId, sentEarly.VacancyOfferId, (int)OutreachChannels.Push, Now.AddHours(-2), Now.AddHours(1))).Should().BeTrue();
			(await Offers().TryMarkSentAsync(DepartmentId, sentLate.VacancyOfferId, (int)OutreachChannels.Push, Now, Now.AddHours(1))).Should().BeTrue();

			(await Offers().SetChannelsSentAsync(DepartmentId, sentLate.VacancyOfferId, (int)(OutreachChannels.Push | OutreachChannels.Voice))).Should().BeTrue();
			(await Offers().SetChannelsSentAsync(OtherDepartmentId, sentLate.VacancyOfferId, (int)OutreachChannels.Email)).Should().BeFalse();
			(await Offers().GetForCampaignAsync(DepartmentId, campaign.VacancyCampaignId)).Single(o => o.VacancyOfferId == sentLate.VacancyOfferId)
				.ChannelsSent.Should().Be((int)(OutreachChannels.Push | OutreachChannels.Voice));

			(await Offers().GetSentSinceAsync(DepartmentId, Now.AddHours(-3))).Select(o => o.VacancyOfferId)
				.Should().Equal(sentEarly.VacancyOfferId, sentLate.VacancyOfferId);
			(await Offers().GetSentSinceAsync(DepartmentId, Now.AddHours(-1))).Select(o => o.VacancyOfferId).Should().Equal(sentLate.VacancyOfferId);
			(await Offers().GetSentSinceAsync(OtherDepartmentId, Now.AddHours(-3))).Should().BeEmpty();
			queued.SentOn.Should().BeNull();
		}
	}
}
