using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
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
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for M0264 on both engines: the counter upsert issues each sequence once (also under concurrent
	/// callers), a raised next number only ever rises, renumbering sets the counter, and the seed scan reads the highest
	/// sequence already written into a scope's call numbers. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION /
	/// RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class CallNumberSequencesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "call_number_sequences_";
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private CallNumberSequencesRepository Repository(IUnitOfWork unitOfWork = null)
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));

			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);

			return new CallNumberSequencesRepository(connections.Object, configuration, unitOfWork ?? Mock.Of<IUnitOfWork>(), new QueryFactory(list.Object));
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

			// A minimal stand-in for the M0001 Calls table the seed scan reads.
			await using (var database = Connect(_connection))
			{
				await database.OpenAsync();
				await database.ExecuteAsync(IsPostgres
					? @"CREATE EXTENSION IF NOT EXISTS citext;
						CREATE TABLE calls (callid serial PRIMARY KEY, departmentid int NOT NULL, number citext NULL, loggedon timestamp NOT NULL, isdeleted boolean NOT NULL DEFAULT false, state int NOT NULL DEFAULT 1, part2consentonfile boolean NOT NULL DEFAULT false);
						CREATE TABLE rmsrecordlegalholds (departmentid int NOT NULL, rmsrecordlegalholdid text NOT NULL, releasedon timestamp NULL);
						CREATE TABLE rmsrecordlegalholdmembers (departmentid int NOT NULL, holdid text NOT NULL, recordid text NOT NULL);
						CREATE TABLE rmsoperationalrecords (departmentid int NOT NULL, rmsoperationalrecordid text NULL, callid int NULL, recordnumber citext NULL);
						CREATE TABLE rmsincidentreports (departmentid int NOT NULL, rmsincidentreportid text NULL, callid int NULL, recordnumber citext NULL, incidentnumber text NULL);"
					: @"CREATE TABLE Calls (CallId int IDENTITY PRIMARY KEY, DepartmentId int NOT NULL, Number nvarchar(max) NULL, LoggedOn datetime2 NOT NULL, IsDeleted bit NOT NULL DEFAULT 0, State int NOT NULL DEFAULT 1, Part2ConsentOnFile bit NOT NULL DEFAULT 0);
						CREATE TABLE RmsRecordLegalHolds (DepartmentId int NOT NULL, RmsRecordLegalHoldId nvarchar(64) NOT NULL, ReleasedOn datetime2 NULL);
						CREATE TABLE RmsRecordLegalHoldMembers (DepartmentId int NOT NULL, HoldId nvarchar(64) NOT NULL, RecordId nvarchar(64) NOT NULL);
						CREATE TABLE RmsOperationalRecords (DepartmentId int NOT NULL, RmsOperationalRecordId nvarchar(64) NULL, CallId int NULL, RecordNumber nvarchar(128) NULL);
						CREATE TABLE RmsIncidentReports (DepartmentId int NOT NULL, RmsIncidentReportId nvarchar(64) NULL, CallId int NULL, RecordNumber nvarchar(128) NULL, IncidentNumber nvarchar(64) NULL);");

				// The connection loaded its types before citext existed; without a reload a citext column cannot be read back.
				if (database is NpgsqlConnection npgsql)
					await npgsql.ReloadTypesAsync();
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres
				? new IMigration[] { new M0264_AddCallNumberSequencesPg(), new M0269_ConvertNumberTextToCitextPg(), new M0468_AddDepartmentNumberClaimsPg(), new M0469_AddCallNumberHistoryPg(), new M0470_AddCallRenumberJobsPg(), new M0471_EnforceDepartmentNumberOwnershipPg(), new M0472_AddCallNumberTransfersPg(), new M0473_AddCallNumberReviewAuditPg(), new M0474_TrackCallRenumberNotificationsPg() }
				: new IMigration[] { new M0264_AddCallNumberSequences(), new M0269_ConvertNumberTextToCitext(), new M0468_AddDepartmentNumberClaims(), new M0469_AddCallNumberHistory(), new M0470_AddCallRenumberJobs(), new M0471_EnforceDepartmentNumberOwnership(), new M0472_AddCallNumberTransfers(), new M0473_AddCallNumberReviewAudit(), new M0474_TrackCallRenumberNotifications() });
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer();
				r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			var migrations = _runner.GetRequiredService<IMigrationRunner>();
			migrations.MigrateUp(264);

			if (IsPostgres)
			{
				await using var database = Connect(_connection);
				// Minimal stand-ins, with their pre-M0269 types, for the other tables M0269 converts; certification types also
				// carry the columns the code de-duplication reads, and the M0213 live-code unique index. Departments 92 and 93
				// already hold the "-{id}" code a duplicate would take (92 in another casing, 93 exactly and then once more).
				await database.ExecuteAsync(@"CREATE TABLE departmentcertificationtypes (departmentcertificationtypeid serial PRIMARY KEY,
						departmentid int NOT NULL, code character varying(50) NULL, isdeleted boolean NOT NULL DEFAULT false);
					CREATE UNIQUE INDEX ux_departmentcertificationtypes_code ON departmentcertificationtypes (departmentid, code) WHERE isdeleted = FALSE;
					INSERT INTO departmentcertificationtypes (departmentid, code, isdeleted) VALUES
						(90, 'EMT', false), (90, 'emt', false), (90, 'Emt', true), (91, 'emt', false),
						(92, 'CERT', false), (92, 'cert', false), (92, 'Cert-6', false),
						(93, 'ABC', false), (93, 'abc', false), (93, 'abc-9', false), (93, 'ABC-9-1', false);");
				foreach (var (table, column, previousType) in M0269_ConvertNumberTextToCitextPg.Columns)
					await database.ExecuteAsync($"CREATE TABLE IF NOT EXISTS {table} (); ALTER TABLE {table} ADD COLUMN IF NOT EXISTS {column} {previousType};");

				// One department's scope written under two casings before M0269 folds them.
				await database.ExecuteAsync(@"INSERT INTO callnumbersequences (departmentid, scopekey, lastsequence, floorsequence, floorseton, floorsetbyuserid, modifiedon) VALUES
					(90, 'ez26-#', 31, 0, NULL, NULL, '2026-10-01'),
					(90, 'EZ26-#', 12, 25, '2026-10-02', 'admin', '2026-10-03'),
					(90, 'Ez26-#', 7, 0, NULL, NULL, '2026-09-30'),
					(90, 'FD26-#', 4, 0, NULL, NULL, '2026-10-01')");
			}

			migrations.MigrateUp(471);
			await using (var database = Connect(_connection))
			{
				await database.ExecuteAsync("""
					INSERT INTO CallRenumberJobs (JobId, DepartmentId, UserId, Reason, Fingerprint, ReferenceUtc, CreatedOn, ExpiresOn, NextAttemptOn, Calls, Changed, LastProjectedCallId, Failures, State)
					VALUES (@JobId, 799, 'legacy-admin', 'Before the migration', @Fingerprint, @Date, @Date, @Date, @Date, 0, 0, 0, 0, 2)
					""", new { JobId = Guid.NewGuid(), Fingerprint = new string('A', 64), Date = new DateTime(2025, 1, 1) });
			}
			migrations.MigrateUp();
			migrations.RollbackToVersion(471);
			migrations.MigrateUp();
		}

		[OneTimeTearDown]
		public async Task Remove_only_this_fixture_database()
		{
			if (_database == null) return;
			_runner?.Dispose();
			DataConfig.DatabaseType = _previous;
			if (!_database.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(Prefix.Length), "N", out _))
				throw new InvalidOperationException("Unexpected test database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private async Task SeedCallAsync(int departmentId, string number, DateTime loggedOn, bool deleted = false)
		{
			await using var database = Connect(_connection);
			await database.ExecuteAsync(IsPostgres
				? "INSERT INTO calls (departmentid, number, loggedon, isdeleted) VALUES (@DepartmentId, @Number, @LoggedOn, @Deleted)"
				: "INSERT INTO Calls (DepartmentId, Number, LoggedOn, IsDeleted) VALUES (@DepartmentId, @Number, @LoggedOn, @Deleted)",
				new { DepartmentId = departmentId, Number = number, LoggedOn = loggedOn, Deleted = deleted });
		}

		private IConnectionProvider Connections()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			return connections.Object;
		}

		[Test]
		public async Task Reads_a_large_department_without_materializing_full_call_rows()
		{
			var started = System.Diagnostics.Stopwatch.StartNew();
			await using var db = Connect(_connection);
			await db.ExecuteAsync(IsPostgres
				? "INSERT INTO calls (departmentid, number, loggedon) SELECT 723, '26-' || x::text, '2026-08-01' FROM generate_series(1,100000) x"
				: "INSERT INTO Calls (DepartmentId, Number, LoggedOn) SELECT TOP (100000) 723, CONCAT('26-', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), '2026-08-01' FROM sys.all_objects a CROSS JOIN sys.all_objects b");
			var inserted = started.ElapsedMilliseconds;
			var day = new DateTime(2026, 8, 1);
			var repository = Repository();
			(await repository.CountCallsOutsideFormatAsync(723, "26-", "", 1, day, day.AddDays(1))).Should().Be(0);
			var counted = started.ElapsedMilliseconds;
			var preview = await repository.ReadCallsForRenumberAsync(723, day, day.AddDays(1), default);
			preview.Should().HaveCount(100000);
			preview[0].PreviousNumber.Should().Be("26-1");
			TestContext.Progress.WriteLine($"{type} 100000 calls inserted in {inserted} ms, settings count in {counted - inserted} ms, preview read in {started.ElapsedMilliseconds - counted} ms");
		}

		[Test]
		public async Task Settings_count_uses_the_exact_sequence_format()
		{
			var day = new DateTime(2026, 8, 1);
			foreach (var number in new[] { "a_001", "A_001", "a_000", "a_2147483647", "a_2147483648", "aX001", "a_001 ", "a_0001" })
				await SeedCallAsync(724, number, day);
			await SeedCallAsync(724, "a_000", day.AddDays(-1));

			var repository = Repository();

			(await repository.CountCallsOutsideFormatAsync(724, "a_", "", 3, day, day.AddDays(1))).Should().Be(6);
			(await repository.GetHighestIssuedTextAsync(724, "a_", "", day.AddDays(-1), day)).Should().BeNull();
		}

		[Test]
		public async Task Refresh_failure_preserves_committed_progress_and_allows_resume()
		{
			var connections = Connections();
			using var unit = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(connections);
			var jobs = new CallRenumberJobsRepository(connections, IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				unit, Mock.Of<IQueryFactory>());
			var now = DateTime.UtcNow;
			var job = new CallRenumberJob { JobId = Guid.NewGuid(), DepartmentId = 725, UserId = "admin", Reason = "Number correction",
				Fingerprint = new string('A', 64), ReferenceUtc = now, CreatedOn = now, ExpiresOn = now.AddHours(1), NextAttemptOn = now };
			await unit.CreateOrGetConnectionAsync();
			(await jobs.EnqueueAsync(job, default)).Should().BeTrue();
			unit.CommitChanges();

			job.State = CallRenumberJobState.Refreshing;
			job.LastProjectedCallId = 27;
			job.LastNotifiedCallId = 26;
			await jobs.SaveProgressAsync(job, default);
			for (var attempt = 0; attempt < 5; attempt++)
			{
				await jobs.RecordFailureAsync(job, now, default);
				job = await jobs.GetAsync(job.DepartmentId, job.JobId, default);
			}

			job.State.Should().Be(CallRenumberJobState.RefreshFailed);
			(await jobs.ResumeRefreshAsync(job.DepartmentId, job.JobId, now, default)).Should().BeTrue();

			var resumed = await jobs.GetAsync(job.DepartmentId, job.JobId, default);
			resumed.State.Should().Be(CallRenumberJobState.Refreshing);
			resumed.Failures.Should().Be(0);
			resumed.LastProjectedCallId.Should().Be(27);
			resumed.LastNotifiedCallId.Should().Be(26);
		}

		[Test]
		public async Task Rms_group_maxima_are_read_in_one_batch_across_both_report_tables()
		{
			await using var db = Connect(_connection);
			await db.ExecuteAsync(IsPostgres
				? """
					INSERT INTO rmsoperationalrecords (departmentid, recordnumber) VALUES (720, 'RUN-G1-0002'), (720, 'RUN-G1-na'), (721, 'RUN-G1-0999');
					INSERT INTO rmsincidentreports (departmentid, recordnumber) VALUES (720, 'RUN-G1-0020'), (720, 'RUN-G2-0014');
					"""
				: """
					INSERT INTO RmsOperationalRecords (DepartmentId, RecordNumber) VALUES (720, 'RUN-G1-0002'), (720, 'RUN-G1-na'), (721, 'RUN-G1-0999');
					INSERT INTO RmsIncidentReports (DepartmentId, RecordNumber) VALUES (720, 'RUN-G1-0020'), (720, 'RUN-G2-0014');
					""");
			var repository = new RmsOperationalRecordsRepository(Connections(), IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
			var scopes = Enumerable.Range(1, 100).SelectMany(group => Enumerable.Range(0, 8).Select(type =>
				new Resgrid.Model.RecordNumberScope($"{(type == 0 ? "RUN" : $"T{type}")}-G{group}-", "", 4))).ToList();
			var results = await repository.GetMaxRecordNumberSequencesAsync(720, scopes);
			results.Should().HaveCount(2);
			results[scopes[0].Key].Should().Be(20);
			results[scopes[8].Key].Should().Be(14);
		}

		[Test]
		public async Task Activating_a_family_fences_legacy_writes_and_binds_reservations_to_the_issuing_transaction()
		{
			var date = new DateTime(2026, 8, 1);
			await using var db = Connect(_connection);
			await db.ExecuteAsync(IsPostgres ? "CREATE TABLE IF NOT EXISTS departments(departmentid int PRIMARY KEY); INSERT INTO departments VALUES (705);"
				: "IF OBJECT_ID('Departments') IS NULL CREATE TABLE Departments(DepartmentId int PRIMARY KEY); INSERT INTO Departments VALUES (705);");
			await SeedCallAsync(705, "legacy", date);
			using var unit = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(Connections());
			var claims = new DepartmentNumberClaimsRepository(Connections(), IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				unit, Mock.Of<IQueryFactory>());
			(await claims.ActivateAsync(705, "call", default)).Rows.Should().Be(1);
			Func<Task> legacyWrite = () => SeedCallAsync(705, "new", date);
			await legacyWrite.Should().ThrowAsync<DbException>();
			Func<Task> clearNumber = () => db.ExecuteAsync("UPDATE Calls SET Number = NULL WHERE DepartmentId = 705");
			await clearNumber.Should().ThrowAsync<DbException>();
			await db.Invoking(_ => SeedCallAsync(705, null, date)).Should().ThrowAsync<DbException>();

			using (var dispatch = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(Connections()))
			{
				await dispatch.CreateOrGetConnectionAsync();
				await Repository(dispatch).LockDepartmentAsync(705, default);
				await unit.CreateOrGetConnectionAsync();
				try
				{
					await Repository(unit).Invoking(r => r.LockDepartmentForRenumberingAsync(705, default)).Should().ThrowAsync<DbException>();
				}
				finally
				{
					unit.DiscardChanges();
					dispatch.DiscardChanges();
				}
			}

			await unit.CreateOrGetConnectionAsync();
			try
			{
				(await claims.TryReserveAsync(705, "call", "legacy")).Should().BeFalse();
				(await claims.TryReserveAsync(705, "call", "new")).Should().BeTrue();
				await unit.Connection.ExecuteAsync(IsPostgres
					? "INSERT INTO calls (departmentid, number, loggedon) VALUES (705, 'new', @Date)"
					: "INSERT INTO Calls (DepartmentId, Number, LoggedOn) VALUES (705, 'new', @Date)", new { Date = date }, unit.Transaction);
				unit.CommitChanges();
			}
			finally { if (unit.Transaction != null) unit.DiscardChanges(); }
			(await Repository().GetCallNumbersAsync(705, date, date.AddDays(1))).Should().BeEquivalentTo("legacy", "new");
			await legacyWrite.Should().ThrowAsync<DbException>();
			var repository = Repository(unit);
			var issued = (await repository.ReadCallsForRenumberAsync(705, date, date.AddDays(1), default)).Single(c => c.PreviousNumber == "new");
			issued.Number = "replacement";
			var operation = Guid.NewGuid();
			await unit.CreateOrGetConnectionAsync();
			(await claims.ReserveCallChangesAsync(705, new[] { issued }, default)).Should().Be(1);
			await repository.ApplyChangesAsync(705, "admin", "Test rewrite", new[] { issued }, default, operation);
			unit.CommitChanges();
			var inverse = await repository.ReadRecoveryChangesAsync(705, operation, default);
			inverse.Should().ContainSingle().Which.Number.Should().Be("new");
			await unit.CreateOrGetConnectionAsync();
			(await claims.AuthorizeCallRecoveryAsync(705, inverse, default)).Should().BeTrue();
			await repository.ApplyChangesAsync(705, "admin", "Test reviewed recovery", inverse, default, Guid.NewGuid());
			unit.CommitChanges();
			(await repository.GetCallNumbersAsync(705, date, date.AddDays(1))).Should().BeEquivalentTo("legacy", "new");
		}

		[Test]
		public async Task Stored_reassignment_review_is_scoped_expires_and_records_one_explicit_approval()
		{
			const int departmentId = 741;
			const string actor = "admin";
			var previous = WorkerConfig.CallNumberReassignmentEnabled;
			try
			{
				WorkerConfig.CallNumberReassignmentEnabled = true;
				using var unit = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(Connections());
				var jobs = new CallRenumberJobsRepository(Connections(), IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
					unit, Mock.Of<IQueryFactory>());
				var authorization = new Mock<IAuthorizationService>();
				authorization.Setup(a => a.CanUserModifyDepartmentAsync(It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(true);
				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetDepartmentByIdAsync(It.IsAny<int>(), true)).ReturnsAsync((int id, bool _) => new Department
				{
					DepartmentId = id,
					Members = [new DepartmentMember { UserId = actor, IsAdmin = true }, new DepartmentMember { UserId = "another", IsAdmin = true }]
				});
				var service = new CallRenumberJobService(jobs, Mock.Of<ICallNumberingService>(), unit, authorization.Object,
					Mock.Of<Resgrid.Model.Repositories.ICallsRepository>(), Mock.Of<Resgrid.Model.Providers.ICacheProvider>(),
					Mock.Of<ISearchProjectionService>(), departments.Object);
				var preview = new CallNumberRenumberPreview { IsReassignment = true, Fingerprint = new string('A', 64) };

				var reviewId = await service.SaveReviewAsync(departmentId, actor, preview, new DateTime(2025, 7, 1), null, default);
				(await service.ApproveAsync(departmentId, "another", reviewId, "Reviewed", true, default)).Should().BeNull();
				(await service.ApproveAsync(departmentId + 1, actor, reviewId, "Reviewed", true, default)).Should().BeNull();
				(await service.ApproveAsync(departmentId, actor, reviewId, "Reviewed", false, default)).Should().BeNull();
				(await jobs.GetAsync(departmentId, reviewId, default)).Should().BeNull();

				var approved = await service.ApproveAsync(departmentId, actor, reviewId, "Reviewed", true, default);
				approved.ApprovedOn.Should().HaveValue();
				approved.ReferenceUtc.Date.Should().Be(new DateTime(2025, 7, 1));
				(await service.ApproveAsync(departmentId, actor, reviewId, "Replay", true, default)).Reason.Should().Be("Reviewed");
				(await jobs.ReadAuditAsync(departmentId, reviewId, default)).Select(a => a.Action)
					.Should().Equal("Approved", "ApprovalDenied", "Reviewed");
				(await jobs.ReadAuditAsync(departmentId + 1, reviewId, default)).Should().BeEmpty();

				var expired = new CallRenumberReview
				{
					JobId = Guid.NewGuid(), DepartmentId = departmentId, UserId = actor, Fingerprint = preview.Fingerprint,
					ExpiresOn = DateTime.UtcNow.AddMinutes(-1), IsReassignment = true
				};
				await jobs.SaveReviewAsync(expired, default);
				(await service.ApproveAsync(departmentId, actor, expired.JobId, "Reviewed", true, default)).Should().BeNull();
				(await jobs.ReadAuditAsync(departmentId, expired.JobId, default)).Should().ContainSingle().Which.Action.Should().Be("ApprovalUnavailable");

				await service.CancelAsync(departmentId, actor, reviewId, default);
				(await jobs.GetAsync(departmentId, reviewId, default)).State.Should().Be(CallRenumberJobState.Canceled);
				(await jobs.ReadAuditAsync(departmentId, reviewId, default))[0].Action.Should().Be("Canceled");
				var migrations = _runner.GetRequiredService<IMigrationRunner>();
				Action rollback = () => migrations.RollbackToVersion(472);
				rollback.Should().Throw<Exception>().WithMessage("*must be preserved*");
				(await jobs.ReadAuditAsync(departmentId, reviewId, default))[0].Action.Should().Be("Canceled");
			}
			finally { WorkerConfig.CallNumberReassignmentEnabled = previous; }
		}

		[Test]
		public async Task Number_history_resolves_legacy_unicode_and_recovery_rejects_a_relogged_call()
		{
			const int departmentId = 743;
			var date = new DateTime(2025, 7, 1);
			await SeedCallAsync(departmentId, " Å-1 ", date);
			await SeedCallAsync(departmentId + 1, "Å-1", date);
			var connections = Connections();
			using var unit = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(connections);
			var repository = Repository(unit);
			var claims = new DepartmentNumberClaimsRepository(connections, IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				unit, Mock.Of<IQueryFactory>());
			(await claims.TryReserveAsync(departmentId, "call", "A\u030a-1")).Should().BeFalse();
			var current = (await repository.FindCallNumberHistoryAsync(departmentId, "A\u030a-1", default)).Should().ContainSingle().Which;
			current.IsCurrent.Should().BeTrue();
			var change = (await repository.ReadCallsForRenumberAsync(departmentId, date, date.AddDays(1), default)).Single();
			change.Number = "25-001";
			var jobId = Guid.NewGuid();
			await unit.CreateOrGetConnectionAsync();
			await repository.ApplyChangesAsync(departmentId, "admin", "Reviewed", [change], default, jobId);
			unit.CommitChanges();

			var history = (await repository.FindCallNumberHistoryAsync(departmentId, "A\u030a-1", default)).Should().ContainSingle().Which;
			history.IsCurrent.Should().BeFalse();
			history.PreviousNumber.Should().Be(" Å-1 ");
			(await repository.ReadRecoveryChangesAsync(departmentId, jobId, default)).Should().ContainSingle();

			await using var db = Connect(_connection);
			await db.ExecuteAsync("UPDATE Calls SET LoggedOn = @Date WHERE DepartmentId = @DepartmentId", new { DepartmentId = departmentId, Date = date.AddHours(1) });
			(await repository.ReadRecoveryChangesAsync(departmentId, jobId, default)).Should().BeEmpty();
			await db.ExecuteAsync("""
				UPDATE Calls SET LoggedOn = @Date WHERE DepartmentId = @DepartmentId;
				INSERT INTO CallNumberHistory (OperationId, DepartmentId, CallId, PreviousNumber, Number, UserId, Reason, ChangedOn)
				VALUES (@OtherJobId, @DepartmentId, @OtherCallId, @Alias, 'legacy-replacement', 'legacy-admin', 'Imported history', @Date);
				""", new { DepartmentId = departmentId, Date = date, OtherJobId = Guid.NewGuid(), OtherCallId = current.CallId + 10000, Alias = "A\u030a-1" });
			(await repository.ReadRecoveryChangesAsync(departmentId, jobId, default)).Should().BeEmpty("a retired alias from another call still reserves the number");
		}

		[Test]
		public async Task Reassignment_moves_only_reviewed_numbers_and_recovers_with_a_second_audited_job()
		{
			const int departmentId = 730;
			var date = new DateTime(2025, 1, 1, 0, 0, 0, 3);
			await using var db = Connect(_connection);
			await db.ExecuteAsync(IsPostgres ? "CREATE TABLE IF NOT EXISTS departments(departmentid int PRIMARY KEY); INSERT INTO departments VALUES (730);"
				: "IF OBJECT_ID('Departments') IS NULL CREATE TABLE Departments(DepartmentId int PRIMARY KEY); INSERT INTO Departments VALUES (730);");
			for (int i = 1; i <= 7; i++)
				await SeedCallAsync(departmentId, $"2025-00{i}", date.AddDays(8 - i), deleted: i == 7);
			await SeedCallAsync(departmentId, "2025-006", date, deleted: true);
			await SeedCallAsync(departmentId + 1, "2025-001", date);
			await db.ExecuteAsync("UPDATE Calls SET State = 0 WHERE DepartmentId = 730 AND Number = '2025-003'");
			await db.ExecuteAsync("UPDATE Calls SET Part2ConsentOnFile = @Protected WHERE DepartmentId = 730 AND Number = '2025-004'", new { Protected = true });
			await db.ExecuteAsync("""
				INSERT INTO RmsRecordLegalHolds (DepartmentId, RmsRecordLegalHoldId) VALUES (730, 'hold');
				INSERT INTO RmsRecordLegalHoldMembers (DepartmentId, HoldId, RecordId) VALUES (730, 'hold', 'record');
				INSERT INTO RmsIncidentReports (DepartmentId, RmsIncidentReportId, CallId)
				SELECT DepartmentId, 'record', CallId FROM Calls WHERE DepartmentId = 730 AND Number = '2025-005';
				INSERT INTO RmsIncidentReports (DepartmentId, RmsIncidentReportId, CallId, IncidentNumber)
				SELECT DepartmentId, 'published', CallId, Number FROM Calls WHERE DepartmentId = 730 AND Number = '2025-001';
				""");

			var connections = Connections();
			using var unit = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(connections);
			SqlConfiguration config = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var claims = new DepartmentNumberClaimsRepository(connections, config, unit, Mock.Of<IQueryFactory>());
			var jobs = new CallRenumberJobsRepository(connections, config, unit, Mock.Of<IQueryFactory>());
			var repository = Repository(unit);

			(await jobs.ListAsync(799, default)).Should().ContainSingle().Which.IsReassignment.Should().BeFalse();
			(await repository.IsReassignmentAvailableAsync(departmentId, default)).Should().BeFalse();
			await claims.ActivateAsync(departmentId, "call", default);
			(await repository.IsReassignmentAvailableAsync(departmentId, default)).Should().BeTrue();
			var mapping = await repository.ReadReassignmentChangesAsync(departmentId, date, date.AddYears(1), null, default);
			mapping.Select(change => change.PreviousNumber).Should().Equal("2025-002", "2025-001");
			var first = mapping[0];
			var second = mapping[1];
			(first.Number, first.FromCallId) = (second.PreviousNumber, second.CallId);
			(second.Number, second.FromCallId) = (first.PreviousNumber, first.CallId);
			await repository.RaiseFloorAsync(departmentId, "test", 70, "admin", date);

			var job = await EnqueueAsync(false);
			job.IsReassignment = true;
			await unit.CreateOrGetConnectionAsync();
			try
			{
				await repository.Invoking(r => r.PrepareReassignmentAsync(job, mapping, default)).Should().ThrowAsync<InvalidOperationException>();
			}
			finally { unit.DiscardChanges(); }
			await jobs.CancelAsync(departmentId, job.JobId, DateTime.UtcNow, default);

			job = await EnqueueAsync(true);
			await unit.CreateOrGetConnectionAsync();
			try
			{
				await repository.PrepareReassignmentAsync(job, mapping, default);
				await repository.Invoking(r => r.ApplyChangesAsync(departmentId, job.UserId, job.Reason, [first], default, job.JobId))
					.Should().ThrowAsync<DbException>();
			}
			finally { unit.DiscardChanges(); }
			(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM CallNumberTransfers WHERE DepartmentId = 730")).Should().Be(0);
			(await repository.FindCallNumberHistoryAsync(departmentId, first.Number, default)).Should().ContainSingle().Which.IsCurrent.Should().BeTrue();

			await ApplyAsync(job, mapping);
			var history = await repository.FindCallNumberHistoryAsync(departmentId, first.Number, default);
			history.Where(h => !h.IsCurrent).Select(h => h.CallId).Should().BeEquivalentTo(new[] { first.CallId, second.CallId });
			history.Where(h => !h.IsCurrent).Should().OnlyContain(h => h.OperationId == job.JobId && h.UserId == "admin" && h.Reason == "Reviewed exchange");
			(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM CallNumberTransfers WHERE DepartmentId = 730 AND OperationId = @JobId AND FromCallId = @Donor AND ToCallId = @Recipient",
				new { job.JobId, Donor = second.CallId, Recipient = first.CallId })).Should().Be(1);
			await unit.CreateOrGetConnectionAsync();
			try
			{
				(await claims.TryReserveAsync(departmentId, "call", first.Number)).Should().BeFalse();
			}
			finally { unit.DiscardChanges(); }
			(await db.ExecuteScalarAsync<string>("SELECT IncidentNumber FROM RmsIncidentReports WHERE DepartmentId = 730 AND RmsIncidentReportId = 'published'"))
				.Should().Be("2025-001");
			(await repository.GetSequenceAsync(departmentId, "test")).FloorSequence.Should().Be(70);
			(await repository.ReadReassignmentChangesAsync(departmentId, date, date.AddYears(1), null, default)).Should().BeEmpty();

			(await repository.ReadReassignmentChangesAsync(departmentId + 1, date, date.AddYears(1), job.JobId, default)).Should().BeEmpty();
			var inverse = await repository.ReadReassignmentChangesAsync(departmentId, date, date.AddYears(1), job.JobId, default);
			inverse.Should().HaveCount(2);
			var recovery = await EnqueueAsync(true, job.JobId);
			await ApplyAsync(recovery, inverse);
			var current = await repository.ReadCallsForRenumberAsync(departmentId, date, date.AddYears(1), default);
			current.Single(c => c.CallId == first.CallId).PreviousNumber.Should().Be(first.PreviousNumber);
			current.Single(c => c.CallId == second.CallId).PreviousNumber.Should().Be(second.PreviousNumber);
			(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM CallNumberTransfers WHERE DepartmentId = 730")).Should().Be(4);
			(await repository.ReadReassignmentChangesAsync(departmentId, date, date.AddYears(1), job.JobId, default)).Should().BeEmpty();

			async Task<CallRenumberJob> EnqueueAsync(bool reassignment, Guid? reverseJobId = null)
			{
				var now = DateTime.UtcNow;
				var approval = new CallRenumberJob
				{
					JobId = Guid.NewGuid(), DepartmentId = departmentId, UserId = "admin", Reason = "Reviewed exchange",
					Fingerprint = new string('A', 64), ReferenceUtc = date, CreatedOn = now, ExpiresOn = now.AddMinutes(15),
					NextAttemptOn = now, IsReassignment = reassignment, ReverseJobId = reverseJobId,
					ApprovedOn = reassignment ? now : null
				};
				await unit.CreateOrGetConnectionAsync();
				(await jobs.EnqueueAsync(approval, default)).Should().BeTrue();
				if (reassignment)
					await jobs.AppendAuditAsync(departmentId, approval.JobId, approval.UserId, "Approved", approval.Reason, default);
				unit.CommitChanges();
				return approval;
			}

			async Task ApplyAsync(CallRenumberJob approval, IReadOnlyList<CallNumberChange> changes)
			{
				await unit.CreateOrGetConnectionAsync();
				await repository.LockDepartmentAsync(departmentId, default);
				await repository.PrepareReassignmentAsync(approval, changes, default);
				await repository.ApplyChangesAsync(departmentId, approval.UserId, approval.Reason, changes, default, approval.JobId);
				approval.State = CallRenumberJobState.Completed;
				approval.Changed = changes.Count;
				await jobs.SaveProgressAsync(approval, default);
				unit.CommitChanges();
			}
		}

		[Test]
		public async Task Job_admission_is_idempotent_and_scoped_and_cancellation_prevents_claiming()
		{
			var now = DateTime.UtcNow;
			using var unit = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(Connections());
			var jobs = new CallRenumberJobsRepository(Connections(), IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				unit, Mock.Of<IQueryFactory>());
			var job = new Resgrid.Model.CallRenumberJob
			{
				JobId = Guid.NewGuid(), DepartmentId = 711, UserId = "admin", Reason = "Changed template", Fingerprint = new string('A', 64),
				CreatedOn = now, NextAttemptOn = now, ReferenceUtc = now, ExpiresOn = now.AddMinutes(15)
			};
			await unit.CreateOrGetConnectionAsync();
			(await jobs.EnqueueAsync(job, default)).Should().BeTrue();
			unit.CommitChanges();
			await unit.CreateOrGetConnectionAsync();
			(await jobs.EnqueueAsync(job, default)).Should().BeFalse();
			(await jobs.LockNextAsync(now.AddSeconds(1), default)).JobId.Should().Be(job.JobId);
			unit.DiscardChanges();
			(await jobs.GetAsync(712, job.JobId, default)).Should().BeNull();
			(await jobs.CancelAsync(711, job.JobId, now, default)).Should().BeTrue();
			await unit.CreateOrGetConnectionAsync();
			(await jobs.LockNextAsync(now.AddSeconds(1), default)).Should().BeNull();
			unit.DiscardChanges();
		}

		[Test]
		public async Task Reservations_reject_existing_and_concurrent_claims_in_the_same_department()
		{
			var date = new DateTime(2026, 6, 1);
			await SeedCallAsync(700, "legacy-1", date, deleted: true);
			var connections = Connections();
			var repository = new DepartmentNumberClaimsRepository(connections, IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
			(await repository.TryReserveAsync(700, "call", "LEGACY-1")).Should().BeFalse();
			var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => repository.TryReserveAsync(700, "call", "New-1")));
			results.Count(r => r).Should().Be(1);
			(await repository.TryReserveAsync(700, "call", "new-1")).Should().BeFalse();
			(await repository.TryReserveAsync(701, "call", "new-1")).Should().BeTrue();
		}

		[Test]
		public async Task Existing_duplicate_numbers_are_counted_and_reserved_without_edits()
		{
			var date = new DateTime(2026, 6, 1);
			await SeedCallAsync(704, "OLD-9", date);
			await SeedCallAsync(704, "old-9", date, deleted: true);
			using var unit = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(Connections());
			var repository = new DepartmentNumberClaimsRepository(Connections(), IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				unit, Mock.Of<IQueryFactory>());
			var dry = await repository.ReconcileAsync(704, "call", false, default);
			dry.Rows.Should().Be(2);
			dry.DuplicateAssignments.Should().Be(1);
			dry.Reserved.Should().Be(0);
			(await repository.ReconcileAsync(704, "call", true, default)).Reserved.Should().Be(1);
			(await repository.ReconcileAsync(704, "call", true, default)).Reserved.Should().Be(0);
			var unchanged = await Repository().GetCallNumbersAsync(704, date, date.AddDays(1));
			unchanged.Should().BeEquivalentTo(new[] { "OLD-9", "old-9" });
		}

		[Test]
		public async Task Number_only_rewrites_and_assignment_history_share_the_transaction()
		{
			var date = new DateTime(2026, 6, 1);
			await SeedCallAsync(702, "before", date);
			await SeedCallAsync(703, "other department", date);
			using var unit = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(Connections());
			var repository = Repository(unit);
			var call = (await repository.ReadCallsForRenumberAsync(702, date, date.AddDays(1), default)).Should().ContainSingle().Subject;
			var other = (await repository.ReadCallsForRenumberAsync(703, date, date.AddDays(1), default)).Should().ContainSingle().Subject;
			(await repository.CountCallsOutsideFormatAsync(702, "26-", "", 1, date, date.AddDays(1))).Should().Be(1);
			call.Number = "26-4";
			other.Number = "26-5";

			await unit.CreateOrGetConnectionAsync();
			await repository.Awaiting(r => r.ApplyChangesAsync(702, "admin", "Test", new[] { call, other }, default)).Should().ThrowAsync<InvalidOperationException>();
			unit.DiscardChanges();
			(await repository.ReadCallsForRenumberAsync(702, date, date.AddDays(1), default)).Single().PreviousNumber.Should().Be("before");

			await unit.CreateOrGetConnectionAsync();
			var reservations = new DepartmentNumberClaimsRepository(Connections(), IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				unit, Mock.Of<IQueryFactory>());
			(await reservations.ReserveCallChangesAsync(702, new[] { call }, default)).Should().Be(1);
			var operationId = Guid.NewGuid();
			await repository.ApplyChangesAsync(702, "admin", "Test", new[] { call }, default, operationId);
			unit.CommitChanges();
			(await repository.ReadCallsForRenumberAsync(702, date, date.AddDays(1), default)).Single().PreviousNumber.Should().Be("26-4");
			(await repository.ReadCallsForRenumberAsync(703, date, date.AddDays(1), default)).Single().PreviousNumber.Should().Be("other department");
			var claims = new DepartmentNumberClaimsRepository(Connections(), IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration(),
				Mock.Of<IUnitOfWork>(), Mock.Of<IQueryFactory>());
			(await claims.TryReserveAsync(702, "call", "before")).Should().BeFalse();
			var inverse = (await repository.ReadRecoveryChangesAsync(702, operationId, default)).Should().ContainSingle().Subject;
			inverse.Number.Should().Be("before");
			inverse.PreviousNumber.Should().Be("26-4");
			(await repository.ReadRecoveryChangesAsync(703, operationId, default)).Should().BeEmpty();
		}

		[Test]
		public async Task Postgres_number_text_columns_are_citext()
		{
			if (!IsPostgres) Assert.Ignore("citext is the PostgreSQL convention; SQL Server compares case-insensitively by collation.");
			await using var database = Connect(_connection);
			var types = (await database.QueryAsync<(string Table, string Column, string Type)>(
				"SELECT table_name, column_name, udt_name FROM information_schema.columns WHERE table_schema = 'public'")).ToList();

			var expected = M0269_ConvertNumberTextToCitextPg.Columns.Select(c => (c.Table, c.Column)).ToList();
			var converted = types.Where(t => expected.Contains((t.Table, t.Column))).ToList();
			converted.Should().HaveCount(expected.Count);
			converted.Should().OnlyContain(t => t.Type == "citext", string.Join(", ", converted.Select(t => t.Table + "." + t.Column + "=" + t.Type)));
		}

		[Test]
		public async Task Case_variant_scopes_fold_into_one_counter()
		{
			if (!IsPostgres) Assert.Ignore("SQL Server's collation never let a scope exist under two casings.");
			await using var database = Connect(_connection);
			var rows = (await database.QueryAsync<Resgrid.Model.CallNumberSequence>(
				"SELECT * FROM callnumbersequences WHERE departmentid = 90 ORDER BY scopekey")).ToList();

			rows.Select(r => r.ScopeKey).Should().Equal("EZ26-#", "FD26-#");
			rows[0].Should().Match<Resgrid.Model.CallNumberSequence>(r => r.LastSequence == 31 && r.FloorSequence == 25 && r.FloorSetByUserId == "admin");
			rows[1].LastSequence.Should().Be(4);

			(await Repository().TakeNextAsync(90, "ez26-#", 0)).Should().Be(32, "the folded key is citext, so any casing reaches the one counter");
		}

		[Test]
		public async Task Case_variant_live_certification_codes_get_the_id_suffix()
		{
			if (!IsPostgres) Assert.Ignore("SQL Server's collation never let a live code exist under two casings.");
			await using var database = Connect(_connection);
			var codes = (await database.QueryAsync<(int Id, int DepartmentId, string Code, bool IsDeleted)>(
				"SELECT departmentcertificationtypeid, departmentid, code::text, isdeleted FROM departmentcertificationtypes WHERE departmentid IN (90, 91) ORDER BY departmentcertificationtypeid")).ToList();

			codes.Select(c => c.Code).Should().Equal("EMT", "emt-2", "Emt", "emt");
		}

		[Test]
		public async Task A_suffixed_certification_code_steps_past_a_live_code_it_would_repeat()
		{
			if (!IsPostgres) Assert.Ignore("SQL Server's collation never let a live code exist under two casings.");
			await using var database = Connect(_connection);
			var codes = (await database.QueryAsync<string>(
				"SELECT code::text FROM departmentcertificationtypes WHERE departmentid IN (92, 93) ORDER BY departmentcertificationtypeid")).ToList();

			codes.Should().Equal(new[] { "CERT", "cert-6-1", "Cert-6", "ABC", "abc-9-2", "abc-9", "ABC-9-1" },
				"cert-6 matches Cert-6 under citext, and abc-9 then abc-9-1 are already live in department 93");
		}

		[Test]
		public async Task A_new_scope_starts_above_its_seed_and_then_counts_up()
		{
			var repository = Repository();

			(await repository.GetSequenceAsync(1, "26-#")).Should().BeNull();
			(await repository.TakeNextAsync(1, "26-#", 153)).Should().Be(154);
			(await repository.TakeNextAsync(1, "26-#", 153)).Should().Be(155, "the seed only applies to the first call of a scope");
			(await repository.TakeNextAsync(2, "26-#", 0)).Should().Be(1, "departments never share a sequence");

			var row = await repository.GetSequenceAsync(1, "26-#");
			row.LastSequence.Should().Be(155);
			row.FloorSequence.Should().Be(0);
			row.ScopeKey.Should().Be("26-#");
		}

		[Test]
		public async Task Concurrent_calls_never_share_a_sequence()
		{
			var repository = Repository();

			var issued = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => Task.Run(() => Repository().TakeNextAsync(3, "FD2026-#", 0))));

			issued.Should().OnlyHaveUniqueItems();
			issued.OrderBy(i => i).Should().Equal(Enumerable.Range(1, 25));
			(await repository.GetSequenceAsync(3, "FD2026-#")).LastSequence.Should().Be(25);
		}

		[Test]
		public async Task A_raised_next_number_only_ever_rises()
		{
			var repository = Repository();
			await repository.TakeNextAsync(4, "26-#", 10);

			await repository.RaiseFloorAsync(4, "26-#", 500, "admin", new DateTime(2026, 10, 6, 12, 0, 0));
			await repository.RaiseFloorAsync(4, "26-#", 200, "other", new DateTime(2026, 10, 6, 13, 0, 0));
			(await repository.TakeNextAsync(4, "26-#", 0)).Should().Be(500);

			var row = await repository.GetSequenceAsync(4, "26-#");
			row.FloorSequence.Should().Be(500);
			row.FloorSetOn.Should().NotBeNull();

			// A raise on a scope no call has used yet creates it.
			await repository.RaiseFloorAsync(4, "27-#", 40, "admin", DateTime.UtcNow);
			(await repository.TakeNextAsync(4, "27-#", 0)).Should().Be(40);
			(await repository.GetSequenceAsync(4, "27-#")).FloorSetByUserId.Should().Be("admin");
		}

		[Test]
		public async Task Renumbering_reserves_the_counter_and_keeps_the_floor()
		{
			var repository = Repository();
			await repository.RaiseFloorAsync(5, "2026-#", 40, "admin", DateTime.UtcNow);
			(await repository.TakeNextAsync(5, "2026-#", 0)).Should().Be(40);

			(await repository.RaiseLastSequenceAsync(5, "2026-#", 45)).Should().Be(45);
			(await repository.RaiseLastSequenceAsync(5, "2026-#", 30)).Should().Be(45, "a reservation never lowers the counter");
			(await repository.RaiseLastSequenceAsync(5, "2025-#", 7)).Should().Be(7, "a scope with no row is created at the reservation");

			(await repository.GetSequenceAsync(5, "2026-#")).Should().Match<Resgrid.Model.CallNumberSequence>(r => r.LastSequence == 45 && r.FloorSequence == 40);
			(await repository.TakeNextAsync(5, "2025-#", 0)).Should().Be(8);
		}

		[Test]
		public async Task A_counter_a_new_call_moved_is_not_set_back()
		{
			var repository = Repository();
			await repository.RaiseLastSequenceAsync(8, "2026-#", 20);
			(await repository.TakeNextAsync(8, "2026-#", 0)).Should().Be(21, "a call created while the year is rewritten");

			(await repository.RaiseLastSequenceAsync(8, "2026-#", 12)).Should().Be(21);
			(await repository.TakeNextAsync(8, "2026-#", 0)).Should().Be(22);
		}

		[Test]
		public async Task Deleted_call_numbers_are_read_for_the_period_only()
		{
			var repository = Repository();
			var year = new DateTime(2026, 1, 1);
			await SeedCallAsync(9, "26-3", year.AddDays(3), deleted: true);
			await SeedCallAsync(9, "26-4", year.AddDays(4));
			await SeedCallAsync(9, "25-8", year.AddDays(-2), deleted: true);
			await SeedCallAsync(10, "26-5", year.AddDays(5), deleted: true);

			(await repository.GetDeletedCallNumbersAsync(9, year, year.AddYears(1))).Should().Equal(new[] { "26-3" });
		}

		[Test]
		public async Task The_seed_scan_reads_the_highest_sequence_in_the_scope_and_period()
		{
			var repository = Repository();
			var year = new DateTime(2026, 1, 1);
			await SeedCallAsync(6, "26-1", year.AddDays(1));
			await SeedCallAsync(6, "26-153", year.AddDays(40));
			await SeedCallAsync(6, "26-200", year.AddDays(41), deleted: true);
			await SeedCallAsync(6, "26-9x", year.AddDays(42));
			await SeedCallAsync(6, "26-", year.AddDays(43));
			await SeedCallAsync(6, "FD26-999", year.AddDays(44));
			await SeedCallAsync(6, "26-900", year.AddYears(-100));
			await SeedCallAsync(7, "26-5000", year.AddDays(2));
			await SeedCallAsync(6, "00153/2026", year.AddDays(5));
			await SeedCallAsync(6, "26_7", year.AddDays(6));
			await SeedCallAsync(6, "07-01-2026-19:53-4", year.AddDays(6).AddHours(19));
			await SeedCallAsync(6, "07-01-2026-08:05-11", year.AddDays(6).AddHours(8));
			await SeedCallAsync(6, "07-01-2026-0805-12", year.AddDays(6).AddHours(9));

			(await repository.GetHighestIssuedAsync(6, "26-", "", year, year.AddYears(1))).Should().Be(200, "deleted calls keep their numbers");
			(await repository.GetHighestIssuedAsync(6, "26-", "", null, null)).Should().Be(900, "a pattern without a date reads every year");
			(await repository.GetHighestIssuedAsync(6, "", "/2026", year, year.AddYears(1))).Should().Be(153);
			(await repository.GetHighestIssuedAsync(6, "26_", "", year, year.AddYears(1))).Should().Be(7, "an underscore in the pattern is literal, not a LIKE wildcard");
			(await repository.GetHighestIssuedAsync(6, "27-", "", year, year.AddYears(1))).Should().Be(0);
			(await repository.GetHighestIssuedAsync(6, "07-01-2026-??:??-", "", year, year.AddYears(1))).Should().Be(11, "'?' is one time-of-day digit, so the day's numbers match whatever time they wrote");
			(await repository.GetHighestIssuedAsync(6, "07-01-2026-", "", year, year.AddYears(1))).Should().Be(0, "without the wildcard the rendered time is not a sequence");
		}
	}
}
