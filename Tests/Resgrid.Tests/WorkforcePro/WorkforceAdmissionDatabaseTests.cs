using System;
using System.Collections.Generic;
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
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;
using Resgrid.Services;
using Resgrid.Tests.Wellness;

namespace Resgrid.Tests.WorkforcePro
{
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class WorkforceAdmissionDatabaseTests(DatabaseTypes type)
	{
		[Test]
		public async Task Department_lock_serializes_the_last_seat_and_effective_punch_reads_respect_cross_window_corrections()
		{
			var pg = type == DatabaseTypes.Postgres;
			var connection = Environment.GetEnvironmentVariable(pg ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrEmpty(connection)) Assert.Ignore("Set a test database connection with the Resgrid prerequisites.");
			DbConnection Connect() => pg ? new NpgsqlConnection(connection) : new SqlConnection(connection);
			var schema = "workforce_" + Guid.NewGuid().ToString("N");
			var previous = DataConfig.DatabaseType;
			await using var db = Connect();
			await db.OpenAsync();
			if (db is NpgsqlConnection npgsql)
			{
				await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext");
				await npgsql.ReloadTypesAsync();
			}
			await db.ExecuteAsync($"CREATE SCHEMA {schema}");
			try
			{
				DataConfig.DatabaseType = type;
				var identity = pg ? "serial" : "int IDENTITY";
				var flag = pg ? "boolean" : "bit";
				var stamp = pg ? "timestamp" : "datetime2";
				var member = pg ? "citext" : "varchar(64)";
				await db.ExecuteAsync($@"
					CREATE TABLE {schema}.Departments (DepartmentId int PRIMARY KEY);
					INSERT INTO {schema}.Departments VALUES (1);
					CREATE TABLE {schema}.WorkforceProSeats (WorkforceProSeatId {identity} PRIMARY KEY, DepartmentId int,
						UserId {member}, EnabledOn {stamp}, EnabledByUserId {member}, UNIQUE (DepartmentId, UserId));
					CREATE TABLE {schema}.WorkforceTimePunches (Id varchar(36) PRIMARY KEY, DepartmentId int, CreatedOn {stamp},
						CreatedBy {member}, UserId {member}, Kind int, PunchedOn {stamp}, Source int, Latitude decimal, Longitude decimal,
						AccuracyMeters decimal, ReplacesPunchId varchar(36), IsVoid {flag}, GeofenceResult int, DistanceMeters decimal,
						KioskId varchar(36), Content varchar(100), IsProtected {flag});");

				SqlConfiguration config = pg ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
				config.SchemaName = schema;
				var provider = new Mock<IConnectionProvider>();
				provider.Setup(x => x.Create()).Returns(Connect);
				var factory = Mock.Of<IQueryFactory>();
				var active = new HashSet<string> { "first", "second" };
				for (var i = 1; i < WorkforceProAddonConfig.PackSize; i++)
				{
					active.Add("held" + i);
					await db.ExecuteAsync($"INSERT INTO {schema}.WorkforceProSeats (DepartmentId, UserId, EnabledOn) VALUES (1, @id, CURRENT_TIMESTAMP)", new { id = "held" + i });
				}

				var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				async Task<WorkforceProSeatOutcomes> Claim(string user)
				{
					using var work = new UnitOfWork(provider.Object);
					var departments = new Mock<IDepartmentsService>();
					departments.Setup(x => x.GetDepartmentMemberAsync(It.IsAny<string>(), 1, true))
						.ReturnsAsync((string id, int _, bool _) => new DepartmentMember { DepartmentId = 1, UserId = id, IsAdmin = id == "admin" });
					departments.Setup(x => x.GetActiveMemberUserIdsAsync(1)).Returns(async () =>
					{
						if (user == "first")
						{
							locked.SetResult();
							await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
						}
						return active;
					});
					var service = new WorkforceProSeatService(new WorkforceProSeatsRepository(provider.Object, config, work, factory),
						new FakeWorkforcePro { Packs = 1 }, departments.Object, null, work, new WorkforceRowRepository(provider.Object, config, work, factory));
					return (await service.SetSeatAsync(1, user, true, "admin")).Outcome;
				}

				var first = Claim("first");
				await Task.WhenAny(first, locked.Task).WaitAsync(TimeSpan.FromSeconds(15));
				if (first.IsCompleted) await first;
				var second = Claim("second");
				await Task.Delay(150);
				release.SetResult();
				(await Task.WhenAll(first, second)).Should().Equal(WorkforceProSeatOutcomes.Enabled, WorkforceProSeatOutcomes.SeatsFull);
				(await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {schema}.WorkforceProSeats")).Should().Be(WorkforceProAddonConfig.PackSize);

				using var work = new UnitOfWork(provider.Object);
				await db.ExecuteAsync($@"
					CREATE TABLE {schema}.ShiftPositions (ShiftPositionId int, DepartmentId int, ShiftId int, SortOrder int, IsDeleted {flag});
					CREATE TABLE {schema}.ShiftSeatOverrides (ShiftSeatOverrideId int, DepartmentId int, ShiftDayId int, ShiftPositionId int);
					INSERT INTO {schema}.ShiftPositions VALUES (1,1,4,0,@no), (2,1,5,0,@yes), (3,2,4,0,@no);
					INSERT INTO {schema}.ShiftSeatOverrides VALUES (1,1,6,1), (2,2,6,1), (3,1,8,1);", new { no = false, yes = true });
				var positions = new ShiftPositionsRepository(provider.Object, config, work, factory);
				var overrides = new ShiftSeatOverridesRepository(provider.Object, config, work, factory);
				(await positions.GetForShiftsAsync(1, new[] { 4, 5 })).Single().ShiftPositionId.Should().Be(1);
				(await overrides.GetForDaysAsync(1, new[] { 6, 7 })).Single().ShiftSeatOverrideId.Should().Be(1);

				var rows = new WorkforceRowRepository(provider.Object, config, work, factory);
				var day = new DateTime(2026, 1, 1);
				WorkforceTimePunch Punch(string id, int offset, string replaces = null) => new WorkforceTimePunch
				{
					Id = id, DepartmentId = 1, UserId = "first", CreatedOn = day, CreatedBy = "admin", PunchedOn = day.AddDays(offset), ReplacesPunchId = replaces
				};
				await rows.InsertAsync(Punch("original", 0));
				await rows.InsertAsync(Punch("kept", 1));
				await rows.InsertAsync(Punch("replacement", 90, "original"));
				(await rows.EffectivePunchesAsync(1, "FIRST", day, day.AddDays(2))).Select(p => p.Id).Should().Equal("kept");
				(await rows.EffectivePunchesAsync(1, "first", null, null, true, true)).Single().Id.Should().Be("replacement");
				var marker = Punch("void", 91, "replacement");
				marker.IsVoid = true;
				await rows.InsertAsync(marker);
				(await rows.EffectivePunchesAsync(1, "first", null, null)).Single().Id.Should().Be("kept");
				(await rows.ListInRangeAsync<WorkforceTimePunch>(1, new { UserId = "first" }, "PunchedOn", day, day.AddDays(2), 0, 100)).Should().HaveCount(2);
			}
			finally
			{
				DataConfig.DatabaseType = previous;
				await db.ExecuteAsync($"DROP TABLE IF EXISTS {schema}.ShiftPositions, {schema}.ShiftSeatOverrides, {schema}.WorkforceTimePunches, {schema}.WorkforceProSeats, {schema}.Departments; DROP SCHEMA {schema}");
			}
		}
	}
}
