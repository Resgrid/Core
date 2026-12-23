using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Moq;
using Npgsql;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Calls;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for the open-dispatch queries behind status attribution, the unit working call (ActiveCallId) and
	/// the auto-close on both engines: a scheduled call the unit or person is listed on only counts once it has gone out or its
	/// dispatch time has passed (PR #546 review). Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION /
	/// RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class OpenCallDispatchQueriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "open_call_dispatches_";
		private const int DepartmentId = 7;
		private const int UnitId = 10;
		private const string UserId = "user-1";
		private DatabaseTypes _previous;
		private string _master, _connection, _database;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private CallsRepository CallsRepository()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(SelectActiveCallsCountDispatchedToUserQuery)] = new SelectActiveCallsCountDispatchedToUserQuery(configuration);
			queries[typeof(SelectActiveCallIdsDispatchedToUserQuery)] = new SelectActiveCallIdsDispatchedToUserQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);

			return new CallsRepository(connections.Object, configuration, Mock.Of<IUnitOfWork>(), new QueryFactory(list.Object));
		}

		private (CallDispatchUnitRepository Units, CallDispatchesRepository People) Repositories()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));

			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(SelectOpenCallUnitDispatchesForUnitQuery)] = new SelectOpenCallUnitDispatchesForUnitQuery(configuration);
			queries[typeof(SelectOpenCallUnitDispatchesForDepartmentQuery)] = new SelectOpenCallUnitDispatchesForDepartmentQuery(configuration);
			queries[typeof(SelectOpenCallDispatchesForUserQuery)] = new SelectOpenCallDispatchesForUserQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			var factory = new QueryFactory(list.Object);

			return (new CallDispatchUnitRepository(connections.Object, configuration, Mock.Of<IUnitOfWork>(), factory),
				new CallDispatchesRepository(connections.Object, configuration, Mock.Of<IUnitOfWork>(), factory));
		}

		[OneTimeSetUp]
		public async Task Create_isolated_database()
		{
			_master = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(_master)) Assert.Ignore("Set a test connection to run real database checks.");

			if (IsPostgres) AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

			_previous = DataConfig.DatabaseType;
			DataConfig.DatabaseType = type;
			_database = Prefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master))
				await master.ExecuteAsync("CREATE DATABASE " + _database);
			_connection = IsPostgres
				? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;

			// Minimal stand-ins for the tables the three queries read, including M0316's release columns and table (a released unit
			// or person is no longer on the call).
			await using var database = Connect(_connection);
			await database.OpenAsync();
			await database.ExecuteAsync(IsPostgres
				? @"CREATE EXTENSION IF NOT EXISTS citext;
					CREATE TABLE calls (callid int PRIMARY KEY, departmentid int NOT NULL, state int NOT NULL, dispatchon timestamp NULL,
						hasbeendispatched boolean NULL, isdeleted boolean NOT NULL DEFAULT false);
					CREATE TABLE calldispatchunits (calldispatchunitid serial PRIMARY KEY, callid int NOT NULL, unitid int NOT NULL,
						dispatchcount int NOT NULL DEFAULT 1, lastdispatchedon timestamp NULL, dispatchedon timestamp NOT NULL,
						releasedon timestamp NULL, releasedbyuserid citext NULL);
					CREATE TABLE callpersonnelreleases (callpersonnelreleaseid varchar(36) PRIMARY KEY, departmentid int NOT NULL, callid int NOT NULL,
						userid citext NOT NULL, releasedon timestamp NOT NULL, releasedbyuserid citext NULL);
					CREATE TABLE calldispatches (calldispatchid serial PRIMARY KEY, callid int NOT NULL, userid citext NOT NULL,
						dispatchedon timestamp NOT NULL, lastdispatchedon timestamp NULL);
					CREATE TABLE calldispatchgroups (calldispatchgroupid serial PRIMARY KEY, callid int NOT NULL, departmentgroupid int NOT NULL,
						dispatchedon timestamp NOT NULL, lastdispatchedon timestamp NULL);
					CREATE TABLE departmentgroupmembers (departmentgroupmemberid serial PRIMARY KEY, departmentgroupid int NOT NULL, userid citext NOT NULL, departmentid int NULL);
					CREATE TABLE calldispatchroles (calldispatchroleid serial PRIMARY KEY, callid int NOT NULL, roleid int NOT NULL,
						dispatchedon timestamp NOT NULL, lastdispatchedon timestamp NULL);
					CREATE TABLE personnelroleusers (personnelroleuserid serial PRIMARY KEY, personnelroleid int NOT NULL, userid citext NOT NULL, departmentid int NULL);
					CREATE TABLE unitactiveroles (unitactiveroleid serial PRIMARY KEY, unitid int NOT NULL, userid citext NOT NULL);"
				: @"CREATE TABLE Calls (CallId int PRIMARY KEY, DepartmentId int NOT NULL, State int NOT NULL, DispatchOn datetime2 NULL,
						HasBeenDispatched bit NULL, IsDeleted bit NOT NULL DEFAULT 0);
					CREATE TABLE CallDispatchUnits (CallDispatchUnitId int IDENTITY PRIMARY KEY, CallId int NOT NULL, UnitId int NOT NULL,
						DispatchCount int NOT NULL DEFAULT 1, LastDispatchedOn datetime2 NULL, DispatchedOn datetime2 NOT NULL,
						ReleasedOn datetime2 NULL, ReleasedByUserId nvarchar(128) NULL);
					CREATE TABLE CallPersonnelReleases (CallPersonnelReleaseId nvarchar(36) PRIMARY KEY, DepartmentId int NOT NULL, CallId int NOT NULL,
						UserId nvarchar(128) NOT NULL, ReleasedOn datetime2 NOT NULL, ReleasedByUserId nvarchar(128) NULL);
					CREATE TABLE CallDispatches (CallDispatchId int IDENTITY PRIMARY KEY, CallId int NOT NULL, UserId nvarchar(128) NOT NULL,
						DispatchedOn datetime2 NOT NULL, LastDispatchedOn datetime2 NULL);
					CREATE TABLE CallDispatchGroups (CallDispatchGroupId int IDENTITY PRIMARY KEY, CallId int NOT NULL, DepartmentGroupId int NOT NULL,
						DispatchedOn datetime2 NOT NULL, LastDispatchedOn datetime2 NULL);
					CREATE TABLE DepartmentGroupMembers (DepartmentGroupMemberId int IDENTITY PRIMARY KEY, DepartmentGroupId int NOT NULL, UserId nvarchar(128) NOT NULL, DepartmentId int NULL);
					CREATE TABLE CallDispatchRoles (CallDispatchRoleId int IDENTITY PRIMARY KEY, CallId int NOT NULL, RoleId int NOT NULL,
						DispatchedOn datetime2 NOT NULL, LastDispatchedOn datetime2 NULL);
					CREATE TABLE PersonnelRoleUsers (PersonnelRoleUserId int IDENTITY PRIMARY KEY, PersonnelRoleId int NOT NULL, UserId nvarchar(128) NOT NULL, DepartmentId int NULL);
					CREATE TABLE UnitActiveRoles (UnitActiveRoleId int IDENTITY PRIMARY KEY, UnitId int NOT NULL, UserId nvarchar(128) NOT NULL);");

			// The connection loaded its types before citext existed; without a reload a citext parameter cannot be sent.
			if (database is NpgsqlConnection npgsql)
				await npgsql.ReloadTypesAsync();
		}

		[OneTimeTearDown]
		public async Task Remove_only_this_fixture_database()
		{
			if (_database == null) return;
			DataConfig.DatabaseType = _previous;
			if (!_database.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(Prefix.Length), "N", out _))
				throw new InvalidOperationException("Unexpected test database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private async Task SeedCallAsync(int callId, CallStates state, DateTime? dispatchOn, bool? hasBeenDispatched, bool deleted = false)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(IsPostgres
				? @"INSERT INTO calls (callid, departmentid, state, dispatchon, hasbeendispatched, isdeleted) VALUES (@CallId, @DepartmentId, @State, @DispatchOn, @HasBeenDispatched, @Deleted);
					INSERT INTO calldispatchunits (callid, unitid, dispatchedon) VALUES (@CallId, @UnitId, @DispatchedOn);
					INSERT INTO calldispatches (callid, userid, dispatchedon) VALUES (@CallId, @UserId, @DispatchedOn);"
				: @"INSERT INTO Calls (CallId, DepartmentId, State, DispatchOn, HasBeenDispatched, IsDeleted) VALUES (@CallId, @DepartmentId, @State, @DispatchOn, @HasBeenDispatched, @Deleted);
					INSERT INTO CallDispatchUnits (CallId, UnitId, DispatchedOn) VALUES (@CallId, @UnitId, @DispatchedOn);
					INSERT INTO CallDispatches (CallId, UserId, DispatchedOn) VALUES (@CallId, @UserId, @DispatchedOn);",
				new
				{
					CallId = callId, DepartmentId, State = (int)state, DispatchOn = dispatchOn, HasBeenDispatched = hasBeenDispatched, Deleted = deleted,
					UnitId, DispatchedOn = DateTime.UtcNow.AddMinutes(-30), UserId
				});
		}

		[Test]
		public async Task a_scheduled_call_counts_only_once_it_has_gone_out_or_is_due()
		{
			var now = DateTime.UtcNow;
			await SeedCallAsync(1, CallStates.Active, null, null);                       // an ordinary call
			await SeedCallAsync(2, CallStates.Active, now.AddHours(1), false);           // scheduled, not yet sent
			await SeedCallAsync(3, CallStates.Active, now.AddMinutes(-1), false);        // due, the worker has not sent it yet
			await SeedCallAsync(4, CallStates.Active, now.AddHours(1), true);            // sent early (Dispatch Now)
			await SeedCallAsync(5, CallStates.Closed, null, null);                       // closed
			await SeedCallAsync(6, CallStates.Pending, null, null);                      // pending
			await SeedCallAsync(7, CallStates.Active, null, null, deleted: true);        // deleted

			var (units, people) = Repositories();

			(await units.GetOpenCallUnitDispatchesForUnitAsync(DepartmentId, UnitId)).Select(x => x.CallId).Should().BeEquivalentTo(new[] { 1, 3, 4 });
			(await units.GetOpenCallUnitDispatchesForDepartmentAsync(DepartmentId)).Select(x => x.CallId).Should().BeEquivalentTo(new[] { 1, 3, 4 });
			(await people.GetOpenCallDispatchesForUserAsync(DepartmentId, UserId)).Select(x => x.CallId).Should().BeEquivalentTo(new[] { 1, 3, 4 });
		}

		// M0316: a unit stood down from a call (ReleasedOn) and a person released from it (CallPersonnelReleases) are no longer
		// working it, so neither open list offers that call for them; another person on the same call still gets it.
		[Test]
		public async Task a_released_unit_or_person_is_no_longer_on_the_open_call()
		{
			const int ReleaseDepartmentId = 9, StillOnCallId = 30, ReleasedCallId = 31;
			const string OtherUserId = "user-2";
			var now = DateTime.UtcNow;
			await using (var database = Connect(_connection))
			{
				await database.ExecuteAsync(IsPostgres
					? @"INSERT INTO calls (callid, departmentid, state, dispatchon, hasbeendispatched, isdeleted) VALUES (@StillOn, @DepartmentId, 0, NULL, NULL, false), (@Released, @DepartmentId, 0, NULL, NULL, false);
						INSERT INTO calldispatchunits (callid, unitid, dispatchedon) VALUES (@StillOn, @UnitId, @Dispatched);
						INSERT INTO calldispatchunits (callid, unitid, dispatchedon, releasedon, releasedbyuserid) VALUES (@Released, @UnitId, @Dispatched, @ReleasedOn, @OtherUserId);
						INSERT INTO calldispatches (callid, userid, dispatchedon) VALUES (@StillOn, @UserId, @Dispatched), (@Released, @UserId, @Dispatched), (@Released, @OtherUserId, @Dispatched);
						INSERT INTO callpersonnelreleases (callpersonnelreleaseid, departmentid, callid, userid, releasedon, releasedbyuserid) VALUES (@ReleaseId, @DepartmentId, @Released, @UserId, @ReleasedOn, @OtherUserId);"
					: @"INSERT INTO Calls (CallId, DepartmentId, State, DispatchOn, HasBeenDispatched, IsDeleted) VALUES (@StillOn, @DepartmentId, 0, NULL, NULL, 0), (@Released, @DepartmentId, 0, NULL, NULL, 0);
						INSERT INTO CallDispatchUnits (CallId, UnitId, DispatchedOn) VALUES (@StillOn, @UnitId, @Dispatched);
						INSERT INTO CallDispatchUnits (CallId, UnitId, DispatchedOn, ReleasedOn, ReleasedByUserId) VALUES (@Released, @UnitId, @Dispatched, @ReleasedOn, @OtherUserId);
						INSERT INTO CallDispatches (CallId, UserId, DispatchedOn) VALUES (@StillOn, @UserId, @Dispatched), (@Released, @UserId, @Dispatched), (@Released, @OtherUserId, @Dispatched);
						INSERT INTO CallPersonnelReleases (CallPersonnelReleaseId, DepartmentId, CallId, UserId, ReleasedOn, ReleasedByUserId) VALUES (@ReleaseId, @DepartmentId, @Released, @UserId, @ReleasedOn, @OtherUserId);",
					new
					{
						StillOn = StillOnCallId, Released = ReleasedCallId, DepartmentId = ReleaseDepartmentId, UnitId, UserId, OtherUserId,
						Dispatched = now.AddMinutes(-30), ReleasedOn = now.AddMinutes(-5), ReleaseId = Guid.NewGuid().ToString("D")
					});
			}

			var (units, people) = Repositories();

			(await units.GetOpenCallUnitDispatchesForUnitAsync(ReleaseDepartmentId, UnitId)).Select(x => x.CallId).Should().BeEquivalentTo(new[] { StillOnCallId });
			(await units.GetOpenCallUnitDispatchesForDepartmentAsync(ReleaseDepartmentId)).Select(x => x.CallId).Should().BeEquivalentTo(new[] { StillOnCallId });
			(await people.GetOpenCallDispatchesForUserAsync(ReleaseDepartmentId, UserId)).Select(x => x.CallId).Should().BeEquivalentTo(new[] { StillOnCallId });
			(await people.GetOpenCallDispatchesForUserAsync(ReleaseDepartmentId, OtherUserId)).Select(x => x.CallId).Should().BeEquivalentTo(new[] { ReleasedCallId });
		}

		// The calls the Dispatch page and the home dashboard highlight for a member, and the "calls I'm on" badge count.
		[Test]
		public async Task a_member_is_on_the_calls_that_reached_them_by_name_group_role_or_unit_seat()
		{
			const int MemberDepartmentId = 11, SeatUnitId = 77;
			const string Member = "user-9";
			var now = DateTime.UtcNow;
			var f = IsPostgres ? "false" : "0";
			await using (var database = Connect(_connection))
			{
				// 40 by name, 41 by group, 42 by role, 43 by unit seat, 44 someone else's, 45 released from, 46 unit released, 47 scheduled for later.
				await database.ExecuteAsync($@"INSERT INTO Calls (CallId, DepartmentId, State, DispatchOn, HasBeenDispatched, IsDeleted) VALUES
							(40, @Dept, 0, NULL, NULL, {f}), (41, @Dept, 0, NULL, NULL, {f}), (42, @Dept, 0, NULL, NULL, {f}), (43, @Dept, 0, NULL, NULL, {f}),
							(44, @Dept, 0, NULL, NULL, {f}), (45, @Dept, 0, NULL, NULL, {f}), (46, @Dept, 0, NULL, NULL, {f}), (47, @Dept, 0, @Later, NULL, {f});
						INSERT INTO CallDispatches (CallId, UserId, DispatchedOn) VALUES (40, @Member, @Now), (44, 'someone-else', @Now), (45, @Member, @Now), (47, @Member, @Now);
						INSERT INTO CallDispatchGroups (CallId, DepartmentGroupId, DispatchedOn) VALUES (40, 61, @Now), (41, 61, @Now);
						INSERT INTO DepartmentGroupMembers (DepartmentGroupId, UserId, DepartmentId) VALUES (61, @Member, @Dept);
						INSERT INTO CallDispatchRoles (CallId, RoleId, DispatchedOn) VALUES (42, 62, @Now);
						INSERT INTO PersonnelRoleUsers (PersonnelRoleId, UserId, DepartmentId) VALUES (62, @Member, @Dept);
						INSERT INTO CallDispatchUnits (CallId, UnitId, DispatchedOn, ReleasedOn) VALUES (43, @Unit, @Now, NULL), (46, @Unit, @Now, @Now);
						INSERT INTO UnitActiveRoles (UnitId, UserId) VALUES (@Unit, @Member);
						INSERT INTO CallPersonnelReleases (CallPersonnelReleaseId, DepartmentId, CallId, UserId, ReleasedOn) VALUES (@ReleaseId, @Dept, 45, @Member, @Now);",
					new { Dept = MemberDepartmentId, Member, Unit = SeatUnitId, Now = now, Later = now.AddHours(1), ReleaseId = Guid.NewGuid().ToString("D") });
			}

			var calls = CallsRepository();

			(await calls.GetActiveCallIdsDispatchedToUserAsync(MemberDepartmentId, Member, 0)).Should().BeEquivalentTo(new[] { 40, 41, 42, 43 }, "each once, however many ways it reached them");
			(await calls.GetActiveCallsCountDispatchedToUserAsync(MemberDepartmentId, Member, 0)).Should().Be(4, "the badge counts the calls the lists highlight");
			(await calls.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, Member, 0)).Should().BeEmpty("another department's calls are not theirs");

			// Their status is committed to a call nobody dispatched them to.
			(await calls.GetActiveCallIdsDispatchedToUserAsync(MemberDepartmentId, Member, 44)).Should().BeEquivalentTo(new[] { 40, 41, 42, 43, 44 });
			(await calls.GetActiveCallsCountDispatchedToUserAsync(MemberDepartmentId, Member, 44)).Should().Be(5);
			(await calls.GetActiveCallsCountDispatchedToUserAsync(MemberDepartmentId, Member, 40)).Should().Be(4, "a call they are dispatched to and responding to counts once");
			(await calls.GetActiveCallIdsDispatchedToUserAsync(MemberDepartmentId, Member, 45)).Should().NotContain(45, "a release wins over the status");
			(await calls.GetActiveCallIdsDispatchedToUserAsync(DepartmentId, Member, 44)).Should().BeEmpty("the call is another department's");
		}

		// Write-time attribution compares these times with the person's last clear (PR #546 follow-up).
		[Test]
		public async Task a_person_gets_one_row_per_dispatch_with_its_latest_time()
		{
			const int OtherDepartmentId = 8, CallId = 20, GroupId = 5, RoleId = 9;
			var now = DateTime.UtcNow;
			await using (var database = Connect(_connection))
			{
				await database.ExecuteAsync(IsPostgres
					? @"INSERT INTO calls (callid, departmentid, state, dispatchon, hasbeendispatched, isdeleted) VALUES (@CallId, @DepartmentId, 0, NULL, NULL, false);
						INSERT INTO calldispatches (callid, userid, dispatchedon) VALUES (@CallId, @UserId, @Direct);
						INSERT INTO calldispatchgroups (callid, departmentgroupid, dispatchedon, lastdispatchedon) VALUES (@CallId, @GroupId, @GroupFirst, @GroupAgain);
						INSERT INTO departmentgroupmembers (departmentgroupid, userid) VALUES (@GroupId, @UserId), (@GroupId, 'someone-else');
						INSERT INTO calldispatchroles (callid, roleid, dispatchedon) VALUES (@CallId, @RoleId, @Role);
						INSERT INTO personnelroleusers (personnelroleid, userid) VALUES (@RoleId, @UserId);"
					: @"INSERT INTO Calls (CallId, DepartmentId, State, DispatchOn, HasBeenDispatched, IsDeleted) VALUES (@CallId, @DepartmentId, 0, NULL, NULL, 0);
						INSERT INTO CallDispatches (CallId, UserId, DispatchedOn) VALUES (@CallId, @UserId, @Direct);
						INSERT INTO CallDispatchGroups (CallId, DepartmentGroupId, DispatchedOn, LastDispatchedOn) VALUES (@CallId, @GroupId, @GroupFirst, @GroupAgain);
						INSERT INTO DepartmentGroupMembers (DepartmentGroupId, UserId) VALUES (@GroupId, @UserId), (@GroupId, 'someone-else');
						INSERT INTO CallDispatchRoles (CallId, RoleId, DispatchedOn) VALUES (@CallId, @RoleId, @Role);
						INSERT INTO PersonnelRoleUsers (PersonnelRoleId, UserId) VALUES (@RoleId, @UserId);",
					new
					{
						CallId, DepartmentId = OtherDepartmentId, UserId, GroupId, RoleId, Direct = now.AddMinutes(-30), GroupFirst = now.AddMinutes(-40),
						GroupAgain = now.AddMinutes(-2), Role = now.AddMinutes(-20)
					});
			}

			var (_, people) = Repositories();
			var rows = (await people.GetOpenCallDispatchesForUserAsync(OtherDepartmentId, UserId)).OrderBy(x => x.DispatchedOn).ToList();

			rows.Should().HaveCount(3);
			rows.Should().OnlyContain(x => x.CallId == CallId);
			rows[0].Paged.Should().BeFalse("the direct dispatch");
			rows[0].DispatchedOn.Should().BeCloseTo(now.AddMinutes(-30), TimeSpan.FromSeconds(1));
			rows[1].Paged.Should().BeTrue("the role page");
			rows[1].DispatchedOn.Should().BeCloseTo(now.AddMinutes(-20), TimeSpan.FromSeconds(1));
			rows[2].Paged.Should().BeTrue("the group page, at its redispatch");
			rows[2].DispatchedOn.Should().BeCloseTo(now.AddMinutes(-2), TimeSpan.FromSeconds(1));
		}
	}
}
