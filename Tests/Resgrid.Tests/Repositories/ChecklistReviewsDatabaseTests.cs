using System;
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
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Servers.PostgreSql;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using Resgrid.Repositories.DataRepository.Transactions;

namespace Resgrid.Tests.Repositories
{
	/// <summary>
	/// Real-database checks of M0429 (Workforce Pro SM11 supervisor review) through WorkforceRowRepository on SQL Server and PostgreSQL (disposable
	/// databases; skipped unless RESGRID_CHECKLIST_SQLSERVER/POSTGRES_TEST_CONNECTION, or RESGRID_ADP_SQLSERVER/POSTGRES_TEST_CONNECTION, is set to a
	/// server-level connection): the flag seeded off, round trips with the citext member ids, one review per completion and one policy per
	/// checklist, optimistic revisions, append-only actions, the review sweep's lists, department cleanup and a reversible migration.
	/// </summary>
	[TestFixture(DatabaseTypes.SqlServer), TestFixture(DatabaseTypes.Postgres), NonParallelizable]
	public class ChecklistReviewsDatabaseTests
	{
		private const string DatabasePrefix = "checklist_reviews_";
		private const string UserA = "4c2b7a10-1d3e-4f5a-8b6c-7d8e9f0a1b2c";
		private const string UserB = "5d3c8b21-2e4f-4a6b-9c7d-8e9f0a1b2c3d";
		private readonly DatabaseTypes _type;
		private DatabaseTypes _previous;
		private string _master, _connection, _database;
		private bool _created, _configured;
		private ServiceProvider _runner;

		public ChecklistReviewsDatabaseTests(DatabaseTypes type) { _type = type; }
		private bool IsPostgres => _type == DatabaseTypes.Postgres;
		private string Q(string name) => IsPostgres ? name.ToLowerInvariant() : "[" + name + "]";
		private DbConnection Connect(string connection) => IsPostgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
		private SqlConfiguration Configuration() => IsPostgres ? new PostgreSqlConfiguration() : new SqlServerConfiguration();
		private IConnectionProvider Connections()
		{
			var provider = new Mock<IConnectionProvider>(); provider.Setup(p => p.Create()).Returns(() => Connect(_connection)); return provider.Object;
		}
		private WorkforceRowRepository Repository(IUnitOfWork uow) => new(Connections(), Configuration(), uow, Mock.Of<IQueryFactory>());
		private IMigration Reviews() => IsPostgres ? new M0429_AddChecklistReviewsPg() : new M0429_AddChecklistReviews();

