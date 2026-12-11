using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Web.Services.Twilio;

public enum HostedDispatchProvider { Translator, Speech, Recognition }

/// <summary>Limits optional provider work per region while the ordinary dispatch route stays independent.</summary>
public sealed class HostedDispatchProviderCapacity(TimeProvider clock)
{
	private readonly ConcurrentDictionary<(HostedDispatchProvider Provider, string Region), State> _regions = new();
	private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);
	private const int FailureLimit = 3;

	public Lease TryStart(HostedDispatchProvider provider, string region)
	{
		var state = _regions.GetOrAdd((provider, region), _ => new State());
		lock (state)
		{
			var limit = provider == HostedDispatchProvider.Recognition ? 16 : 32;
			if (state.Active >= limit || state.RetryOn > clock.GetUtcNow() || state.ProbeRunning)
				return null;
			state.Active++;
			state.ProbeRunning = state.RetryOn.HasValue;
			return new Lease(state, clock, state.ProbeRunning, state.Generation);
		}
	}

	public bool HasOpenCircuit => _regions.Values.Any(state =>
	{
		lock (state)
			return state.RetryOn.HasValue;
	});

	public IReadOnlyDictionary<string, object> Status()
	{
		var result = new Dictionary<string, object>();
		foreach (var (key, state) in _regions)
		{
			lock (state)
				result[$"{key.Provider}/{key.Region}"] = new { state.Active, state.RetryOn, state.LastSuccessUtc };
		}
		return result;
	}

	internal sealed class State
	{
		internal int Active;
		internal int Failures;
		internal int Generation;
		internal bool ProbeRunning;
		internal DateTimeOffset? RetryOn;
		internal DateTimeOffset? LastSuccessUtc;
	}

	public sealed class Lease : IDisposable
	{
		private readonly State _state;
		private readonly TimeProvider _clock;
		private readonly bool _probe;
		private readonly int _generation;
		private bool _disposed;
		private bool? _success;

		internal Lease(State state, TimeProvider clock, bool probe, int generation)
		{
			_state = state;
			_clock = clock;
			_probe = probe;
			_generation = generation;
		}

		public void Succeed() => _success = true;
		public void Fail() => _success = false;

		public void Dispose()
		{
			lock (_state)
			{
				if (_disposed)
					return;
				_disposed = true;
				_state.Active--;
				if (_probe)
					_state.ProbeRunning = false;
				if (_state.Generation != _generation || !_success.HasValue)
					return;
				if (_success.Value)
				{
					_state.Failures = 0;
					_state.RetryOn = null;
					_state.LastSuccessUtc = _clock.GetUtcNow();
				}
				else if (_probe || ++_state.Failures >= FailureLimit)
				{
					_state.Generation++;
					_state.RetryOn = _clock.GetUtcNow().Add(Cooldown);
				}
			}
		}
	}
}
