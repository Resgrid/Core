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
using Resgrid.Model.Repositories;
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
using Resgrid.Services;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for M0439 on both engines. Duplicates M0315 allowed are merged into the first by Sort: the losers'
	/// POI assignments move to it without doubling one a POI already has (or two losers on one POI), their ids in the
	/// availability lists, destination rules (M0317) and AI destination advice (M0323) become its id, they are deleted, and
	/// other departments are left alone. Names that differ only by an emoji are not duplicates (SQL Server's Name moves off the
	/// database collation, under which "Helipad 🚁" = "Helipad"). The unique index then refuses a second capability of one name
	/// in any casing within a department, and MappingService, whose read missed the row that won, hands that row back: a create
	/// inside an open unit of work (PostgreSQL refuses the re-read until it is rolled back) and an import on its own connection.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class PoiCapabilityNameUniqueIndexDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "poi_capability_names_";

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private string T(string table) => IsPostgres ? table.ToLowerInvariant() : table;

		private IConnectionProvider Connections()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			return connections.Object;
		}

		private PoiCapabilitiesRepository Repository(IConnectionProvider connections, IUnitOfWork unitOfWork)
		{
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			queries[typeof(SelectByDepartmentIdQuery)] = new SelectByDepartmentIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);

			return new PoiCapabilitiesRepository(connections, configuration, unitOfWork, new QueryFactory(list.Object));
		}

		/// <summary>
		/// MappingService over the real repository, except that its first department read comes back empty: the read it made
		/// before another save of the name committed.
		/// </summary>
		private MappingService ServiceWhoseFirstReadMissedTheWinner(PoiCapabilitiesRepository real, IUnitOfWork unitOfWork)
		{
			var reads = 0;
			var repository = new Mock<IPoiCapabilitiesRepository>();
			repository.Setup(r => r.GetAllByDepartmentIdAsync(It.IsAny<int>()))
				.Returns((int departmentId) => Interlocked.Increment(ref reads) == 1
					? Task.FromResult(Enumerable.Empty<PoiCapability>())
					: real.GetAllByDepartmentIdAsync(departmentId));
			repository.Setup(r => r.SaveOrUpdateAsync(It.IsAny<PoiCapability>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Returns((PoiCapability c, CancellationToken token, bool firstLevelOnly) => real.SaveOrUpdateAsync(c, token, firstLevelOnly));

			return new MappingService(Mock.Of<IPoiTypesRepository>(), Mock.Of<IPoisRepository>(), null, null, null, null,
				repository.Object, Mock.Of<IPoiAvailabilitiesRepository>(), unitOfWork: unitOfWork);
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

			await using (var setup = Connect(_connection))
			{
				await setup.OpenAsync();
				// M0323 seeds a PlanAddons row and feature flags; those tables belong to earlier migrations.
				if (IsPostgres)
				{
					await setup.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					// The connection loaded its types before citext existed; without a reload a citext column cannot be read back.
					await ((NpgsqlConnection)setup).ReloadTypesAsync();
					await setup.ExecuteAsync("CREATE TABLE planaddons (planaddonid varchar(36) PRIMARY KEY, addontype int NOT NULL, cost numeric NOT NULL, externalid citext, testexternalid citext);" +
						"CREATE TABLE featureflags (featureflagid serial PRIMARY KEY, flagkey citext NOT NULL, name citext, description citext, category citext, isenabledglobally boolean NOT NULL);" +
						"CREATE TABLE featureflagprerequisites (featureflagid int NOT NULL, requiredfeatureflagid int NOT NULL, requiredvalue citext);" +
						"INSERT INTO featureflags (flagkey, name, isenabledglobally) VALUES ('Ai.Enhanced', 'Enhanced AI', false);");
				}
				else
				{
					await setup.ExecuteAsync("CREATE TABLE [PlanAddons] ([PlanAddonId] nvarchar(36) PRIMARY KEY, [AddonType] int NOT NULL, [Cost] decimal(18,2) NOT NULL, [ExternalId] nvarchar(200), [TestExternalId] nvarchar(200));" +
						"CREATE TABLE [FeatureFlags] ([FeatureFlagId] int IDENTITY PRIMARY KEY, [FlagKey] nvarchar(200) NOT NULL, [Name] nvarchar(200), [Description] nvarchar(max), [Category] nvarchar(100), [IsEnabledGlobally] bit NOT NULL);" +
						"CREATE TABLE [FeatureFlagPrerequisites] ([FeatureFlagId] int NOT NULL, [RequiredFeatureFlagId] int NOT NULL, [RequiredValue] nvarchar(200));" +
						"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [IsEnabledGlobally]) VALUES ('Ai.Enhanced', 'Enhanced AI', 0);");
				}
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres
				? new IMigration[]
				{
					new M0315_AddPoiCapabilitiesAndAvailabilityPg(), new M0317_AddDestinationRulesPg(), new M0323_AddIntakeChannelsAndDedicatedNumbersPg(),
					new M0439_AddPoiCapabilityNameUniqueIndexPg()
				}
				: new IMigration[]
				{
					new M0315_AddPoiCapabilitiesAndAvailability(), new M0317_AddDestinationRules(), new M0323_AddIntakeChannelsAndDedicatedNumbers(),
					new M0439_AddPoiCapabilityNameUniqueIndex()
				});
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer();
				r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			var migrations = _runner.GetRequiredService<IMigrationRunner>();
			migrations.MigrateUp(323);

			// What M0315 let in. Department 7 has "Cath Lab" three times: z-cath (Sort 1) stays, b-cath and c-cath (Sort 5) go.
			// POI 100 has the winner and a loser, POI 101 two losers, POI 102 one loser; department 8's "Cath Lab" is its own.
			// Destination rules and AI advice name losers too: r1 "STEMI requires Cath Lab" through a loser, and prefers the
			// winner as well (the rewrite leaves it required only); r2 prefers a loser; r5 names both losers in other casings.
			await using (var seed = Connect(_connection))
			{
				var now = IsPostgres ? "now()" : "SYSUTCDATETIME()";
				var no = IsPostgres ? "false" : "0";
				await seed.ExecuteAsync($@"INSERT INTO {T("PoiCapabilities")} ({Cols("PoiCapabilityId", "DepartmentId", "Name", "Sort")}) VALUES
						('z-cath', 7, 'Cath Lab', 1), ('b-cath', 7, 'CATH LAB', 5), ('c-cath', 7, 'cath lab', 5),
						('stroke', 7, 'Stroke Center', 2), ('d8-cath', 8, 'Cath Lab', 1);
					INSERT INTO {T("PoiCapabilityAssignments")} ({Cols("PoiCapabilityAssignmentId", "DepartmentId", "PoiId", "PoiCapabilityId")}) VALUES
						('as1', 7, 100, 'z-cath'), ('as2', 7, 100, 'b-cath'), ('as3', 7, 101, 'b-cath'), ('as4', 7, 101, 'c-cath'),
						('as5', 7, 102, 'c-cath'), ('as6', 7, 103, 'stroke'), ('as7', 8, 200, 'd8-cath');
					INSERT INTO {T("PoiAvailabilities")} ({Cols("PoiAvailabilityId", "DepartmentId", "PoiId", "Status", "UnavailableCapabilityIds", "SetOn")}) VALUES
						('av1', 7, 100, 1, 'stroke,B-CATH', {now}), ('av2', 7, 101, 1, 'c-cath, b-cath ,z-cath', {now}),
						('av3', 7, 102, 2, 'stroke', {now}), ('av4', 8, 200, 1, 'd8-cath', {now}), ('av5', 7, 103, 2, NULL, {now});
					INSERT INTO {T("DestinationRules")} ({Cols("DestinationRuleId", "DepartmentId", "Name", "RequiredCapabilityIds", "PreferredCapabilityIds", "CreatedOn")}) VALUES
						('r1', 7, 'STEMI', 'b-cath', 'z-cath,stroke', {now}), ('r2', 7, 'Chest pain', NULL, 'c-cath', {now}),
						('r3', 7, 'Stroke', 'stroke', NULL, {now}), ('r4', 8, 'STEMI', 'd8-cath', NULL, {now}),
						('r5', 7, 'Cardiac arrest', 'C-CATH, stroke', 'B-cath', {now});
					INSERT INTO {T("AiDestinationAdvices")} ({Cols("AiDestinationAdviceId", "DepartmentId", "CallId", "RequiredCapabilityIds", "Confidence", "IsChange", "ReviewTrigger", "State", "CreatedOn")}) VALUES
						('ad1', 7, 1000, 'c-cath,stroke', 0.9, {no}, 0, 0, {now}), ('ad2', 7, 1001, NULL, 0.5, {no}, 0, 0, {now}),
						('ad3', 8, 1002, 'd8-cath', 0.8, {no}, 0, 0, {now});");
			}

			// Department 11: names that differ only by an emoji are different capabilities (SQL Server's database collation calls
			// them all equal, and equal to the plain name); "HELIPAD 🚁" is a real duplicate of "Helipad 🚁" and merges into it.
			await SeedCapabilityAsync("heli", 11, "Helipad", 1);
			await SeedCapabilityAsync("heli-emoji", 11, "Helipad 🚁", 2);
			await SeedCapabilityAsync("fire", 11, "🔥", 3);
			await SeedCapabilityAsync("ambulance", 11, "🚑", 4);
			await SeedCapabilityAsync("heli-emoji-upper", 11, "HELIPAD 🚁", 5);

			migrations.MigrateUp();
		}

		private string Cols(params string[] names) => string.Join(", ", names.Select(T));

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

		private async Task<List<TRow>> QueryAsync<TRow>(string sql, object parameters = null)
		{
			await using var database = Connect(_connection);
			return (await database.QueryAsync<TRow>(sql, parameters)).ToList();
		}

		private string Text(string column) => IsPostgres ? column.ToLowerInvariant() + "::text" : column;

		private async Task SeedCapabilityAsync(string id, int departmentId, string name, int sort)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync($"INSERT INTO {T("PoiCapabilities")} ({Cols("PoiCapabilityId", "DepartmentId", "Name", "Sort")}) VALUES (@Id, @DepartmentId, @Name, @Sort)",
				new { Id = id, DepartmentId = departmentId, Name = name, Sort = sort });
		}

		private Task<List<string>> CapabilityIdsAsync(int departmentId)
		{
			return QueryAsync<string>($"SELECT {Text("PoiCapabilityId")} FROM {T("PoiCapabilities")} WHERE {T("DepartmentId")} = @DepartmentId ORDER BY {T("PoiCapabilityId")}",
				new { DepartmentId = departmentId });
		}

		[Test]
		public async Task Duplicates_are_merged_into_the_first_and_their_assignments_and_availability_follow()
		{
			(await CapabilityIdsAsync(7)).Should().Equal("stroke", "z-cath");
			(await CapabilityIdsAsync(8)).Should().Equal("d8-cath");

			var assignments = await QueryAsync<(int PoiId, string PoiCapabilityId)>(
				$"SELECT {T("PoiId")}, {Text("PoiCapabilityId")} FROM {T("PoiCapabilityAssignments")} ORDER BY {T("PoiId")}");
			assignments.Should().Equal((100, "z-cath"), (101, "z-cath"), (102, "z-cath"), (103, "stroke"), (200, "d8-cath"));

			var availability = await QueryAsync<(string PoiAvailabilityId, string UnavailableCapabilityIds)>(
				$"SELECT {Text("PoiAvailabilityId")}, {Text("UnavailableCapabilityIds")} FROM {T("PoiAvailabilities")} ORDER BY {T("PoiAvailabilityId")}");
			availability.Should().Equal(("av1", "stroke,z-cath"), ("av2", "z-cath"), ("av3", "stroke"), ("av4", "d8-cath"), ("av5", null));
		}

		[Test]
		public async Task Destination_rules_and_ai_advice_name_the_capability_that_stayed()
		{
			var rules = await QueryAsync<(string DestinationRuleId, string RequiredCapabilityIds, string PreferredCapabilityIds)>(
				$"SELECT {Text("DestinationRuleId")}, {Text("RequiredCapabilityIds")}, {Text("PreferredCapabilityIds")} FROM {T("DestinationRules")} ORDER BY {T("DestinationRuleId")}");
			rules.Should().Equal(("r1", "z-cath", "stroke"), ("r2", null, "z-cath"), ("r3", "stroke", null), ("r4", "d8-cath", null),
				("r5", "z-cath,stroke", null));

			var advice = await QueryAsync<(string AiDestinationAdviceId, string RequiredCapabilityIds)>(
				$"SELECT {Text("AiDestinationAdviceId")}, {Text("RequiredCapabilityIds")} FROM {T("AiDestinationAdvices")} ORDER BY {T("AiDestinationAdviceId")}");
			advice.Should().Equal(("ad1", "z-cath,stroke"), ("ad2", null), ("ad3", "d8-cath"));

			// The resolver drops ids the department no longer has; "STEMI requires Cath Lab" keeps its requirement.
			var stemi = new DestinationRule { DestinationRuleId = "r1", DepartmentId = 7, Name = "STEMI", RequiredCapabilityIds = rules[0].RequiredCapabilityIds, PreferredCapabilityIds = rules[0].PreferredCapabilityIds };
			var resolved = DestinationRuleResolver.Resolve(new[] { stemi }, new DestinationContext(), null, await CapabilityIdsAsync(7));
			resolved.RequiredCapabilityIds.Should().Equal("z-cath");
			resolved.PreferredCapabilityIds.Should().Equal("stroke");
		}

		[Test]
		public async Task Names_that_differ_only_by_an_emoji_are_different_capabilities()
		{
			(await CapabilityIdsAsync(11)).Should().Equal("ambulance", "fire", "heli", "heli-emoji");
			(await QueryAsync<string>($"SELECT {Text("Name")} FROM {T("PoiCapabilities")} WHERE {T("PoiCapabilityId")} = 'heli-emoji'"))
				.Should().Equal("Helipad 🚁");

			await SeedCapabilityAsync("d12-plain", 12, "Helipad", 1);
			await SeedCapabilityAsync("d12-helicopter", 12, "Helipad 🚁", 2);
			await SeedCapabilityAsync("d12-fire", 12, "🔥", 3);
			await SeedCapabilityAsync("d12-ambulance", 12, "🚑", 4);

			Func<Task> again = () => SeedCapabilityAsync("d12-upper", 12, "HELIPAD 🚁", 5);
			await again.Should().ThrowAsync<DbException>("the index still folds case");
			(await CapabilityIdsAsync(12)).Should().HaveCount(4);

			if (!IsPostgres)
				(await QueryAsync<string>("SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID('PoiCapabilities') AND name = 'Name'"))
					.Should().Equal("Latin1_General_100_CI_AS_SC");
		}

		[Test]
		public async Task The_index_refuses_a_second_capability_of_a_name_in_any_casing_but_not_in_another_department()
		{
			await SeedCapabilityAsync("helipad", 9, "Helipad", 1);

			Func<Task> again = () => SeedCapabilityAsync("helipad-2", 9, "HELIPAD", 2);

			var thrown = (await again.Should().ThrowAsync<DbException>()).Which;
			if (IsPostgres)
				((PostgresException)thrown).SqlState.Should().Be("23505");
			else
				((SqlException)thrown).Number.Should().BeOneOf(2601, 2627);

			await SeedCapabilityAsync("helipad-10", 10, "Helipad", 1);
			(await CapabilityIdsAsync(10)).Should().Equal("helipad-10");
		}

		[Test]
		public async Task A_create_that_missed_the_winner_gets_it_even_inside_an_open_unit_of_work()
		{
			await SeedCapabilityAsync("theirs-burn", 20, "Burn Center", 1);
			var connections = Connections();
			using var unitOfWork = new UnitOfWork(connections);
			var service = ServiceWhoseFirstReadMissedTheWinner(Repository(connections, unitOfWork), unitOfWork);

			// A write already in flight in this scope: the insert runs in its transaction, which the violation fails on PostgreSQL.
			unitOfWork.CreateOrGetConnection();
			var saved = await service.SavePoiCapabilityAsync(new PoiCapability { DepartmentId = 20, Name = "burn center" });

			saved.PoiCapabilityId.Should().Be("theirs-burn");
			saved.Name.Should().Be("Burn Center");
			unitOfWork.Transaction.Should().BeNull("the failed transaction was rolled back before the read");
			(await CapabilityIdsAsync(20)).Should().Equal("theirs-burn");
		}

		[Test]
		public async Task An_import_that_missed_the_winner_uses_it_and_adds_the_rest()
		{
			await SeedCapabilityAsync("theirs-helipad", 21, "Helipad", 1);
			var connections = Connections();
			using var unitOfWork = new UnitOfWork(connections);
			var service = ServiceWhoseFirstReadMissedTheWinner(Repository(connections, unitOfWork), unitOfWork);

			var result = await service.GetOrAddPoiCapabilitiesByNameAsync(21, new[] { "HELIPAD", "Night Landing" });

			result.Select(x => x.Name).Should().Equal("Helipad", "Night Landing");
			result[0].PoiCapabilityId.Should().Be("theirs-helipad");
			(await CapabilityIdsAsync(21)).Should().HaveCount(2).And.Contain("theirs-helipad").And.Contain(result[1].PoiCapabilityId);
		}
	}
}
