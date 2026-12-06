using System;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;
using Quidjibo.Models;
using Quidjibo.Postgres.Providers;
using Quidjibo.Postgres.Utils;

namespace Resgrid.Tests.Workers
{
	/// <summary>
	/// Real-database proof (PostgreSQL only; PR #598 round 3, M8) for the Quidjibo schedule claim: a received schedule is hidden from
	/// an overlapping poll, and completing it ends that hold, so a next run due inside the 60-second claim lease is received when it
	/// is due rather than when the lease runs out. Set RESGRID_ADP_POSTGRES_TEST_CONNECTION (a server-level connection) to run.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class QuidjiboPostgresScheduleDatabaseTests
	{
		private const string Prefix = "quidjibo_schedule_";
		private const string Queue = "default";
		private string _master, _connection, _database;

		[OneTimeSetUp]
		public async Task Create_isolated_database()
		{
			_master = Environment.GetEnvironmentVariable("RESGRID_ADP_POSTGRES_TEST_CONNECTION");
			if (string.IsNullOrWhiteSpace(_master)) Assert.Ignore("Set a test connection to run real database checks.");

			AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

			var database = Prefix + Guid.NewGuid().ToString("N");
			await using (var master = new NpgsqlConnection(_master))
				await master.ExecuteAsync("CREATE DATABASE " + database);
			_database = database;
			_connection = new NpgsqlConnectionStringBuilder(_master) { Database = _database }.ConnectionString;

			await using var setup = new NpgsqlConnection(_connection);
			await setup.ExecuteAsync(await SqlLoader.GetScript("Schedule.Setup"));
		}

		[OneTimeTearDown]
		public async Task Remove_only_this_fixture_database()
		{
			if (_database == null) return;
			if (!_database.StartsWith(Prefix, StringComparison.Ordinal) || !Guid.TryParseExact(_database.Substring(Prefix.Length), "N", out _))
				throw new InvalidOperationException("Unexpected test database name.");
			NpgsqlConnection.ClearAllPools();
			await using var master = new NpgsqlConnection(_master);
			await master.ExecuteAsync("DROP DATABASE " + _database + " WITH (FORCE)");
		}

		[SetUp]
		public async Task Empty_the_schedule()
		{
			await using var database = new NpgsqlConnection(_connection);
			await database.ExecuteAsync("DELETE FROM public.schedule");
		}

		[Test]
		public async Task A_completed_schedule_is_received_at_its_next_run_inside_the_claim_lease()
		{
			var provider = new PostgresScheduleProvider(NullLogger.Instance, _connection, new[] { Queue });
			var now = DateTime.UtcNow;
			await provider.CreateAsync(new ScheduleItem
			{
				Id = Guid.NewGuid(),
				Name = "every-minute",
				Queue = Queue,
				CronExpression = "* * * * *",
				CreatedOn = now,
				EnqueueOn = now.AddSeconds(-5),
				VisibleOn = now.AddSeconds(-5),
				Payload = new byte[] { 1 }
			});

			var claimed = await provider.ReceiveAsync();
			claimed.Should().ContainSingle();
			(await provider.ReceiveAsync()).Should().BeEmpty("an overlapping poll must not enqueue a claimed schedule again");

			var item = claimed[0];
			item.EnqueuedOn = DateTime.UtcNow;
			item.EnqueueOn = DateTime.UtcNow.AddSeconds(2);
			await provider.CompleteAsync(item);

			(await provider.ReceiveAsync()).Should().BeEmpty("a completed schedule waits for its next run");

			await Task.Delay(TimeSpan.FromSeconds(3));
			(await provider.ReceiveAsync()).Should().ContainSingle("the next run is due, well inside the claim lease that completing ended")
				.Which.Id.Should().Be(item.Id);
		}

		[Test]
		public async Task A_claim_that_is_never_completed_stays_hidden_for_the_lease()
		{
			var provider = new PostgresScheduleProvider(NullLogger.Instance, _connection, new[] { Queue });
			var now = DateTime.UtcNow;
			var id = Guid.NewGuid();
			await provider.CreateAsync(new ScheduleItem
			{
				Id = id,
				Name = "abandoned",
				Queue = Queue,
				CronExpression = "* * * * *",
				CreatedOn = now,
				EnqueueOn = now.AddSeconds(-5),
				VisibleOn = now.AddSeconds(-5),
				Payload = new byte[] { 1 }
			});

			(await provider.ReceiveAsync()).Should().Contain(x => x.Id == id);

			await Task.Delay(TimeSpan.FromSeconds(3));
			(await provider.ReceiveAsync()).Should().NotContain(x => x.Id == id, "a worker that died holds the claim until the lease runs out");
		}
	}
}
