extern alias Eventing;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Web.Helpers;
using StackExchange.Redis;
using EventingHubs = Eventing::Resgrid.Web.Eventing.Hubs;
using ServicesHubs = Resgrid.Web.Services.Hubs;

namespace Resgrid.Tests.Web.Eventing
{
	/// <summary>
	/// Guards the SignalR Redis backplane against startup and outage failures.
	/// ASP.NET Core's RedisHubLifetimeManager calls EnsureRedisServerConnection() fire-and-forget from its
	/// constructor; when CacheConfig.RedisConnectionString carries abortConnect=false and Redis is unreachable,
	/// ConnectAsync returns a disconnected multiplexer, SubscribeToAll() times out in the backlog, and the
	/// discarded Task surfaces as an UnobservedTaskException while permanently skipping the remaining 3 channel
	/// subscriptions even after Redis recovers.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class SignalRRedisBackplaneTests
	{
		private int _savedConnectTimeoutSeconds;
		private int _savedBackoffSeconds;

		[SetUp]
		public void SetUp()
		{
			_savedConnectTimeoutSeconds = CacheConfig.SignalRRedisConnectTimeoutSeconds;
			_savedBackoffSeconds = CacheConfig.SignalRRedisUnavailableBackoffSeconds;
			CacheConfig.SignalRRedisConnectTimeoutSeconds = 1;
			CacheConfig.SignalRRedisUnavailableBackoffSeconds = 15;
		}

		[TearDown]
		public void TearDown()
		{
			CacheConfig.SignalRRedisConnectTimeoutSeconds = _savedConnectTimeoutSeconds;
			CacheConfig.SignalRRedisUnavailableBackoffSeconds = _savedBackoffSeconds;
		}

		[Test]
		public async Task Startup_against_unreachable_redis_with_abortConnect_false_raises_no_unobserved_task_exception()
		{
			var deadPort = ReserveUnusedLoopbackPort();
			var unobserved = new List<Exception>();
			EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
			{
				lock (unobserved)
					unobserved.Add(args.Exception);
				args.SetObserved();
			};

			TaskScheduler.UnobservedTaskException += handler;
			try
			{
				await RunUnreachableStartupCycleAsync($"127.0.0.1:{deadPort},abortConnect=false,syncTimeout=500,connectTimeout=500");

				// Force finalization so any discarded faulted Task would fire UnobservedTaskException.
				for (int i = 0; i < 3; i++)
				{
					GC.Collect();
					GC.WaitForPendingFinalizers();
					GC.Collect();
					await Task.Delay(50);
				}

				unobserved.Should().BeEmpty(
					"a startup Redis connection failure must be observed internally instead of faulting on the finalizer thread");
			}
			finally
			{
				TaskScheduler.UnobservedTaskException -= handler;
			}
		}

		private static async Task RunUnreachableStartupCycleAsync(string connectionString)
		{
			var services = new ServiceCollection();
			services.AddLogging();
			services.AddSignalR().AddResilientStackExchangeRedis(connectionString, options =>
			{
				options.Configuration.ChannelPrefix = RedisChannel.Literal("DEVresgrid-evt-sr");
			});

			await using var provider = services.BuildServiceProvider();
			var manager = provider.GetRequiredService<HubLifetimeManager<ServicesHubs.EventingHub>>();
			manager.Should().BeOfType<ResilientRedisHubLifetimeManager<ServicesHubs.EventingHub>>();

			// Allow the background warmup attempt against the dead port to fail and complete.
			await Task.Delay(1500);
		}

		[Test]
		public async Task Startup_against_silent_redis_port_bounds_connect_and_raises_no_unobserved_task_exception()
		{
			using var stop = new CancellationTokenSource();
			var silent = new TcpListener(IPAddress.Loopback, 0);
			silent.Start();
			var held = new List<TcpClient>();
			_ = AcceptAndHoldSilentAsync(silent, held, stop.Token);
			var port = ((IPEndPoint)silent.LocalEndpoint).Port;

			var unobserved = new List<Exception>();
			EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
			{
				lock (unobserved)
					unobserved.Add(args.Exception);
				args.SetObserved();
			};

			TaskScheduler.UnobservedTaskException += handler;
			try
			{
				var stopwatch = Stopwatch.StartNew();
				await RunUnreachableStartupCycleAsync($"127.0.0.1:{port},abortConnect=false,syncTimeout=10000,connectTimeout=10000");

				stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(6),
					"a silent Redis port must time out at the bounded connect timeout instead of hanging for syncTimeout");

				for (int i = 0; i < 3; i++)
				{
					GC.Collect();
					GC.WaitForPendingFinalizers();
					GC.Collect();
					await Task.Delay(50);
				}

				unobserved.Should().BeEmpty();
			}
			finally
			{
				TaskScheduler.UnobservedTaskException -= handler;
				stop.Cancel();
				silent.Stop();
				lock (held)
				{
					foreach (var c in held)
						c.Dispose();
				}
			}
		}

