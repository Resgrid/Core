using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using FluentMigrator.Runner;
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
using Resgrid.Repositories.DataRepository.Queries.ActionLogs;
using Resgrid.Repositories.DataRepository.Queries.Calendar;
using Resgrid.Repositories.DataRepository.Queries.Calls;
using Resgrid.Repositories.DataRepository.Queries.Departments;
using Resgrid.Repositories.DataRepository.Queries.Logs;
using Resgrid.Repositories.DataRepository.Queries.Messages;
using Resgrid.Repositories.DataRepository.Queries.ResourceOrders;
using Resgrid.Repositories.DataRepository.Queries.ScheduledTasks;
using Resgrid.Repositories.DataRepository.Queries.Units;
using Resgrid.Repositories.DataRepository.Queries.UserProfiles;
using Resgrid.Repositories.DataRepository.Queries.UserStates;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// The reads that answer with a newest row (member statuses, staffing, unit states), the sign-in department lookup and
	/// the set-based reads that replaced whole-table ones, on both engines after the whole migration chain. Set
	/// RESGRID_ADP_POSTGRES_TEST_CONNECTION / RESGRID_ADP_SQLSERVER_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(true), TestFixture(false), NonParallelizable]
	public sealed class LatestRowQueriesDatabaseTests(bool postgres)
	{
		private const string Prefix = "latest_rows_";
		private const int FormerDepartment = 900, CurrentDepartment = 901, DefaultDepartment = 902;
		private const string Mover = "11111111-1111-1111-1111-111111111111";
		private const string Manager = "22222222-2222-2222-2222-222222222222";
		private const string Leaver = "33333333-3333-3333-3333-333333333333";

		private DatabaseTypes _previousType;
		private string _previousConnection, _server, _database, _connection;
		private SqlConfiguration _sql;

		private DbConnection Connect(string connection) => postgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		[OneTimeSetUp]
		public async Task Migrate_and_seed_an_isolated_database()
		{
			_server = Environment.GetEnvironmentVariable(postgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(_server))
				Assert.Ignore("Set the isolated database test connection.");
			if (postgres)
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

			_previousType = DataConfig.DatabaseType;
			_previousConnection = DataConfig.CoreConnectionString;
			DataConfig.DatabaseType = postgres ? DatabaseTypes.Postgres : DatabaseTypes.SqlServer;
			_sql = postgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();

			_database = Prefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_server))
				await master.ExecuteAsync("CREATE DATABASE " + _database);
			_connection = postgres
				? new NpgsqlConnectionStringBuilder(_server) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_server) { InitialCatalog = _database }.ConnectionString;
			DataConfig.CoreConnectionString = _connection;

			using (var services = new ServiceCollection().AddFluentMigratorCore()
				.ConfigureRunner(r =>
				{
					if (postgres) r.AddPostgres11_0().WithGlobalConnectionString(_connection).ScanIn(typeof(M0001_InitialMigrationPg).Assembly).For.All();
					else r.AddSqlServer().WithGlobalConnectionString(_connection).ScanIn(typeof(M0001_InitialMigration).Assembly).For.All();
				})
				.BuildServiceProvider(false))
			using (var scope = services.CreateScope())
				scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();

			await using var database = Connect(_connection);
			await database.OpenAsync();
			// The pool loaded its types before M0001 created citext.
			if (database is NpgsqlConnection npgsql)
				await npgsql.ReloadTypesAsync();
			await SeedAsync(database);
		}

		[OneTimeTearDown]
		public async Task Remove_only_this_fixture_database()
		{
			if (_database == null)
				return;
			DataConfig.DatabaseType = _previousType;
			DataConfig.CoreConnectionString = _previousConnection;
			NpgsqlConnection.ClearAllPools();
			SqlConnection.ClearAllPools();
			await using var master = Connect(_server);
			await master.ExecuteAsync(postgres
				? $"DROP DATABASE IF EXISTS {_database} WITH (FORCE)"
				: $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]");
		}

		/// <summary>Inserts a row with the given columns and a placeholder in every other required column that has no default.</summary>
		private async Task InsertAsync(DbConnection database, string table, object values)
		{
			var row = values.GetType().GetProperties().ToDictionary(p => p.Name, p => p.GetValue(values), StringComparer.OrdinalIgnoreCase);
			var columns = (await database.QueryAsync<(string Name, string Type, bool Required, bool IsIdentity)>(postgres
				? @"SELECT column_name::text, data_type::text, is_nullable = 'NO' AND column_default IS NULL AND is_identity = 'NO', is_identity = 'YES'
					FROM information_schema.columns WHERE table_schema = 'public' AND table_name = lower(@Table)"
				: @"SELECT c.name, TYPE_NAME(c.system_type_id),
						CAST(CASE WHEN c.is_nullable = 0 AND c.default_object_id = 0 AND c.is_identity = 0 AND c.is_computed = 0 THEN 1 ELSE 0 END AS bit), c.is_identity
					FROM sys.columns c WHERE c.object_id = OBJECT_ID('dbo.' + @Table)", new { Table = table })).ToList();
			columns.Should().NotBeEmpty(table + " exists");

			var parameters = new DynamicParameters();
			var expressions = new List<(string Column, string Value)>();
			foreach (var (name, value) in row)
			{
				parameters.Add(name, value);
				expressions.Add((postgres ? name.ToLowerInvariant() : name, "@" + name));
			}
			foreach (var column in columns.Where(c => c.Required && !row.ContainsKey(c.Name)))
			{
				expressions.Add((column.Name, column.Type switch
				{
					"boolean" => "false",
					"bit" or "smallint" or "tinyint" or "int" or "integer" or "bigint" or "numeric" or "decimal" or "money" or "float" or "real" or "double precision" => "0",
					"timestamp without time zone" or "timestamp with time zone" or "date" or "datetime" or "datetime2" => "'2026-10-08T00:00:00'",
					"json" or "jsonb" => "'{}'",
					"bytea" => "''::bytea",
					"varbinary" => "0x",
					_ => "'" + Guid.NewGuid() + "'"
				}));
			}

			string Quote(string name) => postgres ? "\"" + name + "\"" : "[" + name + "]";
			var target = postgres ? table.ToLowerInvariant() : "[dbo].[" + table + "]";
			var insert = $"INSERT INTO {target} ({string.Join(", ", expressions.Select(e => Quote(e.Column)))}) VALUES ({string.Join(", ", expressions.Select(e => e.Value))})";
			if (!postgres && columns.Any(c => c.IsIdentity && row.ContainsKey(c.Name)))
				insert = $"SET IDENTITY_INSERT {target} ON; {insert}; SET IDENTITY_INSERT {target} OFF;";
			await database.ExecuteAsync(insert, parameters);
		}

		private async Task SeedAsync(DbConnection database)
		{
			foreach (var (id, name) in new[] { (Mover, "mover"), (Manager, "manager"), (Leaver, "leaver") })
				await InsertAsync(database, "AspNetUsers", new { Id = id, UserName = name, Email = name + "@example.com" });
			foreach (var id in new[] { FormerDepartment, CurrentDepartment, DefaultDepartment })
				await InsertAsync(database, "Departments", new { DepartmentId = id, Name = "Department " + id, ManagingUserId = Manager, ShowWelcome = false });

			async Task Member(int id, int department, string user, bool active, bool isDefault, bool deleted = false, bool hidden = false, string sso = null) =>
				await InsertAsync(database, "DepartmentMembers", new
				{
					DepartmentMemberId = id, DepartmentId = department, UserId = user, IsActive = active, IsDefault = isDefault, IsDeleted = deleted,
					IsDisabled = false, IsHidden = hidden, IsAdmin = false, ExternalSsoId = sso
				});
			// The mover was removed from 900 with the flags still set, keeps 902 as default and works in 901.
			await Member(1001, FormerDepartment, Mover, active: true, isDefault: true, deleted: true);
			await Member(1002, DefaultDepartment, Mover, active: false, isDefault: true);
			await Member(1003, CurrentDepartment, Mover, active: true, isDefault: false, sso: "subject-1");
			await Member(1004, FormerDepartment, Manager, active: true, isDefault: true);
			await Member(1005, CurrentDepartment, Manager, active: true, isDefault: false, hidden: true, sso: "  ");
			await Member(1006, CurrentDepartment, Leaver, active: true, isDefault: true, deleted: true);

			var now = DateTime.UtcNow;
			async Task Status(int id, string user, double hoursAgo) =>
				await InsertAsync(database, "ActionLogs", new { ActionLogId = id, UserId = user, DepartmentId = CurrentDepartment, ActionTypeId = id, Timestamp = now.AddHours(-hoursAgo) });
			await Status(1, Mover, 30);
			await Status(2, Mover, 20);
			await Status(3, Manager, 30);
			await Status(4, Manager, 20);
			await Status(5, Leaver, 1);

			async Task Staffing(int id, string user, double hoursAgo) =>
				await InsertAsync(database, "UserStates", new { UserStateId = id, UserId = user, DepartmentId = CurrentDepartment, State = 1, Timestamp = now.AddHours(-hoursAgo) });
			await Staffing(1, Mover, 30);
			await Staffing(2, Mover, 20);
			await Staffing(3, Manager, 24 * 200);

			async Task Unit(int id, int department, bool deleted = false) =>
				await InsertAsync(database, "Units", new { UnitId = id, DepartmentId = department, Name = "Unit " + id, IsDeleted = deleted });
			await Unit(1, CurrentDepartment);
			await Unit(2, CurrentDepartment);
			await Unit(3, CurrentDepartment, deleted: true);
			await Unit(4, CurrentDepartment);
			await Unit(5, FormerDepartment);

			async Task State(int id, int unit, double hoursAgo) =>
				await InsertAsync(database, "UnitStates", new { UnitStateId = id, UnitId = unit, State = id, Timestamp = now.AddHours(-hoursAgo) });
			await State(10, 1, 5);
			await State(11, 1, 4);
			await State(12, 1, 3);
			await State(13, 1, 2);
			await State(20, 2, 1);
			await State(30, 3, 1);
			await State(50, 5, 1);

			async Task Call(int id, int state, DateTime loggedOn, bool timers = false, bool deleted = false) =>
				await InsertAsync(database, "Calls", new
				{
					CallId = id, DepartmentId = CurrentDepartment, ReportingUserId = Manager, Name = "Call " + id, NatureOfCall = "Test", LoggedOn = loggedOn,
					State = state, IsDeleted = deleted, CheckInTimersEnabled = timers
				});
			await Call(1, 1, new DateTime(2025, 12, 31, 23, 59, 59));
			await Call(2, 1, new DateTime(2026, 1, 1));
			await Call(3, 1, new DateTime(2026, 12, 31, 23, 59, 59));
			await Call(4, 1, new DateTime(2027, 1, 1));
			await Call(5, 0, new DateTime(2026, 6, 1), timers: true);
			await Call(6, 0, new DateTime(2026, 6, 1), timers: true, deleted: true);
			await Call(7, 0, new DateTime(2026, 6, 1));
			await Call(8, 1, new DateTime(2025, 6, 1), timers: true);

			await InsertAsync(database, "POITypes", new { PoiTypeId = 1, DepartmentId = CurrentDepartment, Name = "Hospital", IsDestination = true });
			await InsertAsync(database, "POITypes", new { PoiTypeId = 2, DepartmentId = FormerDepartment, Name = "Other", IsDestination = true });
			await InsertAsync(database, "Pois", new { PoiId = 1, PoiTypeId = 1 });
			await InsertAsync(database, "Pois", new { PoiId = 2, PoiTypeId = 1 });
			await InsertAsync(database, "Pois", new { PoiId = 3, PoiTypeId = 2 });

			await InsertAsync(database, "ProcessLogs", new { ProcessLogId = 1, Type = (int)ProcessLogTypes.ShiftDayStarting, SourceId = 7 });
			await InsertAsync(database, "ProcessLogs", new { ProcessLogId = 2, Type = (int)ProcessLogTypes.ShiftDayNotifier, SourceId = 7 });
			await InsertAsync(database, "ProcessLogs", new { ProcessLogId = 3, Type = (int)ProcessLogTypes.ShiftDayStarting, SourceId = 8 });

			await InsertAsync(database, "RoutePlans", new { RoutePlanId = "plan-1", DepartmentId = CurrentDepartment, Name = "North", AddedById = Manager, IsDeleted = false });
			await InsertAsync(database, "RoutePlans", new { RoutePlanId = "plan-2", DepartmentId = FormerDepartment, Name = "South", AddedById = Manager, IsDeleted = false });
			foreach (var (id, plan, deleted) in new[] { ("s1", "plan-1", false), ("s2", "plan-1", false), ("s3", "plan-1", true), ("s4", "plan-2", false) })
				await InsertAsync(database, "RouteStops", new { RouteStopId = id, RoutePlanId = plan, Name = id, IsDeleted = deleted });
		}

		private QueryFactory Queries()
		{
			var list = new ConcurrentDictionary<Type, IQuery>();
			foreach (var query in new IQuery[]
			{
				new SelectLastActionLogsForDepartmentQuery(_sql), new SelectLastActionLogsForDepartmentIncHiddenQuery(_sql),
				new SelectDepartmentByUsernameQuery(_sql), new SelectDepartmentByUserIdQuery(_sql),
				new SelectLastUnitStateByUnitIdQuery(_sql), new SelectLastUnitStateByUnitIdTimeQuery(_sql), new SelectLastUnitStatesByDidQuery(_sql),
				new SelectLatestUserStatesByDidQuery(_sql), new SelectAllClosedCallsByDidYearQuery(_sql), new SelectProfilesByIdsQuery(_sql),
				new SelectAllUpcomingOrRecurringReportTasksQuery(_sql), new SelectAllOpenNonDVisibleOrdersQuery(_sql),
				new SelectLogAttachmentByLogIdQuery(_sql), new DeleteCalendarItemQuery(_sql), new UpdateRecievedMessagesAsReadQuery(_sql)
			})
				list[query.GetType()] = query;
			var queryList = new Mock<IQueryList>();
			queryList.Setup(l => l.RetrieveQueryList()).Returns(list);
			return new QueryFactory(queryList.Object);
		}

		private IConnectionProvider Connections()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			return connections.Object;
		}

		private DepartmentsRepository Departments() => new(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());
		private UnitStatesRepository UnitStates() => new(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());
		private CallsRepository Calls() => new(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

		[Test]
		public async Task Sign_in_opens_the_active_department_and_never_one_the_user_was_removed_from()
		{
			var department = await Departments().GetDepartmentForUserByUsernameAsync("mover");

			department.DepartmentId.Should().Be(CurrentDepartment);
			department.Members.Select(m => m.UserId).Should().BeEquivalentTo(new[] { Mover, Manager }, "the member list stays filled, without removed people");
		}

		[Test]
		public async Task A_user_removed_from_every_department_has_none()
		{
			(await Departments().GetDepartmentForUserByUsernameAsync("leaver")).Should().BeNull();
			(await Departments().GetDepartmentForUserByUserIdAsync(Leaver)).Should().BeNull();
		}

		[Test]
		public async Task Department_by_user_id_prefers_the_active_membership_over_the_default_one()
		{
			(await Departments().GetDepartmentForUserByUserIdAsync(Mover)).DepartmentId.Should().Be(CurrentDepartment);
		}

		[TestCase(false, new[] { 2 })]
		[TestCase(true, new[] { 2, 4 })]
		public async Task Department_statuses_are_only_each_members_newest(bool includeHidden, int[] expected)
		{
			var logs = new ActionLogsRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

			var newest = (await logs.GetLastActionLogsForDepartmentAsync(CurrentDepartment, true, DateTime.UtcNow.AddHours(-1), includeHidden)).ToList();

			newest.Select(l => l.ActionLogId).Should().BeEquivalentTo(expected);
			newest.Should().OnlyContain(l => l.User != null && l.User.Id == l.UserId);
			(await logs.GetLastActionLogsForDepartmentAsync(CurrentDepartment, false, DateTime.UtcNow.AddHours(-1), includeHidden))
				.Should().BeEmpty("with auto-available on, older statuses are out of the window");
		}

		[Test]
		public async Task Department_staffing_is_each_members_newest_inside_the_window()
		{
			var states = new UserStatesRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

			(await states.GetLatestUserStatesByDepartmentIdAsync(CurrentDepartment)).Select(s => s.UserStateId).Should().Equal(2);
		}

		[Test]
		public async Task Department_unit_states_are_the_newest_of_each_live_unit()
		{
			var states = (await UnitStates().GetLatestUnitStatesForDepartmentAsync(CurrentDepartment)).ToList();

			states.Select(s => (s.UnitId, s.UnitStateId, s.Unit.Name)).Should().BeEquivalentTo(new[] { (1, 13, "Unit 1"), (2, 20, "Unit 2") });
		}

		[Test]
		public async Task A_units_last_state_is_its_newest_with_the_unit()
		{
			var state = await UnitStates().GetLastUnitStateByUnitIdAsync(1);

			state.UnitStateId.Should().Be(13);
			state.UnitId.Should().Be(1);
			state.Unit.Name.Should().Be("Unit 1");
			(await UnitStates().GetLastUnitStateByUnitIdAsync(4)).Should().BeNull();
		}

		[Test]
		public async Task The_state_before_another_is_the_one_right_before_it()
		{
			(await UnitStates().GetLastUnitStateBeforeIdAsync(1, 12)).UnitStateId.Should().Be(11, "not the first, and never a later one");
			(await UnitStates().GetLastUnitStateBeforeIdAsync(1, 10)).Should().BeNull();
		}

		[Test]
		public async Task Closed_calls_of_a_year_include_its_first_and_last_moment_only()
		{
			(await Calls().GetAllClosedCallsByDepartmentYearAsync(CurrentDepartment, "2026")).Select(c => c.CallId).Should().Equal(3, 2);
		}

		[Test]
		public async Task Only_open_calls_with_check_in_timers_are_listed_for_the_par_worker()
		{
			(await Calls().GetOpenCallIdsWithCheckInTimersAsync(CancellationToken.None)).Should().Equal((CurrentDepartment, 5));
		}

		[Test]
		public async Task Pois_by_id_stay_inside_the_department_and_carry_their_type()
		{
			var pois = await new PoisRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries()).GetByIdsAsync(CurrentDepartment, new[] { 1, 3, 99 });

			pois.Select(p => (p.PoiId, p.PoiTypeId, p.Type.Name)).Should().Equal((1, 1, "Hospital"));
		}

		[Test]
		public async Task Process_logs_are_read_by_type_and_source()
		{
			var logs = await new ProcessLogRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries())
				.GetByTypeAndSourcesAsync(ProcessLogTypes.ShiftDayStarting, new[] { 7, 9 });

			logs.Select(l => l.ProcessLogId).Should().Equal(1);
		}

		[Test]
		public async Task Sso_managed_members_are_read_for_the_department()
		{
			var links = new UserExternalIdentityLinksRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

			(await links.GetSsoManagedUserIdsAsync(CurrentDepartment)).Should().Equal(new[] { Mover }, "a blank SSO id is none");
			(await links.GetSsoManagedUserIdsAsync(DefaultDepartment)).Should().Equal(new[] { Mover }, "an SSO id on any live membership counts");
		}

		[Test]
		public async Task Route_stops_are_counted_per_plan_of_the_department()
		{
			(await new RouteStopsRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries()).GetStopCountsByDepartmentIdAsync(CurrentDepartment))
				.Should().Equal(("plan-1", 2));
		}

		[Test]
		public async Task Route_schedules_are_read_for_the_department_only()
		{
			await WithDatabaseAsync(async d =>
			{
				await InsertAsync(d, "RouteSchedules", new { RouteScheduleId = "rs-1", RoutePlanId = "plan-1" });
				await InsertAsync(d, "RouteSchedules", new { RouteScheduleId = "rs-2", RoutePlanId = "plan-2" });
			});

			(await new RouteSchedulesRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries()).GetSchedulesByDepartmentIdAsync(CurrentDepartment))
				.Select(s => s.RouteScheduleId).Should().Equal("rs-1");
		}

		[Test]
		public async Task Report_tasks_still_to_come_are_the_recurring_ones_and_recent_or_future_dates()
		{
			async Task Report(int id, ScheduleTypes schedule, DateTime? date) =>
				await WithDatabaseAsync(d => InsertAsync(d, "ScheduledTasks", new
				{
					ScheduledTaskId = id, UserId = Manager, DepartmentId = CurrentDepartment, ScheduleType = (int)schedule, SpecifcDate = date, Active = true,
					TaskType = (int)TaskTypes.ReportDelivery
				}));
			await Report(1, ScheduleTypes.Weekly, null);
			await Report(2, ScheduleTypes.Weekly, DateTime.UtcNow.AddDays(-90));
			await Report(3, ScheduleTypes.SpecifcDateTime, DateTime.UtcNow.AddHours(-12));
			await Report(4, ScheduleTypes.SpecifcDateTime, DateTime.UtcNow.AddDays(-3));
			await Report(5, ScheduleTypes.SpecifcDateTime, DateTime.UtcNow.AddDays(3));

			(await new ScheduledTasksRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries()).GetAllUpcomingOrRecurringReportDeliveryTasksAsync())
				.Select(t => t.ScheduledTaskId).Should().BeEquivalentTo(new[] { 1, 2, 3, 5 });
		}

		[Test]
		public async Task A_resource_order_item_nobody_filled_yet_is_still_listed()
		{
			await WithDatabaseAsync(async d =>
			{
				await InsertAsync(d, "ResourceOrders", new { ResourceOrderId = 1, DepartmentId = CurrentDepartment, NeededBy = DateTime.UtcNow.AddDays(2), Visibility = 0 });
				await InsertAsync(d, "ResourceOrderItems", new { ResourceOrderItemId = 1, ResourceOrderId = 1, Resource = "Engine" });
				await InsertAsync(d, "ResourceOrderItems", new { ResourceOrderItemId = 2, ResourceOrderId = 1, Resource = "Tender" });
				await InsertAsync(d, "ResourceOrderFills", new { ResourceOrderFillId = 1, ResourceOrderItemId = 1, DepartmentId = FormerDepartment });
			});
			var orders = new ResourceOrdersRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries(), null, null, null);

			await using var database = Connect(_connection);
			(await database.QueryAsync<int>(new SelectItemsByResourceOrderIdQuery(_sql).GetQuery(), new { ResourceOrderId = 1 })).Should().BeEquivalentTo(new[] { 1, 2 });
			(await orders.GetAllNonDepartmentOpenVisibleOrdersAsync(FormerDepartment)).Select(o => o.ResourceOrderId).Should().Equal(1);
			(await orders.GetAllNonDepartmentOpenVisibleOrdersAsync(CurrentDepartment)).Should().BeEmpty("a department's own orders are listed apart");
		}

		/// <summary>
		/// Each engine checks every configured statement against the real schema without running it: PREPARE on PostgreSQL
		/// (tables, columns and types), a NOEXEC compile on SQL Server (tables and columns).
		/// </summary>
		[Test]
		public async Task Every_configured_query_is_valid_against_the_real_schema()
		{
			var broken = new List<string>();
			var checkedStatements = 0;
			await using var database = Connect(_connection);
			await database.OpenAsync();
			if (!postgres)
				await database.ExecuteAsync("SET NOEXEC ON");

			foreach (var type in typeof(SelectProfilesByIdsQuery).Assembly.GetTypes()
				.Where(t => t.IsClass && !t.IsAbstract && (typeof(ISelectQuery).IsAssignableFrom(t) || typeof(IDeleteQuery).IsAssignableFrom(t))).OrderBy(t => t.Name))
			{
				string sql;
				try
				{
					var query = Activator.CreateInstance(type, _sql);
					sql = query is ISelectQuery select ? select.GetQuery() : ((IDeleteQuery)query).GetQuery();
				}
				catch (NotImplementedException) { continue; } // written per entity, exercised by every repository test
				if (string.IsNullOrWhiteSpace(sql))
				{
					broken.Add(type.Name + ": no statement");
					continue;
				}

				// The repositories write these whole numbers into the text themselves.
				sql = sql.Replace("%MESSAGEIDS%", "1", StringComparison.OrdinalIgnoreCase).Replace("%UNITID%", "1", StringComparison.OrdinalIgnoreCase);
				// A lone list parameter is one Dapper expands.
				sql = Regex.Replace(sql, @"\bIN\s*(\(\s*@(?<n>\w+)\s*\)|@(?<n>\w+))", postgres ? "= ANY(@${n})" : "IN (@${n})", RegexOptions.IgnoreCase);
				foreach (var statement in postgres ? sql.Split(';').Where(s => !string.IsNullOrWhiteSpace(s)) : new[] { sql })
				{
					var names = Regex.Matches(statement, @"@(\w+)").Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
					try
					{
						await using var command = database.CreateCommand();
						command.CommandText = postgres
							? $"PREPARE check_{checkedStatements} AS " + Regex.Replace(statement, @"@(\w+)", m => "$" + (names.FindIndex(n => n.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) + 1))
							: string.Concat(names.Select(n => $"DECLARE @{n} {(Regex.IsMatch(statement, $@"\b(TOP|OFFSET|NEXT)\s*\(?\s*@{n}\b", RegexOptions.IgnoreCase) ? "int" : "nvarchar(4000)")};")) + statement;
						await command.ExecuteNonQueryAsync();
						checkedStatements++;
					}
					// 42P18: a parameter's type cannot be told from the text alone; the driver sends it.
					catch (PostgresException e) when (e.SqlState == "42P18") { }
					catch (DbException e) { broken.Add($"{type.Name}: {e.Message}"); }
				}
			}

			string.Join(Environment.NewLine, broken).Should().BeEmpty();
			checkedStatements.Should().BeGreaterThan(300);
		}

		[Test]
		public async Task Files_attached_to_a_log_are_listed_without_their_bytes()
		{
			await WithDatabaseAsync(async d =>
			{
				foreach (var id in new[] { 1, 2 })
					await InsertAsync(d, "Logs", new { LogId = id, DepartmentId = CurrentDepartment, LoggedByUserId = Manager });
				await InsertAsync(d, "LogAttachments", new { LogAttachmentId = 1, LogId = 1, FileName = "scene.jpg", Type = "image/jpeg", UserId = Manager, Data = new byte[] { 1, 2 }, Size = 2 });
				await InsertAsync(d, "LogAttachments", new { LogAttachmentId = 2, LogId = 2, FileName = "other.pdf", Type = "application/pdf", UserId = Manager, Data = new byte[] { 3 }, Size = 1 });
			});

			var listed = (await new LogAttachmentRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries()).GetAttachmentsByLogIdAsync(1)).ToList();

			listed.Select(a => (a.LogAttachmentId, a.FileName, a.Type, a.UserId, a.Size)).Should().Equal((1, "scene.jpg", "image/jpeg", Manager, 2));
			listed.Single().Data.Should().BeNull();
		}

		[Test]
		public async Task Deleting_a_calendar_entry_takes_its_recurrences_and_no_other()
		{
			await WithDatabaseAsync(async d =>
			{
				await InsertAsync(d, "CalendarItems", new { CalendarItemId = 1, DepartmentId = CurrentDepartment, Title = "Drill" });
				await InsertAsync(d, "CalendarItems", new { CalendarItemId = 2, DepartmentId = CurrentDepartment, Title = "Drill", RecurrenceId = "1" });
				await InsertAsync(d, "CalendarItems", new { CalendarItemId = 3, DepartmentId = CurrentDepartment, Title = "Meeting", RecurrenceId = "11" });
			});

			(await new CalendarItemsRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries()).DeleteCalendarItemAndRecurrencesAsync(1, CancellationToken.None)).Should().BeTrue();

			await WithDatabaseAsync(async d => (await d.QueryAsync<int>("SELECT CalendarItemId FROM CalendarItems")).Should().Equal(3));
		}

		[Test]
		public async Task Messages_are_marked_by_whole_number_ids_only()
		{
			var messages = new MessageRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

			await FluentActions.Awaiting(() => messages.UpdateRecievedMessagesAsDeletedAsync(Mover, new List<string> { "1) OR (1=1" })).Should().ThrowAsync<FormatException>();
			await FluentActions.Awaiting(() => messages.UpdateRecievedMessagesAsReadAsync(Mover, new List<string> { "1", "0) OR (1=1" })).Should().ThrowAsync<FormatException>();
			(await messages.UpdateRecievedMessagesAsReadAsync(Mover, new List<string> { "1", "2" })).Should().BeTrue();
		}

		// ---- writes and lookups that decide on their own row ----

		private async Task WithDatabaseAsync(Func<DbConnection, Task> work)
		{
			await using var database = Connect(_connection);
			await database.OpenAsync();
			await work(database);
		}

		[Test]
		public async Task Profiles_by_id_treat_a_hostile_id_as_a_value()
		{
			await WithDatabaseAsync(async d =>
			{
				await InsertAsync(d, "UserProfiles", new { UserId = Mover, FirstName = "Mo", LastName = "Ver" });
				await InsertAsync(d, "UserProfiles", new { UserId = Manager, FirstName = "Man", LastName = "Ager" });
			});
			var profiles = new UserProfilesRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

			(await profiles.GetSelectedUserProfilesAsync(new List<string> { Mover.ToUpperInvariant() })).Select(p => p.UserId).Should().Equal(Mover);
			(await profiles.GetSelectedUserProfilesAsync(new List<string> { "x') OR ('1'='1" })).Should().BeEmpty();
			(await profiles.GetSelectedUserProfilesAsync(Enumerable.Range(0, 2500).Select(i => "none-" + i).Append(Manager).ToList()))
				.Select(p => p.UserId).Should().Equal(new[] { Manager }, "a long list is read in parts");
		}

		[Test]
		public async Task A_payment_event_is_taken_over_once_and_only_when_it_failed_or_was_abandoned()
		{
			var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
			async Task Event(string id, PaymentEventOutcomes outcome, DateTime received, DateTime? processed) =>
				await WithDatabaseAsync(d => InsertAsync(d, "PaymentConnectEvents", new
				{
					PaymentConnectEventId = id, Provider = 1, ExternalEventId = id, Outcome = (int)outcome, ReceivedOn = received, ProcessedOn = processed
				}));
			await Event("failed", PaymentEventOutcomes.Failed, now.AddMinutes(-1), now.AddMinutes(-1));
			await Event("abandoned", PaymentEventOutcomes.Ignored, now.AddMinutes(-30), null);
			await Event("running", PaymentEventOutcomes.Ignored, now.AddMinutes(-1), null);
			await Event("ignored", PaymentEventOutcomes.Ignored, now.AddMinutes(-30), now.AddMinutes(-30));
			var events = new PaymentProviderEventRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

			foreach (var (id, taken) in new[] { ("failed", true), ("failed", false), ("abandoned", true), ("abandoned", false), ("running", false), ("ignored", false) })
				(await events.TryReclaimAsync(id, now, now.AddMinutes(-10))).Should().Be(taken, id);
		}

		[Test]
		public async Task An_invoice_turns_overdue_only_while_it_is_still_unpaid_and_due()
		{
			var due = new DateTime(2026, 12, 1);
			async Task Invoice(string id, int number, InvoiceStatus status) =>
				await WithDatabaseAsync(d => InsertAsync(d, "Invoices", new { InvoiceId = id, InvoiceNumber = number, DepartmentId = CurrentDepartment, Status = (int)status, DueOn = due, IsDeleted = false }));
			await Invoice("sent", 1, InvoiceStatus.Sent);
			await Invoice("paid", 2, InvoiceStatus.Paid);
			var invoices = new InvoiceRepository(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

			(await invoices.GetOverdueCandidatesAsync(due.AddDays(1), null, null, 10)).Select(i => i.InvoiceId).Should().Equal("sent");
			(await invoices.GetOverdueCandidatesAsync(due.AddDays(1), due, "sent", 10)).Should().BeEmpty("the page starts after that invoice");
			(await invoices.GetOverdueCandidatesAsync(due.AddDays(1), due, "a", 10)).Select(i => i.InvoiceId).Should().Equal("sent");
			(await invoices.GetOverdueCandidatesAsync(due.AddDays(1), due.AddDays(-1), "z", 10)).Select(i => i.InvoiceId).Should().Equal("sent");
			(await invoices.MarkOverdueAsync("sent", FormerDepartment, due.AddDays(1), due.AddDays(2))).Should().BeFalse("another department's invoice");
			(await invoices.MarkOverdueAsync("sent", CurrentDepartment, due, due.AddDays(2))).Should().BeFalse("not past its due date");
			(await invoices.MarkOverdueAsync("sent", CurrentDepartment, due.AddDays(1), due.AddDays(2))).Should().BeTrue();
			(await invoices.MarkOverdueAsync("sent", CurrentDepartment, due.AddDays(1), due.AddDays(2))).Should().BeFalse("already overdue");
			(await invoices.MarkOverdueAsync("paid", CurrentDepartment, due.AddDays(1), due.AddDays(2))).Should().BeFalse("a payment is never overwritten");
		}

		[Test]
		public async Task Seats_of_one_class_are_handed_out_one_at_a_time()
		{
			LmsClassSessionsRepository Sessions() => new(Connections(), _sql, Mock.Of<IUnitOfWork>(), Queries());

			var first = await Sessions().AcquireSeatLockAsync(CurrentDepartment, 7);
			first.Should().NotBeNull();
			await using (var other = await Sessions().AcquireSeatLockAsync(CurrentDepartment, 8))
				other.Should().NotBeNull("another class is not held up");

			var second = Sessions().AcquireSeatLockAsync(CurrentDepartment, 7);
			(await Task.WhenAny(second, Task.Delay(700))).Should().NotBe(second, "the first one still holds the class");

			await first.DisposeAsync();
			await using var held = await second.WaitAsync(TimeSpan.FromSeconds(10));
			held.Should().NotBeNull();
		}
	}
}