		[OneTimeSetUp]
		public async Task CreateOnlyAnIsolatedDatabase()
		{
			var configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_CHECKLIST_POSTGRES_TEST_CONNECTION" : "RESGRID_CHECKLIST_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured))
				configured = Environment.GetEnvironmentVariable(IsPostgres ? "RESGRID_ADP_POSTGRES_TEST_CONNECTION" : "RESGRID_ADP_SQLSERVER_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set the checklist or ADP test connection for " + _type + " to enable disposable checklist review database tests.");
			if (IsPostgres)
			{
				var builder = new NpgsqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.Database) && builder.Database != "postgres" && builder.Database != "template1") throw new InvalidOperationException("Checklist review tests require a PostgreSQL administrative database connection.");
				builder.Database = "postgres"; builder.IncludeErrorDetail = false; _master = builder.ConnectionString;
				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			}
			else
			{
				var builder = new SqlConnectionStringBuilder(configured);
				if (!string.IsNullOrEmpty(builder.InitialCatalog) && !string.Equals(builder.InitialCatalog, "master", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Checklist review tests require a SQL Server master connection.");
				builder.InitialCatalog = "master"; _master = builder.ConnectionString;
			}
			_previous = DataConfig.DatabaseType; _configured = true; DataConfig.DatabaseType = _type;
			_database = DatabasePrefix + Guid.NewGuid().ToString("N");
			await using (var master = Connect(_master)) { await master.ExecuteAsync("CREATE DATABASE " + _database); _created = true; }
			_connection = IsPostgres ? new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString
				: new SqlConnectionStringBuilder(_master) { InitialCatalog = _database }.ConnectionString;
			await using (var db = Connect(_connection))
			{
				var text = IsPostgres ? "varchar" : "nvarchar";
				var boolean = IsPostgres ? "boolean" : "bit";
				if (IsPostgres)
				{
					await db.OpenAsync(); await db.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS citext;");
					await ((NpgsqlConnection)db).ReloadTypesAsync();
				}
				// The department lock reads Departments and the migrations seed feature flags: minimal stand-ins so the pairs apply on their own.
				await db.ExecuteAsync($@"CREATE TABLE {Q("Departments")} ({Q("DepartmentId")} int PRIMARY KEY);
INSERT INTO {Q("Departments")} VALUES(77),(88),(99);
CREATE TABLE {Q("FeatureFlags")} ({Q("FeatureFlagId")} int {(IsPostgres ? "GENERATED BY DEFAULT AS IDENTITY" : "IDENTITY(1,1)")} PRIMARY KEY, {Q("FlagKey")} {text}(256) NOT NULL, {Q("Name")} {text}(256), {Q("Description")} {text}(1000), {Q("Category")} {text}(128), {Q("IsEnabledGlobally")} {boolean} NOT NULL);");
			}
			var source = new Mock<IMigrationSource>(); source.Setup(s => s.GetMigrations()).Returns(new IMigration[]
			{
				IsPostgres ? new M0423_AddWorkforceProAddonStatesPg() : new M0423_AddWorkforceProAddonStates(),
				IsPostgres ? new M0428_AddDepartmentTasksPg() : new M0428_AddDepartmentTasks(),
				Reviews()
			});
			_runner = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(r =>
			{
				if (IsPostgres) r.AddPostgres(); else r.AddSqlServer(); r.WithGlobalConnectionString(_connection);
			}).AddSingleton(source.Object).BuildServiceProvider();
			_runner.GetRequiredService<IMigrationRunner>().MigrateUp();
		}

		[SetUp]
		public async Task ClearRows()
		{
			if (_connection == null) return;
			await using var db = Connect(_connection);
			// Only this fixture's tables (M0428 for the shared stand-ins, M0429): later slices' tables are created by their own fixtures.
			foreach (var table in new[] { "ChecklistReviewActions", "ChecklistReviews", "ChecklistReviewPolicies" })
				await db.ExecuteAsync("DELETE FROM " + Q(table));
		}

		[OneTimeTearDown]
		public async Task RemoveOnlyThisFixturesDatabase()
		{
			_runner?.Dispose(); if (_configured) DataConfig.DatabaseType = _previous;
			if (!_created) return;
			if (!_database.StartsWith(DatabasePrefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(DatabasePrefix.Length), "N", out _)) throw new InvalidOperationException("Unexpected checklist review fixture database name.");
			if (IsPostgres) NpgsqlConnection.ClearAllPools(); else SqlConnection.ClearAllPools();
			await using var master = Connect(_master);
			await master.ExecuteAsync(IsPostgres ? "DROP DATABASE " + _database + " WITH (FORCE)"
				: "ALTER DATABASE " + _database + " SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE " + _database);
		}

		private async Task WriteAsync(Func<WorkforceRowRepository, Task> work, int department = 77)
		{
			using var uow = new UnitOfWork(Connections()); var repository = Repository(uow);
			await uow.CreateOrGetConnectionAsync(); await repository.LockDepartmentAsync(department);
			try { await work(repository); uow.CommitChanges(); } catch { uow.DiscardChanges(); throw; }
		}

		private async Task<int> CountAsync(string table, int department)
		{
			await using var db = Connect(_connection);
			return await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q(table)} WHERE {Q("DepartmentId")} = @D", new { D = department });
		}

		private static DateTime At(int minutes) => new DateTime(2026, 11, 28, 8, 0, 0, DateTimeKind.Utc).AddMinutes(minutes);

		private static ChecklistReview Review(int department, ChecklistReviewStates state, int? dueMinute, string completionId = null, string submitter = UserA, DateTime? overdueRaised = null) => new ChecklistReview
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(0), CreatedBy = "system", CompletionId = completionId ?? Guid.NewGuid().ToString("D"),
			DefinitionId = Guid.NewGuid().ToString("D"), VersionId = Guid.NewGuid().ToString("D"), OccurrenceId = Guid.NewGuid().ToString("D"), SubmitterUserId = submitter,
			SubmittedOn = At(0), FailedItemCount = 2, Policy = (int)ChecklistReviewPolicies.FailedOnly, ReviewerKind = (int)ChecklistReviewerKinds.Person, ReviewerId = UserB,
			State = (int)state, DueOn = dueMinute.HasValue ? At(dueMinute.Value) : null, OverdueRaisedOn = overdueRaised, UpdatedOn = At(0)
		};

		private static ChecklistReviewAction Action(ChecklistReview review, ChecklistReviewActionKinds kind, int minute, string note = null) => new ChecklistReviewAction
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = review.DepartmentId, CreatedOn = At(minute), CreatedBy = UserB, ReviewId = review.Id, CompletionId = review.CompletionId,
			Kind = (int)kind, SubjectUserId = review.SubmitterUserId, Content = note == null ? null : "{\"Note\":\"" + note + "\"}"
		};

		[Test]
		public async Task The_reviews_flag_is_seeded_off_beside_the_tasks_flag()
		{
			await using var db = Connect(_connection);
			(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Workforce.Reviews' AND {Q("Category")} = 'Workforce' AND {Q("IsEnabledGlobally")} = {(IsPostgres ? "false" : "0")}"))
				.Should().Be(1);
			(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Workforce.Tasks'")).Should().Be(1);
		}

		[Test]
		public async Task Policies_reviews_and_actions_round_trip_with_case_insensitive_member_filters()
		{
			var policy = new ChecklistReviewPolicy
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(0), CreatedBy = UserA, DefinitionId = Guid.NewGuid().ToString("D"), Policy = (int)ChecklistReviewPolicies.All,
				ReviewerKind = (int)ChecklistReviewerKinds.Role, ReviewerId = "7", DueMinutes = 90, AllowSubmitterReview = false, ApprovalSignatureLevel = (int)SignatureLevels.StepUp, UpdatedOn = At(0), UpdatedBy = UserA
			};
			var review = Review(77, ChecklistReviewStates.Returned, 30);
			review.ReviewedByUserId = UserB; review.ReviewedOn = At(5); review.SignatureId = "12"; review.CorrectedByCompletionId = Guid.NewGuid().ToString("D");
			var other = Review(88, ChecklistReviewStates.Pending, 30);
			await WriteAsync(async r => { await r.InsertAsync(policy); await r.InsertAsync(review); await r.InsertAsync(Action(review, ChecklistReviewActionKinds.Returned, 5, "redo")); });
			await WriteAsync(r => r.InsertAsync(other), 88);

			await WriteAsync(async r =>
			{
				(await r.GetAsync<ChecklistReviewPolicy>(77, policy.Id)).Should().BeEquivalentTo(policy, o => o.Excluding(p => p.IdValue));
				var stored = await r.GetAsync<ChecklistReview>(77, review.Id);
				stored.Should().BeEquivalentTo(review, o => o.Excluding(x => x.IdValue));
				stored.OverdueRaisedOn.Should().BeNull();
				(await r.GetAsync<ChecklistReview>(77, other.Id)).Should().BeNull("another department's review never reads");
				(await r.ListAsync<ChecklistReview>(77, new { SubmitterUserId = UserA.ToUpperInvariant() })).Select(x => x.Id).Should().Equal(new[] { review.Id }, "member ids compare case-insensitively on both engines");
				(await r.ListAsync<ChecklistReview>(77, new { ReviewerKind = (int)ChecklistReviewerKinds.Person, ReviewerId = new[] { UserB.ToUpperInvariant(), "7" } })).Should().ContainSingle();
				(await r.ListAsync<ChecklistReview>(77, new { CorrectedByCompletionId = review.CorrectedByCompletionId })).Should().ContainSingle();
				(await r.ListAsync<ChecklistReviewPolicy>(77, new { DefinitionId = policy.DefinitionId, UpdatedBy = UserA.ToUpperInvariant() })).Should().ContainSingle();
				(await r.ListAsync<ChecklistReview>(77, new { ReviewedByUserId = UserB.ToUpperInvariant(), State = (int)ChecklistReviewStates.Returned })).Should().ContainSingle();
				var actions = await r.ListAsync<ChecklistReviewAction>(77, new { ReviewId = review.Id });
				actions.Should().ContainSingle().Which.Content.Should().Contain("redo");
			});
		}

		[Test]
		public async Task One_review_per_completion_and_one_policy_per_checklist()
		{
			var completion = Guid.NewGuid().ToString("D");
			await WriteAsync(r => r.InsertAsync(Review(77, ChecklistReviewStates.Pending, null, completion)));
			await FluentActions.Awaiting(() => WriteAsync(r => r.InsertAsync(Review(77, ChecklistReviewStates.Pending, null, completion)))).Should().ThrowAsync<DbException>();
			await WriteAsync(r => r.InsertAsync(Review(88, ChecklistReviewStates.Pending, null, completion)), 88);

			var definition = Guid.NewGuid().ToString("D");
			ChecklistReviewPolicy Policy() => new ChecklistReviewPolicy { Id = Guid.NewGuid().ToString("D"), DepartmentId = 77, CreatedOn = At(0), DefinitionId = definition, UpdatedOn = At(0) };
			await WriteAsync(r => r.InsertAsync(Policy()));
			await FluentActions.Awaiting(() => WriteAsync(r => r.InsertAsync(Policy()))).Should().ThrowAsync<DbException>();
			(await CountAsync("ChecklistReviews", 77)).Should().Be(1);
			(await CountAsync("ChecklistReviewPolicies", 77)).Should().Be(1);
		}

		[Test]
		public async Task Revisions_guard_review_updates_and_actions_refuse_update_and_delete()
		{
			var review = Review(77, ChecklistReviewStates.Pending, 30);
			var action = Action(review, ChecklistReviewActionKinds.Requested, 0);
			await WriteAsync(async r => { await r.InsertAsync(review); await r.InsertAsync(action); });
			review.Revision = 2; review.State = (int)ChecklistReviewStates.Acknowledged; review.ReviewedByUserId = UserB;
			await WriteAsync(async r => (await r.UpdateAsync(review, 1)).Should().BeTrue());
			review.Revision = 3; review.State = (int)ChecklistReviewStates.Approved;
			await WriteAsync(async r => (await r.UpdateAsync(review, 1)).Should().BeFalse("the stored revision is 2: the other reviewer won"));
			await WriteAsync(async r =>
			{
				var stored = await r.GetAsync<ChecklistReview>(77, review.Id);
				stored.State.Should().Be((int)ChecklistReviewStates.Acknowledged);
				var storedAction = await r.GetAsync<ChecklistReviewAction>(77, action.Id);
				await FluentActions.Awaiting(() => r.UpdateAsync(storedAction)).Should().ThrowAsync<InvalidOperationException>();
				await FluentActions.Awaiting(() => r.DeleteAsync<ChecklistReviewAction>(77, action.Id)).Should().ThrowAsync<InvalidOperationException>();
			});
		}

		[Test]
		public async Task The_sweep_lists_pending_reviews_past_due_that_were_not_raised_and_their_departments()
		{
			var due = Review(77, ChecklistReviewStates.Pending, 10);
			var later = Review(77, ChecklistReviewStates.Pending, 100);
			await WriteAsync(async r =>
			{
				await r.InsertAsync(due); await r.InsertAsync(later);
				await r.InsertAsync(Review(77, ChecklistReviewStates.Pending, 5, overdueRaised: At(6)));
				await r.InsertAsync(Review(77, ChecklistReviewStates.Acknowledged, 5));
				await r.InsertAsync(Review(77, ChecklistReviewStates.Pending, null));
			});
			await WriteAsync(r => r.InsertAsync(Review(88, ChecklistReviewStates.Pending, 20)), 88);
			await WriteAsync(r => r.InsertAsync(Review(99, ChecklistReviewStates.Returned, 1)), 99);
			await WriteAsync(async r =>
			{
				(await r.DueReviewsAsync(77, At(50))).Select(x => x.Id).Should().Equal(due.Id);
				(await r.DueReviewsAsync(77, At(200))).Select(x => x.Id).Should().Equal(due.Id, later.Id);
				(await r.DueReviewsAsync(77, At(200), 1)).Select(x => x.Id).Should().Equal(due.Id);
				(await r.DepartmentsWithDueReviewsAsync(At(50), 0)).Should().Equal(77, 88);
				(await r.DepartmentsWithDueReviewsAsync(At(50), 77)).Should().Equal(88);
				(await r.DepartmentsWithDueReviewsAsync(At(50), 0, 1)).Should().Equal(77);
				(await r.DepartmentsWithDueReviewsAsync(At(4), 0)).Should().BeEmpty("raised, decided and undated reviews are not the sweep's");
			});
		}

		[Test]
		public async Task Department_cleanup_removes_the_review_tables_for_that_department_only()
		{
			foreach (var department in new[] { 77, 88 })
			{
				var review = Review(department, ChecklistReviewStates.Pending, 10);
				await WriteAsync(async r =>
				{
					await r.InsertAsync(new ChecklistReviewPolicy { Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = At(0), DefinitionId = Guid.NewGuid().ToString("D"), UpdatedOn = At(0) });
					await r.InsertAsync(review);
					await r.InsertAsync(Action(review, ChecklistReviewActionKinds.Requested, 1));
				}, department);
			}
			await using (var db = Connect(_connection))
			{
				await db.OpenAsync();
				await using var transaction = await db.BeginTransactionAsync();
				await UnlinkedDepartmentCleanup.DeleteWithinTransactionAsync(db, transaction, 77, _type);
				await transaction.CommitAsync();
			}
			foreach (var table in new[] { "ChecklistReviewPolicies", "ChecklistReviews", "ChecklistReviewActions" })
			{
				(await CountAsync(table, 77)).Should().Be(0, table);
				(await CountAsync(table, 88)).Should().Be(1, table);
			}
		}

		[Test]
		public async Task The_migration_reruns_as_a_no_op_rolls_back_and_applies_again()
		{
			var runner = _runner.GetRequiredService<IMigrationRunner>();
			runner.Up(Reviews());
			await using (var db = Connect(_connection))
				(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Workforce.Reviews'")).Should().Be(1);

			runner.Down(Reviews());
			await using (var db = Connect(_connection))
			{
				var tables = IsPostgres
					? "SELECT COUNT(1) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('checklistreviewpolicies', 'checklistreviews', 'checklistreviewactions')"
					: "SELECT COUNT(1) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME IN ('ChecklistReviewPolicies', 'ChecklistReviews', 'ChecklistReviewActions')";
				(await db.ExecuteScalarAsync<int>(tables)).Should().Be(0);
				(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Workforce.Reviews'")).Should().Be(0);
				(await db.ExecuteScalarAsync<int>($"SELECT COUNT(1) FROM {Q("FeatureFlags")} WHERE {Q("FlagKey")} = 'Workforce.Tasks'")).Should().Be(1, "M0428 is untouched");
			}

			runner.Up(Reviews());
			await WriteAsync(r => r.InsertAsync(Review(77, ChecklistReviewStates.Pending, 10)));
			(await CountAsync("ChecklistReviews", 77)).Should().Be(1);
		}
	}

	/// <summary>The M0429 pair agrees with the model without a database.</summary>
	[TestFixture]
	public class ChecklistReviewsMigrationContractTests
	{
		[Test]
		public void Both_dialects_take_the_next_number_and_seed_the_reviews_flag()
		{
			M0429_AddChecklistReviews.FlagKey.Should().Be(FeatureFlagKeys.WorkforceReviews).And.Be(M0429_AddChecklistReviewsPg.FlagKey);
			((MigrationAttribute)Attribute.GetCustomAttribute(typeof(M0429_AddChecklistReviews), typeof(MigrationAttribute))).Version.Should().Be(429);
			((MigrationAttribute)Attribute.GetCustomAttribute(typeof(M0429_AddChecklistReviewsPg), typeof(MigrationAttribute))).Version.Should().Be(429);
		}

		[Test]
		public void The_review_tables_are_workforce_tables_with_the_action_log_append_only_and_its_content_protected()
		{
			WorkforceTables.All[typeof(ChecklistReviewPolicy)].Should().Be("ChecklistReviewPolicies");
			WorkforceTables.All[typeof(ChecklistReview)].Should().Be("ChecklistReviews");
			WorkforceTables.All[typeof(ChecklistReviewAction)].Should().Be("ChecklistReviewActions");
			WorkforceTables.AppendOnly.Should().Contain(typeof(ChecklistReviewAction)).And.NotContain(typeof(ChecklistReview));
			WorkforceTables.Fields<ChecklistReviewAction>().Keys.Should().Equal("checklistreviewactions.content");
			WorkforceTables.Fields<ChecklistReview>().Should().BeEmpty("the review row is operational");
			var cleanup = (string[])typeof(UnlinkedDepartmentCleanup).GetField("Tables", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null);
			cleanup.Should().ContainInOrder("ChecklistReviewActions", "ChecklistReviews", "ChecklistReviewPolicies");
		}
	}
}