		[Test]
		public void PrepareConnectOptions_enforces_abort_on_connect_fail_and_bounded_timeouts_while_preserving_settings()
		{
			CacheConfig.SignalRRedisConnectTimeoutSeconds = 3;
			var source = ConfigurationOptions.Parse("rgdevinfaserver:6379,password=s3cr3t,ssl=true,abortConnect=false,syncTimeout=10000,connectRetry=5,connectTimeout=15000");
			source.ChannelPrefix = RedisChannel.Literal("DEVresgrid-evt-sr");

			var prepared = ResilientRedisHubLifetimeManager<ServicesHubs.EventingHub>.PrepareConnectOptions(source);

			prepared.Should().NotBeSameAs(source, "the caller's ConfigurationOptions must not be mutated in place");
			prepared.AbortOnConnectFail.Should().BeTrue("a disconnected multiplexer must never be passed into RedisHubLifetimeManager");
			prepared.ConnectRetry.Should().Be(1);
			prepared.ConnectTimeout.Should().Be(3000);
			prepared.KeepAlive.Should().Be(30);
			prepared.SyncTimeout.Should().Be(10000);
			prepared.Password.Should().Be("s3cr3t");
			prepared.Ssl.Should().BeTrue();
			prepared.ChannelPrefix.Should().Be(RedisChannel.Literal("DEVresgrid-evt-sr"));
			prepared.EndPoints.Should().ContainSingle();
		}

		[Test]
		public async Task Broadcasts_while_redis_is_unavailable_return_fast_and_respect_backoff()
		{
			int attempts = 0;
			var attempted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var options = new RedisOptions
			{
				ConnectionFactory = _ =>
				{
					Interlocked.Increment(ref attempts);
					attempted.TrySetResult(true);
					return Task.FromException<IConnectionMultiplexer>(new InvalidOperationException("Redis unreachable"));
				}
			};

			using var manager = CreateManager(options, _ => throw new AssertionException("inner manager must not be created while Redis is down"));

			(await Task.WhenAny(attempted.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(attempted.Task);
			await Task.Delay(50);

			var stopwatch = Stopwatch.StartNew();
			await manager.SendGroupAsync("42", "callsUpdated", new object[] { "101" });
			await manager.SendAllAsync("departmentUpdated", Array.Empty<object>());
			await manager.SendUserAsync("user-1", "notify", Array.Empty<object>());
			await manager.RemoveFromGroupAsync("conn-1", "42");
			await manager.OnDisconnectedAsync(null);
			stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));

			attempts.Should().Be(1, "subsequent calls during the unavailable backoff must not re-attempt connecting");
		}

