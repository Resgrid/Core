using System;
using System.Linq;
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
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using System.Data.Common;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for M0446 (shifts plan §4.3, D20 / SF-05) on both engines: existing sign-up rows are classified by rule. A
	/// "remove from day" marker and a denied row in a group where the member stands on the shift become removals; a denied request in
	/// another group stays a sign-up (it affects only itself); a reviewed denied row on a shift that does not require approval is a removal
	/// (a review only denies a pending request, and a request is pending only where approval is required); a live row a supervisor put on the
	/// day becomes SupervisorAssigned. User ids compare case-insensitively. The rollback drops the column. The shift tables are stand-ins with
	/// only the columns the migration reads.
	/// Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ShiftSignupKindMigrationDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "signup_kinds_";
		private static readonly DateTime Reviewed = new DateTime(2026, 3, 7, 9, 30, 0);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private string Table(string name) => IsPostgres ? name.ToLowerInvariant() : name;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private IMigration[] Migrations() => IsPostgres ? new IMigration[] { new M0446_AddShiftSignupKindPg() } : new IMigration[] { new M0446_AddShiftSignupKind() };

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

			await using var setup = Connect(_connection);
			await setup.OpenAsync();
			var text = IsPostgres ? "varchar(256)" : "nvarchar(256)";
			var flag = IsPostgres ? "boolean" : "bit";
			var timestamp = IsPostgres ? "timestamp" : "datetime2";
			await setup.ExecuteAsync($"CREATE TABLE {Table("Shifts")} ({Table("ShiftId")} int PRIMARY KEY, {Table("RequireApproval")} {flag} NULL)");
			// EffectiveFrom / EffectiveTo: M0455 (SM2 VS9) effective-dated standing roster, department-local dates.
			await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftPersons")} ({Table("ShiftPersonId")} int PRIMARY KEY, {Table("ShiftId")} int NOT NULL, " +
				$"{Table("UserId")} {text} NOT NULL, {Table("GroupId")} int NULL, {Table("EffectiveFrom")} date NULL, {Table("EffectiveTo")} date NULL)");
			await setup.ExecuteAsync($"CREATE TABLE {Table("ShiftSignups")} ({Table("ShiftSignupId")} int PRIMARY KEY, {Table("ShiftId")} int NOT NULL, " +
				$"{Table("UserId")} {text} NOT NULL, {Table("SignupTimestamp")} {timestamp} NOT NULL, {Table("ShiftDay")} {timestamp} NOT NULL, " +
				$"{Table("Denied")} {flag} NOT NULL, {Table("DepartmentGroupId")} int NULL, {Table("ApprovalPending")} {flag} NOT NULL, " +
				$"{Table("AssignedByUserId")} {text} NULL, {Table("ReviewedByUserId")} {text} NULL, {Table("ReviewedOn")} {timestamp} NULL)");

			// Shift 1 requires approval (a denied row there is ambiguous unless it is a marker or a standing slot); 2 does not; 3 never set it.
			await setup.ExecuteAsync($"INSERT INTO {Table("Shifts")} ({Table("ShiftId")}, {Table("RequireApproval")}) VALUES (1, @Yes), (2, @No), (3, NULL)",
				new { Yes = true, No = false });
			await setup.ExecuteAsync($"INSERT INTO {Table("ShiftPersons")} ({Table("ShiftPersonId")}, {Table("ShiftId")}, {Table("UserId")}, {Table("GroupId")}) " +
				"VALUES (1, 1, 'alice', 10), (2, 1, 'bob', 10), (3, 1, 'frank', NULL)");

			var insert = $"INSERT INTO {Table("ShiftSignups")} ({Table("ShiftSignupId")}, {Table("ShiftId")}, {Table("UserId")}, {Table("SignupTimestamp")}, " +
			             $"{Table("ShiftDay")}, {Table("Denied")}, {Table("DepartmentGroupId")}, {Table("ApprovalPending")}, {Table("AssignedByUserId")}, " +
			             $"{Table("ReviewedByUserId")}, {Table("ReviewedOn")}) VALUES (@Id, @ShiftId, @UserId, @SignedUp, @Day, @Denied, @GroupId, @Pending, @AssignedBy, " +
			             "@ReviewedBy, @ReviewedOn)";
			var day = new DateTime(2026, 3, 7);
			await setup.ExecuteAsync(insert, new[]
			{
				// 1: "remove from day" marker for alice's standing slot: assigned and reviewed by the same supervisor at the same instant.
				Row(1, "alice", Reviewed, day, true, 10, "sup", "sup", Reviewed),
				// 2: alice asked for another group and was denied: only that request.
				Row(2, "alice", Reviewed.AddHours(-1), day, true, 20, null, "sup", Reviewed),
				// 3: Bob's own-group signup denied later (case differs from the standing row): he stands in group 10, so it was a removal.
				Row(3, "Bob", Reviewed.AddHours(-2), day, true, 10, null, "sup", Reviewed),
				// 4: a supervisor put carol on the day.
				Row(4, "carol", Reviewed, day, false, 10, "sup", "sup", Reviewed),
				// 5: dave signed up himself (assigned by himself), and erin with no assigner.
				Row(5, "dave", Reviewed, day, false, 10, "DAVE", null, null),
				Row(6, "erin", Reviewed, day, false, 10, null, null, null),
				// 7: frank stands with no group; a denied row with no group is his removal.
				Row(7, "frank", Reviewed.AddHours(-3), day, true, null, null, "sup", Reviewed),
				// 8: hank signed himself up on a shift without approval and a supervisor took him off the day: a removal.
				Row(8, "hank", Reviewed.AddHours(-4), day, true, 10, null, "sup", Reviewed, shiftId: 2),
				// 9: the same on a shift whose approval flag was never set.
				Row(9, "ivy", Reviewed.AddHours(-4), day, true, 10, null, "sup", Reviewed, shiftId: 3),
				// 10: a denied row on a shift without approval but with no review recorded stays a sign-up.
				Row(10, "jack", Reviewed.AddHours(-4), day, true, 10, null, null, null, shiftId: 2)
			});

			MigrateUp();
		}

		private static object Row(int id, string userId, DateTime signedUp, DateTime day, bool denied, int? groupId, string assignedBy, string reviewedBy,
			DateTime? reviewedOn, int shiftId = 1) =>
			new { Id = id, ShiftId = shiftId, UserId = userId, SignedUp = signedUp, Day = day, Denied = denied, GroupId = groupId, Pending = false, AssignedBy = assignedBy,
				ReviewedBy = reviewedBy, ReviewedOn = reviewedOn };

		private void MigrateUp()
		{
			_runner?.Dispose();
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

		[Test, Order(1)]
		public async Task Existing_rows_are_classified_by_rule()
		{
			await using var db = Connect(_connection);
			var kinds = (await db.QueryAsync<(int Id, int Kind)>($"SELECT {Table("ShiftSignupId")}, {Table("Kind")} FROM {Table("ShiftSignups")}"))
				.ToDictionary(x => x.Id, x => x.Kind);

			kinds[1].Should().Be((int)ShiftSignupKinds.Removal, "a remove-from-day marker");
			kinds[2].Should().Be((int)ShiftSignupKinds.Signup, "a denied request in another group affects only itself (SF-05)");
			kinds[3].Should().Be((int)ShiftSignupKinds.Removal, "a denied row where the member stands on the shift was a removal");
			kinds[4].Should().Be((int)ShiftSignupKinds.SupervisorAssigned);
			kinds[5].Should().Be((int)ShiftSignupKinds.Signup, "assigned by the member themselves");
			kinds[6].Should().Be((int)ShiftSignupKinds.Signup);
			kinds[7].Should().Be((int)ShiftSignupKinds.Removal, "no-group standing slot");
			kinds[8].Should().Be((int)ShiftSignupKinds.Removal, "a review on a shift without approval only ever took a sign-up off the day");
			kinds[9].Should().Be((int)ShiftSignupKinds.Removal, "an unset approval flag means no approval");
			kinds[10].Should().Be((int)ShiftSignupKinds.Signup, "no review recorded");
		}

		[Test, Order(2)]
		public async Task New_rows_default_to_signup()
		{
			await using var db = Connect(_connection);
			await db.ExecuteAsync($"INSERT INTO {Table("ShiftSignups")} ({Table("ShiftSignupId")}, {Table("ShiftId")}, {Table("UserId")}, {Table("SignupTimestamp")}, " +
			                      $"{Table("ShiftDay")}, {Table("Denied")}, {Table("ApprovalPending")}) VALUES (50, 1, 'gina', @Now, @Now, @No, @No)",
				new { Now = Reviewed, No = false });

			(await db.ExecuteScalarAsync<int>($"SELECT {Table("Kind")} FROM {Table("ShiftSignups")} WHERE {Table("ShiftSignupId")} = 50"))
				.Should().Be((int)ShiftSignupKinds.Signup);
		}

		[Test, Order(100)]
		public async Task The_M0446_rollback_removes_the_kind_column()
		{
			try
			{
				_runner.GetRequiredService<IMigrationRunner>().MigrateDown(0);

				await using var db = Connect(_connection);
				var columns = (await db.QueryAsync<string>(IsPostgres
					? "SELECT column_name FROM information_schema.columns WHERE table_name = 'shiftsignups'"
					: "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'ShiftSignups'")).Select(c => c.ToLowerInvariant()).ToList();
				columns.Should().NotContain("kind");
				columns.Should().Contain("denied", "only the M0446 column goes");
			}
			finally
			{
				MigrateUp();
			}
		}
	}
}
