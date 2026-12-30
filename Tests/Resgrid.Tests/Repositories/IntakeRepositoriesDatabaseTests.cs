using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.IO;
using System.Security.Cryptography;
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
using Resgrid.Model.Services;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Transactions;
using Resgrid.Repositories.DataRepository.Queries;
using Resgrid.Repositories.DataRepository.Queries.Common;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database proof for the M0323 intake tables on both engines: an intake message is claimed once per channel and provider
	/// id (without the collision ever raising), a failed claim is taken over by one retry only, counts and call lookups read the
	/// rows back, channel addresses match regardless of case and one live channel holds an address, voice sessions are unique per
	/// CallSid, and purges remove only old rows. Set RESGRID_ADP_SQLSERVER_TEST_CONNECTION / RESGRID_ADP_POSTGRES_TEST_CONNECTION
	/// (server-level connections) to run.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class IntakeRepositoriesDatabaseTests(DatabaseTypes type)
	{
		private const string Prefix = "intake_repositories_";
		private static readonly DateTime Base = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);

		private DatabaseTypes _previous;
		private bool _configured;
		private string _master, _connection, _database;
		private ServiceProvider _runner;

		private bool IsPostgres => type == DatabaseTypes.Postgres;

		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);

		private (IConnectionProvider, SqlConfiguration, IUnitOfWork, IQueryFactory) Parts()
		{
			var connections = new Mock<IConnectionProvider>();
			connections.Setup(c => c.Create()).Returns(() => Connect(_connection));
			SqlConfiguration configuration = IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
			var queries = new ConcurrentDictionary<Type, IQuery>();
			queries[typeof(InsertQuery)] = new InsertQuery(configuration);
			queries[typeof(UpdateQuery)] = new UpdateQuery(configuration);
			queries[typeof(SelectByIdQuery)] = new SelectByIdQuery(configuration);
			queries[typeof(SelectByDepartmentIdQuery)] = new SelectByDepartmentIdQuery(configuration);
			var list = new Mock<IQueryList>();
			list.Setup(l => l.RetrieveQueryList()).Returns(queries);
			return (connections.Object, configuration, Mock.Of<IUnitOfWork>(), new QueryFactory(list.Object));
		}

		private IntakeMessagesRepository Messages() { var (c, s, u, q) = Parts(); return new IntakeMessagesRepository(c, s, u, q); }
		private IntakeChannelsRepository Channels() { var (c, s, u, q) = Parts(); return new IntakeChannelsRepository(c, s, u, q); }
		private VoiceIntakeSessionsRepository Sessions() { var (c, s, _, q) = Parts(); return new VoiceIntakeSessionsRepository(c, s, new UnitOfWork(c), q); }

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
					await ((NpgsqlConnection)setup).ReloadTypesAsync();
					await setup.ExecuteAsync("CREATE TABLE planaddons (planaddonid varchar(36) PRIMARY KEY, addontype int NOT NULL, cost numeric NOT NULL, externalid citext, testexternalid citext);" +
						"CREATE TABLE featureflags (featureflagid serial PRIMARY KEY, flagkey citext NOT NULL, name citext, description citext, category citext, isenabledglobally boolean NOT NULL);" +
						"CREATE TABLE featureflagprerequisites (featureflagid int NOT NULL, requiredfeatureflagid int NOT NULL, requiredvalue citext);" +
						"INSERT INTO featureflags (flagkey, name, isenabledglobally) VALUES ('Ai.Enhanced', 'Enhanced AI', false);" +
						// The Calls columns the abandoned-claim lookup reads (types as M0001 creates them).
						"CREATE TABLE departments (departmentid int PRIMARY KEY); INSERT INTO departments (departmentid) VALUES (55);" +
						"CREATE TABLE calls (callid int PRIMARY KEY, departmentid int NOT NULL, sourceidentifier citext, callsource integer NOT NULL DEFAULT 0, " +
						"loggedon timestamp without time zone NOT NULL, isdeleted boolean NOT NULL, state integer NOT NULL DEFAULT 8);" +
						"CREATE TABLE callnotes (callnoteid int PRIMARY KEY, callid int NOT NULL);" +
						"CREATE TABLE dispatcherqueueitems (dispatcherqueueitemid varchar(36) PRIMARY KEY, departmentid int, callid int, state int, outcome int, completedbyuserid varchar(128), createdon timestamp without time zone);" +
						"CREATE TABLE callattachments (callattachmentid int PRIMARY KEY, callid int NOT NULL, callattachmenttype int, filename text, timestamp timestamp, data bytea, isprotected boolean, isdeleted boolean);" +
						"CREATE TABLE departmentdataprotectionpolicies (departmentid int PRIMARY KEY, state int NOT NULL);");
				}
				else
				{
					await setup.ExecuteAsync("CREATE TABLE [PlanAddons] ([PlanAddonId] nvarchar(36) PRIMARY KEY, [AddonType] int NOT NULL, [Cost] decimal(18,2) NOT NULL, [ExternalId] nvarchar(200), [TestExternalId] nvarchar(200));" +
						"CREATE TABLE [FeatureFlags] ([FeatureFlagId] int IDENTITY PRIMARY KEY, [FlagKey] nvarchar(200) NOT NULL, [Name] nvarchar(200), [Description] nvarchar(max), [Category] nvarchar(100), [IsEnabledGlobally] bit NOT NULL);" +
						"CREATE TABLE [FeatureFlagPrerequisites] ([FeatureFlagId] int NOT NULL, [RequiredFeatureFlagId] int NOT NULL, [RequiredValue] nvarchar(200));" +
						"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [IsEnabledGlobally]) VALUES ('Ai.Enhanced', 'Enhanced AI', 0);" +
						"CREATE TABLE [Departments] ([DepartmentId] int PRIMARY KEY); INSERT INTO [Departments] ([DepartmentId]) VALUES (55);" +
						"CREATE TABLE [Calls] ([CallId] int PRIMARY KEY, [DepartmentId] int NOT NULL, [SourceIdentifier] nvarchar(max) NULL, [CallSource] int NOT NULL DEFAULT 0, " +
						"[LoggedOn] datetime2 NOT NULL, [IsDeleted] bit NOT NULL, [State] int NOT NULL DEFAULT 8);" +
						"CREATE TABLE CallNotes (CallNoteId int PRIMARY KEY, CallId int NOT NULL);" +
						"CREATE TABLE DispatcherQueueItems (DispatcherQueueItemId nvarchar(36) PRIMARY KEY, DepartmentId int, CallId int, State int, Outcome int, CompletedByUserId nvarchar(128), CreatedOn datetime2);" +
						"CREATE TABLE CallAttachments (CallAttachmentId int PRIMARY KEY, CallId int NOT NULL, CallAttachmentType int, FileName nvarchar(max), [Timestamp] datetime2, Data varbinary(max), IsProtected bit, IsDeleted bit);" +
						"CREATE TABLE DepartmentDataProtectionPolicies (DepartmentId int PRIMARY KEY, State int NOT NULL);");
				}
			}

			var source = new Mock<IMigrationSource>();
			source.Setup(s => s.GetMigrations()).Returns(IsPostgres
				? new IMigration[] { new M0323_AddIntakeChannelsAndDedicatedNumbersPg(), new M0326_AddIntakeSpamScreeningPg(), new M0330_AddCallEmailUpdatesPg(), new M0332_AddVoiceIntakeRecordingPg(), new M0475_AddVoiceIntakeStartsPg(), new M0480_AddHostedDispatchLanguageApprovalsPg(), new M0481_AddHostedDispatchLanguageEvidencePg(), new M0484_AddHostedDispatchCaseRetentionPg(), new M0487_AddHostedDispatchDelegationsPg(), new M0493_AddPrivateIntakeDeskRecoveryPg(), new M0494_AddPrivateIntakeReviewPg(), new M0495_AddHostedDispatchMediaRunsPg(), new M0496_AddVoiceCarrierRecordingManifestPg(), new M0497_AddHostedCarrierRecordingControlPg(), new M0488_AddPrivateDispatchUsagePg(), new M0498_ProtectHistoricalVoiceEvidencePg(), new M0325_AddIntakeConversationsPg(), new M0499_ProtectPrivateIntakeProcessingPg(), new M0500_DurablePrivateDispatchReportingPg(), new M0515_AddMultipleDispatchNumbersPg() }
				: new IMigration[] { new M0323_AddIntakeChannelsAndDedicatedNumbers(), new M0326_AddIntakeSpamScreening(), new M0330_AddCallEmailUpdates(), new M0332_AddVoiceIntakeRecording(), new M0475_AddVoiceIntakeStarts(), new M0480_AddHostedDispatchLanguageApprovals(), new M0481_AddHostedDispatchLanguageEvidence(), new M0484_AddHostedDispatchCaseRetention(), new M0487_AddHostedDispatchDelegations(), new M0493_AddPrivateIntakeDeskRecovery(), new M0494_AddPrivateIntakeReview(), new M0495_AddHostedDispatchMediaRuns(), new M0496_AddVoiceCarrierRecordingManifest(), new M0497_AddHostedCarrierRecordingControl(), new M0488_AddPrivateDispatchUsage(), new M0498_ProtectHistoricalVoiceEvidence(), new M0325_AddIntakeConversations(), new M0499_ProtectPrivateIntakeProcessing(), new M0500_DurablePrivateDispatchReporting(), new M0515_AddMultipleDispatchNumbers() });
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
			foreach (var table in new[] { "IntakeMessages", "PrivateDispatchSmsReports", "HostedDispatchParticipantWithdrawals", "IntakeChannels", "VoiceIntakeSessions", "VoiceIntakeStarts", "CallAttachments", "DispatcherQueueItems", "Calls", "IntakeBlockedSenders", "HostedDispatchEvidenceControls", "HostedDispatchLanguageEvidence", "DepartmentDataProtectionPolicies" })
				await database.ExecuteAsync("DELETE FROM " + (IsPostgres ? table.ToLowerInvariant() : "[" + table + "]"));
		}

		private static IntakeMessage Message(string channelId, string providerId, DateTime receivedOn, int state = (int)IntakeMessageStates.Received, int? callId = null,
			int channelType = (int)IntakeChannelTypes.Sms) => new IntakeMessage
		{
			IntakeMessageId = Guid.NewGuid().ToString("D"), DepartmentId = 55, IntakeChannelId = channelId, ChannelType = channelType, ProviderMessageId = providerId,
			Sender = "+15305550199", State = state, CallId = callId, ReceivedOn = receivedOn
		};

		[Test]
		public async Task Restoring_a_snapshot_before_sms_stop_preserves_the_carrier_opt_out_fence()
		{
			var thread = Guid.NewGuid().ToString("D");
			var subject = $"smsStop/{thread}";
			var journal = Directory.CreateTempSubdirectory("resgrid-stop-journal-");
			var previous = (HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory,
				HostedDispatchLanguageConfig.EvidenceRetentionJournalKey, HostedDispatchLanguageConfig.EvidenceRestoreInProgress);
			var (connection, config, _, queries) = Parts();
			using var unitOfWork = new UnitOfWork(connection);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connection, config, unitOfWork, queries);
			await using var sql = Connect(_connection);
			var token = CancellationToken.None;
			try
			{
				HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory = journal.FullName;
				HostedDispatchLanguageConfig.EvidenceRetentionJournalKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
				await sql.ExecuteAsync("""
					INSERT INTO IntakeConversations (IntakeConversationId, DepartmentId, ChannelType, ParticipantAddress, State, Handler, StartedOn, LastActivityOn)
					VALUES (@Thread, 55, 1, '+15550001111', 1, 0, @On, @On)
					""", new { Thread = thread, On = Base });
				(await evidence.TryAppendAsync(new(55, subject, 1, "sealed")
				{
					RevokesParticipantAssistance = true
				}, null, token)).Should().BeTrue();
				await sql.ExecuteAsync("DELETE FROM HostedDispatchParticipantWithdrawals WHERE SubjectKey = @Subject; DELETE FROM HostedDispatchLanguageEvidence WHERE SubjectKey = @Subject;",
					new { Subject = subject });
				(await evidence.ReadParticipantWithdrawalAsync(55, subject, token)).Should().NotBeNull();

				HostedDispatchLanguageConfig.EvidenceRestoreInProgress = true;
				await evidence.ReplayRetentionJournalAsync(55, token);
				await evidence.ReplayRetentionJournalAsync(55, token);
				(await sql.ExecuteScalarAsync<bool>("SELECT OptedOut FROM IntakeConversations WHERE IntakeConversationId = @Thread", new { Thread = thread }))
					.Should().BeTrue();
				(await sql.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM HostedDispatchParticipantWithdrawals WHERE SubjectKey = @Subject",
					new { Subject = subject })).Should().Be(1);
			}
			finally
			{
				(HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory, HostedDispatchLanguageConfig.EvidenceRetentionJournalKey,
					HostedDispatchLanguageConfig.EvidenceRestoreInProgress) = previous;
				await sql.ExecuteAsync("DELETE FROM IntakeConversations WHERE IntakeConversationId = @Thread", new { Thread = thread });
				journal.Delete(recursive: true);
			}
		}

		[Test]
		public async Task Completed_sms_report_is_counted_once_after_raw_intake_expires()
		{
			const int callId = 1991;
			var repository = Messages();
			foreach (var sid in new[] { "SM00000000000000000000000000000001", "SM00000000000000000000000000000002" })
			{
				var message = Message("private-line", sid, Base);
				(await repository.TryClaimAsync(message)).Should().BeTrue();
				(await repository.CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, callId, "saved", Base)).Should().BeTrue();
			}

			await using var database = Connect(_connection);
			await database.ExecuteAsync("DELETE FROM IntakeMessages WHERE CallId = @Id", new { Id = callId });
			(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PrivateDispatchSmsReports WHERE DepartmentId = 55 AND CallId = @Id",
				new { Id = callId })).Should().Be(1);
		}

		[Test]
		public async Task Desk_recovery_lease_and_supervisor_receipt_survive_independent_repository_instances()
		{
			var message = Message("private-line", "SM11111111111111111111111111111111", Base);
			var token = CancellationToken.None;
			(await Messages().TryClaimAsync(message, token)).Should().BeTrue();
			await Messages().ScheduleDeskRecoveryAsync(message, IntakeDeskRecoveryKinds.SmsThread, "es", Base, token);
			(await Messages().TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Received,
				Base.AddMinutes(2), Base.AddMinutes(1), token)).Should().BeTrue();
			await Messages().ScheduleDeskRecoveryAsync(message, IntakeDeskRecoveryKinds.SmsReview, null, Base.AddMinutes(2), token);
			(await Messages().CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, 991, "saved", Base, token)).Should().BeTrue();
			var snapshots = await Task.WhenAll(Messages().ListDueDeskRecoveryAsync(Base, 10, token), Messages().ListDueDeskRecoveryAsync(Base, 10, token));
			var first = snapshots[0].Should().ContainSingle().Subject;
			var second = snapshots[1].Should().ContainSingle().Subject;
			first.DeskReviewStartedOnUtc.Should().Be(Base);
			first.ReceivedOn.Should().Be(Base.AddMinutes(2));
			first.DeskRecoveryKind.Should().Be((int)IntakeDeskRecoveryKinds.SmsThread);
			first.DeskRecoveryLanguage.Should().Be("es");
			(await Messages().GetDeskRecoveryCallIdsAsync(message.DepartmentId, [991], token)).Should().Equal(991);

			var due = Base.AddMinutes(2);
			var claims = await Task.WhenAll(Messages().TryMoveDeskRecoveryAsync(first, due, null, token), Messages().TryMoveDeskRecoveryAsync(second, due, null, token));
			claims.Count(claimed => claimed).Should().Be(1);
			(await Messages().ListDueDeskRecoveryAsync(Base, 10, token)).Should().BeEmpty();
			var leased = (await Messages().ListDueDeskRecoveryAsync(due, 10, token)).Should().ContainSingle().Subject;
			(await Messages().TryMoveDeskRecoveryAsync(leased, due.AddMinutes(1), due, token)).Should().BeTrue();
			var resumed = (await Messages().ListDueDeskRecoveryAsync(due.AddMinutes(1), 10, token)).Should().ContainSingle().Subject;
			resumed.DeskEscalatedOnUtc.Should().Be(due);
			(await Messages().TryMoveDeskRecoveryAsync(resumed, null, null, token)).Should().BeTrue();
			(await Messages().ListDueDeskRecoveryAsync(due.AddDays(1), 10, token)).Should().BeEmpty();
		}

		[Test]
		public async Task The_review_migration_recovers_existing_left_pending_claims_only_when_their_calls_still_need_review()
		{
			var token = CancellationToken.None;
			await using var database = Connect(_connection);
			var migration = _runner.GetRequiredService<IMigrationRunner>();
			var pending = new[] { 991, 992, 993 };
			var ids = new string[pending.Length];
			for (var index = 0; index < pending.Length; index++)
			{
				var callId = pending[index];
				var message = Message("private-line", $"SM{callId:D32}", Base);
				ids[index] = message.IntakeMessageId;
				await database.ExecuteAsync($"INSERT INTO Calls (CallId, DepartmentId, LoggedOn, IsDeleted, State) VALUES (@CallId, 55, @Base, {(IsPostgres ? "FALSE" : "0")}, @CallState)",
					new { CallId = callId, Base, CallState = index == 1 ? (int)CallStates.Active : (int)CallStates.Pending });
				await database.ExecuteAsync("INSERT INTO DispatcherQueueItems (DispatcherQueueItemId, DepartmentId, CallId, State, Outcome, CompletedByUserId, CreatedOn) VALUES (@Id, 55, @CallId, 3, @Outcome, 'dispatcher', @Base)",
					new { Id = Guid.NewGuid().ToString("D"), CallId = callId, Base, Outcome = index == 2 ? (int)DispatcherQueueItemOutcomes.NoActionNeeded : (int)DispatcherQueueItemOutcomes.LeftPending });
				await Messages().TryClaimAsync(message, token);
				await Messages().ScheduleDeskRecoveryAsync(message, IntakeDeskRecoveryKinds.SmsReview, null, Base, token);
				await Messages().CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, callId, "saved", Base, token);
				var open = await Messages().GetDeskRecoveryAsync(55, message.IntakeMessageId, token);
				await Messages().TryMoveDeskRecoveryAsync(open, null, null, token);
			}

			await database.ExecuteAsync("DELETE FROM PrivateDispatchSmsReports");
			migration.MigrateDown(493);
			try
			{
				migration.MigrateUp(494);
				(await Messages().ListDueDeskRecoveryAsync(DateTime.UtcNow.AddMinutes(1), 10, token)).Select(report => report.IntakeMessageId).Should().Equal(ids[0]);
			}
			finally
			{
				migration.MigrateUp();
			}
		}

		[Test]
		public async Task Open_reviews_survive_purge_and_a_late_report_reopens_a_reviewed_claim()
		{
			var message = Message("private", "SM10000000000000000000000000000001", Base);
			var token = CancellationToken.None;
			await Messages().TryClaimAsync(message, token);
			await Messages().ScheduleDeskRecoveryAsync(message, IntakeDeskRecoveryKinds.SmsReview, null, Base, token);
			var open = await Messages().GetDeskRecoveryAsync(55, message.IntakeMessageId, token);
			await Messages().TryMoveDeskRecoveryAsync(open, Base.AddMinutes(3), Base.AddMinutes(2), token);
			var escalated = await Messages().GetDeskRecoveryAsync(55, message.IntakeMessageId, token);

			(await Messages().PurgeReceivedBeforeAsync(Base.AddDays(1), token)).Should().Be(0);
			(await Messages().GetDeskRecoveryAsync(56, message.IntakeMessageId, token)).Should().BeNull();
			(await Messages().TryReviewMissingIntakeAsync(escalated, "supervisor", Base.AddMinutes(3), Base.AddMinutes(-7), token)).Should().BeFalse();
			var finished = Base.AddDays(2);
			(await Messages().TryReviewMissingIntakeAsync(escalated, "supervisor", finished, finished.AddMinutes(-10), token)).Should().BeTrue();
			var reviewed = await Messages().GetDeskRecoveryAsync(55, message.IntakeMessageId, token);
			reviewed.DeskReviewedByUserId.Should().Be("supervisor");
			reviewed.NextDeskRecoveryOnUtc.Should().BeNull();
			(await Messages().PurgeReceivedBeforeAsync(finished.AddMinutes(-1), token)).Should().Be(0);

			var completed = finished.AddMinutes(2);
			(await Messages().CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, 991, "saved", completed, token)).Should().BeTrue();
			var reopened = await Messages().GetDeskRecoveryAsync(55, message.IntakeMessageId, token);
			reopened.NextDeskRecoveryOnUtc.Should().Be(completed);
			(await Messages().PurgeReceivedBeforeAsync(completed.AddDays(7), token)).Should().Be(0);
			(await Messages().TryMoveDeskRecoveryAsync(reopened, null, null, token)).Should().BeTrue();
			(await Messages().PurgeReceivedBeforeAsync(completed.AddDays(7), token)).Should().Be(1);
		}

		[Test]
		public async Task One_private_intake_claim_can_create_only_one_call()
		{
			var claim = Guid.NewGuid().ToString("D");
			await using var database = Connect(_connection);
			var sql = $"INSERT INTO Calls (CallId, DepartmentId, LoggedOn, IsDeleted, IntakeClaimId) VALUES (@Id, 55, @Logged, {(IsPostgres ? "FALSE" : "0")}, @Claim)";
			await database.ExecuteAsync(sql, new { Id = 992, Logged = Base, Claim = claim });

			Func<Task> duplicate = () => database.ExecuteAsync(sql, new { Id = 993, Logged = Base, Claim = claim });
			await duplicate.Should().ThrowAsync<DbException>();
			(await Messages().GetCallIdByIntakeClaimAsync(55, claim, CancellationToken.None)).Should().Be(992);
			(await Messages().GetCallIdByIntakeClaimAsync(56, claim, CancellationToken.None)).Should().BeNull();
		}

		[Test]
		public async Task a_provider_message_is_claimed_once_per_channel_even_concurrently()
		{
			var repository = Messages();

			var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Messages().TryClaimAsync(Message("ch-1", "SM-1", Base))));

			claims.Count(c => c).Should().Be(1);
			(await repository.TryClaimAsync(Message("ch-2", "SM-1", Base))).Should().BeTrue("the same id on another channel is another message");
			(await repository.GetByProviderMessageIdAsync("ch-1", "sm-1")).Should().NotBeNull("provider ids match regardless of case");
		}

		private IntakeBlockedSendersRepository Blocked() { var (c, s, u, q) = Parts(); return new IntakeBlockedSendersRepository(c, s, u, q); }

		private static IntakeBlockedSender Block(string sender, DateTime blockedOn, DateTime? expiresOn, int departmentId = 55) => new IntakeBlockedSender
		{
			IntakeBlockedSenderId = Guid.NewGuid().ToString("D"), DepartmentId = departmentId, Sender = sender, ChannelType = (int)IntakeChannelTypes.Sms,
			Reason = IntakeBlockReasons.Spam, CallId = 900, BlockedByUserId = "dispatcher-1", BlockedOn = blockedOn, ExpiresOn = expiresOn
		};

		[Test]
		public async Task the_per_sender_lookup_reads_only_the_senders_recent_calls_newest_first()
		{
			var repository = Messages();
			var old = Message("ch-1", "SM-old", Base.AddHours(-2), (int)IntakeMessageStates.CallCreated, 800);
			var first = Message("ch-1", "SM-a", Base.AddMinutes(-40), (int)IntakeMessageStates.CallCreated, 801);
			var second = Message("ch-2", "SM-b", Base.AddMinutes(-10), (int)IntakeMessageStates.CallCreated, 802);
			var joined = Message("ch-1", "SM-c", Base.AddMinutes(-5), (int)IntakeMessageStates.AddedToCall, 802);
			var other = Message("ch-1", "SM-d", Base.AddMinutes(-5), (int)IntakeMessageStates.CallCreated, 803);
			other.Sender = "+19165550100";
			var email = Message("ch-3", "EM-1", Base.AddMinutes(-3), (int)IntakeMessageStates.CallCreated, 804, (int)IntakeChannelTypes.Email);
			email.Sender = "Dispatch@Mercy.org";
			// A signed webhook whose sender label is the same phone number: not the texter's history.
			var webhook = Message("ch-4", "WH-1", Base.AddMinutes(-2), (int)IntakeMessageStates.CallCreated, 805, (int)IntakeChannelTypes.Webhook);
			foreach (var message in new[] { old, first, second, joined, other, email, webhook })
				(await repository.TryClaimAsync(message)).Should().BeTrue();

			var phoneLines = new[] { (int)IntakeChannelTypes.Sms, (int)IntakeChannelTypes.Voice, (int)IntakeChannelTypes.WhatsApp };
			var rows = await repository.GetCallsCreatedBySenderSinceAsync(55, "+15305550199", Base.AddHours(-1), phoneLines);
			rows.Select(r => r.CallId).Should().Equal(new int?[] { 802, 801 }, "the webhook row with the same label is left out");

			(await repository.GetCallsCreatedBySenderSinceAsync(55, "dispatch@mercy.org", Base.AddHours(-1), new[] { (int)IntakeChannelTypes.Email }))
				.Should().ContainSingle("senders match regardless of case");
			(await repository.GetCallsCreatedBySenderSinceAsync(55, "dispatch@mercy.org", Base.AddHours(-1), phoneLines)).Should().BeEmpty();
			(await repository.GetCallsCreatedBySenderSinceAsync(56, "+15305550199", Base.AddHours(-1), phoneLines)).Should().BeEmpty();
		}

		[Test]
		public async Task a_renewal_never_shortens_a_block_or_ends_a_permanent_one()
		{
			var repository = Blocked();
			var block = Block("+15305550199", Base, Base.AddDays(30));
			(await repository.TryInsertAsync(block)).Should().BeTrue();

			// Two dismissals read the row at once; the one with the later end commits first, then the stale one.
			var later = await repository.GetCurrentAsync(55, "+15305550199");
			var stale = await repository.GetCurrentAsync(55, "+15305550199");
			later.ExpiresOn = Base.AddDays(90);
			stale.ExpiresOn = Base.AddDays(45);
			(await repository.RenewAsync(later)).Should().BeTrue();
			(await repository.RenewAsync(stale)).Should().BeTrue();
			(await repository.GetCurrentAsync(55, "+15305550199")).ExpiresOn.Should().BeCloseTo(Base.AddDays(90), TimeSpan.FromSeconds(1), "the later end stands");

			// A permanent renewal makes it permanent, and a finite one written after it does not end it.
			var permanent = await repository.GetCurrentAsync(55, "+15305550199");
			permanent.ExpiresOn = null;
			(await repository.RenewAsync(permanent)).Should().BeTrue();
			stale.ExpiresOn = Base.AddDays(120);
			(await repository.RenewAsync(stale)).Should().BeTrue();
			(await repository.GetCurrentAsync(55, "+15305550199")).ExpiresOn.Should().BeNull();
		}

		[Test]
		public async Task a_completion_never_clears_or_replaces_the_call_recorded_on_the_claim()
		{
			var repository = Messages();
			var message = Message("ch-1", "SM-late", Base);
			(await repository.TryClaimAsync(message)).Should().BeTrue();
			(await repository.CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, 900, "ok", Base.AddSeconds(1))).Should().BeTrue();

			// A late attempt that lost the claim reports a failure, or the duplicate call it made: neither unlinks call 900.
			(await repository.CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.Failed, null, "Failed", Base.AddSeconds(2))).Should().BeFalse();
			(await repository.CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, 901, "late", Base.AddSeconds(3))).Should().BeFalse();
			(await repository.CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, 900, "AfterSaveFailed", Base.AddSeconds(4)))
				.Should().BeTrue("the same call may be recorded again");

			var stored = await repository.GetByProviderMessageIdAsync("ch-1", "SM-late");
			stored.State.Should().Be((int)IntakeMessageStates.CallCreated);
			stored.CallId.Should().Be(900);
		}

		[Test]
		public async Task a_takeover_whose_lookup_failed_is_given_back_for_the_next_delivery()
		{
			var repository = Messages();
			var message = Message("ch-1", "SM-back", Base);
			(await repository.TryClaimAsync(message)).Should().BeTrue();
			var now = Base.AddMinutes(15);
			(await repository.TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Received, now, now.AddMinutes(-10))).Should().BeTrue();

			(await repository.ReleaseReclaimAsync(message.IntakeMessageId, now, Base)).Should().BeTrue();
			(await repository.GetByProviderMessageIdAsync("ch-1", "SM-back")).ReceivedOn.Should().BeCloseTo(Base, TimeSpan.FromSeconds(1));
			(await repository.TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Received, now.AddMinutes(1), now.AddMinutes(-9)))
				.Should().BeTrue("the next delivery takes it over at once");

			(await repository.CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, 902, "ok", now.AddMinutes(2))).Should().BeTrue();
			(await repository.ReleaseReclaimAsync(message.IntakeMessageId, now.AddMinutes(1), Base)).Should().BeFalse("a finished claim is never moved back");
		}

		[Test]
		public async Task a_stalled_takeover_never_gives_back_a_newer_owners_takeover()
		{
			var repository = Messages();
			var message = Message("ch-1", "SM-stall", Base);
			(await repository.TryClaimAsync(message)).Should().BeTrue();

			// Attempt A takes the abandoned claim over, then stalls past its own lease; attempt B takes it over from A.
			var claimedByA = Base.AddMinutes(15);
			(await repository.TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Received, claimedByA, claimedByA.AddMinutes(-10))).Should().BeTrue();
			var claimedByB = claimedByA.AddMinutes(11);
			(await repository.TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Received, claimedByB, claimedByB.AddMinutes(-10))).Should().BeTrue();

			// A's lookup fails late: its release must not move B's lease back (a third delivery would then take over while B builds the call).
			(await repository.ReleaseReclaimAsync(message.IntakeMessageId, claimedByA, Base)).Should().BeFalse();
			(await repository.GetByProviderMessageIdAsync("ch-1", "SM-stall")).ReceivedOn.Should().BeCloseTo(claimedByB, TimeSpan.FromSeconds(1));

			(await repository.ReleaseReclaimAsync(message.IntakeMessageId, claimedByB, Base)).Should().BeTrue("B may still give its own takeover back");
		}

		[Test]
		public async Task screenings_replace_only_what_they_are_allowed_to()
		{
			var repository = Messages();
			var created = Message("ch-1", "SM-s", Base, (int)IntakeMessageStates.CallCreated, 900);
			var joined = Message("ch-1", "SM-j", Base, (int)IntakeMessageStates.AddedToConversation, 900);
			(await repository.TryClaimAsync(created)).Should().BeTrue();
			(await repository.TryClaimAsync(joined)).Should().BeTrue();

			(await repository.SetScreeningAsync(55, 900, (int)IntakeScreenings.LikelyNotIncident, new[] { 0, 1 }, null, Base)).Should().BeTrue("unscreened (NULL) reads as None");
			(await repository.SetScreeningAsync(55, 900, (int)IntakeScreenings.LikelyNotIncident, new[] { 0, 1 }, null, Base)).Should().BeFalse("no change");
			(await repository.SetScreeningAsync(55, 900, (int)IntakeScreenings.DismissedAsSpam, new[] { 0, 1, 2 }, "dispatcher-1", Base.AddMinutes(1))).Should().BeTrue();
			(await repository.SetScreeningAsync(55, 900, (int)IntakeScreenings.None, new[] { 1 }, null, Base.AddMinutes(2))).Should().BeFalse("the AI never clears a dismissal");
			(await repository.SetScreeningAsync(56, 900, (int)IntakeScreenings.RepeatSender, new[] { 0, 1, 2, 3 }, null, Base)).Should().BeFalse("another department's call");

			var rows = await repository.GetByCallIdsAsync(55, new[] { 900 });
			rows.Should().ContainSingle("only the row that created the call carries the screening");
			rows[0].Screening.Should().Be((int)IntakeScreenings.DismissedAsSpam);
			rows[0].ScreenedByUserId.Should().Be("dispatcher-1");
			rows[0].ScreenedOn.Should().Be(Base.AddMinutes(1));
		}

		[Test]
		public async Task one_standing_block_per_sender_even_concurrently_and_expiry_and_lifting_apply()
		{
			var repository = Blocked();
			var inserts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Blocked().TryInsertAsync(Block("+15305550199", Base, Base.AddDays(30)))));
			inserts.Count(i => i).Should().Be(1);
			(await repository.TryInsertAsync(Block("+15305550199", Base, null, departmentId: 56))).Should().BeTrue("another department blocks on its own");

			(await repository.GetInForceAsync(55, "+15305550199", Base.AddDays(29))).Should().NotBeNull();
			(await repository.GetInForceAsync(55, "+15305550199", Base.AddDays(31))).Should().BeNull("expired");
			(await repository.GetCurrentAsync(55, "+15305550199")).Should().NotBeNull("an expired row stands until lifted or purged");

			var current = await repository.GetCurrentAsync(55, "+15305550199");
			current.ExpiresOn = Base.AddDays(60);
			current.BlockedByUserId = "dispatcher-2";
			(await repository.RenewAsync(current)).Should().BeTrue();
			(await repository.GetInForceAsync(55, "+15305550199", Base.AddDays(45))).BlockedByUserId.Should().Be("dispatcher-2");

			(await repository.RemoveAsync(56, current.IntakeBlockedSenderId, "admin-1", Base.AddDays(1))).Should().BeFalse("not that department's block");
			(await repository.RemoveAsync(55, current.IntakeBlockedSenderId, "admin-1", Base.AddDays(1))).Should().BeTrue();
			(await repository.RemoveAsync(55, current.IntakeBlockedSenderId, "admin-1", Base.AddDays(1))).Should().BeFalse("already lifted");
			(await repository.GetInForceAsync(55, "+15305550199", Base.AddDays(2))).Should().BeNull();
			(await repository.GetCurrentForDepartmentAsync(55)).Should().BeEmpty();
			(await repository.TryInsertAsync(Block("+15305550199", Base.AddDays(3), null))).Should().BeTrue("a lifted block makes room for a new one");
		}

		[Test]
		public async Task email_blocks_match_regardless_of_case()
		{
			var repository = Blocked();
			(await repository.TryInsertAsync(Block("dispatch@mercy.org", Base, null))).Should().BeTrue();
			(await repository.TryInsertAsync(Block("Dispatch@Mercy.ORG", Base, null))).Should().BeFalse("the same sender");
			(await repository.GetInForceAsync(55, "DISPATCH@mercy.org", Base)).Should().NotBeNull();
		}

		[Test]
		public async Task the_purge_removes_only_blocks_that_ended_before_the_cutoff()
		{
			var repository = Blocked();
			var lifted = Block("+15305550101", Base.AddDays(-200), null);
			var expired = Block("+15305550102", Base.AddDays(-200), Base.AddDays(-100));
			var standing = Block("+15305550103", Base.AddDays(-200), null);
			var recent = Block("+15305550104", Base.AddDays(-20), Base.AddDays(-10));
			foreach (var block in new[] { lifted, expired, standing, recent })
				(await repository.TryInsertAsync(block)).Should().BeTrue();
			(await repository.RemoveAsync(55, lifted.IntakeBlockedSenderId, "admin-1", Base.AddDays(-150))).Should().BeTrue();

			(await repository.PurgeEndedBeforeAsync(Base.AddDays(-90))).Should().Be(2);

			(await repository.GetCurrentForDepartmentAsync(55)).Select(b => b.Sender).Should().BeEquivalentTo("+15305550103", "+15305550104");
		}

		[Test]
		public async Task rows_without_a_provider_id_always_insert()
		{
			var repository = Messages();

			(await repository.TryClaimAsync(Message("ch-1", null, Base))).Should().BeTrue();
			(await repository.TryClaimAsync(Message("ch-1", null, Base))).Should().BeTrue();
		}

		[Test]
		public async Task a_failed_claim_is_taken_over_by_one_retry_and_completion_is_recorded()
		{
			var repository = Messages();
			var message = Message("ch-1", "SM-2", Base, (int)IntakeMessageStates.Failed);
			(await repository.TryClaimAsync(message)).Should().BeTrue();

			var takers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
				Messages().TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Failed, Base.AddMinutes(1), Base.AddMinutes(-9))));
			takers.Count(t => t).Should().Be(1);

			(await repository.CompleteAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, 900, "ok", Base.AddSeconds(2))).Should().BeTrue();
			var stored = await repository.GetByProviderMessageIdAsync("ch-1", "SM-2");
			stored.State.Should().Be((int)IntakeMessageStates.CallCreated);
			stored.CallId.Should().Be(900);
			(await repository.TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.CallCreated, Base.AddMinutes(2), Base.AddMinutes(-8)))
				.Should().BeFalse("a message with a call is never taken over");
		}

		[Test]
		public async Task an_abandoned_claim_is_taken_over_by_one_retry_and_the_new_owner_gets_a_fresh_window()
		{
			var repository = Messages();
			var message = Message("ch-1", "SM-3", Base);
			(await repository.TryClaimAsync(message)).Should().BeTrue();

			var now = Base.AddMinutes(15);
			(await repository.TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Received, Base.AddMinutes(5), Base.AddMinutes(-5)))
				.Should().BeFalse("the claim is not old enough yet");

			// Two retries read the same stale row at once: the state stays Received, so only the restamped ReceivedOn stops the second.
			var takers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
				Messages().TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Received, now, now.AddMinutes(-10))));
			takers.Count(t => t).Should().Be(1);

			var stored = await repository.GetByProviderMessageIdAsync("ch-1", "SM-3");
			stored.State.Should().Be((int)IntakeMessageStates.Received);
			stored.ReceivedOn.Should().BeCloseTo(now, TimeSpan.FromSeconds(1));
			(await repository.TryReclaimAsync(message.IntakeMessageId, (int)IntakeMessageStates.Received, now.AddMinutes(1), now.AddMinutes(-9)))
				.Should().BeFalse("the new owner's claim is fresh again");
		}

		[Test]
		public async Task the_call_an_abandoned_claim_saved_is_found_by_its_provider_id_unless_a_message_names_it()
		{
			await using (var database = Connect(_connection))
			{
				await database.ExecuteAsync(IsPostgres
					? "INSERT INTO calls (callid, departmentid, sourceidentifier, callsource, loggedon, isdeleted) VALUES " +
					  "(700, 55, 'SM-4', 6, @Logged, false), (701, 55, 'SM-4', 6, @Old, false), (702, 56, 'SM-4', 6, @Logged, false), " +
					  "(703, 55, 'SM-4', 1, @Logged, false), (704, 55, 'SM-4', 6, @Logged, true), (705, 55, 'SM-5', 7, @Logged, false), (706, 55, 'SM-5', 7, @Logged, false)"
					: "INSERT INTO [Calls] ([CallId], [DepartmentId], [SourceIdentifier], [CallSource], [LoggedOn], [IsDeleted]) VALUES " +
					  "(700, 55, 'SM-4', 6, @Logged, 0), (701, 55, 'SM-4', 6, @Old, 0), (702, 56, 'SM-4', 6, @Logged, 0), " +
					  "(703, 55, 'SM-4', 1, @Logged, 0), (704, 55, 'SM-4', 6, @Logged, 1), (705, 55, 'SM-5', 7, @Logged, 0), (706, 55, 'SM-5', 7, @Logged, 0)",
					new { Logged = Base.AddMinutes(1), Old = Base.AddDays(-2) });
			}

			var repository = Messages();
			var sources = new[] { (int)CallSources.Intake, (int)CallSources.VoiceIntake };
			(await repository.GetUnclaimedIntakeCallIdAsync(55, "sm-4", sources, Base)).Should().Be(700,
				"same department, intake source, logged after the claim, not deleted (and provider ids match regardless of case)");

			// 706 already belongs to another message (it made it); 705 is the orphan.
			await repository.TryClaimAsync(Message("ch-2", "other", Base, (int)IntakeMessageStates.CallCreated, 706));
			(await repository.GetUnclaimedIntakeCallIdAsync(55, "SM-5", sources, Base)).Should().Be(705);
			(await repository.GetUnclaimedIntakeCallIdAsync(55, "SM-9", sources, Base)).Should().BeNull();
		}

		[Test]
		public async Task counts_and_call_lookups()
		{
			var repository = Messages();
			await repository.TryClaimAsync(Message("ch-1", "a", Base, (int)IntakeMessageStates.CallCreated, 900));
			await repository.TryClaimAsync(Message("ch-1", "b", Base.AddDays(1), (int)IntakeMessageStates.SenderNotAllowed));
			await repository.TryClaimAsync(Message("ch-2", "c", Base, (int)IntakeMessageStates.CallCreated, 901, (int)IntakeChannelTypes.Email));
			await repository.TryClaimAsync(Message("ch-1", "d", Base.AddMonths(-1), (int)IntakeMessageStates.CallCreated, 800));

			var from = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
			var before = from.AddMonths(1);
			(await repository.CountAsync(55, (int)IntakeChannelTypes.Sms, from, before, new[] { (int)IntakeMessageStates.Duplicate })).Should().Be(2);
			(await repository.CountAsync(55, (int)IntakeChannelTypes.Sms, from, before, new[] { (int)IntakeMessageStates.SenderNotAllowed })).Should().Be(1);
			(await repository.CountAsync(55, (int)IntakeChannelTypes.Sms, from, before, Array.Empty<int>())).Should().Be(2);
			var byType = await repository.CountByTypeAsync(55, from, before, Array.Empty<int>());
			byType[(int)IntakeChannelTypes.Sms].Should().Be(2);
			byType[(int)IntakeChannelTypes.Email].Should().Be(1);
			(await repository.CountByChannelAsync(55, from, before, Array.Empty<int>()))["ch-1"].Should().Be(2);

			var calls = await repository.GetByCallIdsAsync(55, new[] { 900, 901, 902 });
			calls.Select(c => c.CallId).Should().BeEquivalentTo(new int?[] { 900, 901 });
			(await repository.GetByCallIdsAsync(99, new[] { 900 })).Should().BeEmpty();

			(await repository.PurgeReceivedBeforeAsync(from)).Should().Be(1);
		}

		[Test]
		public async Task one_live_channel_per_address_matched_regardless_of_case()
		{
			var repository = Channels();
			var channel = new IntakeChannel
			{
				DepartmentId = 55, Name = "Intake", ChannelType = (int)IntakeChannelTypes.Email, Address = "hospital", ProcessingMode = 1, IsEnabled = true, CreatedOn = Base
			};
			await repository.SaveOrUpdateAsync(channel, CancellationToken.None);

			(await repository.GetLiveByAddressAsync((int)IntakeChannelTypes.Email, "HOSPITAL"))?.IntakeChannelId.Should().Be(channel.IntakeChannelId);
			(await repository.GetLiveByAddressAsync((int)IntakeChannelTypes.Slack, "hospital")).Should().BeNull();
			(await repository.GetLiveForDepartmentAsync(55)).Should().ContainSingle();

			Func<Task> twin = () => Channels().SaveOrUpdateAsync(new IntakeChannel
			{
				DepartmentId = 99, Name = "Twin", ChannelType = (int)IntakeChannelTypes.Email, Address = "hospital", ProcessingMode = 1, IsEnabled = true, CreatedOn = Base
			}, CancellationToken.None);
			await twin.Should().ThrowAsync<Exception>("UX_IntakeChannels_Address holds one live channel per address");

			channel.IsDeleted = true;
			await repository.SaveOrUpdateAsync(channel, CancellationToken.None);
			(await repository.GetLiveByAddressAsync((int)IntakeChannelTypes.Email, "hospital")).Should().BeNull();
			(await repository.GetLiveForDepartmentAsync(55)).Should().BeEmpty();
		}

		[Test]
		public async Task Voice_session_cleanup_keeps_the_session_needed_by_an_open_review()
		{
			const string sid = "CA10000000000000000000000000000000";
			var session = new VoiceIntakeSession { VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = sid,
				FromNumber = "+15305550199", ToNumber = "+17755550100", Step = (int)VoiceIntakeSteps.Nature, StartedOn = Base };
			(await Sessions().TryInsertAsync(session)).Should().BeTrue();
			var message = Message("private-voice", sid, Base, channelType: (int)IntakeChannelTypes.Voice);
			await Messages().TryClaimAsync(message);
			await Messages().ScheduleDeskRecoveryAsync(message, IntakeDeskRecoveryKinds.Voice, null, Base, CancellationToken.None);
			var review = await Messages().GetDeskRecoveryAsync(55, message.IntakeMessageId, CancellationToken.None);

			(await Sessions().PurgeStartedBeforeAsync(Base.AddDays(1), false)).Should().Be(0);
			(await Messages().TryMoveDeskRecoveryAsync(review, null, null, CancellationToken.None)).Should().BeTrue();
			(await Sessions().PurgeStartedBeforeAsync(Base.AddDays(1), false)).Should().Be(1);
		}

		[Test]
		public async Task voice_sessions_are_unique_per_call_sid_and_purged_by_age()
		{
			var repository = Sessions();
			VoiceIntakeSession Session(string sid, DateTime started) => new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = sid, FromNumber = "+15305550199", ToNumber = "+17755550100",
				Step = (int)VoiceIntakeSteps.Nature, AnswersJson = "{}", StartedOn = started
			};

			var first = Session("CA1", Base);
			(await repository.TryInsertAsync(first)).Should().BeTrue();
			(await repository.TryInsertAsync(Session("CA1", Base))).Should().BeFalse();

			// An overlapping callback's snapshot (still at Nature, retries 0) moved it on first: a write from a stale read applies nothing.
			var newer = await repository.GetByProviderCallIdAsync("CA1");
			newer.Step = (int)VoiceIntakeSteps.Location;
			newer.AnswersJson = "{\"Nature\":\"Fire\"}";
			(await repository.UpdateProgressAsync(newer, (int)VoiceIntakeSteps.Nature, 0)).Should().BeTrue();

			first.Retries = 1;
			(await repository.UpdateProgressAsync(first, (int)VoiceIntakeSteps.Nature, 0)).Should().BeFalse("the stored session is no longer at the step this callback read");
			(await repository.GetByProviderCallIdAsync("CA1")).Step.Should().Be((int)VoiceIntakeSteps.Location);

			first.Step = (int)VoiceIntakeSteps.Completed;
			first.Retries = 0;
			first.CallId = 900;
			first.AnswersJson = null;
			first.CompletedOn = Base.AddMinutes(2);
			(await repository.UpdateProgressAsync(first, (int)VoiceIntakeSteps.Location, 0)).Should().BeTrue();
			var stored = await repository.GetByProviderCallIdAsync("ca1");
			stored.Step.Should().Be((int)VoiceIntakeSteps.Completed);
			stored.CallId.Should().Be(900);
			stored.AnswersJson.Should().BeNull();

			// A completed session is never rewritten, even by a write that read the same step.
			first.Step = (int)VoiceIntakeSteps.Location;
			first.CallId = null;
			first.CompletedOn = null;
			(await repository.UpdateProgressAsync(first, (int)VoiceIntakeSteps.Completed, 0)).Should().BeFalse();
			(await repository.GetByProviderCallIdAsync("CA1")).CallId.Should().Be(900);

			await repository.TryInsertAsync(Session("CA2", Base.AddDays(-3)));
			(await repository.CountStartedAsync(55, Base.AddHours(-1), Base.AddHours(1))).Should().Be(1);
			(await repository.PurgeStartedBeforeAsync(Base.AddDays(-2), true)).Should().Be(1);
			(await repository.GetByProviderCallIdAsync("CA2")).Should().BeNull();
		}

		[Test]
		public async Task Recording_migration_classifies_verified_links_and_quarantines_ambiguous_matches()
		{
			var migration = _runner.GetRequiredService<IMigrationRunner>();
			var (connection, config, _, queries) = Parts();
			using var uow = new UnitOfWork(connection);
			var attachments = new CallAttachmentRepository(connection, config, uow, queries);
			await using var sql = Connect(_connection);
			const string carrierCall = "CA98000000000000000000000000000000";
			migration.MigrateDown(497);
			try
			{
				await sql.ExecuteAsync("""
					INSERT INTO Calls (CallId, DepartmentId, LoggedOn, IsDeleted, CallSource)
						VALUES (978, 55, @Logged, @Off, @Voice), (979, 55, @Logged, @Off, 0);
					INSERT INTO CallAttachments (CallAttachmentId, CallId, CallAttachmentType, FileName, Data, IsProtected, Timestamp)
						VALUES (906, 978, 3, 'renamed.mp3', @Data, @Off, @Logged),
							(907, 978, 3, 'caller-recording-suspected.mp3', @Data, @Off, @Logged),
							(908, 979, 3, 'caller-recording-uploaded.mp3', @Data, @Off, @Logged),
							(909, 978, 3, 'sealed-name', @Data, @On, @Logged);
					""", new { Logged = Base, Off = false, On = true, Voice = (int)CallSources.VoiceIntake, Data = new byte[] { 9 } });
				var session = new VoiceIntakeSession { VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55,
					ProviderCallId = carrierCall, FromNumber = "+15305550199", ToNumber = "+17755550100",
					Step = (int)VoiceIntakeSteps.Completed, StartedOn = Base };
				(await Sessions().TryInsertAsync(session)).Should().BeTrue();
				await sql.ExecuteAsync("""
					UPDATE VoiceIntakeSessions SET CallId = 978, RecordingCallAttachmentId = 906, RecordingSid = 'RE98000000000000000000000000000000'
						WHERE ProviderCallId = @CarrierCall
					""", new { CarrierCall = carrierCall });

				migration.MigrateUp(498);
				(await attachments.ReadRecordingAttachmentAsync(906)).IsPrivateVoiceRecording.Should().BeTrue();
				(await attachments.ReadRecordingAttachmentAsync(907)).IsUnverifiedVoiceRecording.Should().BeTrue();
				(await attachments.ReadRecordingAttachmentAsync(909)).IsUnverifiedVoiceRecording.Should().BeTrue();
				(await attachments.GetByIdAsync(908)).Should().NotBeNull();
				(await attachments.GetByIdAsync(906)).Should().BeNull();
				(await attachments.GetByIdAsync(907)).Should().BeNull();
			}
			finally
			{
				migration.MigrateUp();
			}
		}

		[Test]
		public async Task Historical_recording_holds_and_purges_follow_merges_and_survive_older_database_restore()
		{
			const int original = 971;
			const int merged = 972;
			const int expired = 973;
			const int protectedFile = 902;
			const int uncertainFile = 903;
			var token = CancellationToken.None;
			var journal = Directory.CreateTempSubdirectory("resgrid-retention-tests-");
			var previous = (HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory,
				HostedDispatchLanguageConfig.EvidenceRetentionJournalKey, HostedDispatchLanguageConfig.EvidenceRestoreInProgress);
			var (connection, config, _, queries) = Parts();
			using var uow = new UnitOfWork(connection);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connection, config, uow, queries);
			var ordinary = new CallAttachmentRepository(connection, config, uow, queries);
			var calls = new CallsRepository(connection, config, uow, queries);
			await using var sql = Connect(_connection);
			var old = Base.AddDays(-12);
			async Task AddFilesAsync()
			{
				await sql.ExecuteAsync("""
					INSERT INTO CallAttachments (CallAttachmentId, CallId, CallAttachmentType, Data, IsPrivateVoiceRecording, IsUnverifiedVoiceRecording)
					VALUES (@Protected, @CallId, 3, @Data, @True, @False), (@Uncertain, @CallId, 3, @Data, @False, @True)
					""", new { Protected = protectedFile, Uncertain = uncertainFile, CallId = expired, Data = new byte[] { 10, 20 }, True = true, False = false });
			}

			try
			{
				HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory = journal.FullName;
				HostedDispatchLanguageConfig.EvidenceRetentionJournalKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
				await sql.ExecuteAsync("""
					INSERT INTO Calls (CallId, DepartmentId, LoggedOn, IsDeleted, State)
					VALUES (@Original, 55, @Logged, @Off, @Closed), (@Merged, 55, @Logged, @Off, @Closed), (@Expired, 55, @Logged, @Off, @Closed)
					""", new { Original = original, Merged = merged, Expired = expired, Logged = old, Off = false, Closed = (int)CallStates.Closed });
				await AddFilesAsync();
				(await ordinary.GetByIdAsync(protectedFile)).Should().BeNull();
				(await calls.GetCallContentCountsAsync(55, [expired], token)).Should().ContainSingle().Which.FileCount.Should().Be(0);
				(await ordinary.GetByIdAsync(uncertainFile)).Should().BeNull();
				(await ordinary.ReadRecordingAttachmentAsync(protectedFile)).Data.Should().Equal(10, 20);
				Func<Task> rewrite = () => sql.ExecuteAsync("UPDATE CallAttachments SET CallId = @CallId WHERE CallAttachmentId = @Id",
					new { CallId = merged, Id = protectedFile });
				await rewrite.Should().ThrowAsync<DbException>().WithMessage("*keep its evidence classification*");

				const string carrierCall = "CA97000000000000000000000000000000";
				const string recording = "RE97000000000000000000000000000000";
				var voiceSession = new VoiceIntakeSession { VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55,
					ProviderCallId = carrierCall, FromNumber = "+15305550199", ToNumber = "+17755550100",
					Step = (int)VoiceIntakeSteps.Completed, StartedOn = old, AnswersJson = "{}" };
				(await Sessions().TryInsertAsync(voiceSession, token)).Should().BeTrue();
				await sql.ExecuteAsync("""
					UPDATE VoiceIntakeSessions SET CallId = @CallId, RecordingCallAttachmentId = @File, RecordingSid = @Recording
						WHERE ProviderCallId = @CarrierCall
					""", new { CallId = expired, File = protectedFile, Recording = recording, CarrierCall = carrierCall });
				(await Sessions().PurgeStartedBeforeAsync(Base.AddDays(-1), false, token)).Should().Be(0);
				var retainedSession = await Sessions().GetByProviderCallIdAsync(carrierCall);
				retainedSession.RecordingCallAttachmentId.Should().Be(protectedFile);
				retainedSession.AnswersJson.Should().BeNull();
				(await evidence.ReadHistoricalRecordingSourcesAsync(55, expired, token)).Should().ContainSingle();

				var hold = new HostedDispatchEvidenceCaseControl(55, merged, 1, HostedDispatchEvidenceCaseState.Held, "sealed hold");
				var tombstone = new HostedDispatchEvidenceCaseControl(55, expired, 1, HostedDispatchEvidenceCaseState.Expired, "sealed expiry");
				(await evidence.TrySetCaseHoldAsync(hold, token)).Should().BeTrue();
				(await evidence.MergeRecordingCasesAsync(new(55, original, merged, Base), token)).Should().BeTrue();
				(await evidence.MergeRecordingCasesAsync(new(55, merged, original, Base), token)).Should().BeFalse();
				(await evidence.GetRecordingOriginsAsync(55, merged, token)).Should().Equal(original, merged);
				(await evidence.TryAppendAsync(new(55, "older-recording", 1, "audio") { CallId = original, RecordedOnUtc = old }, null, token)).Should().BeTrue();
				(await evidence.TryPurgeCaseAsync(tombstone with { CallId = original }, Base.AddDays(-1), token)).Should().Be(0);
				(await evidence.ListDueCasesAsync(Base.AddDays(-1), 1, token)).Should().ContainSingle().Which.CallId.Should().Be(expired);
				await evidence.TryPurgeCaseAsync(tombstone, Base.AddDays(-1), token);
				(await ordinary.ReadRecordingAttachmentAsync(protectedFile)).Should().BeNull();
				(await ordinary.ReadRecordingAttachmentAsync(uncertainFile)).Should().NotBeNull();

				// Rewind the Core database while leaving the independent signed journal at its latest state.
				await sql.ExecuteAsync("DELETE FROM HostedDispatchEvidenceControls WHERE DepartmentId = 55; DELETE FROM HostedDispatchEvidenceMerges WHERE DepartmentId = 55; DELETE FROM CallAttachments WHERE CallAttachmentId = @Id",
					new { Id = uncertainFile });
				await AddFilesAsync();
				(await evidence.ReadCaseControlAsync(55, expired, token)).State.Should().Be(HostedDispatchEvidenceCaseState.Expired);

				HostedDispatchLanguageConfig.EvidenceRestoreInProgress = true;
				await evidence.ReplayRetentionJournalAsync(55, token);
				await evidence.ReplayRetentionJournalAsync(55, token);
				HostedDispatchLanguageConfig.EvidenceRestoreInProgress = false;

				(await evidence.ReadCaseControlAsync(55, merged, token)).Should().Be(hold);
				(await evidence.GetRecordingOriginsAsync(55, merged, token)).Should().Equal(original, merged);
				(await ordinary.ReadRecordingAttachmentAsync(protectedFile)).Should().BeNull();
				(await ordinary.ReadRecordingAttachmentAsync(uncertainFile)).Should().NotBeNull();
				Func<Task> delayedAttachment = () => ordinary.SaveOrUpdateAsync(new CallAttachment { CallId = expired, IsPrivateVoiceRecording = true }, token);
				await delayedAttachment.Should().ThrowAsync<InvalidOperationException>().WithMessage("*expired*");
				(await evidence.TryAppendAsync(new(55, "late carrier replay", 1, "blocked") { CallId = expired }, null, token)).Should().BeFalse();

				var file = journal.EnumerateFiles("*.bin").Single();
				var bytes = await System.IO.File.ReadAllBytesAsync(file.FullName, token);
				bytes[^1] ^= 1;
				await System.IO.File.WriteAllBytesAsync(file.FullName, bytes, token);
				Func<Task> unsafeRead = () => evidence.ReadCaseControlAsync(55, expired, token);
				await unsafeRead.Should().ThrowAsync<CryptographicException>();
			}
			finally
			{
				(HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory, HostedDispatchLanguageConfig.EvidenceRetentionJournalKey,
					HostedDispatchLanguageConfig.EvidenceRestoreInProgress) = previous;
				await sql.ExecuteAsync("DELETE FROM HostedDispatchEvidenceMerges WHERE DepartmentId = 55; DELETE FROM HostedDispatchEvidenceClosures WHERE DepartmentId = 55");
				journal.Delete(recursive: true);
			}
		}

		[Test]
		public async Task Department_closure_defers_to_holds_and_restores_pending_and_deleted_carrier_identities()
		{
			const int callId = 975;
			const int attachmentId = 905;
			const string account = "AC64000000000000000000000000000000";
			const string carrierCall = "CA64000000000000000000000000000000";
			const string lateRecording = "RE64000000000000000000000000000000";
			const string confirmedRecording = "RE64000000000000000000000000000001";
			var token = CancellationToken.None;
			var journal = Directory.CreateTempSubdirectory("resgrid-closure-tests-");
			var previous = (HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory,
				HostedDispatchLanguageConfig.EvidenceRetentionJournalKey, HostedDispatchLanguageConfig.EvidenceRestoreInProgress);
			var (connection, config, _, queries) = Parts();
			using var uow = new UnitOfWork(connection);
			var evidence = new HostedDispatchLanguageEvidenceRepository(connection, config, uow, queries);
			await using var sql = Connect(_connection);
			var leg = new VoiceCarrierRecordingLeg { AccountSid = account, CallSid = carrierCall, DepartmentId = 55,
				SessionId = Guid.NewGuid().ToString("D"), CallId = callId, StartedOnUtc = Base };
			var hold = new HostedDispatchEvidenceCaseControl(55, callId, 1, HostedDispatchEvidenceCaseState.Held, "sealed");
			async Task CloseAsync()
			{
				await using var transaction = await sql.BeginTransactionAsync(token);
				await UnlinkedDepartmentCleanup.DeleteWithinTransactionAsync(sql, transaction, 55, DataConfig.DatabaseType, token);
				await transaction.CommitAsync(token);
			}

			try
			{
				HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory = journal.FullName;
				HostedDispatchLanguageConfig.EvidenceRetentionJournalKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
				await sql.OpenAsync(token);
				await sql.ExecuteAsync("""
					INSERT INTO Calls (CallId, DepartmentId, LoggedOn, IsDeleted, State) VALUES (@CallId, 55, @Logged, @Off, @Closed);
					INSERT INTO CallAttachments (CallAttachmentId, CallId, CallAttachmentType, Data, IsUnverifiedVoiceRecording)
						VALUES (@AttachmentId, @CallId, 3, @Data, @On);
					""", new { CallId = callId, AttachmentId = attachmentId, Logged = Base, On = true, Off = false,
					Closed = (int)CallStates.Closed, Data = new byte[] { 10, 20 } });
				(await evidence.AuthorizeLegAsync(leg, token)).Should().BeTrue();
				(await evidence.TrySetCaseHoldAsync(hold, token)).Should().BeTrue();
				await ((Func<Task>)CloseAsync).Should().ThrowAsync<DepartmentDeletionDeferredException>();
				(await evidence.IsDepartmentClosedAsync(55, token)).Should().BeFalse();
				(await evidence.TrySetCaseHoldAsync(hold with { Revision = 2, State = HostedDispatchEvidenceCaseState.Released }, token)).Should().BeTrue();

				await CloseAsync();
				(await sql.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM CallAttachments WHERE CallAttachmentId = @Id",
					new { Id = attachmentId })).Should().Be(0);
				(await evidence.IsDepartmentClosedAsync(55, token)).Should().BeTrue();
				await sql.ExecuteAsync("DELETE FROM Departments WHERE DepartmentId = 55");
				var late = await evidence.ObserveAsync(leg, lateRecording, VoiceCarrierRecordingState.Available, Base, 14, Base, token);
				late.CaseExpired.Should().BeTrue();
				var confirmed = await evidence.ObserveAsync(leg, confirmedRecording, VoiceCarrierRecordingState.Available, Base, 12, Base, token);
				(await evidence.DeleteIfEligibleAsync(confirmed, Base, Base, _ => Task.FromResult(true), token)).Should().BeTrue();

				// Restore a database taken before closure and before either callback arrived.
				await sql.ExecuteAsync("""
					INSERT INTO Departments (DepartmentId) VALUES (55);
					INSERT INTO CallAttachments (CallAttachmentId, CallId, CallAttachmentType, Data, IsUnverifiedVoiceRecording)
						VALUES (@AttachmentId, @CallId, 3, @Data, @On);
					DELETE FROM VoiceCarrierRecordings WHERE AccountSid = @Account;
					DELETE FROM VoiceCarrierRecordingLegs WHERE AccountSid = @Account;
					DELETE FROM HostedDispatchEvidenceClosures WHERE DepartmentId = 55;
					""", new { Account = account, AttachmentId = attachmentId, CallId = callId, Data = new byte[] { 10, 20 }, On = true });
				HostedDispatchLanguageConfig.EvidenceRestoreInProgress = true;
				await evidence.ReplayRetentionJournalAsync(55, token);
				await evidence.ReplayRetentionJournalAsync(55, token);
				HostedDispatchLanguageConfig.EvidenceRestoreInProgress = false;

				(await sql.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM CallAttachments WHERE CallAttachmentId = @Id",
					new { Id = attachmentId })).Should().Be(0);
				(await evidence.GetLegAsync(account, carrierCall, token)).SessionId.Should().Be(leg.SessionId);
				var due = await evidence.ListDueAsync(account, DateTime.UtcNow.AddMinutes(2), true, 20, token);
				due.Should().ContainSingle().Which.RecordingSid.Should().Be(lateRecording);
				var repeated = await evidence.ObserveAsync(leg, confirmedRecording, VoiceCarrierRecordingState.Available, Base, 12, Base, token);
				repeated.CarrierDeletedOnUtc.Should().Be(Base);
				(await evidence.AuthorizeLegAsync(new VoiceCarrierRecordingLeg { DepartmentId = 55 }, token)).Should().BeFalse();
			}
			finally
			{
				(HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory, HostedDispatchLanguageConfig.EvidenceRetentionJournalKey,
					HostedDispatchLanguageConfig.EvidenceRestoreInProgress) = previous;
				await sql.ExecuteAsync("""
					INSERT INTO Departments (DepartmentId) SELECT 55 WHERE NOT EXISTS (SELECT 1 FROM Departments WHERE DepartmentId = 55);
					DELETE FROM VoiceCarrierRecordings WHERE AccountSid = @Account;
					DELETE FROM VoiceCarrierRecordingLegs WHERE AccountSid = @Account;
					DELETE FROM HostedDispatchEvidenceClosures WHERE DepartmentId = 55;
					""", new { Account = account });
				journal.Delete(recursive: true);
			}
		}

		[Test]
		public async Task Hosted_carrier_control_claims_only_current_consent_and_keeps_withdrawal_and_expiry_durable()
		{
			const string account = "AC23000000000000000000000000000000";
			const string call = "CA23000000000000000000000000000000";
			const string sid = "RE23000000000000000000000000000000";
			var (connection, config, _, queries) = Parts();
			using var uow = new UnitOfWork(connection);
			using var otherUow = new UnitOfWork(connection);
			var host = new HostedDispatchLanguageEvidenceRepository(connection, config, uow, queries);
			var worker = new HostedDispatchLanguageEvidenceRepository(connection, config, otherUow, queries);
			await using var sql = Connect(_connection);
			var token = CancellationToken.None;
			var leg = new VoiceCarrierRecordingLeg
			{
				AccountSid = account, CallSid = call, DepartmentId = 55, SessionId = call, HostedNumberId = Guid.NewGuid().ToString("D"),
				HostedConsentRevision = 1, HostedApprovalRevision = 3, StartedOnUtc = Base, ControlDueOnUtc = Base,
				AlertDueOnUtc = Base.AddHours(48), CarrierExpiryOnUtc = Base.AddHours(72)
			};
			try
			{
				await sql.ExecuteAsync("INSERT INTO HostedDispatchLanguageApprovals (DepartmentId, Revision, DecisionId, Evidence) VALUES (55, 3, @Id, 'sealed')",
					new { Id = Guid.NewGuid().ToString("N") });
				(await worker.TryAuthorizeHostedLegAsync(leg, token)).Should().BeFalse();
				(await host.TryAppendAsync(new(55, "voice/" + call, 1, "sealed consent"), null, token)).Should().BeTrue();

				(await host.TryAuthorizeHostedLegAsync(leg, token)).Should().BeTrue();
				(await worker.TryAuthorizeHostedLegAsync(leg, token)).Should().BeFalse();
				(await worker.ClaimHostedControlAsync(leg, Base, Base.AddMinutes(1), token)).Should().BeTrue();
				(await host.ClaimHostedControlAsync(leg, Base, Base.AddMinutes(1), token)).Should().BeFalse();

				var withdrawn = await worker.WithdrawAsync(leg, Base.AddSeconds(5), "reporter", token);
				(await host.WithdrawAsync(leg, Base.AddMinutes(2), "operator", token)).ConsentWithdrawnOnUtc.Should().Be(withdrawn.ConsentWithdrawnOnUtc);
				var due = (await host.ListHostedControlsAsync(account, Base.AddMinutes(1), 10, token)).Should().ContainSingle().Subject;
				(await host.SaveHostedCarrierStatusAsync(due, sid, Base.AddSeconds(6), token)).Should().BeTrue();
				(await worker.ListHostedControlsAsync(account, Base.AddMinutes(1), 10, token)).Should().BeEmpty();

				var recording = await host.ObserveAsync(leg, sid, VoiceCarrierRecordingState.Available, Base.AddSeconds(1), 5, Base, token);
				recording.ConsentWithdrawnOnUtc.Should().Be(Base.AddSeconds(5));
				recording.CaptureEndedOnUtc.Should().Be(Base.AddSeconds(6));
				(await worker.ListHostedAlertsAsync(account, Base.AddHours(47), 10, token)).Should().BeEmpty();
				(await worker.ListHostedAlertsAsync(account, Base.AddHours(48), 10, token)).Should().ContainSingle();
				(await worker.ListHostedRecoveryAsync(55, 10, token)).Should().ContainSingle();
				await worker.SetHostedAlertDueAsync(leg, null, token);
				(await host.ListHostedAlertsAsync(account, Base.AddHours(49), 10, token)).Should().BeEmpty();
				(await host.ListHostedRecoveryAsync(55, 10, token)).Should().ContainSingle("sending the alert does not resolve the recording");
			}
			finally
			{
				await sql.ExecuteAsync("DELETE FROM VoiceCarrierRecordings WHERE AccountSid = @Account; DELETE FROM VoiceCarrierRecordingLegs WHERE AccountSid = @Account; DELETE FROM HostedDispatchLanguageApprovals WHERE DepartmentId = 55 AND Revision = 3",
					new { Account = account });
			}
		}

		[Test]
		public async Task Carrier_cleanup_uses_the_durable_case_link_and_serializes_with_holds_after_session_purge()
		{
			const int callId = 967;
			const string account = "AC10000000000000000000000000000000";
			const string firstSid = "RE10000000000000000000000000000000";
			const string secondSid = "RE20000000000000000000000000000000";
			var token = CancellationToken.None;
			var sessions = Sessions();
			var old = Base.AddDays(-3);
			var session = new VoiceIntakeSession { VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55,
				ProviderCallId = "CA10000000000000000000000000000000", StartedOn = old, CallId = callId };
			(await sessions.TryInsertAsync(session)).Should().BeTrue();
			(await sessions.TryBeginRecordingAsync(session.ProviderCallId)).Should().BeTrue();
			(await sessions.SetRecordingSidAsync(session.ProviderCallId, firstSid)).Should().BeTrue();
			await using var db = Connect(_connection);
			await db.ExecuteAsync("INSERT INTO Calls (CallId, DepartmentId, LoggedOn, IsDeleted) VALUES (@CallId, 55, @LoggedOn, @Deleted)",
				new { CallId = callId, LoggedOn = Base, Deleted = false });
			var (connection, config, _, queries) = Parts();
			using var workerUnit = new UnitOfWork(connection);
			using var holdUnit = new UnitOfWork(connection);
			var worker = new HostedDispatchLanguageEvidenceRepository(connection, config, workerUnit, queries);
			var holds = new HostedDispatchLanguageEvidenceRepository(connection, config, holdUnit, queries);
			var leg = new VoiceCarrierRecordingLeg { AccountSid = account, CallSid = session.ProviderCallId, DepartmentId = 55,
				SessionId = session.VoiceIntakeSessionId, StartedOnUtc = old };

			try
			{
				(await worker.AuthorizeLegAsync(leg, token)).Should().BeTrue();
				await worker.ObserveAsync(leg, firstSid, VoiceCarrierRecordingState.Requested, null, null, Base, token);
				await sessions.PurgeStartedBeforeAsync(Base.AddDays(-2), keepCarrierCleanup: true, token);
				(await sessions.GetByProviderCallIdAsync(leg.CallSid)).Should().BeNull();

				leg = await worker.GetLegAsync(account, leg.CallSid, token);
				var recording = await worker.ObserveAsync(leg, firstSid, VoiceCarrierRecordingState.Available, old.AddSeconds(7), 11, Base, token);
				recording.CallId.Should().Be(callId);
				var replay = await worker.ObserveAsync(leg, firstSid, VoiceCarrierRecordingState.Available, old.AddHours(1), 999, Base, token);
				replay.CoverageStartedOnUtc.Should().Be(old.AddSeconds(7));
				replay.DurationSeconds.Should().Be(11);
				var second = await worker.ObserveAsync(leg, secondSid, VoiceCarrierRecordingState.Available, old.AddSeconds(35), 9, Base, token);
				second.CoverageStartedOnUtc.Should().Be(old.AddSeconds(35));
				var due = await worker.ListDueAsync(account, Base, true, 10, token);
				due.Select(row => row.RecordingSid).Should().BeEquivalentTo(firstSid, secondSid);

				var held = new HostedDispatchEvidenceCaseControl(55, callId, 1, HostedDispatchEvidenceCaseState.Held, "hold");
				var deleteCalls = 0;
				Task<bool> Delete(CancellationToken _) { deleteCalls++; return Task.FromResult(true); }
				var cutoff = Base.AddDays(-2);
				(await holds.TrySetCaseHoldAsync(held, token)).Should().BeTrue();
				(await worker.DeleteIfEligibleAsync(recording, Base, cutoff, Delete, token)).Should().BeFalse();
				(await holds.TrySetCaseHoldAsync(held with { Revision = 2, State = HostedDispatchEvidenceCaseState.Released }, token)).Should().BeTrue();

				const string lease = "3b8822f7b6a24fd8b0d75ec302f06098";
				(await worker.ClaimAsync(recording, Base, Base.AddMinutes(5), lease, token)).Should().NotBeNull();
				(await worker.SaveOutcomeAsync(recording, VoiceCarrierRecordingState.Archived, null, new string('A', 64), Base, lease, token, 2)).Should().BeTrue();
				var audioKey = $"legacyRecordingAudio/{callId}/{firstSid}";
				(await worker.TryAppendAsync(new(55, audioKey, 1, "sealed first chunk") { CallId = callId }, null, token)).Should().BeTrue();
				(await worker.DeleteIfEligibleAsync(recording, Base, cutoff, Delete, token)).Should().BeFalse("the verified manifest requires two chunks");
				deleteCalls.Should().Be(0);
				(await worker.TryAppendAsync(new(55, audioKey, 2, "sealed second chunk") { CallId = callId }, null, token)).Should().BeTrue();

				var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				var allowDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				var cleanup = worker.DeleteIfEligibleAsync(recording, Base, cutoff, async deadline =>
				{
					deleting.SetResult();
					await allowDelete.Task.WaitAsync(deadline);
					return await Delete(deadline);
				}, token);
				await deleting.Task.WaitAsync(TimeSpan.FromSeconds(8));
				var placeHold = holds.TrySetCaseHoldAsync(held with { Revision = 3 }, token);
				try
				{
					(await Task.WhenAny(placeHold, Task.Delay(150))).Should().NotBeSameAs(placeHold, "the carrier request is inside the hold transaction barrier");
				}
				finally
				{
					allowDelete.TrySetResult();
				}
				(await cleanup).Should().BeTrue();
				(await placeHold).Should().BeTrue();
				(await worker.DeleteIfEligibleAsync(second, Base, cutoff, Delete, token)).Should().BeFalse();
				var receipt = await worker.ObserveAsync(leg, firstSid, VoiceCarrierRecordingState.Available, null, null, Base, token);
				receipt.CarrierDeletedOnUtc.Should().Be(Base);
				deleteCalls.Should().Be(1);
			}
			finally
			{
				await db.ExecuteAsync("DELETE FROM VoiceCarrierRecordings WHERE AccountSid = @Account; DELETE FROM VoiceCarrierRecordingLegs WHERE AccountSid = @Account",
					new { Account = account });
			}
		}

		[Test]
		public async Task Legacy_attachment_backfill_requires_the_stored_link_archived_bytes_and_no_hold()
		{
			var sessions = Sessions();
			var session = new VoiceIntakeSession { VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, CallId = 960,
				ProviderCallId = "CA11111111111111111111111111111111", StartedOn = Base.AddDays(-3) };
			const string sid = "RE22222222222222222222222222222222";
			var bytes = new byte[] { 7, 12, 21 };
			var token = CancellationToken.None;
			(await sessions.TryInsertAsync(session)).Should().BeTrue();
			await using var db = Connect(_connection);
			await db.ExecuteAsync("INSERT INTO Calls (CallId, DepartmentId, LoggedOn, IsDeleted) VALUES (960, 55, @LoggedOn, @Deleted)",
				new { LoggedOn = Base, Deleted = false });
			await db.ExecuteAsync("INSERT INTO CallAttachments (CallAttachmentId, CallId, CallAttachmentType, Data, IsProtected, IsDeleted) VALUES (820, 960, @Type, @Data, @Off, @Off), (821, 960, @Type, @Data, @Off, @Off)",
				new { Type = (int)CallAttachmentTypes.File, Data = bytes, Off = false });
			await db.ExecuteAsync("UPDATE VoiceIntakeSessions SET RecordingCallAttachmentId = 820, RecordingState = @State, RecordingSid = @Sid WHERE ProviderCallId = @CallSid",
				new { State = (int)VoiceIntakeRecordingStates.Attached, Sid = sid, CallSid = session.ProviderCallId });
			var (connection, config, _, queries) = Parts();
			using var uow = new UnitOfWork(connection);
			var archive = new HostedDispatchLanguageEvidenceRepository(connection, config, uow, queries);
			var candidates = await archive.ListLinkedLegacyRecordingsAsync(55, 100, 16, token);
			candidates.Select(row => row.RecordingCallAttachmentId).Should().Equal(820);
			var candidate = candidates.Single();
			var enveloped = "rgdpb:synthetic"u8.ToArray();
			await db.ExecuteAsync("UPDATE CallAttachments SET Data = @enveloped WHERE CallAttachmentId = 820", new { enveloped });
			(await archive.ListLinkedLegacyRecordingsAsync(55, 100, 16, token)).Should().BeEmpty();
			await db.ExecuteAsync("UPDATE CallAttachments SET Data = @bytes WHERE CallAttachmentId = 820", new { bytes });
			const string skippedCall = "CA00000000000000000000000000000000";
			(await sessions.TryInsertAsync(new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, CallId = 960,
				ProviderCallId = skippedCall, StartedOn = Base.AddDays(-4)
			})).Should().BeTrue();
			await db.ExecuteAsync("UPDATE CallAttachments SET Data = @enveloped WHERE CallAttachmentId = 821", new { enveloped });
			await db.ExecuteAsync("UPDATE VoiceIntakeSessions SET RecordingCallAttachmentId = 821, RecordingState = @State, RecordingSid = @Sid WHERE ProviderCallId = @CallSid",
				new { State = (int)VoiceIntakeRecordingStates.Attached, Sid = sid, CallSid = skippedCall });

			(await archive.RemoveArchivedRecordingAttachmentAsync(candidate, bytes, token)).Should().BeFalse();
			(await archive.TryAppendAsync(new(55, "legacyRecordingIndex/960", 1, "sealed index") { CallId = 960 }, null, token)).Should().BeTrue();
			(await archive.RemoveArchivedRecordingAttachmentAsync(candidate, [6, 12, 21], token)).Should().BeFalse();
			(await archive.TrySetCaseHoldAsync(new(55, 960, 1, HostedDispatchEvidenceCaseState.Held, "hold"), token)).Should().BeTrue();
			(await archive.RemoveArchivedRecordingAttachmentAsync(candidate, bytes, token)).Should().BeFalse();
			(await archive.ListLinkedLegacyRecordingsAsync(55, 100, 16, token)).Should().BeEmpty();
			(await archive.TrySetCaseHoldAsync(new(55, 960, 2, HostedDispatchEvidenceCaseState.Released, "release"), token)).Should().BeTrue();
			var backfill = (IntakeConfig.RestrictedPrivateRecordingArchiveEnabled, IntakeConfig.RestrictedPrivateRecordingBackfillDepartments);
			try
			{
				IntakeConfig.RestrictedPrivateRecordingArchiveEnabled = true;
				IntakeConfig.RestrictedPrivateRecordingBackfillDepartments = "55";
				await sessions.PurgeStartedBeforeAsync(Base.AddDays(-2), keepCarrierCleanup: false, token);
				(await sessions.GetByProviderCallIdAsync(skippedCall)).Should().BeNull();
				(await sessions.GetByProviderCallIdAsync(session.ProviderCallId)).RecordingCallAttachmentId.Should().Be(820);
			}
			finally
			{
				(IntakeConfig.RestrictedPrivateRecordingArchiveEnabled, IntakeConfig.RestrictedPrivateRecordingBackfillDepartments) = backfill;
			}
			(await archive.RemoveArchivedRecordingAttachmentAsync(candidate, bytes, token)).Should().BeTrue();
			(await db.QueryAsync<int>("SELECT CallAttachmentId FROM CallAttachments")).Should().Equal(821);
		}

		[Test]
		public async Task a_case_hold_preserves_an_expired_voice_session_until_the_latest_control_releases_it()
		{
			const string carrierId = "CA-held-evidence";
			var repository = Sessions();
			var session = new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = carrierId,
				CallId = 900, StartedOn = Base.AddDays(-3), Step = (int)VoiceIntakeSteps.Completed, AnswersJson = "{}"
			};
			(await repository.TryInsertAsync(session)).Should().BeTrue();
			await using var database = Connect(_connection);
			const string insert = "INSERT INTO HostedDispatchEvidenceControls (DepartmentId, CallId, Revision, State, Evidence) VALUES (55, 900, @Revision, @State, 'test')";
			await database.ExecuteAsync(insert, new { Revision = 1, State = (int)HostedDispatchEvidenceCaseState.Held });
			(await repository.PurgeStartedBeforeAsync(Base.AddDays(-2), true)).Should().Be(0);
			(await repository.GetByProviderCallIdAsync(carrierId)).AnswersJson.Should().Be("{}");
			await database.ExecuteAsync(insert, new { Revision = 2, State = (int)HostedDispatchEvidenceCaseState.Released });
			(await repository.PurgeStartedBeforeAsync(Base.AddDays(-2), true)).Should().Be(1);
		}

		[Test]
		public async Task the_monthly_voice_limit_is_atomic_and_survives_session_cleanup()
		{
			VoiceIntakeSession Session(string callSid, DateTime startedOn) => new()
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = callSid,
				Step = (int)VoiceIntakeSteps.Nature, AnswersJson = "{}", StartedOn = startedOn
			};

			var first = Session("CAQuota1", Base);
			var second = Session("CAQuota2", Base);
			var starts = await Task.WhenAll(Sessions().TryInsertAsync(first, monthlyLimit: 1),
				Sessions().TryInsertAsync(second, monthlyLimit: 1));
			starts.Count(started => started).Should().Be(1);
			var winner = starts[0] ? first : second;
			var repository = Sessions();

			(await repository.PurgeStartedBeforeAsync(Base.AddHours(49), false)).Should().Be(1);
			(await repository.GetByProviderCallIdAsync(winner.ProviderCallId)).Should().BeNull();
			(await repository.CountStartedAsync(55, Base.Date, Base.AddDays(3))).Should().Be(1);
			(await repository.TryInsertAsync(Session(winner.ProviderCallId.ToLowerInvariant(), Base.AddHours(50)))).Should().BeFalse();
			(await repository.TryInsertAsync(Session("CAQuota3", Base.AddHours(50)), monthlyLimit: 1)).Should().BeFalse();
			(await repository.TryInsertAsync(Session("CAQuota4", Base.AddMonths(1)), monthlyLimit: 1)).Should().BeTrue();
		}

		[Test]
		public async Task hosted_and_legacy_voice_share_the_monthly_limit_without_creating_a_second_session()
		{
			var legacy = new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = "CALegacyQuota",
				Step = (int)VoiceIntakeSteps.Nature, AnswersJson = "{}", StartedOn = Base
			};
			var repository = Sessions();

			(await repository.TryReserveHostedStartAsync(55, "CAHostedQuota", Base, 1, default)).Should().BeTrue();
			(await repository.TryReserveHostedStartAsync(55, "cahostedquota", Base, 1, default)).Should().BeTrue();
			(await repository.TryReserveHostedStartAsync(56, "CAHostedQuota", Base, 1, default)).Should().BeFalse();
			(await repository.TryInsertAsync(legacy, monthlyLimit: 1)).Should().BeFalse();
			(await repository.GetByProviderCallIdAsync("CAHostedQuota")).Should().BeNull();
			(await repository.CountStartedAsync(55, Base.Date, Base.AddDays(1))).Should().Be(1);

			legacy.StartedOn = Base.AddMonths(1);
			(await repository.TryInsertAsync(legacy, monthlyLimit: 1)).Should().BeTrue();
			(await repository.TryReserveHostedStartAsync(55, "CAOtherHostedQuota", legacy.StartedOn, 1, default)).Should().BeFalse();
		}

		[Test]
		public async Task the_purge_keeps_a_session_whose_recording_is_still_at_the_carrier_but_drops_its_answers()
		{
			var repository = Sessions();
			VoiceIntakeSession Old(string callSid) => new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = callSid, FromNumber = "+15305550199", ToNumber = "+17755550100",
				Step = (int)VoiceIntakeSteps.Completed, AnswersJson = "{\"Nature\":\"Fire\"}", StartedOn = Base.AddDays(-3)
			};

			// A recording deleted at Twilio, one still there, and a session never recorded.
			var deleted = Old("CAPURGE1");
			var pending = Old("CAPURGE2");
			var plain = Old("CAPURGE3");
			foreach (var s in new[] { deleted, pending, plain })
				(await repository.TryInsertAsync(s)).Should().BeTrue();
			foreach (var s in new[] { deleted, pending })
			{
				await repository.TryBeginRecordingAsync(s.ProviderCallId);
				await repository.CompleteRecordingAsync(s.ProviderCallId, "RE-" + s.ProviderCallId, 30, (int)VoiceIntakeRecordingStates.Completed);
				await repository.SetRecordingStateAsync(s.VoiceIntakeSessionId, (int)VoiceIntakeRecordingStates.Failed, null);
			}
			await repository.MarkRecordingCarrierDeletedAsync(deleted.VoiceIntakeSessionId, Base);

			(await repository.PurgeStartedBeforeAsync(Base.AddDays(-2), true)).Should().Be(2);

			(await repository.GetByProviderCallIdAsync("CAPURGE1")).Should().BeNull();
			(await repository.GetByProviderCallIdAsync("CAPURGE3")).Should().BeNull();
			var kept = await repository.GetByProviderCallIdAsync("CAPURGE2");
			kept.Should().NotBeNull("worker 80 still needs the sid to delete Twilio's copy");
			kept.RecordingSid.Should().Be("RE-CAPURGE2");
			kept.AnswersJson.Should().BeNull("the transcript expires all the same");
			(await repository.GetRecordingWorkAsync(Base.AddHours(-48), true, 10)).Select(s => s.ProviderCallId).Should().Equal("CAPURGE2");

			// Once the copy is gone the next purge takes the session; a host that keeps the copies purges by age alone.
			await repository.MarkRecordingCarrierDeletedAsync(kept.VoiceIntakeSessionId, Base);
			(await repository.PurgeStartedBeforeAsync(Base.AddDays(-2), true)).Should().Be(1);

			var held = Old("CAPURGE4");
			await repository.TryInsertAsync(held);
			await repository.TryBeginRecordingAsync("CAPURGE4");
			await repository.CompleteRecordingAsync("CAPURGE4", "RE-CAPURGE4", 30, (int)VoiceIntakeRecordingStates.Completed);
			(await repository.PurgeStartedBeforeAsync(Base.AddDays(-2), false)).Should().Be(1);
			(await repository.GetByProviderCallIdAsync("CAPURGE4")).Should().BeNull();
		}

		[Test]
		public async Task the_attach_lease_fences_every_write_after_the_claim_and_the_timeout_discard_needs_an_unconfirmed_start()
		{
			var repository = Sessions();
			var session = new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = "CAFENCE1", FromNumber = "+15305550199", ToNumber = "+17755550100",
				Step = (int)VoiceIntakeSteps.Completed, StartedOn = Base
			};
			(await repository.TryInsertAsync(session)).Should().BeTrue();
			var id = session.VoiceIntakeSessionId;

			// The timeout discard: only Requested with no sid.
			await repository.TryBeginRecordingAsync("CAFENCE1");
			await repository.CompleteRecordingAsync("CAFENCE1", "RE-FENCE", 12, (int)VoiceIntakeRecordingStates.Completed);
			(await repository.TryDiscardUnconfirmedRecordingAsync(id)).Should().BeFalse("a callback completed it");
			(await repository.GetByProviderCallIdAsync("CAFENCE1")).RecordingState.Should().Be((int)VoiceIntakeRecordingStates.Completed);

			var unconfirmed = new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = "CAFENCE2", FromNumber = "+15305550199", ToNumber = "+17755550100",
				Step = (int)VoiceIntakeSteps.Location, StartedOn = Base
			};
			await repository.TryInsertAsync(unconfirmed);
			await repository.TryBeginRecordingAsync("CAFENCE2");
			(await repository.TryDiscardUnconfirmedRecordingAsync(unconfirmed.VoiceIntakeSessionId)).Should().BeTrue();
			(await repository.GetByProviderCallIdAsync("CAFENCE2")).RecordingState.Should().Be((int)VoiceIntakeRecordingStates.Discarded);
			(await repository.SetRecordingSidAsync("CAFENCE2", "RE-LATE")).Should().BeTrue("a late first sid is stored for the carrier delete");

			// The lease (sub-millisecond stamps, as the clock gives them): a stale attempt's renewal and writes fail once it is taken over.
			var first = Base.AddMinutes(1).AddTicks(1234567);
			(await repository.TryClaimRecordingAsync(id, (int)VoiceIntakeRecordingStates.Completed, first, Base)).Should().BeTrue();
			var renewed = first.AddSeconds(40).AddTicks(7654321);
			(await repository.RenewRecordingClaimAsync(id, first, renewed)).Should().BeTrue();
			(await repository.RenewRecordingClaimAsync(id, first, renewed.AddSeconds(1))).Should().BeFalse("the lease is no longer the first stamp");

			var takeover = renewed.AddMinutes(6);
			(await repository.TryClaimRecordingAsync(id, (int)VoiceIntakeRecordingStates.Completed, takeover, renewed.AddSeconds(1))).Should().BeTrue("stale");
			(await repository.SetClaimedRecordingStateAsync(id, renewed, (int)VoiceIntakeRecordingStates.Attached, 7001)).Should().BeFalse("the stale attempt lost its lease");
			var stored = await repository.GetByProviderCallIdAsync("CAFENCE1");
			stored.RecordingState.Should().Be((int)VoiceIntakeRecordingStates.Completed);
			stored.RecordingCallAttachmentId.Should().BeNull();

			(await repository.SetClaimedRecordingStateAsync(id, takeover, (int)VoiceIntakeRecordingStates.Attached, 7002)).Should().BeTrue();
			stored = await repository.GetByProviderCallIdAsync("CAFENCE1");
			stored.RecordingState.Should().Be((int)VoiceIntakeRecordingStates.Attached);
			stored.RecordingCallAttachmentId.Should().Be(7002);
			stored.RecordingClaimedOn.Should().BeNull();
			(await repository.RenewRecordingClaimAsync(id, takeover, takeover.AddMinutes(1))).Should().BeFalse("no lease is held any more");
		}

		[Test]
		public async Task a_voice_session_recording_moves_only_from_the_state_each_step_expects()
		{
			var repository = Sessions();
			var session = new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = "CAREC1", FromNumber = "+15305550199", ToNumber = "+17755550100",
				Step = (int)VoiceIntakeSteps.Nature, AnswersJson = "{\"Nature\":\"Fire\"}", StartedOn = Base
			};
			(await repository.TryInsertAsync(session)).Should().BeTrue();

			// M0332 defaults: a session inserted without the recording columns is not recorded.
			var stored = await repository.GetByProviderCallIdAsync("CAREC1");
			stored.RecordingState.Should().Be((int)VoiceIntakeRecordingStates.None);
			stored.RecordingAttempts.Should().Be(0);
			stored.RecordingSid.Should().BeNull();

			// Start: once per call.
			(await repository.TryBeginRecordingAsync("carec1")).Should().BeTrue();
			(await repository.TryBeginRecordingAsync("CAREC1")).Should().BeFalse("a repeated gate webhook never starts a second recording");
			(await repository.SetRecordingSidAsync("CAREC1", "RE1")).Should().BeTrue();
			(await repository.SetRecordingSidAsync("CAREC1", "RE2")).Should().BeFalse("the first sid stays");

			// The guided questions' progress writes leave the recording columns alone (and the other way round).
			stored = await repository.GetByProviderCallIdAsync("CAREC1");
			stored.Step = (int)VoiceIntakeSteps.Completed;
			stored.CallId = 900;
			stored.AnswersJson = null;
			stored.CompletedOn = Base.AddMinutes(3);
			(await repository.UpdateProgressAsync(stored, (int)VoiceIntakeSteps.Nature, 0)).Should().BeTrue();

			// Status callback: Requested → Completed once; the stored sid wins over the callback's.
			(await repository.CompleteRecordingAsync("CAREC1", "RE9", 161, (int)VoiceIntakeRecordingStates.Completed)).Should().BeTrue();
			(await repository.CompleteRecordingAsync("CAREC1", "RE9", 161, (int)VoiceIntakeRecordingStates.Completed)).Should().BeFalse("a repeated callback");
			stored = await repository.GetByProviderCallIdAsync("CAREC1");
			stored.RecordingState.Should().Be((int)VoiceIntakeRecordingStates.Completed);
			stored.RecordingSid.Should().Be("RE1");
			stored.RecordingDurationSeconds.Should().Be(161);
			stored.CallId.Should().Be(900);
			stored.Step.Should().Be((int)VoiceIntakeSteps.Completed);

			// The attach lease: one holder; a stale lease is taken over; each claim counts an attempt.
			var id = session.VoiceIntakeSessionId;
			(await repository.TryClaimRecordingAsync(id, (int)VoiceIntakeRecordingStates.Completed, Base.AddMinutes(5), Base)).Should().BeTrue();
			(await repository.TryClaimRecordingAsync(id, (int)VoiceIntakeRecordingStates.Completed, Base.AddMinutes(6), Base.AddMinutes(1))).Should().BeFalse("the lease is held");
			(await repository.TryClaimRecordingAsync(id, (int)VoiceIntakeRecordingStates.Requested, Base.AddMinutes(20), Base.AddMinutes(15))).Should().BeFalse("wrong state");
			(await repository.TryClaimRecordingAsync(id, (int)VoiceIntakeRecordingStates.Completed, Base.AddMinutes(20), Base.AddMinutes(15))).Should().BeTrue("the lease is stale");
			(await repository.GetByProviderCallIdAsync("CAREC1")).RecordingAttempts.Should().Be(2);

			// Worker 80 sees it while Completed.
			var purgeBefore = Base.AddHours(-48);
			(await repository.GetRecordingWorkAsync(purgeBefore, true, 10)).Select(s => s.VoiceIntakeSessionId).Should().Equal(id);

			(await repository.SetRecordingStateAsync(id, (int)VoiceIntakeRecordingStates.Attached, 7000)).Should().BeTrue();
			(await repository.SetRecordingStateAsync(id, (int)VoiceIntakeRecordingStates.Attached, null)).Should().BeTrue();
			stored = await repository.GetByProviderCallIdAsync("CAREC1");
			stored.RecordingCallAttachmentId.Should().Be(7000, "a later write without an attachment keeps the one recorded");
			stored.RecordingClaimedOn.Should().BeNull();

			// Attached with Twilio's copy left: work only when carrier copies are deleted.
			(await repository.GetRecordingWorkAsync(purgeBefore, false, 10)).Should().BeEmpty();
			var work = (await repository.GetRecordingWorkAsync(purgeBefore, true, 10)).Should().ContainSingle().Subject;
			work.AnswersJson.Should().BeNull("the work list never reads the answers");
			work.RecordingSid.Should().Be("RE1");

			(await repository.MarkRecordingCarrierDeletedAsync(id, Base.AddMinutes(21))).Should().BeTrue();
			(await repository.MarkRecordingCarrierDeletedAsync(id, Base.AddMinutes(22))).Should().BeFalse();
			(await repository.GetRecordingWorkAsync(purgeBefore, true, 10)).Should().BeEmpty();

			// A Failed recording's copy is work only once its session is about to be purged.
			var failed = new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = "CAREC2", Step = (int)VoiceIntakeSteps.Completed, StartedOn = Base.AddHours(-50)
			};
			await repository.TryInsertAsync(failed);
			await repository.TryBeginRecordingAsync("CAREC2");
			await repository.CompleteRecordingAsync("CAREC2", "RE3", null, (int)VoiceIntakeRecordingStates.Completed);
			await repository.SetRecordingStateAsync(failed.VoiceIntakeSessionId, (int)VoiceIntakeRecordingStates.Failed, null);
			(await repository.GetRecordingWorkAsync(Base.AddHours(-51), true, 10)).Should().BeEmpty();
			(await repository.GetRecordingWorkAsync(Base.AddHours(-48), true, 10)).Select(s => s.ProviderCallId).Should().Equal("CAREC2");
		}

		[Test]
		public async Task a_recording_without_a_call_is_discarded_only_while_the_session_still_has_none()
		{
			var repository = Sessions();
			var session = new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = "CANOCALL1", FromNumber = "+15305550199", ToNumber = "+17755550100",
				Step = (int)VoiceIntakeSteps.Location, StartedOn = Base
			};
			(await repository.TryInsertAsync(session)).Should().BeTrue();
			await repository.TryBeginRecordingAsync("CANOCALL1");
			await repository.CompleteRecordingAsync("CANOCALL1", "RE-NOCALL", 9, (int)VoiceIntakeRecordingStates.Completed);

			// Intake saves the pending call after worker 80 read the session without one: the discard no longer applies.
			var stored = await repository.GetByProviderCallIdAsync("CANOCALL1");
			stored.CallId = 900;
			(await repository.UpdateProgressAsync(stored, (int)VoiceIntakeSteps.Location, 0)).Should().BeTrue();
			(await repository.TryDiscardWithoutCallAsync(session.VoiceIntakeSessionId)).Should().BeFalse("the session has a call now");
			(await repository.GetByProviderCallIdAsync("CANOCALL1")).RecordingState.Should().Be((int)VoiceIntakeRecordingStates.Completed);

			var orphan = new VoiceIntakeSession
			{
				VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = "CANOCALL2", FromNumber = "+15305550199", ToNumber = "+17755550100",
				Step = (int)VoiceIntakeSteps.Abandoned, StartedOn = Base
			};
			await repository.TryInsertAsync(orphan);
			await repository.TryBeginRecordingAsync("CANOCALL2");
			(await repository.TryDiscardWithoutCallAsync(orphan.VoiceIntakeSessionId)).Should().BeFalse("only a completed recording is discarded this way");
			await repository.CompleteRecordingAsync("CANOCALL2", "RE-NOCALL2", 9, (int)VoiceIntakeRecordingStates.Completed);
			(await repository.TryDiscardWithoutCallAsync(orphan.VoiceIntakeSessionId)).Should().BeTrue();
			(await repository.GetByProviderCallIdAsync("CANOCALL2")).RecordingState.Should().Be((int)VoiceIntakeRecordingStates.Discarded);
		}

		[Test]
		public async Task recordings_to_attach_come_before_carrier_copies_whose_deletes_keep_failing()
		{
			var repository = Sessions();
			async Task<string> Recorded(string callSid, DateTime startedOn, VoiceIntakeRecordingStates state)
			{
				var row = new VoiceIntakeSession
				{
					VoiceIntakeSessionId = Guid.NewGuid().ToString("D"), DepartmentId = 55, ProviderCallId = callSid, FromNumber = "+15305550199", ToNumber = "+17755550100",
					Step = (int)VoiceIntakeSteps.Completed, StartedOn = startedOn
				};
				await repository.TryInsertAsync(row);
				await repository.TryBeginRecordingAsync(callSid);
				await repository.CompleteRecordingAsync(callSid, "RE-" + callSid, 9, (int)VoiceIntakeRecordingStates.Completed);
				if (state != VoiceIntakeRecordingStates.Completed)
					await repository.SetRecordingStateAsync(row.VoiceIntakeSessionId, (int)state, null);
				return callSid;
			}

			// Two older copies left at the carrier (their deletes failing), one newer recording still to attach.
			await Recorded("CAORDER1", Base.AddHours(-3), VoiceIntakeRecordingStates.Attached);
			await Recorded("CAORDER2", Base.AddHours(-2), VoiceIntakeRecordingStates.Discarded);
			await Recorded("CAORDER3", Base.AddHours(-1), VoiceIntakeRecordingStates.Completed);

			(await repository.GetRecordingWorkAsync(Base.AddHours(-48), true, 1)).Select(s => s.ProviderCallId).Should().Equal(new[] { "CAORDER3" },
				"a full batch of failing cleanups never starves the attach");
			(await repository.GetRecordingWorkAsync(Base.AddHours(-48), true, 10)).Select(s => s.ProviderCallId).Should().Equal("CAORDER3", "CAORDER1", "CAORDER2");
		}
	}
}
