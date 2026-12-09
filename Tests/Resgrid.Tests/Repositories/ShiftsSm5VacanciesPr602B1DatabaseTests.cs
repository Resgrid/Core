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
	/// PR #602 review (fork B1), real-database proof of the SM6 repository writes added for the review: the campaign fill needs the running
	/// campaign that holds the seat and the winning bid in one statement; the holdover fill takes only an expired seat that has not ended; a
	/// Starting campaign is activated or abandoned once and stays out of the worker's reads; the member's batch offers are read directly; and
	/// the batch refusal claim succeeds once under parallel writers.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftsSm5VacanciesPr602B1DatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "sm5_vacancy_b1_";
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

		private async Task<VacancyCampaign> AddCampaign(StaffingVacancy vacancy, VacancyCampaignStatuses status, string batchKey = null) =>
			await Campaigns().InsertAsync(new VacancyCampaign
			{
				DepartmentId = vacancy.DepartmentId,
				StaffingVacancyId = vacancy.StaffingVacancyId,
				Mode = (int)VacancyCampaignModes.Ranked,
				Status = (int)status,
				Channels = (int)(OutreachChannels.Push | OutreachChannels.Sms),
				WaveSize = 1,
				WaveMinutes = 10,
				OfferMinutes = 30,
				BatchKey = batchKey,
				NextWaveOnUtc = Now,
				StartedOn = Now,
				StartedByUserId = "admin"
			}, CancellationToken.None);

		private async Task Hold(StaffingVacancy vacancy, VacancyCampaign campaign)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync($"UPDATE {Table("StaffingVacancies")} SET {Table("VacancyCampaignId")} = {campaign.VacancyCampaignId} " +
			                            $"WHERE {Table("StaffingVacancyId")} = {vacancy.StaffingVacancyId}");
		}

		private async Task<VacancyOffer> Bid(VacancyCampaign campaign, string userId)
		{
			var offer = await AddOffer(campaign, userId);
			(await Offers().TryTransitionAsync(campaign.DepartmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Queued, (int)VacancyOfferStatuses.Bid, Now,
				(int)OutreachResponseChannels.Web)).Should().BeTrue();
			return offer;
		}

		private Task<StaffingVacancy> Seat(StaffingVacancy vacancy) => Vacancies().GetByIdForDepartmentAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId);

		[Test]
		public async Task B1_CR015_the_campaign_fill_needs_the_running_campaign_holding_the_seat_and_the_standing_bid()
		{
			var vacancy = await AddVacancy(Vacancy(status: VacancyStatuses.Offering));
			var campaign = await AddCampaign(vacancy, VacancyCampaignStatuses.Running);
			await Hold(vacancy, campaign);
			var queued = await AddOffer(campaign, "member1");
			var bid = await Bid(campaign, "member2");
			var elsewhere = await AddVacancy(Vacancy(status: VacancyStatuses.Offering, startsInHours: 48));
			var otherCampaign = await AddCampaign(elsewhere, VacancyCampaignStatuses.Running);
			var otherBid = await Bid(otherCampaign, "member3");

			Task<bool> Fill(int campaignId, int offerId, int departmentId = DepartmentId) => Vacancies().TryFillForCampaignAsync(departmentId, vacancy.StaffingVacancyId,
				campaignId, offerId, "member2", (int)VacancyFillMethods.Offer, Now, "admin");

			(await Fill(campaign.VacancyCampaignId, queued.VacancyOfferId)).Should().BeFalse("an offer that is not a standing bid never fills");
			(await Fill(campaign.VacancyCampaignId, otherBid.VacancyOfferId)).Should().BeFalse("the bid must belong to the campaign");
			(await Fill(otherCampaign.VacancyCampaignId, otherBid.VacancyOfferId)).Should().BeFalse("the campaign must hold the seat");
			(await Fill(campaign.VacancyCampaignId, bid.VacancyOfferId, OtherDepartmentId)).Should().BeFalse("the fill is scoped to the department");
			(await Offers().TryTransitionAsync(DepartmentId, bid.VacancyOfferId, (int)VacancyOfferStatuses.Bid, (int)VacancyOfferStatuses.Withdrawn, Now, null))
				.Should().BeTrue();
			(await Fill(campaign.VacancyCampaignId, bid.VacancyOfferId)).Should().BeFalse("a withdrawn bid never fills");
			var second = await Bid(campaign, "member4");
			(await Campaigns().TryEndAsync(DepartmentId, campaign.VacancyCampaignId, (int)VacancyCampaignStatuses.Stopped, "admin",
				(int)VacancyReasonCodes.NoLongerNeeded, Now)).Should().BeTrue();
			(await Fill(campaign.VacancyCampaignId, second.VacancyOfferId)).Should().BeFalse("a stopped campaign never fills");
			(await Seat(vacancy)).Status.Should().Be((int)VacancyStatuses.Offering);

			var live = await AddVacancy(Vacancy(status: VacancyStatuses.Offering, startsInHours: 72));
			var running = await AddCampaign(live, VacancyCampaignStatuses.Running);
			await Hold(live, running);
			var winner = await Bid(running, "Member5");
			(await Vacancies().TryFillForCampaignAsync(DepartmentId, live.StaffingVacancyId, running.VacancyCampaignId, winner.VacancyOfferId, "Member5",
				(int)VacancyFillMethods.Offer, Now, "admin")).Should().BeTrue();
			var filled = await Seat(live);
			filled.Status.Should().Be((int)VacancyStatuses.Filled);
			filled.FilledByUserId.Should().Be("Member5");
			filled.FilledOn.Should().Be(Now);
			(await Vacancies().TryFillForCampaignAsync(DepartmentId, live.StaffingVacancyId, running.VacancyCampaignId, winner.VacancyOfferId, "Member5",
				(int)VacancyFillMethods.Offer, Now, "admin")).Should().BeFalse("a filled seat is never filled again");
		}

		[Test]
		public async Task B1_CR028_a_holdover_fills_only_an_expired_seat_that_has_not_ended()
		{
			var started = await AddVacancy(Vacancy(status: VacancyStatuses.Expired, startsInHours: -2));
			var ended = await AddVacancy(Vacancy(status: VacancyStatuses.Expired, startsInHours: -30));
			var open = await AddVacancy(Vacancy(startsInHours: -1));
			var cancelled = await AddVacancy(Vacancy(status: VacancyStatuses.Cancelled, startsInHours: -1));

			Task<bool> Fill(StaffingVacancy v, int departmentId = DepartmentId) =>
				Vacancies().TryFillHoldoverAsync(departmentId, v.StaffingVacancyId, "member1", (int)VacancyFillMethods.ForcedHire, Now, "admin");

			(await Fill(started, OtherDepartmentId)).Should().BeFalse();
			(await Fill(ended)).Should().BeFalse("the seat has ended");
			(await Fill(open)).Should().BeFalse("an open seat takes the ordinary fill");
			(await Fill(cancelled)).Should().BeFalse();
			(await Fill(started)).Should().BeTrue();
			(await Fill(started)).Should().BeFalse();
			var filled = await Seat(started);
			filled.Status.Should().Be((int)VacancyStatuses.Filled);
			filled.FilledVia.Should().Be((int)VacancyFillMethods.ForcedHire);
			filled.UpdatedByUserId.Should().Be("admin");
		}

		[Test]
		public async Task B1_CR019_a_starting_campaign_is_activated_or_abandoned_once_and_found_when_stalled()
		{
			var first = await AddVacancy(Vacancy(status: VacancyStatuses.Offering));
			var starting = await AddCampaign(first, VacancyCampaignStatuses.Starting);
			var second = await AddVacancy(Vacancy(status: VacancyStatuses.Offering, startsInHours: 48));
			var stalled = await AddCampaign(second, VacancyCampaignStatuses.Starting);
			var third = await AddVacancy(Vacancy(status: VacancyStatuses.Offering, startsInHours: 72));
			await AddCampaign(third, VacancyCampaignStatuses.Running);
			var foreign = await AddVacancy(Vacancy(OtherDepartmentId, status: VacancyStatuses.Offering));
			var foreignStart = await AddCampaign(foreign, VacancyCampaignStatuses.Starting);

			(await Campaigns().GetStartingBeforeAsync(Now)).Should().BeEmpty("a start begun at the cut-off is not stalled yet");
			(await Campaigns().GetStartingBeforeAsync(Now.AddMinutes(1))).Select(c => c.VacancyCampaignId).Should()
				.BeEquivalentTo(new[] { starting.VacancyCampaignId, stalled.VacancyCampaignId, foreignStart.VacancyCampaignId });
			(await Campaigns().GetRunningAsync()).Should().ContainSingle("the worker's own reads never see a start in progress");
			(await Campaigns().GetDueAsync(Now.AddDays(1))).Should().HaveCount(1);

			(await Campaigns().TryActivateAsync(OtherDepartmentId, starting.VacancyCampaignId, null, Now.AddMinutes(1))).Should().BeFalse();
			(await Campaigns().TryActivateAsync(DepartmentId, starting.VacancyCampaignId, null, Now.AddMinutes(1))).Should().BeTrue();
			(await Campaigns().TryActivateAsync(DepartmentId, starting.VacancyCampaignId, null, Now.AddMinutes(2))).Should().BeFalse("only a start activates");
			(await Campaigns().TryAbandonStartAsync(DepartmentId, starting.VacancyCampaignId, "admin", null, Now)).Should().BeFalse("a running campaign is stopped, not abandoned");
			var active = await Campaigns().GetByIdForDepartmentAsync(DepartmentId, starting.VacancyCampaignId);
			active.Status.Should().Be((int)VacancyCampaignStatuses.Running);
			active.NextWaveOnUtc.Should().Be(Now.AddMinutes(1));

			(await Campaigns().TryAbandonStartAsync(DepartmentId, stalled.VacancyCampaignId, null, (int)VacancyReasonCodes.NoLongerNeeded, Now)).Should().BeTrue();
			(await Campaigns().TryAbandonStartAsync(DepartmentId, stalled.VacancyCampaignId, null, null, Now)).Should().BeFalse();
			(await Campaigns().TryActivateAsync(DepartmentId, stalled.VacancyCampaignId, null, Now)).Should().BeFalse("an abandoned start never runs");
			var abandoned = await Campaigns().GetByIdForDepartmentAsync(DepartmentId, stalled.VacancyCampaignId);
			abandoned.Status.Should().Be((int)VacancyCampaignStatuses.Stopped);
			abandoned.EndedOn.Should().Be(Now);
			abandoned.ReasonCode.Should().Be((int)VacancyReasonCodes.NoLongerNeeded);
			abandoned.NextWaveOnUtc.Should().BeNull();
			(await Campaigns().GetStartingBeforeAsync(Now.AddMinutes(1))).Select(c => c.VacancyCampaignId).Should().Equal(foreignStart.VacancyCampaignId);
		}

		[Test]
		public async Task B1_CR024_CR016_the_member_s_batch_offers_are_read_directly_and_a_batch_refusal_is_claimed_once()
		{
			var seats = new List<VacancyCampaign>();
			for (var i = 0; i < 2; i++)
				seats.Add(await AddCampaign(await AddVacancy(Vacancy(status: VacancyStatuses.Offering, startsInHours: 24 + i * 24)), VacancyCampaignStatuses.Running, "batch-1"));
			var otherBatch = await AddCampaign(await AddVacancy(Vacancy(status: VacancyStatuses.Offering, startsInHours: 96)), VacancyCampaignStatuses.Running, "batch-2");
			var foreign = await AddCampaign(await AddVacancy(Vacancy(OtherDepartmentId, status: VacancyStatuses.Offering)), VacancyCampaignStatuses.Running, "batch-1");
			var mine = new List<int>();
			foreach (var campaign in seats)
			{
				mine.Add((await AddOffer(campaign, "Member1")).VacancyOfferId);
				await AddOffer(campaign, "member2");
			}
			await AddOffer(otherBatch, "member1");
			await AddOffer(foreign, "member1");

			(await Offers().GetForBatchUserAsync(DepartmentId, "batch-1", "MEMBER1")).Select(o => o.VacancyOfferId).Should().Equal(mine);
			(await Offers().GetForBatchUserAsync(DepartmentId, "batch-1", "member3")).Should().BeEmpty();
			(await Offers().GetForBatchUserAsync(DepartmentId, null, "member1")).Should().BeEmpty();
			(await Offers().GetForBatchUserAsync(OtherDepartmentId, "batch-1", "member1")).Should().ContainSingle();

			(await Offers().TryClaimBatchRefusalAsync(OtherDepartmentId, mine[0], Now)).Should().BeFalse("the claim is scoped to the department");
			var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => Offers().TryClaimBatchRefusalAsync(DepartmentId, mine[0], Now))));
			claims.Count(c => c).Should().Be(1, "one refusal per member and batch");
			var claimed = (await Offers().GetForCampaignAsync(DepartmentId, seats[0].VacancyCampaignId)).Single(o => o.VacancyOfferId == mine[0]);
			claimed.RefusalChargedOn.Should().Be(Now);
			(await Offers().GetForBatchUserAsync(DepartmentId, "batch-1", "member1")).Count(o => o.RefusalChargedOn.HasValue).Should().Be(1);
		}
	}
}
