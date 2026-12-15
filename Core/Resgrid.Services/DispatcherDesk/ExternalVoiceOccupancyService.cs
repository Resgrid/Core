using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class ExternalVoiceOccupancyService(IDispatcherDeskConfigService settings, IExternalVoiceOccupancyRepository repository,
	TimeProvider clock, Lazy<IDispatcherRoutingService> routing = null) : IExternalVoiceOccupancyService
{
	public const int MaxBodyBytes = 4096;
	private const int LeaseSeconds = 90;
	private const int MaxRequestAgeSeconds = 120;
	private const int MaxClockLeadSeconds = 15;
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
	{
		PropertyNameCaseInsensitive = false,
		UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
		MaxDepth = 4
	};

	public async Task<ExternalVoiceWebhookResult> ReceiveAsync(int departmentId, string feedId, string timestamp,
		string signature, byte[] body, CancellationToken token)
	{
		if (!ExternalVoiceOccupancyConfig.Enabled)
			return ExternalVoiceWebhookResult.Disabled;

		var now = clock.GetUtcNow();
		if (!Authorized(departmentId, feedId, timestamp, signature, body, now))
			return ExternalVoiceWebhookResult.Unauthorized;

		VoiceEvent input;
		try
		{
			input = JsonSerializer.Deserialize<VoiceEvent>(body, Json);
		}
		catch (JsonException)
		{
			return ExternalVoiceWebhookResult.InvalidEvent;
		}

		if (input == null)
			return ExternalVoiceWebhookResult.InvalidEvent;

		var extension = ExternalVoiceMapping.NormalizeIdentifier(input.Extension);
		if (extension == null || input.Sequence <= 0 || input.LegId is not { Length: > 0 and <= 128 } ||
			string.IsNullOrWhiteSpace(input.LegId) || input.LegId.Any(char.IsControl) ||
			input.State is not ("ringing" or "connected" or "held" or "ended") ||
			input.OccurredAtUnixMs <= 0 || input.OccurredAtUnixMs > now.AddSeconds(MaxClockLeadSeconds).ToUnixTimeMilliseconds())
			return ExternalVoiceWebhookResult.InvalidEvent;

		// An old observation is acknowledged without extending occupancy. A late end can still fence an in-flight retry.
		var ended = input.State == "ended";
		var age = ended ? MaxRequestAgeSeconds : LeaseSeconds;
		if (input.OccurredAtUnixMs <= now.AddSeconds(-age).ToUnixTimeMilliseconds())
			return ExternalVoiceWebhookResult.Accepted;

		var config = await settings.GetConfigAsync(departmentId, bypassCache: true);
		var mapping = config?.ExternalVoiceFeedId == feedId
			? config.GetExternalVoiceMappings().SingleOrDefault(candidate => candidate.Extension == extension && candidate.HasBinding) : null;
		if (mapping == null || input.OccurredAtUnixMs < mapping.BoundAtUnixMilliseconds)
			return ExternalVoiceWebhookResult.Accepted;

		var occurred = DateTimeOffset.FromUnixTimeMilliseconds(input.OccurredAtUnixMs).UtcDateTime;
		var expiry = occurred.AddSeconds(LeaseSeconds);
		var busyUntil = ended ? (DateTime?)null : expiry < now.UtcDateTime.AddSeconds(LeaseSeconds) ? expiry : now.UtcDateTime.AddSeconds(LeaseSeconds);
		var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.LegId)));
		try
		{
			await repository.RecordAsync(new(departmentId, mapping.BindingId, key, input.Sequence, occurred, busyUntil, now.UtcDateTime.AddDays(1)), token);
			if (routing != null)
			{
				try
				{
					await routing.Value.ReconcileLanguageAvailabilityAsync(departmentId, token);
				}
				catch (Exception reconcileError) when (reconcileError is not OperationCanceledException || !token.IsCancellationRequested)
				{
					Logging.LogWarning($"Dispatcher language availability reconciliation after external voice occupancy failed ({reconcileError.GetType().Name}).");
				}
			}
			return ExternalVoiceWebhookResult.Accepted;
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogException(error, $"External voice occupancy write failed for department {departmentId}, binding {mapping.BindingId}.");
			return ExternalVoiceWebhookResult.Unavailable;
		}
	}

	public async Task<IReadOnlySet<string>> GetBusyUsersAsync(int departmentId, DispatcherDeskConfig config, DateTime utcNow, string userId = null)
	{
		var busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		if (!ExternalVoiceOccupancyConfig.Enabled || string.IsNullOrEmpty(config?.ExternalVoiceFeedId))
			return busy;
		var mappings = config.GetExternalVoiceMappings()
			.Where(mapping => mapping.HasBinding && (userId == null || string.Equals(mapping.DispatcherUserId, userId, StringComparison.OrdinalIgnoreCase))).ToArray();
		if (mappings.Length == 0)
			return busy;

		try
		{
			using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
			var active = await repository.GetBusyBindingsAsync(departmentId, mappings.Select(mapping => mapping.BindingId).ToArray(), utcNow, deadline.Token);
			var bindings = active.ToHashSet(StringComparer.Ordinal);
			busy.UnionWith(mappings.Where(mapping => bindings.Contains(mapping.BindingId)).Select(mapping => mapping.DispatcherUserId));
		}
		catch (Exception error)
		{
			Logging.LogException(error, "External voice occupancy could not be read. Dispatcher routing remains available.");
		}
		return busy;
	}

	private static bool Authorized(int departmentId, string feedId, string timestamp, string signature, byte[] body, DateTimeOffset now)
	{
		if (departmentId <= 0 || feedId == null || ExternalVoiceMapping.NormalizeIdentifier(feedId) != feedId ||
			body is not { Length: > 0 and <= MaxBodyBytes } || timestamp is not { Length: > 0 and <= 12 } ||
			!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var signedOn) ||
			signedOn < now.ToUnixTimeSeconds() - MaxRequestAgeSeconds || signedOn > now.ToUnixTimeSeconds() + MaxClockLeadSeconds ||
			signature is not { Length: 71 } || !signature.StartsWith("sha256=", StringComparison.Ordinal))
			return false;

		var keys = FindKeys(departmentId, feedId);
		if (keys == null)
			return false;
		Span<byte> actual = stackalloc byte[32];
		if (Convert.FromHexString(signature.AsSpan(7), actual, out _, out var written) != System.Buffers.OperationStatus.Done || written != actual.Length)
			return false;

		var context = FormattableString.Invariant($"resgrid-external-voice-v1\n{departmentId}\n{feedId}\n{timestamp}\n");
		var signed = Encoding.UTF8.GetBytes(context).Concat(body).ToArray();
		var current = Matches(keys.Key, signed, actual);
		var previous = Matches(keys.PreviousKey, signed, actual);
		return current || previous;
	}

	private static FeedKeys FindKeys(int departmentId, string feedId)
	{
		if (ExternalVoiceOccupancyConfig.FeedKeysJson is not { Length: > 0 and <= 65536 } json)
			return null;
		try
		{
			var entries = JsonSerializer.Deserialize<FeedKeys[]>(json, Json);
			if (entries is not { Length: > 0 and <= 256 })
				return null;
			var matching = entries.Where(entry => entry?.DepartmentId == departmentId && entry.FeedId == feedId).Take(2).ToArray();
			var keys = matching.Length == 1 ? matching[0] : null;
			if (keys?.Key is not { Length: 44 } || entries.Any(entry => entry != null && entry != keys &&
				(entry.Key == keys.Key || entry.PreviousKey == keys.Key ||
					keys.PreviousKey != null && (entry.Key == keys.PreviousKey || entry.PreviousKey == keys.PreviousKey))))
				return null;
			return keys;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static bool Matches(string encodedKey, byte[] payload, ReadOnlySpan<byte> actual)
	{
		if (encodedKey is not { Length: 44 })
			return false;
		Span<byte> key = stackalloc byte[32];
		if (!Convert.TryFromBase64String(encodedKey, key, out var bytes) || bytes != key.Length)
			return false;
		try
		{
			return Convert.ToBase64String(key) == encodedKey &&
				CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, payload), actual);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(key);
		}
	}

	private sealed record FeedKeys(int DepartmentId, string FeedId, string Key, string PreviousKey = null);
	private sealed record VoiceEvent(string Extension, string LegId, long Sequence, string State, long OccurredAtUnixMs);
}
