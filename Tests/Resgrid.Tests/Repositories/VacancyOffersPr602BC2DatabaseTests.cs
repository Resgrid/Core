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
	/// PR #602 review (fork BC2), real-database proof on both engines: a posting bid lands only on a sent, unexpired offer of a running campaign
	/// whose bidding has not closed (one statement, so a bid racing the close or the award does not land); an award keeps the bid's time and
	/// channel; one claimed seat per member per batch (the M0463 unique index), released when the fill does not happen; and M0463 takes the
	/// claim column down and back up. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class VacancyOffersPr602BC2DatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "pr602bc2_offers_";
		private const int DepartmentId = 7;
		private const int OtherDepartmentId = 8;
		private static readonly DateTime Now = new DateTime(2026, 12, 8, 14, 0, 0, DateTimeKind.Utc);
		private static readonly string[] OwnTables = { "VacancyOffers", "VacancyCampaigns", "StaffingVacancies" };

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

				// Stand-ins for the feature flag tables the migrations seed and clean (only the columns they touch).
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

		private async Task<(VacancyCampaign Campaign, StaffingVacancy Vacancy)> Posting(DateTime? closes, int status = (int)VacancyCampaignStatuses.Running,
			string batch = null, int departmentId = DepartmentId)
		{
			var vacancy = await Vacancies().InsertAsync(new StaffingVacancy
			{
				DepartmentId = departmentId, ShiftId = 30, StartsOnUtc = Now.AddDays(1), EndsOnUtc = Now.AddDays(1).AddHours(12), Cause = (int)VacancyCauses.Absence,
				Source = (int)VacancySources.Manual, Status = (int)VacancyStatuses.Offering, CreatedOn = Now
			}, CancellationToken.None);
			var campaign = await Campaigns().InsertAsync(new VacancyCampaign
			{
				DepartmentId = departmentId, StaffingVacancyId = vacancy.StaffingVacancyId, Mode = (int)VacancyCampaignModes.Posting, Status = status,
				Channels = (int)OutreachChannels.Push, WaveSize = 1, WaveMinutes = 10, OfferMinutes = 30, StartedOn = Now.AddHours(-1), StartedByUserId = "Admin",
				BatchKey = batch, PostingClosesOnUtc = closes
			}, CancellationToken.None);
			return (campaign, vacancy);
		}

		private async Task<VacancyOffer> Offer(VacancyCampaign campaign, string userId = "member1", int status = (int)VacancyOfferStatuses.Sent, DateTime? expires = null) =>
			await Offers().InsertAsync(new VacancyOffer
			{
				DepartmentId = campaign.DepartmentId, VacancyCampaignId = campaign.VacancyCampaignId, StaffingVacancyId = campaign.StaffingVacancyId, UserId = userId, Wave = 1,
				Status = status, Token = VacancyCampaignRules.NewToken(), SentOn = Now.AddMinutes(-30), ExpiresOn = expires ?? Now.AddMinutes(30), ChannelsSent = 1
			}, CancellationToken.None);

		private async Task<VacancyOffer> Read(VacancyOffer offer) => await Offers().GetByIdAsync(offer.VacancyOfferId);

		[Test]
		public async Task A_bid_lands_on_a_sent_open_offer_with_its_time_and_channel()
		{
			var (campaign, _) = await Posting(Now.AddHours(1));
			var offer = await Offer(campaign);

			(await Offers().TryBidAsync(DepartmentId, offer.VacancyOfferId, campaign.VacancyCampaignId, Now, (int)OutreachResponseChannels.Sms)).Should().BeTrue();
			(await Offers().TryBidAsync(DepartmentId, offer.VacancyOfferId, campaign.VacancyCampaignId, Now.AddMinutes(1), (int)OutreachResponseChannels.Api))
				.Should().BeFalse("a bid lands once");

			var stored = await Read(offer);
			stored.Status.Should().Be((int)VacancyOfferStatuses.Bid);
			stored.RespondedOn.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1));
			stored.ResponseChannel.Should().Be((int)OutreachResponseChannels.Sms);
		}

		[Test]
		public async Task A_bid_does_not_land_after_the_close_on_an_ended_campaign_an_expired_offer_or_across_departments()
		{
			var (closed, _) = await Posting(Now.AddSeconds(-1));
			var afterClose = await Offer(closed);
			var (ended, _) = await Posting(Now.AddHours(1), (int)VacancyCampaignStatuses.Filled);
			var onEnded = await Offer(ended);
			var (open, _) = await Posting(Now.AddHours(1));
			var expired = await Offer(open, expires: Now);
			var queued = await Offer(open, "member2", (int)VacancyOfferStatuses.Queued);
			var other = await Offer(open, "member3");

			(await Offers().TryBidAsync(DepartmentId, afterClose.VacancyOfferId, closed.VacancyCampaignId, Now, null)).Should().BeFalse("bidding closed");
			(await Offers().TryBidAsync(DepartmentId, onEnded.VacancyOfferId, ended.VacancyCampaignId, Now, null)).Should().BeFalse("the campaign ended");
			(await Offers().TryBidAsync(DepartmentId, expired.VacancyOfferId, open.VacancyCampaignId, Now, null)).Should().BeFalse("the offer expired");
			(await Offers().TryBidAsync(DepartmentId, queued.VacancyOfferId, open.VacancyCampaignId, Now, null)).Should().BeFalse("not sent yet");
			(await Offers().TryBidAsync(DepartmentId, other.VacancyOfferId, closed.VacancyCampaignId, Now, null)).Should().BeFalse("another campaign's offer");
			(await Offers().TryBidAsync(OtherDepartmentId, other.VacancyOfferId, open.VacancyCampaignId, Now, null)).Should().BeFalse("another department");

			foreach (var offer in new[] { afterClose, onEnded, expired, other })
				(await Read(offer)).Status.Should().Be((int)VacancyOfferStatuses.Sent);
			(await Read(queued)).Status.Should().Be((int)VacancyOfferStatuses.Queued);
			(await Offers().TryBidAsync(DepartmentId, other.VacancyOfferId, open.VacancyCampaignId, Now, null)).Should().BeTrue("a null channel binds");
		}

		[Test]
		public async Task An_award_keeps_the_bids_time_and_channel_and_a_plain_answer_records_its_own()
		{
			var (campaign, _) = await Posting(Now.AddHours(1));
			var bid = await Offer(campaign);
			var direct = await Offer(campaign, "member2");
			await Offers().TryBidAsync(DepartmentId, bid.VacancyOfferId, campaign.VacancyCampaignId, Now, (int)OutreachResponseChannels.Voice);

			(await Offers().TryTransitionAsync(DepartmentId, bid.VacancyOfferId, (int)VacancyOfferStatuses.Bid, (int)VacancyOfferStatuses.Accepted, Now.AddHours(2), null))
				.Should().BeTrue();
			(await Offers().TryTransitionAsync(DepartmentId, direct.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Declined, Now.AddMinutes(5),
				(int)OutreachResponseChannels.Sms)).Should().BeTrue();

			var awarded = await Read(bid);
			awarded.Status.Should().Be((int)VacancyOfferStatuses.Accepted);
			awarded.RespondedOn.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1), "when the member bid");
			awarded.ResponseChannel.Should().Be((int)OutreachResponseChannels.Voice);
			var declined = await Read(direct);
			declined.RespondedOn.Should().BeCloseTo(Now.AddMinutes(5), TimeSpan.FromMilliseconds(1));
			declined.ResponseChannel.Should().Be((int)OutreachResponseChannels.Sms);
		}

		[Test]
		public async Task One_seat_per_member_per_batch_is_claimed_and_a_released_claim_frees_the_member()
		{
			var (first, _) = await Posting(null, batch: "batch-1");
			var (second, _) = await Posting(null, batch: "batch-1");
			var (otherDepartment, _) = await Posting(null, batch: "batch-1", departmentId: OtherDepartmentId);
			var seat1 = await Offer(first);
			var seat2 = await Offer(second);
			var colleague = await Offer(second, "member2");
			var elsewhere = await Offer(otherDepartment);
			const string Key = "batch-1:member1";

			(await Offers().TryClaimBatchSeatAsync(DepartmentId, seat1.VacancyOfferId, Key)).Should().BeTrue();
			(await Offers().TryClaimBatchSeatAsync(DepartmentId, seat1.VacancyOfferId, Key)).Should().BeTrue("a re-claim of the same seat is a no-op");
			(await Offers().TryClaimBatchSeatAsync(DepartmentId, seat2.VacancyOfferId, Key)).Should().BeFalse("the member already holds a seat of the batch");
			(await Offers().TryClaimBatchSeatAsync(DepartmentId, colleague.VacancyOfferId, "batch-1:member2")).Should().BeTrue("another member's claim");
			(await Offers().TryClaimBatchSeatAsync(OtherDepartmentId, elsewhere.VacancyOfferId, Key)).Should().BeTrue("the claim is per department");
			(await Offers().TryClaimBatchSeatAsync(DepartmentId, seat2.VacancyOfferId, " ")).Should().BeFalse("no key, no claim");

			(await Offers().ReleaseBatchSeatAsync(DepartmentId, seat1.VacancyOfferId)).Should().BeTrue();
			(await Offers().ReleaseBatchSeatAsync(DepartmentId, seat1.VacancyOfferId)).Should().BeFalse("nothing left to release");
			(await Offers().TryClaimBatchSeatAsync(DepartmentId, seat2.VacancyOfferId, Key)).Should().BeTrue("the released claim frees the member's other seat");
		}

		[Test]
		public async Task Parallel_claims_of_two_seats_let_one_through()
		{
			var (first, _) = await Posting(null, batch: "batch-9");
			var (second, _) = await Posting(null, batch: "batch-9");
			var seats = new[] { await Offer(first), await Offer(second) };

			var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
				Task.Run(() => Offers().TryClaimBatchSeatAsync(DepartmentId, seats[i % 2].VacancyOfferId, "batch-9:member1"))));

			await using var database = Connect(_connection);
			(await database.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Table("VacancyOffers")} WHERE {Table("BatchClaimKey")} IS NOT NULL")).Should().Be(1);
			results.Should().Contain(true);
		}

		[Test]
		public async Task M0463_takes_the_claim_column_down_and_back_up()
		{
			async Task<bool> Exists()
			{
				await using var database = Connect(_connection);
				var sql = IsPostgres
					? "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'vacancyoffers' AND column_name = 'batchclaimkey'"
					: "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'VacancyOffers' AND COLUMN_NAME = 'BatchClaimKey'";
				return await database.ExecuteScalarAsync<int>(sql) > 0;
			}

			(await Exists()).Should().BeTrue();
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			try
			{
				runner.MigrateDown(452);
				(await Exists()).Should().BeFalse();
			}
			finally
			{
				runner.MigrateUp();
			}
			(await Exists()).Should().BeTrue();
			var (campaign, _) = await Posting(null, batch: "batch-2");
			var (sibling, _) = await Posting(null, batch: "batch-2");
			var a = await Offer(campaign);
			var b = await Offer(sibling);
			(await Offers().TryClaimBatchSeatAsync(DepartmentId, a.VacancyOfferId, "batch-2:member1")).Should().BeTrue();
			(await Offers().TryClaimBatchSeatAsync(DepartmentId, b.VacancyOfferId, "batch-2:member1")).Should().BeFalse("the unique index is back");
		}
	}
}
