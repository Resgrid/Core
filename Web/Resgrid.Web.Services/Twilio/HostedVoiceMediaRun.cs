using System;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Resgrid.Framework;
using Resgrid.Model.Services;
using Resgrid.Model;
using Resgrid.Model.Repositories;

namespace Resgrid.Web.Services.Twilio;

/// <summary>Tracks one verified inbound stream. Never feeds discontinuous audio to recognition or counts it as archived.</summary>
public sealed class HostedVoiceMediaRun(IHostedDispatchLanguageEvidenceRepository evidence, HostedVoiceMediaStart start)
{
	private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(2);
	private static readonly TimeSpan StorageTimeout = TimeSpan.FromSeconds(2);
	private long _checkpoint = Stopwatch.GetTimestamp();
	private int? _firstTimestamp;
	private long _firstFrameOn;
	private int _lastChunk;
	private int? _observedChunk;
	private int _receivedBytes;
	public int StoredBytes { get; set; }
	public HostedVoiceMediaEnd? EndReason { get; set; }

	public async Task<string[]> ResolveRecognitionTermsAsync(IServiceScopeFactory scopes, HostedVoiceProfile profile,
		PrivateDispatchSiteRoute site, string question, CancellationToken token)
	{
		using var scope = scopes.CreateScope();
		return await scope.ServiceProvider.GetRequiredService<IHostedDispatchVoiceProfileService>()
			.EffectiveRecognitionTermsAsync(start.DepartmentId, profile, site, question, DateTimeOffset.UtcNow, token);
	}

	public async Task RecordRecognitionTermsAsync(IServiceScopeFactory scopes, DispatchRecognitionTerms terms, CancellationToken token)
	{
		using var scope = scopes.CreateScope();
		var resolver = scope.ServiceProvider;
		var content = resolver.GetRequiredService<IEncryptionService>().Encrypt("resgrid-recognition-scope-v1|" +
			JsonSerializer.Serialize(new { start.DepartmentId, start.RunId, start.Kind, start.QuestionIndex, terms.Status,
				AudioOffsetMs = terms.AudioBytes / 8, terms.Terms }));
		if (content?.StartsWith("enc2:", StringComparison.Ordinal) != true ||
			!await resolver.GetRequiredService<IHostedDispatchLanguageEvidenceRepository>().TryAppendAuditAsync(
				new(start.DepartmentId, $"recognitionTerms/{start.RunId}", 0, content)
				{ InteractionKey = start.InteractionKey, RecordedOnUtc = DateTime.UtcNow }, token))
			throw new System.IO.IOException("Recognition scope could not be durably recorded.");
	}

	private HostedVoiceMediaProgress Progress => new(_receivedBytes, StoredBytes, _lastChunk, _observedChunk);
	public async Task<bool> StartAsync(CancellationToken token)
	{
		using var admission = CancellationTokenSource.CreateLinkedTokenSource(token);
		admission.CancelAfter(StorageTimeout);
		return await evidence.TryStartVoiceMediaAsync(start, admission.Token);
	}

	public async Task<bool> CheckpointAsync(CancellationToken token)
	{
		if (Stopwatch.GetElapsedTime(_checkpoint) < CheckpointInterval)
			return true;
		using var renewal = CancellationTokenSource.CreateLinkedTokenSource(token);
		renewal.CancelAfter(StorageTimeout);
		if (!await evidence.CheckpointVoiceMediaAsync(start.DepartmentId, start.RunId, Progress, renewal.Token))
		{
			EndReason = HostedVoiceMediaEnd.LeaseExpired;
			return false;
		}
		_checkpoint = Stopwatch.GetTimestamp();
		return true;
	}

	public byte[] ReadAudio(JsonElement message, int maxBytes)
	{
		if (!message.TryGetProperty("media", out var media) || Read(media, "track") != "inbound" ||
			!TryReadNumber(media, "chunk", out var chunk) || !TryReadNumber(media, "timestamp", out var stamp))
		{
			EndReason = HostedVoiceMediaEnd.InvalidFrame;
			return null;
		}
		if (chunk != _lastChunk + 1 || _firstTimestamp.HasValue && Math.Abs((long)stamp - _firstTimestamp.Value - _receivedBytes / 8) > 80)
		{
			_observedChunk = chunk;
			EndReason = HostedVoiceMediaEnd.DiscontinuousAudio;
			return null;
		}
		if (_firstTimestamp.HasValue && Stopwatch.GetElapsedTime(_firstFrameOn).TotalMilliseconds - (stamp - _firstTimestamp.Value) > 2000)
		{
			_observedChunk = chunk;
			EndReason = HostedVoiceMediaEnd.AudioBacklog;
			return null;
		}
		var payload = Read(media, "payload");
		Span<byte> decoded = stackalloc byte[1600];
		if (payload == null || !Convert.TryFromBase64String(payload, decoded, out var size) || size == 0)
		{
			EndReason = HostedVoiceMediaEnd.InvalidFrame;
			return null;
		}
		if (size > maxBytes - _receivedBytes)
		{
			_observedChunk = chunk;
			EndReason = HostedVoiceMediaEnd.AudioLimit;
			return null;
		}

		if (!_firstTimestamp.HasValue)
		{
			_firstTimestamp = stamp;
			_firstFrameOn = Stopwatch.GetTimestamp();
		}
		_lastChunk = chunk;
		_receivedBytes += size;
		return decoded[..size].ToArray();
	}

	public async Task FinishAsync()
	{
		try
		{
			using var timeout = new CancellationTokenSource(StorageTimeout);
			await evidence.EndVoiceMediaAsync(start.DepartmentId, start.RunId, Progress, EndReason ?? HostedVoiceMediaEnd.Completed, timeout.Token);
		}
		catch (Exception error)
		{
			// The admission record and latest checkpoint survive and expose the interrupted tail after the lease expires.
			Logging.LogWarning("Hosted voice media could not finalize coverage (" + error.GetType().Name + ").");
		}
	}

	internal static HostedVoiceMediaEnd Failure(Exception error, bool carrierSocketClosed) => error switch
	{
		JsonException or System.IO.InvalidDataException => HostedVoiceMediaEnd.InvalidFrame,
		System.Net.WebSockets.WebSocketException => HostedVoiceMediaEnd.ConnectionLost,
		System.Data.Common.DbException => HostedVoiceMediaEnd.EvidenceWriteFailed,
		OperationCanceledException => carrierSocketClosed ? HostedVoiceMediaEnd.ConnectionLost : HostedVoiceMediaEnd.DeadlineExceeded,
		_ => HostedVoiceMediaEnd.ProviderFailed
	};

	private static bool TryReadNumber(JsonElement media, string name, out int value) =>
		int.TryParse(Read(media, name), NumberStyles.None, CultureInfo.InvariantCulture, out value);

	private static string Read(JsonElement media, string name) => media.ValueKind == JsonValueKind.Object && media.TryGetProperty(name, out var field) &&
		field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
