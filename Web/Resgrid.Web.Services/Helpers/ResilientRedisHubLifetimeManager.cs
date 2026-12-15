using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Resgrid.Config;
using StackExchange.Redis;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// Wraps ASP.NET Core's <see cref="RedisHubLifetimeManager{THub}"/> so an unreachable Redis server at startup
	/// cannot leak an <see cref="UnobservedTaskExceptionEventArgs"/> or leave the backplane permanently half-subscribed.
	/// </summary>
	/// <remarks>
	/// <see cref="RedisHubLifetimeManager{THub}"/> calls its private <c>EnsureRedisServerConnection()</c> fire-and-forget
	/// from its constructor without observing the returned <see cref="Task"/>. When the connection string specifies
	/// <c>abortConnect=false</c> and Redis is unreachable, <see cref="ConnectionMultiplexer.ConnectAsync"/> returns a
	/// disconnected multiplexer, <c>RedisHubLifetimeManager</c> caches it in <c>_redisServerConnection</c>, and
	/// <c>SubscribeToAll()</c> then times out in the StackExchange.Redis backlog — firing <c>UnobservedTaskException</c>
	/// on GC while permanently skipping the remaining channel subscriptions (<c>GroupManagement</c>, <c>Ack</c>,
	/// <c>ReturnResults</c>) even after Redis recovers. This wrapper connects first with <c>AbortOnConnectFail = true</c>
	/// inside an observed try/catch with backoff, and constructs <see cref="RedisHubLifetimeManager{THub}"/> only once a
	/// live, connected multiplexer is available.
	/// </remarks>
	public sealed class ResilientRedisHubLifetimeManager<THub> : HubLifetimeManager<THub>, IDisposable where THub : Hub
	{
		private readonly ILogger<ResilientRedisHubLifetimeManager<THub>> _logger;
		private readonly ILogger<RedisHubLifetimeManager<THub>> _innerLogger;
		private readonly IOptions<RedisOptions> _options;
		private readonly IHubProtocolResolver _hubProtocolResolver;
		private readonly IOptions<HubOptions> _globalHubOptions;
		private readonly IOptions<HubOptions<THub>> _hubOptions;
		private readonly Func<IConnectionMultiplexer, HubLifetimeManager<THub>> _innerFactory;
		private readonly SemaphoreSlim _initLock = new SemaphoreSlim(1, 1);

		private HubLifetimeManager<THub> _inner;
		private long _unavailableUntilTicks;
		private int _connectErrorLogged;
		private int _disposed;

		/// <summary>
		/// Initializes a new instance of <see cref="ResilientRedisHubLifetimeManager{THub}"/> and starts an
		/// observed background connection warmup.
		/// </summary>
		public ResilientRedisHubLifetimeManager(
			ILogger<ResilientRedisHubLifetimeManager<THub>> logger,
			ILogger<RedisHubLifetimeManager<THub>> innerLogger,
			IOptions<RedisOptions> options,
			IHubProtocolResolver hubProtocolResolver,
			IOptions<HubOptions> globalHubOptions,
			IOptions<HubOptions<THub>> hubOptions)
			: this(logger, innerLogger, options, hubProtocolResolver, globalHubOptions, hubOptions, null)
		{
		}

		internal ResilientRedisHubLifetimeManager(
			ILogger<ResilientRedisHubLifetimeManager<THub>> logger,
			ILogger<RedisHubLifetimeManager<THub>> innerLogger,
			IOptions<RedisOptions> options,
			IHubProtocolResolver hubProtocolResolver,
			IOptions<HubOptions> globalHubOptions,
			IOptions<HubOptions<THub>> hubOptions,
			Func<IConnectionMultiplexer, HubLifetimeManager<THub>> innerFactory)
		{
			_logger = logger ?? throw new ArgumentNullException(nameof(logger));
			_innerLogger = innerLogger ?? throw new ArgumentNullException(nameof(innerLogger));
			_options = options ?? throw new ArgumentNullException(nameof(options));
			_hubProtocolResolver = hubProtocolResolver ?? throw new ArgumentNullException(nameof(hubProtocolResolver));
			_globalHubOptions = globalHubOptions;
			_hubOptions = hubOptions;
			_innerFactory = innerFactory ?? CreateDefaultInner;

			_ = WarmupAsync();
		}

		internal static ConfigurationOptions PrepareConnectOptions(ConfigurationOptions source)
		{
			var options = source != null ? source.Clone() : new ConfigurationOptions();

			if (options.EndPoints.Count == 0)
			{
				options.EndPoints.Add(IPAddress.Loopback, 0);
				options.SetDefaultPorts();
			}

			// Fail the initial connect fast when Redis is unreachable so we never pass a disconnected
			// multiplexer into RedisHubLifetimeManager (which would skip its remaining subscriptions).
			// Once connected, StackExchange.Redis still reconnects automatically on later disconnects.
			options.AbortOnConnectFail = true;

			var maxConnectTimeoutMs = Math.Max(1, CacheConfig.SignalRRedisConnectTimeoutSeconds) * 1000;
			options.ConnectTimeout = options.ConnectTimeout > 0
				? Math.Min(options.ConnectTimeout, maxConnectTimeoutMs)
				: maxConnectTimeoutMs;

			options.ConnectRetry = Math.Min(Math.Max(options.ConnectRetry, 0), 1);

			// Ping every 30s (matching AzureRedisCacheProvider) so NAT/LB/conntrack doesn't drop idle sockets.
			options.KeepAlive = options.KeepAlive > 0
				? Math.Min(options.KeepAlive, 30)
				: 30;

			return options;
		}

		private async Task WarmupAsync()
		{
			try
			{
				await TryEnsureInnerAsync(CancellationToken.None).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				// Guaranteed observation barrier so startup warmup can never become an UnobservedTaskException.
				LogConnectFailureOnce(ex);
			}
		}

		private async Task<HubLifetimeManager<THub>> TryEnsureInnerAsync(CancellationToken cancellationToken)
		{
			var existing = Volatile.Read(ref _inner);
			if (existing != null)
				return existing;

			if (Volatile.Read(ref _disposed) != 0 || IsInUnavailableBackoff())
				return null;

			await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				existing = Volatile.Read(ref _inner);
				if (existing != null)
					return existing;

				if (Volatile.Read(ref _disposed) != 0 || IsInUnavailableBackoff())
					return null;

				IConnectionMultiplexer multiplexer;
				try
				{
					multiplexer = await ConnectMultiplexerAsync().ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					MarkUnavailable();
					LogConnectFailureOnce(ex);
					return null;
				}

				if (multiplexer == null || !multiplexer.IsConnected)
				{
					SafeDispose(multiplexer);
					MarkUnavailable();
					LogDisconnectedOnce();
					return null;
				}

				if (Volatile.Read(ref _disposed) != 0)
				{
					SafeDispose(multiplexer);
					return null;
				}

				HubLifetimeManager<THub> inner;
				try
				{
					inner = _innerFactory(multiplexer);
				}
				catch (Exception ex)
				{
					SafeDispose(multiplexer);
					MarkUnavailable();
					LogConnectFailureOnce(ex);
					return null;
				}

				Volatile.Write(ref _inner, inner);
				if (Volatile.Read(ref _disposed) != 0)
				{
					SafeDispose(Interlocked.Exchange(ref _inner, null));
					return null;
				}

				Interlocked.Exchange(ref _unavailableUntilTicks, 0);
				Interlocked.Exchange(ref _connectErrorLogged, 0);
				return inner;
			}
			finally
			{
				_initLock.Release();
			}
		}

		private async Task<IConnectionMultiplexer> ConnectMultiplexerAsync()
		{
			var configured = _options.Value;
			if (configured.ConnectionFactory != null)
				return await configured.ConnectionFactory(TextWriter.Null).ConfigureAwait(false);

			var connectOptions = PrepareConnectOptions(configured.Configuration);
			return await ConnectionMultiplexer.ConnectAsync(connectOptions, TextWriter.Null).ConfigureAwait(false);
		}

		private HubLifetimeManager<THub> CreateDefaultInner(IConnectionMultiplexer multiplexer)
		{
			var innerOptions = new RedisOptions
			{
				Configuration = _options.Value.Configuration != null
					? _options.Value.Configuration.Clone()
					: new ConfigurationOptions(),
				ConnectionFactory = _ => Task.FromResult(multiplexer)
			};

			return new RedisHubLifetimeManager<THub>(
				_innerLogger,
				Options.Create(innerOptions),
				_hubProtocolResolver,
				_globalHubOptions,
				_hubOptions);
		}

		private bool IsInUnavailableBackoff() =>
			DateTime.UtcNow.Ticks < Interlocked.Read(ref _unavailableUntilTicks);

		private void MarkUnavailable()
		{
			var backoffSeconds = Math.Max(0, CacheConfig.SignalRRedisUnavailableBackoffSeconds);
			var until = backoffSeconds > 0
				? DateTime.UtcNow.AddSeconds(backoffSeconds).Ticks
				: 0;
			Interlocked.Exchange(ref _unavailableUntilTicks, until);
		}

		private void LogConnectFailureOnce(Exception ex)
		{
			if (Interlocked.Exchange(ref _connectErrorLogged, 1) == 0)
			{
				_logger.LogWarning(ex,
					"SignalR Redis backplane for {Hub} could not connect; retrying after {BackoffSeconds}s.",
					typeof(THub).Name,
					Math.Max(0, CacheConfig.SignalRRedisUnavailableBackoffSeconds));
			}
		}

		private void LogDisconnectedOnce()
		{
			if (Interlocked.Exchange(ref _connectErrorLogged, 1) == 0)
			{
				_logger.LogWarning(
					"SignalR Redis backplane for {Hub} received a disconnected Redis multiplexer; retrying after {BackoffSeconds}s.",
					typeof(THub).Name,
					Math.Max(0, CacheConfig.SignalRRedisUnavailableBackoffSeconds));
			}
		}

		private static void SafeDispose(object resource)
		{
			if (resource is IDisposable disposable)
			{
				try
				{
					disposable.Dispose();
				}
				catch
				{
					// Best-effort cleanup of an abandoned or shutting-down connection.
				}
			}
		}

		private static InvalidOperationException UnavailableException() =>
			new InvalidOperationException($"SignalR Redis backplane for {typeof(THub).Name} is currently unavailable.");

		/// <inheritdoc />
		public override async Task OnConnectedAsync(HubConnectionContext connection)
		{
			var inner = await TryEnsureInnerAsync(connection?.ConnectionAborted ?? CancellationToken.None).ConfigureAwait(false);
			if (inner == null)
				throw UnavailableException();

			await inner.OnConnectedAsync(connection).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override Task OnDisconnectedAsync(HubConnectionContext connection)
		{
			var inner = Volatile.Read(ref _inner);
			return inner != null ? inner.OnDisconnectedAsync(connection) : Task.CompletedTask;
		}

		/// <inheritdoc />
		public override async Task SendAllAsync(string methodName, object[] args, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendAllAsync(methodName, args, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task SendAllExceptAsync(string methodName, object[] args, IReadOnlyList<string> excludedConnectionIds, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendAllExceptAsync(methodName, args, excludedConnectionIds, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task SendConnectionAsync(string connectionId, string methodName, object[] args, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendConnectionAsync(connectionId, methodName, args, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task SendConnectionsAsync(IReadOnlyList<string> connectionIds, string methodName, object[] args, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendConnectionsAsync(connectionIds, methodName, args, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task SendGroupAsync(string groupName, string methodName, object[] args, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendGroupAsync(groupName, methodName, args, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task SendGroupsAsync(IReadOnlyList<string> groupNames, string methodName, object[] args, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendGroupsAsync(groupNames, methodName, args, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task SendGroupExceptAsync(string groupName, string methodName, object[] args, IReadOnlyList<string> excludedConnectionIds, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendGroupExceptAsync(groupName, methodName, args, excludedConnectionIds, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task SendUserAsync(string userId, string methodName, object[] args, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendUserAsync(userId, methodName, args, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task SendUsersAsync(IReadOnlyList<string> userIds, string methodName, object[] args, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner != null)
				await inner.SendUsersAsync(userIds, methodName, args, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override async Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner == null)
				throw UnavailableException();

			await inner.AddToGroupAsync(connectionId, groupName, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
		{
			var inner = Volatile.Read(ref _inner);
			return inner != null ? inner.RemoveFromGroupAsync(connectionId, groupName, cancellationToken) : Task.CompletedTask;
		}

		/// <inheritdoc />
		public override async Task<T> InvokeConnectionAsync<T>(string connectionId, string methodName, object[] args, CancellationToken cancellationToken)
		{
			var inner = await TryEnsureInnerAsync(cancellationToken).ConfigureAwait(false);
			if (inner == null)
				throw UnavailableException();

			return await inner.InvokeConnectionAsync<T>(connectionId, methodName, args, cancellationToken).ConfigureAwait(false);
		}

		/// <inheritdoc />
		public override Task SetConnectionResultAsync(string connectionId, CompletionMessage result)
		{
			var inner = Volatile.Read(ref _inner);
			return inner != null ? inner.SetConnectionResultAsync(connectionId, result) : Task.CompletedTask;
		}

		/// <inheritdoc />
		public override bool TryGetReturnType(string invocationId, out Type type)
		{
			var inner = Volatile.Read(ref _inner);
			if (inner != null)
				return inner.TryGetReturnType(invocationId, out type);

			type = null;
			return false;
		}

		/// <inheritdoc />
		public void Dispose()
		{
			Interlocked.Exchange(ref _disposed, 1);
			SafeDispose(Interlocked.Exchange(ref _inner, null));
		}
	}

	/// <summary>
	/// Extension methods for registering the resilient StackExchange.Redis SignalR backplane.
	/// </summary>
	public static class SignalRRedisBackplaneExtensions
	{
		/// <summary>
		/// Registers <see cref="ResilientRedisHubLifetimeManager{THub}"/> when <paramref name="redisConnectionString"/>
		/// is configured; leaves SignalR on its default in-memory lifetime manager when blank.
		/// </summary>
		public static ISignalRServerBuilder AddResilientStackExchangeRedis(
			this ISignalRServerBuilder signalrBuilder,
			string redisConnectionString,
			Action<RedisOptions> configure = null)
		{
			if (signalrBuilder == null)
				throw new ArgumentNullException(nameof(signalrBuilder));

			if (string.IsNullOrWhiteSpace(redisConnectionString))
				return signalrBuilder;

			signalrBuilder.Services.Configure<RedisOptions>(options =>
			{
				options.Configuration = ConfigurationOptions.Parse(redisConnectionString);
				configure?.Invoke(options);
			});

			signalrBuilder.Services.Replace(ServiceDescriptor.Singleton(typeof(HubLifetimeManager<>), typeof(ResilientRedisHubLifetimeManager<>)));
			return signalrBuilder;
		}
	}
}
