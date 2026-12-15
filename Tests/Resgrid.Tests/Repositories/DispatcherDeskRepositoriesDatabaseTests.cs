using System;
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
using Resgrid.Model.Services;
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
using Resgrid.Repositories.DataRepository.Transactions;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// M0324 dispatcher desk tables on real SQL Server and PostgreSQL: the migration, entity inserts with string keys, the
	/// version-conditional queue update, case-insensitive (citext) user and key lookups, break state transitions and alert stamps,
	/// the unique presence row, the shift day join and the closed-item purge. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION /
	/// RESGRID_ADP_POSTGRES_TEST_CONNECTION (server-level connections) to run; ignored otherwise.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class DispatcherDeskRepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "dispatcher_desk_";
		private const int Dept = 7;
		private static readonly DateTime Now = new DateTime(2026, 11, 19, 16, 0, 0, DateTimeKind.Utc);

		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private (IConnectionProvider Connections, SqlConfiguration Configuration, QueryFactory Queries) Parts()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();

			// The entity insert / update / delete / by-id queries the base repository uses (the real QueryList needs the service locator).
			var queries = new System.Collections.Concurrent.ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			queries[typeof(DeleteQuery)] = new DeleteQuery(configuration);
			queries[typeof(SelectByIdQuery)] = new SelectByIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);

			return (connections.Object, configuration, new QueryFactory(list.Object));
		}

		private T Repo<T>(Func<IConnectionProvider, SqlConfiguration, IUnitOfWork, QueryFactory, T> create)
		{
			var (connections, configuration, queries) = Parts();
			return create(connections, configuration, Mock.Of<IUnitOfWork>(), queries);
		}

		private DispatcherQueueItemsRepository Items()
		{
			var (connections, configuration, queries) = Parts();
			return new DispatcherQueueItemsRepository(connections, configuration, new UnitOfWork(connections), queries);
		}
		private DispatcherQueueEventsRepository Events() => Repo((c, s, u, q) => new DispatcherQueueEventsRepository(c, s, u, q));
		private DispatcherConversationMessagesRepository Messages() => Repo((c, s, u, q) => new DispatcherConversationMessagesRepository(c, s, u, q));
		private DispatcherPresencesRepository Presences() => Repo((c, s, u, q) => new DispatcherPresencesRepository(c, s, u, q));
		private DispatcherBreaksRepository Breaks() => Repo((c, s, u, q) => new DispatcherBreaksRepository(c, s, u, q));
		private ShiftDispatchersRepository Dispatchers() => Repo((c, s, u, q) => new ShiftDispatchersRepository(c, s, u, q));
		private ShiftDispatchSettingsRepository Settings() => Repo((c, s, u, q) => new ShiftDispatchSettingsRepository(c, s, u, q));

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

			// citext, and minimal stand-ins for the shift tables the duty query joins (M0001 shapes).
			await using (var database = Connect(_connection))
			{
				await database.OpenAsync();
				await database.ExecuteAsync(IsPostgres
					? "CREATE EXTENSION IF NOT EXISTS citext; " +
					  "CREATE TABLE shifts (shiftid int PRIMARY KEY, departmentid int NOT NULL, name citext, color citext, starttime citext, endtime citext, hours int NULL, " +
					  "assignmenttype int NOT NULL DEFAULT 0, requireapproval boolean NULL); " +
					  "CREATE TABLE shiftdays (shiftdayid int PRIMARY KEY, shiftid int NOT NULL, day timestamp NOT NULL, processed boolean NULL);"
					: "CREATE TABLE Shifts (ShiftId int PRIMARY KEY, DepartmentId int NOT NULL, Name nvarchar(max), Color nvarchar(max), StartTime nvarchar(max), " +
					  "EndTime nvarchar(max), Hours int NULL, AssignmentType int NOT NULL DEFAULT 0, RequireApproval bit NULL); " +
					  "CREATE TABLE ShiftDays (ShiftDayId int PRIMARY KEY, ShiftId int NOT NULL, Day datetime NOT NULL, Processed bit NULL);");

				await database.ExecuteAsync(IsPostgres
					? "CREATE TABLE departments (departmentid int PRIMARY KEY, managinguserid citext); " +
					  "CREATE TABLE departmentmembers (departmentmemberid int PRIMARY KEY, departmentid int NOT NULL, userid citext, isdisabled boolean, isdeleted boolean, isadmin boolean, importactivationstate int); " +
					  "CREATE TABLE auditlogs (auditlogid serial PRIMARY KEY, departmentid int, objectdepartmentid int, userid citext, objectid citext, logtype int, message text, successful boolean, loggedon timestamp); " +
					  "CREATE TABLE departmentphonenumbers (departmentphonenumberid citext PRIMARY KEY, departmentid int NOT NULL, status int NOT NULL);"
					: "CREATE TABLE Departments (DepartmentId int PRIMARY KEY, ManagingUserId nvarchar(128)); " +
					  "CREATE TABLE DepartmentMembers (DepartmentMemberId int PRIMARY KEY, DepartmentId int NOT NULL, UserId nvarchar(128), IsDisabled bit, IsDeleted bit, IsAdmin bit, ImportActivationState int); " +
					  "CREATE TABLE AuditLogs (AuditLogId int IDENTITY PRIMARY KEY, DepartmentId int, ObjectDepartmentId int, UserId nvarchar(128), ObjectId nvarchar(128), LogType int, Message nvarchar(max), Successful bit, LoggedOn datetime2); " +
					  "CREATE TABLE DepartmentPhoneNumbers (DepartmentPhoneNumberId nvarchar(36) PRIMARY KEY, DepartmentId int NOT NULL, Status int NOT NULL);");

				await database.ExecuteAsync(IsPostgres
					? "CREATE TABLE calls (callid int PRIMARY KEY, departmentid int NOT NULL, state int, isdeleted boolean, " +
					  "geolocationdata text, address citext, locationpoiid int, indoormapzoneid citext, indoormapfloorid citext); " +
					  "CREATE TABLE departmentdataprotectionpolicies (departmentid int PRIMARY KEY, state int NOT NULL);"
					: "CREATE TABLE Calls (CallId int PRIMARY KEY, DepartmentId int NOT NULL, State int, IsDeleted bit, " +
					  "GeoLocationData nvarchar(max), Address nvarchar(max), LocationPoiId int, IndoorMapZoneId nvarchar(36), IndoorMapFloorId nvarchar(36)); " +
					  "CREATE TABLE DepartmentDataProtectionPolicies (DepartmentId int PRIMARY KEY, State int NOT NULL);");

				if (database is NpgsqlConnection postgres)
					await postgres.ReloadTypesAsync();
			}

			await using (var intake = Connect(_connection))
			{
				await intake.ExecuteAsync(IsPostgres
					? "CREATE TABLE IntakeMessages (DepartmentId int, CallId int, ReceivedOn timestamp, State int, ChannelType int);"
					: "CREATE TABLE IntakeMessages (DepartmentId int, CallId int, ReceivedOn datetime2, State int, ChannelType int);");
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres
				? new IMigration[] { new M0324_AddDispatcherDeskPg(), new M0445_AddShiftTimeModelPg(), new M0477_AddDispatcherLanguageProfilesPg(), new M0478_AddDispatcherReporterLanguagePg(), new M0479_AddPrivateDeskVoicePg(), new M0480_AddHostedDispatchLanguageApprovalsPg(), new M0481_AddHostedDispatchLanguageEvidencePg(), new M0482_AddPrivateDeskCallbackPg(), new M0483_AddPrivateDeskConferencePg(), new M0484_AddHostedDispatchCaseRetentionPg(), new M0485_AddDispatcherShiftLanguageOverridesPg(), new M0487_AddHostedDispatchDelegationsPg(), new M0488_AddPrivateDispatchUsagePg(), new M0490_AddPrivateVoiceSiteRoutingPg(), new M0491_AddExternalVoiceOccupancyPg(), new M0492_AddGuidedVoiceReportRecoveryPg(), new M0495_AddHostedDispatchMediaRunsPg(), new M0500_DurablePrivateDispatchReportingPg() }
				: new IMigration[] { new M0324_AddDispatcherDesk(), new M0445_AddShiftTimeModel(), new M0477_AddDispatcherLanguageProfiles(), new M0478_AddDispatcherReporterLanguage(), new M0479_AddPrivateDeskVoice(), new M0480_AddHostedDispatchLanguageApprovals(), new M0481_AddHostedDispatchLanguageEvidence(), new M0482_AddPrivateDeskCallback(), new M0483_AddPrivateDeskConference(), new M0484_AddHostedDispatchCaseRetention(), new M0485_AddDispatcherShiftLanguageOverrides(), new M0487_AddHostedDispatchDelegations(), new M0488_AddPrivateDispatchUsage(), new M0490_AddPrivateVoiceSiteRouting(), new M0491_AddExternalVoiceOccupancy(), new M0492_AddGuidedVoiceReportRecovery(), new M0495_AddHostedDispatchMediaRuns(), new M0500_DurablePrivateDispatchReporting() });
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

		private static DispatcherQueueItem NewItem(int departmentId = Dept, int? callId = null, string key = null, string reference = null,
			DispatcherQueueItemStates state = DispatcherQueueItemStates.Queued, DateTime? created = null) => new DispatcherQueueItem
		{
			DispatcherQueueItemId = Guid.NewGuid().ToString(),
			DepartmentId = departmentId,
			Kind = (int)DispatcherQueueItemKinds.Text,
			State = (int)state,
			CallId = callId,
			Priority = 300,
			SourceAddress = "+15551230001",
			Preview = "Fire in the barn",
			ConversationKey = key,
			ExternalReference = reference,
			CreatedOn = created ?? Now,
			LastActivityOn = created ?? Now
		};

		[Test]
		public async Task External_voice_leases_keep_overlapping_calls_and_ignore_stale_or_reopened_legs()
		{
			var (connections, _, _) = Parts();
			var repository = new ExternalVoiceOccupancyRepository(connections);
			var binding = Guid.NewGuid().ToString("N");
			var first = new ExternalVoiceLeg(Dept, binding, new string('A', 64), 2, Now, Now.AddSeconds(90), Now.AddDays(1));
			var second = first with { LegKey = new string('B', 64), Sequence = 1, BusyUntilUtc = Now.AddSeconds(25) };
			await Task.WhenAll(repository.RecordAsync(first, CancellationToken.None), repository.RecordAsync(second, CancellationToken.None));
			(await repository.GetBusyBindingsAsync(Dept, [binding], Now, CancellationToken.None)).Should().Equal(binding);
			(await repository.GetBusyBindingsAsync(Dept + 1, [binding], Now, CancellationToken.None)).Should().BeEmpty();

			await repository.RecordAsync(first with { Sequence = 3, OccurredOnUtc = Now.AddSeconds(10), BusyUntilUtc = null }, CancellationToken.None);
			await repository.RecordAsync(first with { Sequence = 4, OccurredOnUtc = Now.AddSeconds(11) }, CancellationToken.None);
			await repository.RecordAsync(second with { BusyUntilUtc = Now.AddMinutes(5) }, CancellationToken.None);

			(await repository.GetBusyBindingsAsync(Dept, [binding], Now.AddSeconds(24), CancellationToken.None)).Should().Equal(binding);
			(await repository.GetBusyBindingsAsync(Dept, [binding], Now.AddSeconds(25), CancellationToken.None)).Should().BeEmpty();
			(await repository.GetBusyBindingsAsync(Dept, [Guid.NewGuid().ToString("N")], Now, CancellationToken.None)).Should().BeEmpty();
			(await repository.PurgeAsync(Now.AddDays(2), CancellationToken.None)).Should().BeGreaterThanOrEqualTo(2);
		}

		[Test]
		public async Task Staged_sms_expiry_is_available_on_the_latest_revision()
		{
			var (connections, configuration, queries) = Parts();
			using var unit = new UnitOfWork(connections);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connections, configuration, unit, queries);
			var row = new HostedDispatchLanguageEvidenceRow(0, "unassignedSms/" + Guid.NewGuid().ToString("N"), 1, "synthetic-staged") { ExpiresOnUtc = Now.AddDays(1) };

			(await evidence.TryAppendAsync(row, null, CancellationToken.None)).Should().BeTrue();
			var latest = await evidence.LatestAsync(0, row.SubjectKey, CancellationToken.None);
			latest.Should().NotBeNull("the staging row was inserted");
			latest.ExpiresOnUtc.Should().Be(row.ExpiresOnUtc);
		}

		[Test]
		public async Task Sms_delivery_batch_reads_only_the_latest_revision_in_the_requested_department()
		{
			const int department = 587;
			const int otherDepartment = 588;
			await using (var db = Connect(_connection))
				await db.ExecuteAsync("INSERT INTO Departments (DepartmentId) VALUES (@Department), (@OtherDepartment)",
					new { Department = department, OtherDepartment = otherDepartment });
			var (connections, configuration, queries) = Parts();
			using var unit = new UnitOfWork(connections);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connections, configuration, unit, queries);
			var token = CancellationToken.None;
			var requested = new HostedDispatchLanguageEvidenceRow(department, "smsDelivery/" + Guid.NewGuid().ToString("N"), 1, "synthetic-queued");
			var sibling = new HostedDispatchLanguageEvidenceRow(department, "smsDelivery/" + Guid.NewGuid().ToString("N"), 1, "synthetic-failed");

			(await evidence.TryAppendAsync(requested, null, token)).Should().BeTrue();
			(await evidence.TryAppendAsync(requested with { Revision = 2, Evidence = "synthetic-delivered" }, null, token)).Should().BeTrue();
			(await evidence.TryAppendAsync(requested with { DepartmentId = otherDepartment, Evidence = "synthetic-other-department" }, null, token)).Should().BeTrue();
			(await evidence.TryAppendAsync(sibling, null, token)).Should().BeTrue();

			var result = await evidence.LatestForSubjectsAsync(department, [requested.SubjectKey, sibling.SubjectKey, requested.SubjectKey, "missing"], token);

			result.Select(row => (row.SubjectKey, row.Revision, row.Evidence)).Should().BeEquivalentTo(new[]
			{
				(requested.SubjectKey, 2, "synthetic-delivered"), (sibling.SubjectKey, 1, "synthetic-failed")
			});
		}

		[Test]
		public async Task An_inbound_message_event_is_recorded_only_once()
		{
			var queueEvent = new DispatcherQueueEvent
			{
				DispatcherQueueEventId = Guid.NewGuid().ToString("D"), DepartmentId = 512,
				DispatcherQueueItemId = Guid.NewGuid().ToString("D"), EventType = (int)DispatcherQueueEventTypes.MessageReceived, OccurredOn = Now
			};

			var results = await Task.WhenAll(Events().TryInsertAsync(queueEvent, CancellationToken.None),
				Events().TryInsertAsync(queueEvent, CancellationToken.None));
			results.Count(saved => saved).Should().Be(1);
			(await Events().GetForItemAsync(queueEvent.DispatcherQueueItemId)).Should().ContainSingle();
		}

		[Test]
		public async Task The_first_guided_evidence_and_its_recovery_marker_commit_together()
		{
			const int department = 527;
			const int call = 798;
			const string subject = "voice/CA79400000000000000000000000000000";
			var token = CancellationToken.None;
			await using (var db = Connect(_connection))
				await db.ExecuteAsync(IsPostgres
					? "INSERT INTO departments (departmentid) VALUES (527); INSERT INTO calls (callid,departmentid,state,isdeleted) VALUES (798,527,1,FALSE);"
					: "INSERT INTO Departments (DepartmentId) VALUES (527); INSERT INTO Calls (CallId,DepartmentId,State,IsDeleted) VALUES (798,527,1,0);");
			var (connections, configuration, queries) = Parts();
			using var unit = new UnitOfWork(connections);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connections, configuration, unit, queries);
			var first = new HostedDispatchLanguageEvidenceRow(department, subject, 1, "synthetic-answer")
			{
				InteractionKey = subject, RecordedOnUtc = Now, NextGuidedReportAttemptOnUtc = Now
			};
			var recovery = new HostedGuidedReportRecovery(department, subject);

			(await evidence.TryAppendAsync(first, null, token)).Should().BeTrue();
			(await evidence.TryAppendAsync(first, null, token)).Should().BeFalse();
			(await evidence.ListDueGuidedReportsAsync(Now, 20, token)).Should().ContainSingle(row => row == recovery);
			(await evidence.BindInteractionAsync(department, subject, call, token)).Should().BeTrue();
			(await evidence.GetBoundCallAsync(department, subject, token)).Should().Be(call);
			await evidence.SetGuidedReportRetryAsync(department, subject, Now.AddMinutes(5), token);
			(await evidence.ListDueGuidedReportsAsync(Now, 20, token)).Should().NotContain(recovery);
			(await evidence.ListDueGuidedReportsAsync(Now.AddMinutes(5), 20, token)).Should().Contain(recovery);
			await evidence.SetGuidedReportRetryAsync(department, subject, null, token);
			await evidence.SetGuidedReportRetryAsync(department, subject, Now, token);
			(await evidence.ListDueGuidedReportsAsync(Now.AddMinutes(5), 20, token)).Should().NotContain(recovery);
			(await evidence.LatestAsync(department, subject, token)).Evidence.Should().Be("synthetic-answer");
		}

		[Test]
		public async Task Hosted_media_admission_is_shared_and_an_expired_replica_leaves_a_reviewable_gap()
		{
			const int department = 565;
			const int call = 1765;
			const string interaction = "voice/CA90000000000000000000000000000000";
			const string caption = "captions/09000000-0000-0000-0000-000000000000";
			var token = CancellationToken.None;
			await using var db = Connect(_connection);
			await db.ExecuteAsync($"""
				INSERT INTO Departments (DepartmentId) VALUES (565);
				INSERT INTO Calls (CallId,DepartmentId,State,IsDeleted) VALUES (1765,565,1,{(IsPostgres ? "FALSE" : "0")});
				INSERT INTO HostedDispatchLanguageApprovals (DepartmentId, Revision, DecisionId, Evidence) VALUES (565,1,'test','test');
				""");
			var (connections, configuration, queries) = Parts();
			using var firstUnit = new UnitOfWork(connections);
			using var secondUnit = new UnitOfWork(connections);
			var firstHost = new HostedDispatchLanguageEvidenceRepository(connections, configuration, firstUnit, queries);
			var secondHost = new HostedDispatchLanguageEvidenceRepository(connections, configuration, secondUnit, queries);
			foreach (var subject in new[] { interaction, caption })
				(await firstHost.TryAppendAsync(new(department, subject, 1, "test") { InteractionKey = interaction, RecordedOnUtc = Now }, 1, token)).Should().BeTrue();
			(await firstHost.BindInteractionAsync(department, interaction, call, token)).Should().BeTrue();
			var first = new HostedVoiceMediaStart(department, Guid.NewGuid().ToString("N"), interaction, HostedVoiceMediaKind.Guided, null, 0, 1, interaction, 1, 1);
			var second = new HostedVoiceMediaStart(department, Guid.NewGuid().ToString("N"), interaction, HostedVoiceMediaKind.Captions, Guid.NewGuid().ToString("N"), null, null, caption, 1, 1);
			var previousLimit = HostedDispatchLanguageConfig.VoiceMediaStreamsPerDepartment;
			HostedDispatchLanguageConfig.VoiceMediaStreamsPerDepartment = 1;
			try
			{
				var results = await Task.WhenAll(firstHost.TryStartVoiceMediaAsync(first, token), secondHost.TryStartVoiceMediaAsync(second, token));
				results.Count(allowed => allowed).Should().Be(1);
				var winner = results[0] ? first : second;
				(await firstHost.IsVoiceMediaActiveAsync(department, winner.RunId, token)).Should().BeTrue();
				var progress = new HostedVoiceMediaProgress(320, 160, 2);
				(await firstHost.CheckpointVoiceMediaAsync(department, winner.RunId, progress, token)).Should().BeTrue();
				await db.ExecuteAsync("UPDATE HostedDispatchMediaRuns SET LeaseUntilUtc = @Expired WHERE DepartmentId = @Department AND RunId = @RunId",
					new { Expired = Now, Department = department, winner.RunId });
				(await secondHost.CheckpointVoiceMediaAsync(department, winner.RunId, new(480, 480, 3), token)).Should().BeFalse();
				(await secondHost.IsVoiceMediaActiveAsync(department, winner.RunId, token)).Should().BeFalse();
				await secondHost.EndVoiceMediaAsync(department, winner.RunId, progress, HostedVoiceMediaEnd.Completed, token);

				var retry = first with { RunId = Guid.NewGuid().ToString("N") };
				(await secondHost.TryStartVoiceMediaAsync(retry, token)).Should().BeTrue();
				await secondHost.EndVoiceMediaAsync(department, retry.RunId, new(320, 320, 2, 4), HostedVoiceMediaEnd.DiscontinuousAudio, token);
				var coverage = await firstHost.ReadVoiceMediaAsync(department, call, token);
				coverage.Should().HaveCount(3).And.OnlyContain(media => media.HasAudioGap);
				coverage.Should().ContainSingle(run => run.EndReason == HostedVoiceMediaEnd.CapacityLimit);
				coverage.Should().ContainSingle(run => run.EndReason == HostedVoiceMediaEnd.LeaseExpired && run.ReceivedBytes == 320 && run.StoredBytes == 160);
				coverage.Should().ContainSingle(run => run.EndReason == HostedVoiceMediaEnd.DiscontinuousAudio && run.LastChunk == 2 && run.ObservedChunk == 4);
				(await firstHost.ReadVoiceMediaAsync(department + 1, call, token)).Should().BeEmpty();
				var held = new HostedDispatchEvidenceCaseControl(department, call, 1, HostedDispatchEvidenceCaseState.Held, "hold");
				await firstHost.TrySetCaseHoldAsync(held, token);
				var expiry = held with { Revision = 2, State = HostedDispatchEvidenceCaseState.Expired };
				(await firstHost.TryPurgeCaseAsync(expiry, Now.AddDays(1), token)).Should().Be(0);
				(await firstHost.ReadVoiceMediaAsync(department, call, token)).Should().HaveCount(3);
				await firstHost.TrySetCaseHoldAsync(held with { Revision = 2, State = HostedDispatchEvidenceCaseState.Released }, token);
				(await firstHost.TryPurgeCaseAsync(expiry with { Revision = 3 }, Now.AddDays(1), token)).Should().Be(2);
				(await firstHost.ReadVoiceMediaAsync(department, call, token)).Should().BeEmpty();
				(await firstHost.TryStartVoiceMediaAsync(retry, token)).Should().BeFalse();
			}
			finally
			{
				HostedDispatchLanguageConfig.VoiceMediaStreamsPerDepartment = previousLimit;
			}
		}

		[Test]
		public async Task Hosted_retention_preserves_holds_and_rejects_late_writes_after_expiry()
		{
			const int department = 511;
			const int call = 770;
			var token = CancellationToken.None;
			await using (var db = Connect(_connection))
				await db.ExecuteAsync(IsPostgres
					? "INSERT INTO departments (departmentid) VALUES (511),(512); INSERT INTO calls (callid,departmentid,state,isdeleted) VALUES (770,511,1,FALSE),(771,512,1,FALSE);"
					: "INSERT INTO Departments (DepartmentId) VALUES (511),(512); INSERT INTO Calls (CallId,DepartmentId,State,IsDeleted) VALUES (770,511,1,0),(771,512,1,0);");
			var (connections, configuration, queries) = Parts();
			using var unit = new UnitOfWork(connections);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connections, configuration, unit, queries);
			var archived = new HostedDispatchLanguageEvidenceRow(department, "voice/source", 1, "synthetic-source")
			{
				InteractionKey = "voice/test", RecordedOnUtc = Now.AddDays(-5)
			};
			(await evidence.TryAppendAsync(archived, null, token)).Should().BeTrue();
			(await evidence.BindInteractionAsync(department, "voice/test", 771, token)).Should().BeFalse("the call belongs to another department");
			(await evidence.BindInteractionAsync(department, "voice/test", call, token)).Should().BeTrue();

			var cutoff = Now.AddDays(-1);
			var held = new HostedDispatchEvidenceCaseControl(department, call, 1, HostedDispatchEvidenceCaseState.Held, "synthetic-hold");
			(await evidence.TrySetCaseHoldAsync(held, token)).Should().BeTrue();
			await using (var db = Connect(_connection))
			{
				await db.OpenAsync(token);
				await using var deletion = await db.BeginTransactionAsync(token);
				await FluentActions.Awaiting(() => UnlinkedDepartmentCleanup.DeleteWithinTransactionAsync(db, deletion, department, type, token))
					.Should().ThrowAsync<DepartmentDeletionDeferredException>();
				await deletion.RollbackAsync(token);
			}
			(await evidence.ListDueCasesAsync(cutoff, 10, token)).Should().NotContain(c => c.CallId == call);
			var expiry = held with { Revision = 2, State = HostedDispatchEvidenceCaseState.Expired, Evidence = "synthetic-expiry" };
			(await evidence.TryPurgeCaseAsync(expiry, cutoff, token)).Should().Be(0);

			(await evidence.TrySetCaseHoldAsync(held with { Revision = 2, State = HostedDispatchEvidenceCaseState.Released }, token)).Should().BeTrue();
			(await evidence.ListDueCasesAsync(cutoff, 10, token)).Should().Contain(c => c.CallId == call);
			(await evidence.TryPurgeCaseAsync(expiry with { Revision = 3 }, cutoff, token)).Should().Be(1);
			(await evidence.LatestAsync(department, archived.SubjectKey, token)).Should().BeNull();
			(await evidence.ReadCaseControlAsync(department, call, token)).State.Should().Be(HostedDispatchEvidenceCaseState.Expired);
			(await evidence.TryAppendAsync(archived, null, token)).Should().BeFalse("a provider retry cannot recreate expired evidence");
		}

		[Test]
		public async Task Purging_the_latest_sms_link_does_not_make_its_predecessor_current()
		{
			const int department = 534, earlierTarget = 803, latestTarget = 804;
			var token = CancellationToken.None;
			await using (var db = Connect(_connection))
				await db.ExecuteAsync("""
					INSERT INTO Departments (DepartmentId) VALUES (@department);
					INSERT INTO Calls (CallId, DepartmentId, State, IsDeleted) VALUES
						(@earlierTarget, @department, @closed, @deleted), (@latestTarget, @department, @closed, @deleted);
					""", new { department, earlierTarget, latestTarget, closed = (int)CallStates.Closed, deleted = false });
			var (connections, configuration, queries) = Parts();
			using var unit = new UnitOfWork(connections);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connections, configuration, unit, queries);
			var key = $"smsCaseLink/{Guid.NewGuid():N}";
			var first = new HostedDispatchLanguageEvidenceRow(department, key, 1, "synthetic-first-link")
				{ CallId = earlierTarget, RecordedOnUtc = Now.AddDays(-5) };
			var second = first with { Revision = 2, CallId = latestTarget, Evidence = "synthetic-latest-link" };

			(await evidence.TryAppendAsync(first, null, token)).Should().BeTrue();
			(await evidence.LatestAsync(department, key, token)).Revision.Should().Be(1);
			(await evidence.TryAppendAsync(second, null, token)).Should().BeTrue();
			(await evidence.TryPurgeCaseAsync(new(department, latestTarget, 1, HostedDispatchEvidenceCaseState.Expired, "expiry"),
				Now.AddDays(-1), token)).Should().Be(1);

			var latest = await evidence.LatestAsync(department, key, token);
			latest.Revision.Should().Be(2);
			latest.Evidence.Should().Be(HostedDispatchEvidenceFormats.PurgedSmsCaseLink);
			(await evidence.ReadCaseAsync(department, latestTarget, "smsCaseLink/", null, 0, 8, token)).Should().BeEmpty();
			(await evidence.ReadCaseAsync(department, earlierTarget, "smsCaseLink/", null, 0, 8, token))
				.Should().ContainSingle(row => row.SubjectKey == key && row.Revision == 1);
			(await evidence.TryPurgeCaseAsync(new(department, earlierTarget, 1, HostedDispatchEvidenceCaseState.Expired, "expiry"),
				Now.AddDays(-1), token)).Should().Be(1);
			(await evidence.LatestAsync(department, key, token)).Should().BeNull();
		}

		[Test]
		public async Task Reporter_point_requires_current_assignment_and_never_overwrites_an_authoritative_location()
		{
			const int department = 513;
			const int call = 772;
			const string op = "dispatch-user";
			const string coordinates = "41.123,-120.456";
			var token = CancellationToken.None;
			await using var db = Connect(_connection);
			await db.ExecuteAsync(IsPostgres
				? "INSERT INTO departments (departmentid) VALUES (513); INSERT INTO calls (callid,departmentid,state,isdeleted) VALUES (772,513,0,FALSE);"
				: "INSERT INTO Departments (DepartmentId) VALUES (513); INSERT INTO Calls (CallId,DepartmentId,State,IsDeleted) VALUES (772,513,0,0);");
			var item = NewItem(department, call, state: DispatcherQueueItemStates.Accepted);
			item.AssignedUserId = op;
			var saved = await Items().InsertAsync(item, token, true);
			var (connections, configuration, queries) = Parts();
			using var unit = new UnitOfWork(connections);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connections, configuration, unit, queries);
			var observation = new HostedDispatchLanguageEvidenceRow(department, "location/test", 1, "reviewed-observation") { CallId = call, RecordedOnUtc = Now };
			(await evidence.TryAppendAsync(observation, null, token)).Should().BeTrue();
			var applied = observation with { Revision = 2, Evidence = "applied-observation" };
			(await evidence.TryApplyIncidentPointAsync(applied, saved.DispatcherQueueItemId, saved.Version + 1, op, coordinates, token)).Should().BeFalse();
			(await evidence.TryApplyIncidentPointAsync(applied, saved.DispatcherQueueItemId, saved.Version, op, coordinates, token)).Should().BeTrue();
			(await evidence.TryApplyIncidentPointAsync(applied with { Revision = 3 }, saved.DispatcherQueueItemId, saved.Version, op, "1,2", token)).Should().BeFalse();
			(await db.QuerySingleAsync<string>("SELECT GeoLocationData FROM Calls WHERE CallId = 772")).Should().Be(coordinates);
			(await evidence.ReadAfterAsync(department, observation.SubjectKey, 1, 32, token)).Select(row => row.Evidence).Should().Equal("applied-observation");
		}

		[Test]
		public async Task Unassigned_sms_expiry_keeps_only_a_duplicate_marker()
		{
			var (connections, configuration, queries) = Parts();
			using var unit = new UnitOfWork(connections);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connections, configuration, unit, queries);
			var row = new HostedDispatchLanguageEvidenceRow(0, "unassignedSms/test", 1, "synthetic-body")
			{ RecordedOnUtc = Now.AddHours(-24), ExpiresOnUtc = Now.AddMinutes(-1) };
			var token = CancellationToken.None;
			(await evidence.TryAppendAsync(row, null, token)).Should().BeTrue();
			var claim = row with { Revision = 2, Evidence = "synthetic-destination", ExpiresOnUtc = null, RecordedOnUtc = Now.AddMinutes(-2) };
			var pending = row with { SubjectKey = "unassignedSms/pending", InteractionKey = new string('0', 64), ExpiresOnUtc = Now.AddMinutes(10) };
			(await evidence.TryAppendAsync(pending, null, token)).Should().BeTrue();
			(await evidence.FindUnassignedSmsAsync(new string('1', 64), Now, token)).Should().BeEmpty();
			(await evidence.FindUnassignedSmsAsync(pending.InteractionKey, Now, token)).Should().ContainSingle(result => result.SubjectKey == pending.SubjectKey && result.Evidence == null);
			var pendingClaim = claim with { SubjectKey = pending.SubjectKey };
			(await evidence.TryAppendAsync(pendingClaim, null, token)).Should().BeTrue();
			(await evidence.FindUnassignedSmsAsync(pending.InteractionKey, Now, token)).Should().ContainSingle(result => result.SubjectKey == pending.SubjectKey);
			(await evidence.TryAppendAsync(pendingClaim with { Revision = 3, RecordedOnUtc = Now }, null, token)).Should().BeTrue();
			(await evidence.FindUnassignedSmsAsync(pending.InteractionKey, Now, token)).Should().BeEmpty();
			(await evidence.TryAppendAsync(claim, null, token)).Should().BeTrue();
			(await evidence.ExpireUnassignedSmsAsync(Now, 10, token)).Should().Be(2);
			(await evidence.LatestAsync(0, row.SubjectKey, token)).Evidence.Should().Be("expired");
			(await evidence.ReadAsync(0, row.SubjectKey, 8, token)).Should().OnlyContain(revision => revision.Evidence == "expired");
			(await evidence.TryAppendAsync(claim with { Revision = 3, RecordedOnUtc = Now }, null, token)).Should().BeFalse();
			(await evidence.TryAppendAsync(row, null, token)).Should().BeFalse();
		}

		[Test]
		public async Task Hosted_processing_decisions_require_current_number_ownership_and_one_revision_wins()
		{
			const int departmentId = 84;
			await using (var db = Connect(_connection))
			{
				await db.ExecuteAsync("""
					INSERT INTO Departments (DepartmentId, ManagingUserId) VALUES (84, 'owner-languages');
					INSERT INTO DepartmentMembers (DepartmentMemberId, DepartmentId, UserId) VALUES
						(96, 84, 'owner-languages'), (97, 84, 'another-member');
					INSERT INTO DepartmentPhoneNumbers (DepartmentPhoneNumberId, DepartmentId, Status) VALUES
						('active-language-line', 84, 2), ('lapsed-language-line', 84, 3), ('other-language-line', 85, 2);
					""");
			}

			var (connections, configuration, queries) = Parts();
			async Task<bool> Append(int revision, string actor, string number)
			{
				using var uow = new UnitOfWork(connections);
				var repository = new HostedDispatchLanguageApprovalsRepository(connections, configuration, uow, queries);
				return await repository.TryAppendAsync(new(departmentId, revision, Guid.NewGuid().ToString("N"), "synthetic-envelope"),
					actor, number, CancellationToken.None);
			}

			(await Append(1, "another-member", "active-language-line")).Should().BeFalse();
			(await Append(1, "owner-languages", "lapsed-language-line")).Should().BeFalse();
			(await Append(1, "owner-languages", "other-language-line")).Should().BeFalse();
			var parallel = await Task.WhenAll(Append(1, "owner-languages", "active-language-line"), Append(1, "owner-languages", "active-language-line"));
			parallel.Count(committed => committed).Should().Be(1);
			using var evidenceUow = new UnitOfWork(connections);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connections, configuration, evidenceUow, queries);
			var entry = new HostedDispatchLanguageEvidenceRow(departmentId, "operator/96", 1, "synthetic-evidence");
			(await evidence.TryAppendAsync(entry, 1, CancellationToken.None)).Should().BeTrue();
			(await evidence.TryAppendAsync(entry, 1, CancellationToken.None)).Should().BeFalse();
			(await Append(2, "owner-languages", null)).Should().BeTrue();
			(await evidence.TryAppendAsync(entry with { Revision = 2 }, 1, CancellationToken.None)).Should().BeFalse();
			(await evidence.LatestAsync(departmentId, "operator/96", CancellationToken.None)).Should().Be(entry);
			(await evidence.TryAppendAsync(entry with { Revision = 2 }, 2, CancellationToken.None)).Should().BeTrue();
			(await evidence.ReadBeforeAsync(departmentId, "operator/96", 2, 64, CancellationToken.None))
				.Select(row => row.Revision).Should().Equal(1);
			(await evidence.ReadBeforeAsync(departmentId, "operator/96", null, 64, CancellationToken.None))
				.Select(row => row.Revision).Should().Equal(2, 1);

			using var readUow = new UnitOfWork(connections);
			var read = new HostedDispatchLanguageApprovalsRepository(connections, configuration, readUow, queries);
			(await read.ReadAsync(departmentId, null, 2, CancellationToken.None)).Select(row => row.Revision).Should().Equal(2, 1);
			(await read.ReadAsync(departmentId, 2, 2, CancellationToken.None)).Select(row => row.Revision).Should().Equal(1);
			(await read.ReadAsync(85, null, 2, CancellationToken.None)).Should().BeEmpty();

			await using var audit = Connect(_connection);
			(await audit.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AuditLogs WHERE DepartmentId = 84 AND LogType = @Type",
				new { Type = (int)AuditLogTypes.DepartmentConfigurationChanged })).Should().Be(2);
		}

		[Test]
		public async Task Private_dispatch_usage_deduplicates_carrier_retries_and_fills_only_unknown_units()
		{
			var previous = IntakeConfig.PrivateDispatchUsageEnabled;
			IntakeConfig.PrivateDispatchUsageEnabled = true;
			try
			{
				var (connections, _, _) = Parts();
				// Warm the disposable database connection pool before testing the webhook write budget.
				await using var db = connections.Create();
				await db.OpenAsync();
				var usage = new HostedDispatchUsage(connections, TimeProvider.System);
				await usage.RecordAsync(77, HostedDispatchUsageKind.OutboundSms, "carrier/first", null);
				await usage.RecordAsync(77, HostedDispatchUsageKind.OutboundSms, "carrier/first", 3);
				await usage.RecordAsync(77, HostedDispatchUsageKind.OutboundSms, "carrier/first", 1);
				await usage.RecordAsync(77, HostedDispatchUsageKind.OutboundSms, "carrier/next", null);
				await usage.RecordAsync(78, HostedDispatchUsageKind.OutboundSms, "carrier/first", 8);
				await usage.RecordAsync(77, HostedDispatchUsageKind.RecognitionMilliseconds, "audio/first", 4250);
				var month = DateTime.UtcNow;
				(await usage.ReadMonthAsync(77, month, CancellationToken.None)).Should().Equal(
					new HostedDispatchUsageTotal(HostedDispatchUsageKind.OutboundSms, 2, 3, 1),
					new HostedDispatchUsageTotal(HostedDispatchUsageKind.RecognitionMilliseconds, 1, 4250, 0));
				(await usage.ReadMonthAsync(77, month.AddMonths(-1), CancellationToken.None)).Should().BeEmpty();

				const string account = "AC11111111111111111111111111111111", message = "SM22222222222222222222222222222222";
				var reconciler = new HostedDispatchUsage(connections, TimeProvider.System, new Resgrid.Services.EncryptionService());
				await reconciler.RecordAsync(79, HostedDispatchUsageKind.OutboundSms, account + "/" + message, null);
				(await reconciler.ClaimCarrierChecksAsync(month, CancellationToken.None)).Should().BeEmpty();
				var due = DateTime.SpecifyKind(month.AddMinutes(14), DateTimeKind.Unspecified);
				await db.ExecuteAsync("""
					INSERT INTO PrivateDispatchUsageEvents (DepartmentId, Kind, SourceKey, ObservedOnUtc, CarrierReference, NextCarrierCheckUtc)
					VALUES (80, @kind, @key, @observed, 'enc2:invalid-base64', @due);
					""", new { kind = (int)HostedDispatchUsageKind.OutboundSms, key = new string('A', 64), observed = due.AddMinutes(-15), due });
				(await reconciler.ClaimCarrierChecksAsync(month.AddMinutes(16), CancellationToken.None)).Should().Equal(new HostedDispatchUsageCheck(79, account, message));
				(await reconciler.ClaimCarrierChecksAsync(month.AddMinutes(16), CancellationToken.None)).Should().BeEmpty();
				await reconciler.RecordAsync(79, HostedDispatchUsageKind.OutboundSms, account + "/" + message, 2);
				(await reconciler.ReadMonthAsync(79, month, CancellationToken.None)).Should().Equal(new HostedDispatchUsageTotal(HostedDispatchUsageKind.OutboundSms, 1, 2, 0));
				(await reconciler.ClaimCarrierChecksAsync(month.AddHours(2), CancellationToken.None)).Should().BeEmpty();
			}
			finally
			{
				IntakeConfig.PrivateDispatchUsageEnabled = previous;
			}
		}

		[Test]
		public async Task Delegated_approval_requires_the_current_owner_admin_and_delegation_revision()
		{
			const int department = 844, member = 944;
			const string owner = "primary-language-manager", admin = "language-delegate";
			await using var db = Connect(_connection);
			await db.ExecuteAsync("INSERT INTO Departments (DepartmentId, ManagingUserId) VALUES (@Department, @Owner)", new { Department = department, Owner = owner });
			await db.ExecuteAsync("INSERT INTO DepartmentMembers (DepartmentMemberId, DepartmentId, UserId, IsAdmin) VALUES (943, @Department, @Owner, @Admin), (944, @Department, @User, @Admin)",
				new { Department = department, Owner = owner, User = admin, Admin = true });
			var (connections, configuration, queries) = Parts();
			using var unit = new UnitOfWork(connections);
			var repository = new HostedDispatchLanguageApprovalsRepository(connections, configuration, unit, queries);
			var grant = new HostedDispatchLanguageDelegation(department, member, 1, true, owner, Now);
			var receipt = new HostedDispatchLanguageApprovalRow(department, 1, Guid.NewGuid().ToString("N"), "sealed receipt");
			var token = CancellationToken.None;

			(await repository.TryChangeDelegationAsync(grant with { GrantedBy = admin }, token)).Should().BeFalse();
			(await repository.TryChangeDelegationAsync(grant, token)).Should().BeTrue();
			(await repository.ReadDelegationAsync(department, member, token)).Should().Be(grant);
			(await repository.TryAppendAsDelegateAsync(receipt, admin, null, grant, token)).Should().BeTrue();
			(await repository.TryChangeDelegationAsync(grant with { Active = false, Revision = 2 }, token)).Should().BeTrue();
			(await repository.TryAppendAsDelegateAsync(receipt with { Revision = 2, DecisionId = Guid.NewGuid().ToString("N") }, admin, null, grant, token)).Should().BeFalse();
			(await repository.ReadAsync(department, null, 20, token)).Should().Equal(receipt);
		}

		[Test]
		public async Task Dispatcher_language_revisions_are_scoped_to_live_memberships_and_saved_atomically()
		{
			// Unique ids keep the fixture independent of the queue & roster tests.
			const int departmentId = 81, otherDepartmentId = 82, membershipId = 95;
			await using (var db = Connect(_connection))
			{
				await db.ExecuteAsync("INSERT INTO Departments (DepartmentId) VALUES (81), (82); " +
					"INSERT INTO DepartmentMembers (DepartmentMemberId, DepartmentId, UserId, IsDisabled, IsDeleted) VALUES (95, 81, 'u1', NULL, NULL);" +
					"INSERT INTO Shifts (ShiftId, DepartmentId) VALUES (810, 81), (820, 82);" +
					"INSERT INTO ShiftDays (ShiftDayId, ShiftId, Day) VALUES (811, 810, @Now), (821, 820, @Now);", new { Now });
			}

			var (connections, config, queries) = Parts();
			async Task<bool> Write(string language, int revision, int department)
			{
				using var uow = new UnitOfWork(connections);
				var repository = new DispatcherLanguageProfilesRepository(connections, config, uow, queries);
				return await repository.TryAppendAsync(department, membershipId, new DispatcherLanguageProfile
				{
					UserId = "u1", SpokenLanguages = new[] { language }, WrittenLanguages = new[] { "en" },
					Revision = revision, ConfirmedOnUtc = Now, ConfirmedByUserId = "editor"
				});
			}

			(await Write("es", 1, otherDepartmentId)).Should().BeFalse();
			var writes = await Task.WhenAll(Write("es", 1, departmentId), Write("fr", 1, departmentId));
			writes.Count(saved => saved).Should().Be(1);
			(await Write("es", 2, departmentId)).Should().BeTrue();
			using var readUow = new UnitOfWork(connections);
			var read = new DispatcherLanguageProfilesRepository(connections, config, readUow, queries);
			var current = (await read.GetForDepartmentAsync(departmentId))["u1"];
			current.Revision.Should().Be(2);
			current.SpokenLanguages.Should().Equal("es");
			current.WrittenLanguages.Should().Equal("en");
			current.ConfirmedByUserId.Should().Be("editor");
			(await read.GetForDepartmentAsync(otherDepartmentId)).Should().BeEmpty();

			var shift = new DispatcherShiftLanguageOverride(811, "u1", 1, ["es"], [], Now, "editor");
			(await read.TryAppendShiftOverrideAsync(departmentId, membershipId, shift with { ShiftDayId = 821 }, default)).Should().BeFalse();
			(await read.TryAppendShiftOverrideAsync(departmentId, membershipId, shift, default)).Should().BeTrue();
			(await read.TryAppendShiftOverrideAsync(departmentId, membershipId, shift, default)).Should().BeFalse();
			var effective = DispatcherLanguageRules.ForDuty(current, (await read.GetShiftOverridesAsync(departmentId, [811], default)).Single());
			effective.SpokenLanguages.Should().BeEmpty();
			effective.WrittenLanguages.Should().Equal("en");
			current.SpokenLanguages.Should().Equal("es");
			(await read.GetShiftOverridesAsync(departmentId, [821], default)).Should().BeEmpty();

			await using (var db = Connect(_connection))
			{
				await db.ExecuteAsync(IsPostgres
					? "UPDATE departmentmembers SET isdeleted = TRUE WHERE departmentmemberid = 95;"
					: "UPDATE DepartmentMembers SET IsDeleted = 1 WHERE DepartmentMemberId = 95;");
			}
			(await read.GetForDepartmentAsync(departmentId)).Should().BeEmpty();
			(await read.GetShiftOverridesAsync(departmentId, [811], default)).Should().BeEmpty();
			(await Write("en", 3, departmentId)).Should().BeFalse();
		}

		[Test]
		public async Task Private_voice_legs_can_be_offered_only_once_per_dispatcher_and_deduplicate_after_completion()
		{
			await using (var db = Connect(_connection))
				await db.ExecuteAsync("INSERT INTO Departments (DepartmentId) VALUES (83);");

			DispatcherQueueItem Voice(string reference)
			{
				var item = NewItem(departmentId: 83, reference: reference);
				item.Kind = (int)DispatcherQueueItemKinds.Voice;
				item.ReporterLanguage = "es";
				item.PrivateVoiceFallbackNumber = "+15551230099";
				item.PrivateVoiceSiteRouting = System.Text.Json.JsonSerializer.Serialize(new PrivateDispatchSiteRoute
					{ Digit = 3, Name = "Site three", PrimaryGroupId = 14, BackupGroupId = 15, StaffedNumber = "+15555550151" });
				return item;
			}

			var first = Voice("CA-private-one");
			var second = Voice("CA-private-two");
			(await Items().TryInsertAsync(first)).Should().BeTrue();
			(await Items().TryInsertAsync(second)).Should().BeTrue();
			foreach (var item in new[] { first, second })
			{
				item.AssignedUserId = "spanish-dispatcher";
				item.State = (int)DispatcherQueueItemStates.Offered;
			}

			var reservations = await Task.WhenAll(Items().TryUpdateAsync(first, 0), Items().TryUpdateAsync(second, 0));
			reservations.Count(won => won).Should().Be(1);
			var winner = reservations[0] ? first : second;
			var waiting = reservations[0] ? second : first;
			var stored = await Items().GetItemAsync(winner.DispatcherQueueItemId);
			stored.ReporterLanguage.Should().Be("es");
			stored.PrivateVoiceFallbackNumber.Should().Be("+15551230099");
			stored.ReadPrivateVoiceSite().Should().BeEquivalentTo(new PrivateDispatchSiteRoute
				{ Digit = 3, Name = "Site three", PrimaryGroupId = 14, BackupGroupId = 15, StaffedNumber = "+15555550151" });

			winner.State = (int)DispatcherQueueItemStates.Completed;
			winner.PrivateVoiceCallbackRequestedOn = Now;
			(await Items().TryUpdateAsync(winner, 1)).Should().BeTrue();
			(await Items().GetItemAsync(winner.DispatcherQueueItemId)).PrivateVoiceCallbackRequestedOn.Should().Be(Now);
			(await Items().TryInsertAsync(Voice(winner.ExternalReference))).Should().BeFalse();
			(await Items().TryUpdateAsync(waiting, 0)).Should().BeTrue();
		}

		[Test]
		public async Task A_private_offer_and_handoff_cannot_reserve_the_same_dispatcher()
		{
			const int department = 85;
			await using (var db = Connect(_connection))
				await db.ExecuteAsync("INSERT INTO Departments (DepartmentId) VALUES (85);");
			var expiry = DateTime.UtcNow.AddMinutes(5);
			var offer = NewItem(department, reference: "CA-reservation-offer");
			var handoff = NewItem(department, reference: "CA-reservation-handoff", state: DispatcherQueueItemStates.Accepted);
			foreach (var item in new[] { offer, handoff })
			{
				item.Kind = (int)DispatcherQueueItemKinds.Voice;
				item.PrivateVoiceFallbackNumber = "+15551230099";
			}
			handoff.AssignedUserId = "original-owner";
			(await Items().TryInsertAsync(offer)).Should().BeTrue();
			(await Items().TryInsertAsync(handoff)).Should().BeTrue();

			offer.State = (int)DispatcherQueueItemStates.Offered;
			offer.AssignedUserId = "replacement";
			offer.OfferExpiresOn = expiry;
			handoff.PrivateVoiceHandoffUserId = "Replacement";
			handoff.PrivateVoiceHandoffExpiresOn = expiry;

			var results = await Task.WhenAll(Items().TryUpdateAsync(offer, 0), Items().TryUpdateAsync(handoff, 0));
			results.Count(won => won).Should().Be(1);
		}

		[Test]
		public async Task An_expired_handoff_cannot_transfer_ownership_and_does_not_block_a_new_invitation()
		{
			const int department = 86;
			await using (var db = Connect(_connection))
				await db.ExecuteAsync("INSERT INTO Departments (DepartmentId) VALUES (@Department);", new { Department = department });
			var original = NewItem(department, reference: "CA-expired-handoff", state: DispatcherQueueItemStates.Accepted);
			var fresh = NewItem(department, reference: "CA-fresh-handoff", state: DispatcherQueueItemStates.Accepted);
			foreach (var item in new[] { original, fresh })
			{
				item.Kind = (int)DispatcherQueueItemKinds.Voice;
				item.PrivateVoiceFallbackNumber = "+15551230099";
				item.AssignedUserId = item.ExternalReference;
				(await Items().TryInsertAsync(item)).Should().BeTrue();
			}

			original.PrivateVoiceHandoffUserId = "replacement";
			original.PrivateVoiceHandoffExpiresOn = DateTime.UtcNow.AddMinutes(-1);
			await using (var db = Connect(_connection))
				await db.ExecuteAsync("UPDATE DispatcherQueueItems SET PrivateVoiceHandoffUserId = @PrivateVoiceHandoffUserId, " +
					"PrivateVoiceHandoffExpiresOn = @Expires WHERE DispatcherQueueItemId = @DispatcherQueueItemId",
					new { original.PrivateVoiceHandoffUserId, Expires = DateTime.SpecifyKind(original.PrivateVoiceHandoffExpiresOn.Value, DateTimeKind.Unspecified), original.DispatcherQueueItemId });

			original.AssignedUserId = "replacement";
			original.PrivateVoiceHandoffUserId = null;
			original.PrivateVoiceHandoffExpiresOn = null;
			(await Items().TryUpdateAsync(original, original.Version)).Should().BeFalse();

			fresh.PrivateVoiceHandoffUserId = "Replacement";
			fresh.PrivateVoiceHandoffExpiresOn = DateTime.UtcNow.AddMinutes(2);
			(await Items().TryUpdateAsync(fresh, fresh.Version)).Should().BeTrue();
			(await Items().GetItemAsync(original.DispatcherQueueItemId)).PrivateVoiceHandoffUserId.Should().BeNull();
		}

		[Test]
		public async Task Renewing_an_expired_handoff_rechecks_conflicting_offers()
		{
			const int department = 87;
			await using (var db = Connect(_connection))
				await db.ExecuteAsync("INSERT INTO Departments (DepartmentId) VALUES (@Department);", new { Department = department });
			var handoff = NewItem(department, reference: "CA-expired-renewal", state: DispatcherQueueItemStates.Accepted);
			var competitor = NewItem(department, reference: "CA-competing-offer");
			foreach (var item in new[] { handoff, competitor })
			{
				item.Kind = (int)DispatcherQueueItemKinds.Voice;
				item.PrivateVoiceFallbackNumber = "+15551230099";
			}
			handoff.AssignedUserId = "owner";
			handoff.PrivateVoiceHandoffUserId = "replacement";
			handoff.PrivateVoiceHandoffExpiresOn = DateTime.UtcNow.AddMinutes(-1);
			(await Items().TryInsertAsync(handoff)).Should().BeTrue();
			(await Items().TryInsertAsync(competitor)).Should().BeTrue();

			competitor.AssignedUserId = "replacement";
			competitor.OfferExpiresOn = DateTime.UtcNow.AddMinutes(2);
			competitor.State = (int)DispatcherQueueItemStates.Offered;
			(await Items().TryUpdateAsync(competitor, competitor.Version)).Should().BeTrue();

			handoff.PrivateVoiceHandoffExpiresOn = DateTime.UtcNow.AddMinutes(2);
			(await Items().TryUpdateAsync(handoff, handoff.Version)).Should().BeFalse("the other offer now holds the replacement");

			competitor.State = (int)DispatcherQueueItemStates.Completed;
			(await Items().TryUpdateAsync(competitor, competitor.Version)).Should().BeTrue();
			(await Items().TryUpdateAsync(handoff, handoff.Version)).Should().BeTrue("an expired reservation remains renewable when the dispatcher is free");
		}

		[Test]
		public async Task Queue_items_insert_with_their_string_key_and_read_back_whatever_the_id_case()
		{
			var item = NewItem();
			await Items().InsertAsync(item, CancellationToken.None, true);

			var read = await Items().GetItemAsync(item.DispatcherQueueItemId.ToUpperInvariant());

			read.Should().NotBeNull();
			read.Preview.Should().Be("Fire in the barn");
			read.CreatedOn.Should().Be(Now);
			read.Version.Should().Be(0);
		}

		[Test]
		public async Task The_version_update_refuses_a_stale_writer_and_bumps_the_version()
		{
			var item = NewItem();
			await Items().InsertAsync(item, CancellationToken.None, true);

			item.State = (int)DispatcherQueueItemStates.Offered;
			item.AssignedUserId = "Ann-User";
			item.OfferExpiresOn = Now.AddSeconds(45);
			item.DeclinedUserIds = "bob";

			(await Items().TryUpdateAsync(item, 5)).Should().BeFalse();
			(await Items().TryUpdateAsync(item, 0)).Should().BeTrue();
			item.Version.Should().Be(1);

			var stale = await Items().GetItemAsync(item.DispatcherQueueItemId);
			stale.Version.Should().Be(1);
			stale.AssignedUserId.Should().Be("Ann-User");
			stale.OfferExpiresOn.Should().Be(Now.AddSeconds(45));
			(await Items().TryUpdateAsync(stale, 0)).Should().BeFalse("a second dispatcher holding version 0 must lose");
		}

		[Test]
		public async Task Stranded_voicemail_claims_are_the_recent_overflowed_voice_items_with_a_claim_and_no_call()
		{
			const int dept = 77;
			DispatcherQueueItem Voice(DispatcherQueueItemStates state, string note, int? callId = null, DateTime? created = null)
			{
				var item = NewItem(departmentId: dept, callId: callId, state: state, created: created);
				item.Kind = (int)DispatcherQueueItemKinds.Voice;
				item.OverflowNote = note;
				return item;
			}

			var claim = "Voicemail recording RE1 (claimed 2026-11-22T18:00:00.0000000Z): https://api.twilio.com/rec/RE1";
			var stranded = Voice(DispatcherQueueItemStates.Overflowed, claim, created: Now.AddHours(-1));
			var linked = Voice(DispatcherQueueItemStates.Overflowed, claim, callId: 9001);
			var tooOld = Voice(DispatcherQueueItemStates.Overflowed, claim, created: Now.AddDays(-3));
			var noClaim = Voice(DispatcherQueueItemStates.Overflowed, "No dispatcher free: voicemail");
			var queued = Voice(DispatcherQueueItemStates.Queued, claim);
			var text = NewItem(departmentId: dept, state: DispatcherQueueItemStates.Overflowed);
			text.OverflowNote = claim;
			foreach (var item in new[] { stranded, linked, tooOld, noClaim, queued, text })
				await Items().InsertAsync(item, CancellationToken.None, true);

			var found = (await Items().GetUnlinkedVoicemailClaimsAsync(Now.AddDays(-2))).Where(x => x.DepartmentId == dept).ToList();

			found.Select(x => x.DispatcherQueueItemId).Should().BeEquivalentTo(new[] { stranded.DispatcherQueueItemId });
			found.Single().OverflowNote.Should().Be(claim);
		}

		[Test]
		public async Task Open_item_lookups_by_call_conversation_and_reference()
		{
			var forCall = NewItem(callId: 4321);
			var conversation = NewItem(key: "3:+15551230009", created: Now.AddMinutes(-5));
			var closed = NewItem(callId: 4321, state: DispatcherQueueItemStates.Completed);
			var voice = NewItem(reference: "CA-abc123");
			foreach (var item in new[] { forCall, conversation, closed, voice })
				await Items().InsertAsync(item, CancellationToken.None, true);

			(await Items().GetOpenForCallAsync(Dept, 4321)).Select(x => x.DispatcherQueueItemId).Should().Equal(forCall.DispatcherQueueItemId);
			(await Items().AnyForCallAsync(Dept, 4321)).Should().BeTrue();
			(await Items().AnyForCallAsync(Dept, 9999)).Should().BeFalse();

			(await Items().GetOpenByConversationKeyAsync(Dept, "3:+15551230009", Now.AddMinutes(-30)))?.DispatcherQueueItemId.Should().Be(conversation.DispatcherQueueItemId);
			(await Items().GetOpenByConversationKeyAsync(Dept, "3:+15551230009", Now.AddMinutes(-1))).Should().BeNull("its last activity is older than the join window");
			(await Items().GetOpenByConversationKeyAnyDepartmentAsync("3:+15551230009", Now.AddMinutes(-30))).Should().NotBeNull();

			(await Items().GetByExternalReferenceAsync("ca-ABC123"))?.DispatcherQueueItemId.Should().Be(voice.DispatcherQueueItemId);
			(await Items().GetOpenForDepartmentAsync(Dept)).Should().NotContain(x => x.DispatcherQueueItemId == closed.DispatcherQueueItemId);
			(await Items().GetDepartmentsWithOpenItemsAsync()).Should().Contain(Dept);
			(await Items().GetCreatedInRangeAsync(Dept, Now.AddMinutes(-10), Now.AddMinutes(1))).Should().HaveCountGreaterThanOrEqualTo(4);
		}

		[Test]
		public async Task One_open_item_per_call_and_reference_while_closed_items_never_block_new_work()
		{
			const int dept = 91;
			var first = NewItem(departmentId: dept, callId: 5150);
			(await Items().TryInsertAsync(first)).Should().BeTrue();
			(await Items().TryInsertAsync(NewItem(departmentId: dept, callId: 5150))).Should().BeFalse("a second open item for the call loses");
			(await Items().TryInsertAsync(NewItem(departmentId: dept + 1, callId: 5150))).Should().BeTrue("the key is per department");

			var voice = NewItem(departmentId: dept, reference: "CA-Unique");
			(await Items().TryInsertAsync(voice)).Should().BeTrue();
			(await Items().TryInsertAsync(NewItem(departmentId: dept, reference: "ca-unique"))).Should().BeFalse("a provider retry of the same call");

			// Linking a call another open item has loses like a stale version (no exception).
			var other = NewItem(departmentId: dept);
			(await Items().TryInsertAsync(other)).Should().BeTrue();
			other.CallId = 5150;
			(await Items().TryUpdateAsync(other, 0)).Should().BeFalse();

			// Once the first is closed, the call may come back to the desk.
			first.State = (int)DispatcherQueueItemStates.Completed;
			(await Items().TryUpdateAsync(first, 0)).Should().BeTrue();
			(await Items().TryUpdateAsync(other, 0)).Should().BeTrue();
			(await Items().TryInsertAsync(NewItem(departmentId: dept, callId: 5150, state: DispatcherQueueItemStates.Completed))).Should().BeTrue();

			(await Items().GetCallIdsOnDeskAsync(dept, new[] { 5150, 5151, 5150 })).Should().Equal(5150);
			(await Items().GetCallIdsOnDeskAsync(dept, new int[0])).Should().BeEmpty();

			// The insert race's winner lookup is scoped like the index: this department's open row, whatever another department or a
			// closed row holds under the same reference (newer ones included).
			var elsewhere = NewItem(departmentId: dept + 1, reference: "CA-Unique", created: Now.AddMinutes(1));
			(await Items().TryInsertAsync(elsewhere)).Should().BeTrue();
			(await Items().GetOpenByExternalReferenceAsync(dept, "ca-UNIQUE"))?.DispatcherQueueItemId.Should().Be(voice.DispatcherQueueItemId);
			voice.State = (int)DispatcherQueueItemStates.Completed;
			(await Items().TryUpdateAsync(voice, 0)).Should().BeTrue();
			(await Items().GetOpenByExternalReferenceAsync(dept, "CA-Unique")).Should().BeNull("its only row is closed now");
		}

		[Test]
		public async Task The_offer_stamp_changes_only_the_last_offered_time()
		{
			var presence = new DispatcherPresence
			{
				DispatcherPresenceId = Guid.NewGuid().ToString(), DepartmentId = 92, UserId = "offer-stamp", State = (int)DispatcherPresenceStates.OnBreak,
				StateChangedOn = Now, SignedInOn = Now
			};
			(await Presences().TryInsertAsync(presence)).Should().BeTrue();

			(await Presences().SetLastOfferedOnAsync(presence.DispatcherPresenceId.ToUpperInvariant(), Now.AddMinutes(3))).Should().BeTrue();

			var read = await Presences().GetForUserAsync(92, "offer-stamp");
			read.LastOfferedOn.Should().Be(Now.AddMinutes(3));
			read.State.Should().Be((int)DispatcherPresenceStates.OnBreak);
		}

		[Test]
		public async Task Purging_removes_old_closed_items_with_their_history_and_messages_only()
		{
			var old = NewItem(departmentId: 90, state: DispatcherQueueItemStates.Completed, created: Now.AddDays(-200));
			var recent = NewItem(departmentId: 90, state: DispatcherQueueItemStates.Completed, created: Now.AddDays(-2));
			var openOld = NewItem(departmentId: 90, created: Now.AddDays(-200));
			foreach (var item in new[] { old, recent, openOld })
				await Items().InsertAsync(item, CancellationToken.None, true);

			await Events().InsertAsync(new DispatcherQueueEvent
			{
				DispatcherQueueEventId = Guid.NewGuid().ToString(), DepartmentId = 90, DispatcherQueueItemId = old.DispatcherQueueItemId,
				EventType = (int)DispatcherQueueEventTypes.Completed, OccurredOn = Now.AddDays(-200)
			}, CancellationToken.None, true);
			await Messages().InsertAsync(new DispatcherConversationMessage
			{
				DispatcherConversationMessageId = Guid.NewGuid().ToString(), DepartmentId = 90, DispatcherQueueItemId = old.DispatcherQueueItemId,
				Direction = (int)DispatcherMessageDirections.Inbound, Body = "old", CreatedOn = Now.AddDays(-200), ProviderMessageId = "SM-old"
			}, CancellationToken.None, true);

			(await Items().PurgeClosedBeforeAsync(Now.AddDays(-180))).Should().Be(1);

			(await Items().GetItemAsync(old.DispatcherQueueItemId)).Should().BeNull();
			(await Items().GetItemAsync(recent.DispatcherQueueItemId)).Should().NotBeNull();
			(await Items().GetItemAsync(openOld.DispatcherQueueItemId)).Should().NotBeNull("open work is never purged");
			(await Events().GetForItemAsync(old.DispatcherQueueItemId)).Should().BeEmpty();
			(await Messages().GetByProviderMessageIdAsync("SM-old")).Should().BeNull();
		}

		[Test]
		public async Task Messages_are_found_by_provider_id_and_item()
		{
			var item = NewItem();
			await Items().InsertAsync(item, CancellationToken.None, true);
			await Messages().InsertAsync(new DispatcherConversationMessage
			{
				DispatcherConversationMessageId = Guid.NewGuid().ToString(), DepartmentId = Dept, DispatcherQueueItemId = item.DispatcherQueueItemId,
				Direction = (int)DispatcherMessageDirections.Inbound, Body = new string('x', 3000), CreatedOn = Now, ProviderMessageId = "SM-Abc"
			}, CancellationToken.None, true);

			(await Messages().GetByProviderMessageIdAsync("sm-abc")).Should().NotBeNull();
			(await Messages().GetForItemAsync(item.DispatcherQueueItemId)).Single().Body.Length.Should().Be(3000);
		}

		[Test]
		public async Task A_provider_message_is_stored_once_and_messages_without_one_are_not_limited()
		{
			var item = NewItem();
			await Items().InsertAsync(item, CancellationToken.None, true);

			DispatcherConversationMessage Message(string providerId, DispatcherMessageDirections direction = DispatcherMessageDirections.Inbound) => new DispatcherConversationMessage
			{
				DispatcherConversationMessageId = Guid.NewGuid().ToString(), DepartmentId = Dept, DispatcherQueueItemId = item.DispatcherQueueItemId,
				Direction = (int)direction, Body = "hello", CreatedOn = Now, ProviderMessageId = providerId
			};

			(await Messages().TryInsertAsync(Message("SM-dup"))).Should().BeTrue();
			(await Messages().TryInsertAsync(Message("sm-DUP"))).Should().BeFalse("the provider id is unique regardless of case (UX_DispatcherConversationMessages_Provider)");
			(await Messages().TryInsertAsync(Message(null, DispatcherMessageDirections.Note))).Should().BeTrue();
			(await Messages().TryInsertAsync(Message(null, DispatcherMessageDirections.Outbound))).Should().BeTrue("replies and notes carry no provider id");

			(await Messages().GetForItemAsync(item.DispatcherQueueItemId)).Should().HaveCount(3);
		}

		[Test]
		public async Task One_presence_row_per_member_and_lookups_ignore_user_id_case()
		{
			var presence = new DispatcherPresence
			{
				DispatcherPresenceId = Guid.NewGuid().ToString(), DepartmentId = Dept, UserId = "Mixed-Case-Ann", State = (int)DispatcherPresenceStates.Available,
				StateChangedOn = Now, SignedInOn = Now, CallbackNumber = "+15551230009"
			};
			(await Presences().TryInsertAsync(presence)).Should().BeTrue();

			var duplicate = new DispatcherPresence { DepartmentId = Dept, UserId = "Mixed-Case-Ann", StateChangedOn = Now };
			if (IsPostgres)
				(await Presences().TryInsertAsync(duplicate)).Should().BeFalse("the unique (department, user) index refuses a second row");
			else
				(await Presences().TryInsertAsync(duplicate)).Should().BeFalse();

			var read = await Presences().GetForUserAsync(Dept, "mixed-case-ann");
			read.Should().NotBeNull();
			read.CallbackNumber.Should().Be("+15551230009");
			(await Presences().GetSignedInAsync()).Should().Contain(x => x.DispatcherPresenceId == presence.DispatcherPresenceId);

			read.State = (int)DispatcherPresenceStates.Offline;
			await Presences().SaveOrUpdateAsync(read, CancellationToken.None, true);
			(await Presences().GetSignedInAsync()).Should().NotContain(x => x.DispatcherPresenceId == presence.DispatcherPresenceId);
		}

		[Test]
		public async Task Presence_writes_are_conditional_on_the_signed_in_session()
		{
			// PR 589: the heartbeat, the duty carry-on and the sign-off each act only on the session they read.
			var signedIn = Now.AddHours(-2);
			var presence = new DispatcherPresence
			{
				DispatcherPresenceId = Guid.NewGuid().ToString(), DepartmentId = Dept, UserId = "Session-Ann", State = (int)DispatcherPresenceStates.Available,
				StateChangedOn = signedIn, SignedInOn = signedIn, LastSeenOn = signedIn, AwayReason = "x", MissedOffers = 2
			};
			(await Presences().TryInsertAsync(presence)).Should().BeTrue();
			var stored = await Presences().GetForUserAsync(Dept, "session-ann");

			(await Presences().TouchAsync(presence.DispatcherPresenceId.ToUpperInvariant(), Now)).Should().BeTrue();
			var otherSession = await Presences().GetForUserAsync(Dept, "session-ann");
			otherSession.SignedInOn = stored.SignedInOn.Value.AddSeconds(1);
			(await Presences().TrySetDutyAsync(otherSession, (int)DispatcherDutyModes.Scheduled, 3, 100, Now.AddHours(8))).Should().BeFalse("another session");
			(await Presences().TrySetDutyAsync(stored, (int)DispatcherDutyModes.Unscheduled, 3, 100, null)).Should().BeTrue();
			(await Presences().TrySignOffAsync(presence.DispatcherPresenceId, stored.SignedInOn.Value.AddSeconds(1), Now)).Should().BeFalse("another session");

			var touched = await Presences().GetForUserAsync(Dept, "Session-Ann");
			touched.LastSeenOn.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1));
			touched.State.Should().Be((int)DispatcherPresenceStates.Available, "the heartbeat writes nothing else");
			touched.DutyMode.Should().Be((int)DispatcherDutyModes.Unscheduled);
			touched.DutyEndsOn.Should().BeNull();

			(await Presences().TrySignOffAsync(presence.DispatcherPresenceId, touched.SignedInOn, Now)).Should().BeTrue();
			(await Presences().TrySignOffAsync(presence.DispatcherPresenceId, touched.SignedInOn, Now)).Should().BeFalse("already signed off");
			(await Presences().TouchAsync(presence.DispatcherPresenceId, Now.AddMinutes(1))).Should().BeFalse("a heartbeat cannot bring it back");
			(await Presences().TrySetDutyAsync(touched, (int)DispatcherDutyModes.Scheduled, 3, 100, Now)).Should().BeFalse();

			var off = await Presences().GetForUserAsync(Dept, "Session-Ann");
			off.State.Should().Be((int)DispatcherPresenceStates.Offline);
			off.AwayReason.Should().BeNull();
			off.MissedOffers.Should().Be(0);
			off.LastSeenOn.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1));
		}

		[Test]
		public async Task The_duty_carry_on_and_the_return_from_break_write_only_what_the_caller_read()
		{
			// PR 589 round 2: a duty another worker moved on, and a sign-off or later break, win over a stale write.
			var signedIn = Now.AddHours(-3);
			var presence = new DispatcherPresence
			{
				DispatcherPresenceId = Guid.NewGuid().ToString(), DepartmentId = Dept, UserId = "Duty-Bob", State = (int)DispatcherPresenceStates.OnBreak,
				StateChangedOn = signedIn, SignedInOn = signedIn, LastSeenOn = signedIn, DutyMode = (int)DispatcherDutyModes.Scheduled, DutyShiftId = 3,
				DutyShiftDayId = 100, DutyEndsOn = Now.AddMinutes(-1), ActiveBreakId = "Break-One", MissedOffers = 2
			};
			(await Presences().TryInsertAsync(presence)).Should().BeTrue();
			var evaluated = await Presences().GetForUserAsync(Dept, "duty-bob");

			// Another worker carries the session on to the next shift day first.
			(await Presences().TrySetDutyAsync(evaluated, (int)DispatcherDutyModes.Scheduled, 3, 101, Now.AddHours(8))).Should().BeTrue();
			(await Presences().TrySetDutyAsync(evaluated, (int)DispatcherDutyModes.Unscheduled, 3, 100, null)).Should().BeFalse("the duty changed since it was read");

			var carried = await Presences().GetForUserAsync(Dept, "Duty-Bob");
			carried.DutyShiftDayId.Should().Be(101);
			carried.DutyEndsOn.Should().BeCloseTo(Now.AddHours(8), TimeSpan.FromMilliseconds(1));

			// Back from a break other than the one on the row: nothing written.
			var otherBreak = await Presences().GetForUserAsync(Dept, "Duty-Bob");
			otherBreak.ActiveBreakId = "Break-Two";
			(await Presences().TryReturnFromBreakAsync(otherBreak, Now, Now)).Should().BeFalse("a later break is not ended by an older one's return");

			(await Presences().TryReturnFromBreakAsync(carried, Now, null)).Should().BeTrue();
			var back = await Presences().GetForUserAsync(Dept, "Duty-Bob");
			back.State.Should().Be((int)DispatcherPresenceStates.Available);
			back.ActiveBreakId.Should().BeNull();
			back.MissedOffers.Should().Be(0);
			back.LastSeenOn.Should().BeCloseTo(signedIn, TimeSpan.FromMilliseconds(1), "LastSeenOn moves only for the dispatcher's own return");

			// A sign-off committed after the read keeps the row offline.
			(await Presences().TrySignOffAsync(back.DispatcherPresenceId, back.SignedInOn, Now)).Should().BeTrue();
			(await Presences().TryReturnFromBreakAsync(back, Now, Now)).Should().BeFalse("signed off since the read");
			(await Presences().GetForUserAsync(Dept, "Duty-Bob")).State.Should().Be((int)DispatcherPresenceStates.Offline);
		}

		[Test]
		public async Task The_sign_in_write_needs_the_state_session_and_break_it_read()
		{
			// PR 589 round 3: a sign-in, a break or a sign-off committed after the sign-in read the row wins over its write.
			var signedOff = Now.AddHours(-1);
			var presence = new DispatcherPresence
			{
				DispatcherPresenceId = Guid.NewGuid().ToString(), DepartmentId = Dept, UserId = "SignIn-Cat", State = (int)DispatcherPresenceStates.Offline,
				StateChangedOn = signedOff, LastOfferedOn = signedOff, CallbackNumber = "+15555550100"
			};
			(await Presences().TryInsertAsync(presence)).Should().BeTrue();
			var read = await Presences().GetForUserAsync(Dept, "signin-cat");

			var signIn = await Presences().GetForUserAsync(Dept, "signin-cat");
			signIn.State = (int)DispatcherPresenceStates.Available;
			signIn.StateChangedOn = Now;
			signIn.SignedInOn = Now;
			signIn.LastSeenOn = Now;
			signIn.DutyMode = (int)DispatcherDutyModes.Scheduled;
			signIn.DutyShiftId = 3;
			signIn.DutyShiftDayId = 100;
			signIn.DutyEndsOn = Now.AddHours(8);
			signIn.DeviceKind = "web";
			signIn.CallbackNumber = "+15555550199";

			var stale = new DispatcherPresence { DispatcherPresenceId = read.DispatcherPresenceId, State = read.State, SignedInOn = Now.AddMinutes(-5) };
			(await Presences().TrySignInAsync(signIn, stale, cancellationToken: CancellationToken.None)).Should().BeFalse("another session was read");

			(await Presences().TrySignInAsync(signIn, read)).Should().BeTrue("the row is still the signed-off one read");
			var stored = await Presences().GetForUserAsync(Dept, "SignIn-Cat");
			stored.State.Should().Be((int)DispatcherPresenceStates.Available);
			stored.SignedInOn.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1));
			stored.DutyShiftDayId.Should().Be(100);
			stored.DutyEndsOn.Should().BeCloseTo(Now.AddHours(8), TimeSpan.FromMilliseconds(1));
			stored.DeviceKind.Should().Be("web");
			stored.CallbackNumber.Should().Be("+15555550199");
			stored.LastOfferedOn.Should().BeCloseTo(signedOff, TimeSpan.FromMilliseconds(1), "the sign-in writes only its own columns");

			(await Presences().TrySignInAsync(signIn, read)).Should().BeFalse("the row read was signed off; it is signed in now");

			// On break: the refresh is conditional on the break read (case-insensitive id).
			stored.State = (int)DispatcherPresenceStates.OnBreak;
			stored.ActiveBreakId = "Break-Cat";
			(await Presences().TrySignInAsync(stored, await Presences().GetForUserAsync(Dept, "signin-cat"))).Should().BeTrue();
			var onBreak = await Presences().GetForUserAsync(Dept, "signin-cat");
			var otherBreak = new DispatcherPresence { DispatcherPresenceId = onBreak.DispatcherPresenceId, State = onBreak.State, SignedInOn = onBreak.SignedInOn, ActiveBreakId = "Break-Other" };
			(await Presences().TrySignInAsync(onBreak, otherBreak)).Should().BeFalse("another break was read");
			var sameBreak = new DispatcherPresence { DispatcherPresenceId = onBreak.DispatcherPresenceId, State = onBreak.State, SignedInOn = onBreak.SignedInOn, ActiveBreakId = "break-cat" };
			(await Presences().TrySignInAsync(onBreak, sameBreak)).Should().BeTrue();

			// PR 589 round 4: a sign-in that supplies no callback number leaves the stored one alone (one saved since its read stands).
			var refresh = await Presences().GetForUserAsync(Dept, "signin-cat");
			var refreshRead = await Presences().GetForUserAsync(Dept, "signin-cat");
			refresh.CallbackNumber = null;
			refresh.SignedInOn = Now.AddMinutes(1);
			(await Presences().TrySignInAsync(refresh, refreshRead)).Should().BeTrue();
			var kept = await Presences().GetForUserAsync(Dept, "signin-cat");
			kept.CallbackNumber.Should().Be("+15555550199");
			kept.SignedInOn.Should().BeCloseTo(Now.AddMinutes(1), TimeSpan.FromMilliseconds(1));
		}

		[Test]
		public async Task A_withdrawal_write_needs_the_source_it_checked()
		{
			var row = new ShiftDispatcher
			{
				// A shift of its own: the fixture's database is shared by the tests, and shift 3's roster is counted elsewhere.
				ShiftDispatcherId = Guid.NewGuid().ToString(), DepartmentId = Dept, ShiftId = 77, ShiftDayId = 7700, UserId = "Signup-Cat",
				Source = (int)ShiftDispatcherSources.Assigned, Status = (int)ShiftDispatcherStatuses.Active, AddedOn = Now
			};
			await Dispatchers().InsertAsync(row, CancellationToken.None, true);

			row.Status = (int)ShiftDispatcherStatuses.Denied;
			row.ReviewedByUserId = "Signup-Cat";
			row.ReviewedOn = Now;
			row.Note = "Withdrawn";
			(await Dispatchers().TryUpdateReviewWithSourceAsync(row, (int)ShiftDispatcherSources.Signup)).Should().BeFalse("a manager's assignment now");
			(await Dispatchers().GetByShiftIdAsync(77)).Single(x => x.ShiftDispatcherId == row.ShiftDispatcherId).Status
				.Should().Be((int)ShiftDispatcherStatuses.Active);

			(await Dispatchers().TryUpdateReviewWithSourceAsync(row, (int)ShiftDispatcherSources.Assigned)).Should().BeTrue();
			var stored = (await Dispatchers().GetByShiftIdAsync(77)).Single(x => x.ShiftDispatcherId == row.ShiftDispatcherId);
			stored.Status.Should().Be((int)ShiftDispatcherStatuses.Denied);
			stored.Note.Should().Be("Withdrawn");
			stored.ReviewedOn.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1));
		}

		[Test]
		public async Task One_standing_row_per_shift_and_dispatcher_whatever_the_case_but_day_rows_are_free()
		{
			// PR 589: two editors adding the same dispatcher at once cannot both insert a standing row.
			ShiftDispatcher Row(string userId, int? shiftDayId) => new ShiftDispatcher
			{
				ShiftDispatcherId = Guid.NewGuid().ToString(), DepartmentId = Dept, ShiftId = 4242, ShiftDayId = shiftDayId, UserId = userId,
				Source = (int)ShiftDispatcherSources.Assigned, Status = (int)ShiftDispatcherStatuses.Active, AddedOn = Now
			};

			await Dispatchers().InsertAsync(Row("Standing-Ann", null), CancellationToken.None, true);

			Func<Task> second = () => Dispatchers().InsertAsync(Row("standing-ann", null), CancellationToken.None, true);
			await second.Should().ThrowAsync<Exception>("UX_ShiftDispatchers_Standing");

			await Dispatchers().InsertAsync(Row("standing-ann", 900), CancellationToken.None, true);
			await Dispatchers().InsertAsync(Row("standing-ann", 900), CancellationToken.None, true);
			(await Dispatchers().GetByShiftIdAsync(4242)).Should().HaveCount(3);
		}

		[Test]
		public async Task Break_transitions_are_conditional_and_alerts_are_stamped_once()
		{
			var planned = new DispatcherBreak
			{
				DispatcherBreakId = Guid.NewGuid().ToString(), DepartmentId = Dept, UserId = "Ann-Break", BreakType = (int)DispatcherBreakTypes.Meal,
				State = (int)DispatcherBreakStates.Scheduled, ScheduledStartOn = Now.AddMinutes(20), DurationMinutes = 60, CreatedOn = Now, ShiftDayId = 100
			};
			await Breaks().InsertAsync(planned, CancellationToken.None, true);

			(await Breaks().GetOpenForUserAsync(Dept, "ann-break", Now.AddHours(-1), Now.AddHours(2))).Should().ContainSingle();
			(await Breaks().GetForTimersAsync(Now.AddMinutes(30), Now.AddHours(-1))).Should().Contain(x => x.DispatcherBreakId == planned.DispatcherBreakId);
			(await Breaks().GetForShiftDayAsync(100)).Should().ContainSingle();

			var moved = new DispatcherBreak { DispatcherBreakId = planned.DispatcherBreakId, State = planned.State, DurationMinutes = 60, ScheduledStartOn = Now.AddMinutes(25) };
			(await Breaks().TryMarkAlertAsync(moved, "ReminderSentOn", Now)).Should().BeFalse("the timer read another plan than the one stored");
			var started = new DispatcherBreak { DispatcherBreakId = planned.DispatcherBreakId, State = (int)DispatcherBreakStates.Active, DurationMinutes = 60, ScheduledStartOn = planned.ScheduledStartOn };
			(await Breaks().TryMarkAlertAsync(started, "ReminderSentOn", Now)).Should().BeFalse("the stored break is not in the state the timer read");

			// PR 589 round 2: a claim whose push was not accepted is given back, only by the claim that set it (sub-millisecond ticks
			// included: PostgreSQL keeps microseconds).
			var claim = Now.AddTicks(1234);
			(await Breaks().TryMarkAlertAsync(planned, "DueAlertSentOn", claim)).Should().BeTrue();
			(await Breaks().TryClearAlertAsync(planned.DispatcherBreakId, "DueAlertSentOn", claim.AddMinutes(1))).Should().BeFalse("another claim's stamp");
			(await Breaks().TryClearAlertAsync(planned.DispatcherBreakId.ToUpperInvariant(), "DueAlertSentOn", claim)).Should().BeTrue();
			(await Breaks().TryMarkAlertAsync(planned, "DueAlertSentOn", Now)).Should().BeTrue("the next pass claims it again");
			Func<Task> injectedClear = () => Breaks().TryClearAlertAsync(planned.DispatcherBreakId, "Note; DROP TABLE x", Now);
			await injectedClear.Should().ThrowAsync<ArgumentOutOfRangeException>();

			(await Breaks().TryMarkAlertAsync(planned, "ReminderSentOn", Now)).Should().BeTrue();
			(await Breaks().TryMarkAlertAsync(planned, "ReminderSentOn", Now.AddMinutes(1))).Should().BeFalse();
			Func<Task> injected = () => Breaks().TryMarkAlertAsync(planned, "Note; DROP TABLE x", Now);
			await injected.Should().ThrowAsync<ArgumentOutOfRangeException>();

			planned.State = (int)DispatcherBreakStates.Active;
			planned.StartedOn = Now.AddMinutes(-10);
			planned.ExpectedReturnOn = Now.AddMinutes(50);
			(await Breaks().TryTransitionAsync(planned, (int)DispatcherBreakStates.Active)).Should().BeFalse("it is still Scheduled");
			(await Breaks().TryTransitionAsync(planned, (int)DispatcherBreakStates.Scheduled)).Should().BeTrue();

			var active = await Breaks().GetActiveForUserAsync(Dept, "ANN-BREAK");
			active.ExpectedReturnOn.Should().Be(Now.AddMinutes(50));
			active.ReminderSentOn.Should().Be(Now, "the transition leaves the alert stamps alone");
			(await Breaks().GetForDepartmentInRangeAsync(Dept, Now.AddDays(5), Now.AddDays(6))).Should().Contain(x => x.DispatcherBreakId == planned.DispatcherBreakId,
				"active breaks are always in range");
		}

		[Test]
		public async Task Observed_break_updates_need_the_read_plan_and_reset_reminders_in_the_same_write()
		{
			var planned = new DispatcherBreak
			{
				DispatcherBreakId = Guid.NewGuid().ToString(), DepartmentId = Dept, UserId = "Obs-Break", BreakType = (int)DispatcherBreakTypes.Break,
				State = (int)DispatcherBreakStates.Scheduled, ScheduledStartOn = Now.AddMinutes(40).AddTicks(1234560), DurationMinutes = 15, CreatedOn = Now,
				ReminderSentOn = Now, DueAlertSentOn = Now, ReturnAlertSentOn = Now
			};
			await Breaks().InsertAsync(planned, CancellationToken.None, true);
			var read = await Breaks().GetByIdAsync(planned.DispatcherBreakId);
			var observed = new DispatcherBreak { DispatcherBreakId = read.DispatcherBreakId, State = read.State, DurationMinutes = read.DurationMinutes, ScheduledStartOn = read.ScheduledStartOn };

			var stale = new DispatcherBreak { DispatcherBreakId = read.DispatcherBreakId, State = read.State, DurationMinutes = 30, ScheduledStartOn = read.ScheduledStartOn };
			read.ScheduledStartOn = Now.AddHours(2);
			(await Breaks().TryUpdateObservedAsync(read, stale, true)).Should().BeFalse("the plan read was a 30-minute break");

			(await Breaks().TryUpdateObservedAsync(read, observed, true)).Should().BeTrue("the stored plan is the one read back, to the database's precision");
			var replanned = await Breaks().GetByIdAsync(planned.DispatcherBreakId);
			replanned.ScheduledStartOn.Should().Be(Now.AddHours(2));
			replanned.ReminderSentOn.Should().BeNull();
			replanned.DueAlertSentOn.Should().BeNull();
			replanned.ReturnAlertSentOn.Should().Be(Now, "only the plan reminders reset");

			(await Breaks().TryUpdateObservedAsync(read, observed, true)).Should().BeFalse("the plan moved with the first write");

			var ancient = new DispatcherBreak
			{
				DispatcherBreakId = Guid.NewGuid().ToString(), DepartmentId = Dept, UserId = "Obs-Break", State = (int)DispatcherBreakStates.Scheduled,
				ScheduledStartOn = Now.AddDays(-3), DurationMinutes = 15, CreatedOn = Now.AddDays(-3)
			};
			await Breaks().InsertAsync(ancient, CancellationToken.None, true);
			(await Breaks().GetForTimersAsync(Now.AddHours(2), Now.AddHours(-25))).Should().NotContain(x => x.DispatcherBreakId == ancient.DispatcherBreakId);
			(await Breaks().GetOverdueScheduledAsync(Now.AddHours(-25), 50)).Should().Contain(x => x.DispatcherBreakId == ancient.DispatcherBreakId,
				"a break the timer window passed by is still found for the catch-up");
			(await Breaks().GetOverdueScheduledAsync(Now.AddHours(-25), 1)).Should().HaveCount(1);
		}

		[Test]
		public async Task A_break_start_writes_only_the_start_columns_and_needs_the_read_plan()
		{
			// PR 589 round 3: a note or shift-day edit saved after the start read the plan stands; a moved plan refuses the start.
			var planned = new DispatcherBreak
			{
				DispatcherBreakId = Guid.NewGuid().ToString(), DepartmentId = Dept, UserId = "Start-Break", BreakType = (int)DispatcherBreakTypes.Meal,
				State = (int)DispatcherBreakStates.Scheduled, ScheduledStartOn = Now.AddMinutes(5).AddTicks(1234560), DurationMinutes = 15, Note = "Old note",
				ShiftId = 3, ShiftDayId = 100, CreatedOn = Now, ReminderSentOn = Now
			};
			await Breaks().InsertAsync(planned, CancellationToken.None, true);
			var read = await Breaks().GetByIdAsync(planned.DispatcherBreakId);
			var observed = new DispatcherBreak { DispatcherBreakId = read.DispatcherBreakId, State = read.State, DurationMinutes = read.DurationMinutes, ScheduledStartOn = read.ScheduledStartOn };

			// A supervisor's edit lands after the read (plan start and length unchanged).
			var edited = await Breaks().GetByIdAsync(planned.DispatcherBreakId);
			edited.Note = "New note";
			edited.ShiftDayId = 101;
			(await Breaks().TryUpdateObservedAsync(edited, observed, false)).Should().BeTrue();

			read.State = (int)DispatcherBreakStates.Active;
			read.DurationMinutes = 20;
			read.StartedOn = Now;
			read.ExpectedReturnOn = Now.AddMinutes(20);
			read.UpdatedByUserId = "start-break";
			read.UpdatedOn = Now;
			var moved = new DispatcherBreak { DispatcherBreakId = read.DispatcherBreakId, State = observed.State, DurationMinutes = 30, ScheduledStartOn = observed.ScheduledStartOn };
			(await Breaks().TryStartObservedAsync(read, moved)).Should().BeFalse("the plan read was a 30-minute break");

			(await Breaks().TryStartObservedAsync(read, observed)).Should().BeTrue();
			var started = await Breaks().GetByIdAsync(planned.DispatcherBreakId);
			started.State.Should().Be((int)DispatcherBreakStates.Active);
			started.DurationMinutes.Should().Be(20);
			started.StartedOn.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1));
			started.ExpectedReturnOn.Should().BeCloseTo(Now.AddMinutes(20), TimeSpan.FromMilliseconds(1));
			started.Note.Should().Be("New note", "the edit saved after the read stands");
			started.ShiftDayId.Should().Be(101);
			started.BreakType.Should().Be((int)DispatcherBreakTypes.Meal);
			started.ReminderSentOn.Should().BeCloseTo(Now, TimeSpan.FromMilliseconds(1), "alert stamps are untouched");

			(await Breaks().TryStartObservedAsync(read, observed)).Should().BeFalse("already started");
		}

		[Test]
		public async Task Break_start_lock_needs_a_transaction_and_is_taken_inside_one()
		{
			var (connections, configuration, queries) = Parts();
			Func<Task> outside = () => Breaks().LockDepartmentForBreakStartAsync(Dept);
			await outside.Should().ThrowAsync<InvalidOperationException>();

			using var unitOfWork = new Resgrid.Repositories.DataRepository.Transactions.UnitOfWork(connections);
			var repository = new DispatcherBreaksRepository(connections, configuration, unitOfWork, queries);
			await unitOfWork.CreateOrGetConnectionAsync();
			await repository.LockDepartmentForBreakStartAsync(Dept);
			await repository.LockDepartmentForBreakStartAsync(Dept);
			unitOfWork.CommitChanges();
		}

		[Test]
		public async Task Duty_rows_join_their_shift_days_and_settings_are_one_per_shift()
		{
			await using (var db = Connect(_connection))
			{
				await db.ExecuteAsync(IsPostgres
					? "INSERT INTO shifts (shiftid, departmentid, name, color, starttime, endtime, assignmenttype, requireapproval) VALUES (3, 7, 'Dispatch A', '#123456', '7:00 AM', '7:00 PM', 1, true); " +
					  "INSERT INTO shiftdays (shiftdayid, shiftid, day) VALUES (100, 3, '2026-11-19'), (101, 3, '2026-11-20'), (102, 3, '2026-12-25');"
					: "INSERT INTO Shifts (ShiftId, DepartmentId, Name, Color, StartTime, EndTime, AssignmentType, RequireApproval) VALUES (3, 7, 'Dispatch A', '#123456', '7:00 AM', '7:00 PM', 1, 1); " +
					  "INSERT INTO ShiftDays (ShiftDayId, ShiftId, Day) VALUES (100, 3, '2026-11-19'), (101, 3, '2026-11-20'), (102, 3, '2026-12-25');");
				// Day 100 kept the window it started with (M0445): the desk reads it rather than the shift's current times.
				await db.ExecuteAsync(IsPostgres
						? "UPDATE shiftdays SET startsonutc = @Start, endsonutc = @End WHERE shiftdayid = 100"
						: "UPDATE ShiftDays SET StartsOnUtc = @Start, EndsOnUtc = @End WHERE ShiftDayId = 100",
					new { Start = new DateTime(2026, 11, 19, 12, 0, 0), End = new DateTime(2026, 11, 20, 0, 0, 0) });
			}

			var days = (await Dispatchers().GetShiftDayTimesAsync(Dept, new[] { 3 }, new DateTime(2026, 11, 19), new DateTime(2026, 11, 20))).ToList();
			days.Select(x => x.ShiftDayId).Should().BeEquivalentTo(new[] { 100, 101 });
			days.First().ShiftName.Should().Be("Dispatch A");
			days.First().RequireApproval.Should().BeTrue();
			days.Single(x => x.ShiftDayId == 100).StartsOnUtc.Should().Be(new DateTime(2026, 11, 19, 12, 0, 0));
			days.Single(x => x.ShiftDayId == 100).EndsOnUtc.Should().Be(new DateTime(2026, 11, 20, 0, 0, 0));
			days.Single(x => x.ShiftDayId == 101).StartsOnUtc.Should().BeNull();
			(await Dispatchers().GetShiftDayTimesAsync(Dept, new int[0], new DateTime(2026, 11, 19), new DateTime(2026, 11, 20))).Should().BeEmpty();
			(await Dispatchers().GetShiftDayTimesByIdAsync(102)).Day.Should().Be(new DateTime(2026, 12, 25));

			await Dispatchers().SaveOrUpdateAsync(new ShiftDispatcher { DepartmentId = Dept, ShiftId = 3, UserId = "Ann-Roster", Source = 1, AddedOn = Now }, CancellationToken.None, true);
			await Dispatchers().SaveOrUpdateAsync(new ShiftDispatcher { DepartmentId = Dept, ShiftId = 3, ShiftDayId = 100, UserId = "bob", Source = 2, Status = 1, AddedOn = Now },
				CancellationToken.None, true);
			(await Dispatchers().GetByUserIdAsync(Dept, "ann-roster")).Should().ContainSingle();
			(await Dispatchers().GetByShiftIdAsync(3)).Should().HaveCount(2);

			await Settings().SaveOrUpdateAsync(new ShiftDispatchSetting { DepartmentId = Dept, ShiftId = 3, IsEnabled = true, MinimumOnDesk = 2, UpdatedOn = Now }, CancellationToken.None, true);
			Func<Task> second = () => Settings().InsertAsync(new ShiftDispatchSetting
			{
				ShiftDispatchSettingId = Guid.NewGuid().ToString(), DepartmentId = Dept, ShiftId = 3, UpdatedOn = Now
			}, CancellationToken.None, true);
			await second.Should().ThrowAsync<Exception>("one settings row per shift");
			(await Settings().GetByShiftIdAsync(3)).MinimumOnDesk.Should().Be(2);

			(await Dispatchers().DeleteByShiftIdAsync(3)).Should().Be(2);
			(await Settings().DeleteByShiftIdAsync(3)).Should().Be(1);
		}
	}
}