		[Test]
		public async Task Client_connect_and_group_add_fail_fast_while_redis_is_unavailable()
		{
			int attempts = 0;
			var attempted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var options = new RedisOptions
			{
				ConnectionFactory = _ =>
				{
					Interlocked.Increment(ref attempts);
					attempted.TrySetResult(true);
					return Task.FromException<IConnectionMultiplexer>(new InvalidOperationException("Redis unreachable"));
				}
			};

			using var manager = CreateManager(options, _ => throw new AssertionException("inner manager must not be created while Redis is down"));

			(await Task.WhenAny(attempted.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(attempted.Task);
			await Task.Delay(50);

			Func<Task> onConnected = () => manager.OnConnectedAsync(null);
			await onConnected.Should().ThrowAsync<InvalidOperationException>();

			Func<Task> addToGroup = () => manager.AddToGroupAsync("conn-1", "42");
			await addToGroup.Should().ThrowAsync<InvalidOperationException>();

			Func<Task> invokeClient = () => manager.InvokeConnectionAsync<string>("conn-1", "ping", Array.Empty<object>(), CancellationToken.None);
			await invokeClient.Should().ThrowAsync<InvalidOperationException>();

			attempts.Should().Be(1);
		}

		[Test]
		public async Task Disconnected_multiplexer_is_rejected_and_disposed_instead_of_creating_half_subscribed_manager()
		{
			var disconnected = new Mock<IConnectionMultiplexer>();
			disconnected.SetupGet(x => x.IsConnected).Returns(false);
			var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			disconnected.Setup(x => x.Dispose()).Callback(() => disposed.TrySetResult(true));

			int innerCreated = 0;
			var options = new RedisOptions
			{
				ConnectionFactory = _ => Task.FromResult(disconnected.Object)
			};

			using var manager = CreateManager(options, _ =>
			{
				Interlocked.Increment(ref innerCreated);
				return new RecordingHubLifetimeManager<ServicesHubs.EventingHub>();
			});

			(await Task.WhenAny(disposed.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(disposed.Task,
				"a disconnected multiplexer must be disposed and never handed to RedisHubLifetimeManager");
			innerCreated.Should().Be(0);
		}

		[Test]
		public async Task Recovers_after_backoff_once_redis_comes_up_and_forwards_operations_to_inner_manager()
		{
			CacheConfig.SignalRRedisUnavailableBackoffSeconds = 1;

			int attempts = 0;
			var firstAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var connected = new Mock<IConnectionMultiplexer>();
			connected.SetupGet(x => x.IsConnected).Returns(true);

			var inner = new RecordingHubLifetimeManager<ServicesHubs.EventingHub>();
			var options = new RedisOptions
			{
				ConnectionFactory = _ =>
				{
					if (Interlocked.Increment(ref attempts) == 1)
					{
						firstAttempt.TrySetResult(true);
						return Task.FromException<IConnectionMultiplexer>(new InvalidOperationException("Redis still booting"));
					}

					return Task.FromResult(connected.Object);
				}
			};

			var manager = CreateManager(options, _ => inner);
			(await Task.WhenAny(firstAttempt.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(firstAttempt.Task);
			await Task.Delay(50);

			// During backoff: still unavailable.
			await manager.SendGroupAsync("42", "beforeRecovery", Array.Empty<object>());
			inner.SentGroups.Should().BeEmpty();

			// Wait for 1-second backoff to expire, then send again: recovers cleanly.
			await Task.Delay(TimeSpan.FromSeconds(1.2));
			await manager.SendGroupAsync("42", "callsUpdated", new object[] { "99" });
			await manager.AddToGroupAsync("conn-1", "42");
			await manager.RemoveFromGroupAsync("conn-1", "42");

			attempts.Should().Be(2);
			inner.SentGroups.Should().ContainSingle(x => x.Group == "42" && x.Method == "callsUpdated");
			inner.AddedGroups.Should().ContainSingle(x => x.ConnectionId == "conn-1" && x.Group == "42");
			inner.RemovedGroups.Should().ContainSingle(x => x.ConnectionId == "conn-1" && x.Group == "42");

			manager.Dispose();
			inner.DisposedCount.Should().Be(1);
		}

		[Test]
		public async Task Late_connection_completing_after_dispose_is_disposed_without_creating_inner_manager()
		{
			var connectTcs = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
			var connectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			var lateMultiplexer = new Mock<IConnectionMultiplexer>();
			lateMultiplexer.SetupGet(x => x.IsConnected).Returns(true);
			var lateDisposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			lateMultiplexer.Setup(x => x.Dispose()).Callback(() => lateDisposed.TrySetResult(true));

			int innerCreated = 0;
			var options = new RedisOptions
			{
				ConnectionFactory = _ =>
				{
					connectStarted.TrySetResult(true);
					return connectTcs.Task;
				}
			};

			var manager = CreateManager(options, _ =>
			{
				Interlocked.Increment(ref innerCreated);
				return new RecordingHubLifetimeManager<ServicesHubs.EventingHub>();
			});

			(await Task.WhenAny(connectStarted.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(connectStarted.Task);

			manager.Dispose();
			connectTcs.SetResult(lateMultiplexer.Object);

			(await Task.WhenAny(lateDisposed.Task, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(lateDisposed.Task,
				"a multiplexer arriving after Dispose must be cleaned up rather than leaked");
			innerCreated.Should().Be(0);
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("   ")]
		public void Empty_connection_string_keeps_default_in_memory_hub_lifetime_manager(string connectionString)
		{
			var services = new ServiceCollection();
			services.AddLogging();
			services.AddSignalR().AddResilientStackExchangeRedis(connectionString);

			using var provider = services.BuildServiceProvider();
			var manager = provider.GetRequiredService<HubLifetimeManager<ServicesHubs.EventingHub>>();

			manager.Should().BeOfType<DefaultHubLifetimeManager<ServicesHubs.EventingHub>>();
		}

		[Test]
		public void Autofac_resolves_ResilientRedisHubLifetimeManager_for_signalr_hubs()
		{
			var deadPort = ReserveUnusedLoopbackPort();
			var services = new ServiceCollection();
			services.AddLogging();
			services.AddSignalR().AddResilientStackExchangeRedis($"127.0.0.1:{deadPort},abortConnect=false,syncTimeout=500", options =>
			{
				options.Configuration.ChannelPrefix = RedisChannel.Literal("DEVresgrid-evt-sr");
			});

			var builder = new ContainerBuilder();
			builder.Populate(services);
			using var container = builder.Build();

			var manager = container.Resolve<HubLifetimeManager<ServicesHubs.EventingHub>>();
			var hubContext = container.Resolve<IHubContext<ServicesHubs.EventingHub>>();

			manager.Should().BeOfType<ResilientRedisHubLifetimeManager<ServicesHubs.EventingHub>>();
			hubContext.Should().NotBeNull();
		}

		[Test]
		public void Eventing_host_Autofac_resolves_ResilientRedisHubLifetimeManager_for_all_eventing_hubs()
		{
			var deadPort = ReserveUnusedLoopbackPort();
			var services = new ServiceCollection();
			services.AddLogging();
			var signalr = services.AddSignalR();
			Eventing::Resgrid.Web.Helpers.SignalRRedisBackplaneExtensions.AddResilientStackExchangeRedis(
				signalr,
				$"127.0.0.1:{deadPort},abortConnect=false,syncTimeout=500",
				options =>
				{
					options.Configuration.ChannelPrefix = RedisChannel.Literal("DEVresgrid-evt-sr");
				});

			var builder = new ContainerBuilder();
			builder.Populate(services);
			using var container = builder.Build();

			container.Resolve<HubLifetimeManager<EventingHubs.EventingHub>>()
				.Should().BeOfType<Eventing::Resgrid.Web.Helpers.ResilientRedisHubLifetimeManager<EventingHubs.EventingHub>>();
			container.Resolve<HubLifetimeManager<EventingHubs.GeolocationHub>>()
				.Should().BeOfType<Eventing::Resgrid.Web.Helpers.ResilientRedisHubLifetimeManager<EventingHubs.GeolocationHub>>();
			container.Resolve<HubLifetimeManager<EventingHubs.ChatHub>>()
				.Should().BeOfType<Eventing::Resgrid.Web.Helpers.ResilientRedisHubLifetimeManager<EventingHubs.ChatHub>>();
		}

		private static ResilientRedisHubLifetimeManager<ServicesHubs.EventingHub> CreateManager(
			RedisOptions options,
			Func<IConnectionMultiplexer, HubLifetimeManager<ServicesHubs.EventingHub>> innerFactory)
		{
			return new ResilientRedisHubLifetimeManager<ServicesHubs.EventingHub>(
				NullLogger<ResilientRedisHubLifetimeManager<ServicesHubs.EventingHub>>.Instance,
				NullLogger<RedisHubLifetimeManager<ServicesHubs.EventingHub>>.Instance,
				Options.Create(options),
				Mock.Of<IHubProtocolResolver>(),
				Options.Create(new HubOptions()),
				Options.Create(new HubOptions<ServicesHubs.EventingHub>()),
				innerFactory);
		}

		private static int ReserveUnusedLoopbackPort()
		{
			var probe = new TcpListener(IPAddress.Loopback, 0);
			probe.Start();
			var port = ((IPEndPoint)probe.LocalEndpoint).Port;
			probe.Stop();
			return port;
		}

		private static async Task AcceptAndHoldSilentAsync(TcpListener listener, List<TcpClient> held, CancellationToken stop)
		{
			try
			{
				while (!stop.IsCancellationRequested)
				{
					var client = await listener.AcceptTcpClientAsync(stop);
					lock (held)
						held.Add(client);
				}
			}
			catch (Exception)
			{
				// Listener stopped.
			}
		}

		private sealed class RecordingHubLifetimeManager<THub> : HubLifetimeManager<THub>, IDisposable where THub : Hub
		{
			public List<(string Group, string Method, object[] Args)> SentGroups { get; } = new();
			public List<(string ConnectionId, string Group)> AddedGroups { get; } = new();
			public List<(string ConnectionId, string Group)> RemovedGroups { get; } = new();
			public int DisposedCount { get; private set; }

			public override Task OnConnectedAsync(HubConnectionContext connection) => Task.CompletedTask;
			public override Task OnDisconnectedAsync(HubConnectionContext connection) => Task.CompletedTask;
			public override Task SendAllAsync(string methodName, object[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
			public override Task SendAllExceptAsync(string methodName, object[] args, IReadOnlyList<string> excludedConnectionIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
			public override Task SendConnectionAsync(string connectionId, string methodName, object[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
			public override Task SendConnectionsAsync(IReadOnlyList<string> connectionIds, string methodName, object[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
			public override Task SendGroupAsync(string groupName, string methodName, object[] args, CancellationToken cancellationToken = default)
			{
				SentGroups.Add((groupName, methodName, args));
				return Task.CompletedTask;
			}
			public override Task SendGroupsAsync(IReadOnlyList<string> groupNames, string methodName, object[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
			public override Task SendGroupExceptAsync(string groupName, string methodName, object[] args, IReadOnlyList<string> excludedConnectionIds, CancellationToken cancellationToken = default) => Task.CompletedTask;
			public override Task SendUserAsync(string userId, string methodName, object[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
			public override Task SendUsersAsync(IReadOnlyList<string> userIds, string methodName, object[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
			public override Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
			{
				AddedGroups.Add((connectionId, groupName));
				return Task.CompletedTask;
			}
			public override Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
			{
				RemovedGroups.Add((connectionId, groupName));
				return Task.CompletedTask;
			}
			public void Dispose() => DisposedCount++;
		}
	}
}
