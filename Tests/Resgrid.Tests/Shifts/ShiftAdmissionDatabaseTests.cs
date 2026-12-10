using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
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
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Queries.Shifts;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Shifts
{
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftAdmissionDatabaseTests(DatabaseTypes type)
	{
		[TestCase(false)]
		[TestCase(true)]
		public async Task Concurrent_requests_respect_day_capacity_and_member_labor_rules(bool sameMemberOnDifferentDays)
		{
			var pg = type == DatabaseTypes.Postgres;
			var connection = Environment.GetEnvironmentVariable(pg ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrEmpty(connection)) Assert.Ignore("Set a test database connection to exercise admission locking.");
			DbConnection Connect() => pg ? new NpgsqlConnection(connection) : new SqlConnection(connection);
			var schema = "admission_" + Guid.NewGuid().ToString("N");
			var previous = DataConfig.DatabaseType;
			await using var db = Connect();
			await db.OpenAsync();
			await db.ExecuteAsync($"CREATE SCHEMA {schema}");
			try
			{
				DataConfig.DatabaseType = type;
				var identity = pg ? "serial" : "int IDENTITY";
				var flag = pg ? "boolean" : "bit";
				var stamp = pg ? "timestamp" : "datetime2";
				await db.ExecuteAsync($@"
					CREATE TABLE {schema}.ShiftDays (ShiftDayId int PRIMARY KEY, ShiftId int, Day {stamp});
					INSERT INTO {schema}.ShiftDays (ShiftDayId) VALUES (1), (2);
					CREATE TABLE {schema}.Shifts (ShiftId int PRIMARY KEY, DepartmentId int);
					INSERT INTO {schema}.Shifts VALUES (1,1);
					CREATE TABLE {schema}.ShiftSignups (ShiftSignupId {identity} PRIMARY KEY, ShiftId int, UserId varchar(64),
						SignupTimestamp {stamp}, ShiftDay {stamp}, Denied {flag}, DepartmentGroupId int, ApprovalPending {flag},
						AssignedByUserId varchar(64), ReviewedByUserId varchar(64), ReviewedOn {stamp}, ReviewNote varchar(255), Kind int,
						AssignedStartsOnUtc {stamp}, AssignedEndsOnUtc {stamp});");

				SqlConfiguration config = pg ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
				config.SchemaName = schema;
				var queries = new ConcurrentDictionary<Type, IQuery>();
				queries[typeof(InsertQuery)] = new InsertQuery(config);
				queries[typeof(SelectShiftSignupsByDepartmentIdAndDateRangeQuery)] = new SelectShiftSignupsByDepartmentIdAndDateRangeQuery(config);
				var list = new Mock<IQueryList>();
				list.Setup(x => x.RetrieveQueryList()).Returns(queries);
				var provider = new Mock<IConnectionProvider>();
				provider.Setup(x => x.Create()).Returns(Connect);
				var date = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(2), DateTimeKind.Unspecified);
				var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

				async Task<ShiftActionErrors> Claim(int dayId, string user, bool firstRequest)
				{
					using var work = new UnitOfWork(provider.Object);
					var factory = new QueryFactory(list.Object);
					var days = new ShiftDaysRepository(provider.Object, config, work, factory);
					var signups = new ShiftSignupRepository(provider.Object, config, work, factory);
					var roster = new Mock<IRosterService>();
					var shiftDate = date.AddDays(dayId - 1);
					roster.Setup(x => x.GetScheduleForDayAsync(dayId, RosterChecks.None, It.IsAny<CancellationToken>())).Returns(async () =>
					{
						var rows = (await signups.GetShiftSignupsByDepartmentIdAndDateRangeAsync(1, shiftDate, shiftDate.AddDays(1))).ToList();
						if (firstRequest && !sameMemberOnDifferentDays)
						{
							firstRead.SetResult();
							await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
						}
						var group = new ShiftGroup { DepartmentGroupId = 1, Roles = new List<ShiftGroupRole> { new() { PersonnelRoleId = 1, Required = 1 } } };
						return new ShiftDaySchedule
						{
							Shift = new Shift { ShiftId = 1, DepartmentId = 1, Groups = new List<ShiftGroup> { group } },
							Day = new ShiftDay { ShiftDayId = dayId, Day = shiftDate }, Signups = rows,
							Roster = rows.Select(x => new ShiftDayRosterEntry { UserId = x.UserId, DepartmentGroupId = 1 }).ToList()
						};
					});
					var members = new Mock<IDepartmentsService>();
					members.Setup(x => x.GetDepartmentMemberAsync(user, 1, true)).ReturnsAsync(new DepartmentMember { DepartmentId = 1, UserId = user });
					var roles = new Mock<IPersonnelRolesService>();
					roles.Setup(x => x.GetAllRolesForUsersInDepartmentAsync(1)).ReturnsAsync(new[] { "first", "second" }
						.ToDictionary(x => x, x => new List<PersonnelRole> { new() { PersonnelRoleId = 1 } }));
					var labor = new Mock<ILaborRulesService>();
					var service = AdmissionFixture.Create(days, signups, members.Object, Mock.Of<IDepartmentSettingsService>(), roles.Object,
						new Lazy<IRosterService>(() => roster.Object), labor, work);
					if (sameMemberOnDifferentDays)
					{
						labor.Setup(x => x.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), user, null, It.IsAny<CancellationToken>())).Returns(async () =>
						{
							var committed = await signups.GetShiftSignupsByDepartmentIdAndDateRangeAsync(1, date, date.AddDays(2));
							if (firstRequest)
							{
								firstRead.SetResult();
								await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
							}
							return committed.Any(x => string.Equals(x.UserId, user, StringComparison.OrdinalIgnoreCase))
								? new LaborRuleGate { Items = { new LaborRuleGateItem { Outcome = LaborRuleGateOutcomes.Blocked } } }
								: LaborRuleGate.Open;
						});
					}
					return (await service.AdmitAsync(dayId, 1, user, ShiftAdmissionKind.Signup, user, null, default)).Result.Error;
				}

				// A rejected nested assignment must roll back the vacancy claim and suppress its notifications.
				using (var work = new UnitOfWork(provider.Object))
				{
					var days = new ShiftDaysRepository(provider.Object, config, work, new QueryFactory(list.Object));
					var admission = AdmissionFixture.Create(days, null, null, null, null, null, unitOfWork: work);
					var notified = false;
					var filled = await admission.TryFillAsync(new StaffingVacancy { DepartmentId = 1, ShiftDayId = 1 }, "first", async () =>
					{
						await work.Connection.ExecuteAsync($"INSERT INTO {schema}.ShiftDays (ShiftDayId) VALUES (3)", transaction: work.Transaction);
						await admission.AfterCommitAsync(() => { notified = true; return Task.CompletedTask; });
						return false;
					}, default);
					filled.Should().BeFalse();
					notified.Should().BeFalse();
					(await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {schema}.ShiftDays")).Should().Be(2);
				}

				var first = Claim(1, "first", true);
				await Task.WhenAny(first, firstRead.Task).WaitAsync(TimeSpan.FromSeconds(15));
				if (first.IsCompleted) await first;
				var second = sameMemberOnDifferentDays ? Claim(2, "first", false) : Claim(1, "second", false);
				await Task.Delay(150);
				release.SetResult();
				(await Task.WhenAll(first, second)).Should().Equal(ShiftActionErrors.None,
					sameMemberOnDifferentDays ? ShiftActionErrors.NotAllowed : ShiftActionErrors.GroupFull);
				(await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {schema}.ShiftSignups")).Should().Be(1);

				await db.ExecuteAsync($"UPDATE {schema}.ShiftDays SET ShiftId = 1, Day = @date WHERE ShiftDayId = 2", new { date });
				using var waitlistWork = new UnitOfWork(provider.Object);
				var waitlistDays = new ShiftDaysRepository(provider.Object, config, waitlistWork, new QueryFactory(list.Object));
				var signups = new ShiftSignupRepository(provider.Object, config, waitlistWork, new QueryFactory(list.Object));
				var windowStart = DateTime.SpecifyKind(date.AddHours(15), DateTimeKind.Utc);
				var windowEnd = windowStart.AddHours(4);
				await signups.SaveOrUpdateAsync(new ShiftSignup
				{
					ShiftId = 1, UserId = "coverage", ShiftDay = date, SignupTimestamp = windowStart,
					Kind = (int)ShiftSignupKinds.SupervisorAssigned, AssignedStartsOnUtc = windowStart, AssignedEndsOnUtc = windowEnd
				}, default);
				var saved = (await signups.GetShiftSignupsByDepartmentIdAndDateRangeAsync(1, date, date.AddDays(1))).Single(x => x.UserId == "coverage");
				saved.AssignedStartsOnUtc.Should().Be(windowStart);
				saved.AssignedEndsOnUtc.Should().Be(windowEnd);
				(await waitlistDays.GetDaysWithWaitlistsAsync(date, 0, 1, default)).Should().BeEmpty();
				await db.ExecuteAsync($"INSERT INTO {schema}.ShiftSignups (ShiftId, ShiftDay, Kind) VALUES (1, @stamp, 3)", new { stamp = date.AddHours(10) });
				(await waitlistDays.GetDaysWithWaitlistsAsync(date, 0, 1, default)).Should().Equal(2);
				(await waitlistDays.GetDaysWithWaitlistsAsync(date, 2, 1, default)).Should().BeEmpty();
			}
			finally
			{
				DataConfig.DatabaseType = previous;
				await db.ExecuteAsync($"DROP TABLE IF EXISTS {schema}.ShiftSignups, {schema}.ShiftDays, {schema}.Shifts; DROP SCHEMA {schema}");
			}
		}
	}
}
