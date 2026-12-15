using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Web.Services.Twilio;

public sealed record DispatchSpeechSegment(string Text, double StartSeconds, double DurationSeconds, double Confidence,
	bool IsFinal, bool IsSpeechFinal);

/// <summary>Streams one authorized caller track. The caller owns consent, stream binding and durable evidence.</summary>
public sealed record DispatchRecognitionTerms(string[] Terms, int AudioBytes, string Status);

public sealed class DeepgramDispatchRecognizer(IHostedDispatchUsage usage = null, HostedDispatchProviderCapacity capacity = null, TimeProvider clock = null)
{
	private const int MaximumFrameBytes = 1600;
	private const int MaximumMessageBytes = 64 * 1024;
	private const int MaximumEndpointLength = 2048;
	private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(3);
	private static readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
	{
		AllowAutoRedirect = false,
		UseCookies = false,
		ConnectTimeout = IoTimeout
	});

	public static Uri Endpoint(string region, string language, IReadOnlyList<string> approvedKeyterms, bool guidedTurn = false, bool multiLanguage = false)
	{
		var host = region?.ToLowerInvariant() switch
		{
			"us" => "api.us.deepgram.com",
			"eu" => "api.eu.deepgram.com",
			_ => throw new ArgumentException("An approved Deepgram region is required.", nameof(region))
		};
		if (!HostedDispatchAiLanguages.Allows(language))
			throw new ArgumentException("Select English or Spanish before opening the stream.", nameof(language));

		var model = string.IsNullOrWhiteSpace(Resgrid.Config.HostedDispatchLanguageConfig.DeepgramModel)
			? HostedDispatchAiLanguages.RecognitionModel
			: Resgrid.Config.HostedDispatchLanguageConfig.DeepgramModel.Trim();
		var langParam = multiLanguage && Resgrid.Config.HostedDispatchLanguageConfig.DeepgramMultiLanguageEnabled ? "multi" : language;
		var endpoint = $"wss://{host}/v1/listen?model={Uri.EscapeDataString(model)}&language={langParam}&encoding=mulaw&sample_rate=8000" +
			"&channels=1&interim_results=true&punctuate=true&mip_opt_out=true&redact_usage=true";
		if (guidedTurn)
			endpoint += "&endpointing=750";
		if (approvedKeyterms == null)
			return new Uri(endpoint);

		if (!HostedDispatchAiLanguages.AllowsKeyterms(approvedKeyterms) || EstimateKeytermTokens(approvedKeyterms) > 500)
			throw new ArgumentException("The approved recognition terms exceed the stream budget.", nameof(approvedKeyterms));
		var full = endpoint + string.Concat(approvedKeyterms.Select(term => "&keyterm=" + Uri.EscapeDataString(term)));
		if (full.Length > MaximumEndpointLength)
			throw new ArgumentException("The encoded recognition stream URL exceeds the maximum length.", nameof(approvedKeyterms));
		return new Uri(full);
	}

	private static int EstimateKeytermTokens(IReadOnlyList<string> terms)
	{
		var tokens = 0;
		foreach (var term in terms)
			tokens += Math.Max(1, (term.Length + 2) / 3) + term.Count(char.IsWhiteSpace);
		return tokens;
	}

	public async Task RecognizeAsync(string region, string language, IReadOnlyList<string> approvedKeyterms, string apiKey,
		IAsyncEnumerable<ReadOnlyMemory<byte>> callerAudio, Func<DispatchSpeechSegment, CancellationToken, ValueTask> onSegment,
		CancellationToken cancellationToken, bool guidedTurn = false, int departmentId = 0,
		Func<CancellationToken, Task<string[]>> resolveTerms = null,
		Func<DispatchRecognitionTerms, CancellationToken, Task> recordTerms = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
		ArgumentNullException.ThrowIfNull(callerAudio);
		ArgumentNullException.ThrowIfNull(onSegment);
		var multi = !guidedTurn && Resgrid.Config.HostedDispatchLanguageConfig.DeepgramMultiLanguageEnabled;
		var endpoint = Endpoint(region, language, approvedKeyterms, guidedTurn, multi);
		using var work = capacity?.TryStart(HostedDispatchProvider.Recognition, region.ToLowerInvariant());
		if (capacity != null && work == null)
			throw new IOException("Regional speech recognition is temporarily unavailable.");
		try
		{
			await RecognizeCoreAsync(endpoint, Endpoint(region, language, null, guidedTurn, multi), apiKey, callerAudio, onSegment, cancellationToken, departmentId,
				approvedKeyterms?.ToArray() ?? [], resolveTerms, recordTerms, guidedTurn);
			work?.Succeed();
		}
		catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
			ex is WebSocketException or IOException or HttpRequestException or TimeoutException or OperationCanceledException)
		{
			work?.Fail();
			throw;
		}
	}

	private async Task RecognizeCoreAsync(Uri endpoint, Uri withoutTerms, string apiKey, IAsyncEnumerable<ReadOnlyMemory<byte>> callerAudio,
		Func<DispatchSpeechSegment, CancellationToken, ValueTask> onSegment, CancellationToken cancellationToken, int departmentId,
		string[] initialTerms, Func<CancellationToken, Task<string[]>> resolveTerms,
		Func<DispatchRecognitionTerms, CancellationToken, Task> recordTerms, bool guidedTurn)
	{
		var time = clock ?? TimeProvider.System;
		var sessionMinutes = guidedTurn
			? 10
			: Math.Clamp(Resgrid.Config.HostedDispatchLanguageConfig.LiveCaptionMaxDurationMinutes, 1, 120);
		using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		session.CancelAfter(TimeSpan.FromMinutes(sessionMinutes));
		using var initial = CreateSocket(apiKey);
		using var fallback = initialTerms.Length == 0 ? null : CreateSocket(apiKey);
		var socket = initial;
		using (var connect = Deadline(session.Token))
		{
			try { await initial.ConnectAsync(endpoint, Transport, connect.Token); }
			catch (WebSocketException) when (fallback != null && !session.IsCancellationRequested &&
				initial.HttpStatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
			{
				using var reconnect = Deadline(session.Token);
				await fallback.ConnectAsync(withoutTerms, Transport, reconnect.Token);
				socket = fallback;
			}
		}

		var audioBytes = 0;
		var billableBytes = new Dictionary<DateTime, int>();
		var usageAttempt = Guid.NewGuid().ToString("N");
		void Sent(int count)
		{
			Interlocked.Add(ref audioBytes, count);
			var now = time.GetUtcNow().UtcDateTime;
			var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
			lock (billableBytes)
				billableBytes[month] = billableBytes.GetValueOrDefault(month) + count;
		}
		var currentTerms = socket == initial ? initialTerms : [];
		var rejectedTerms = socket == initial ? null : initialTerms;
		using var sendLock = new SemaphoreSlim(1, 1);
		long generation = 0;
		(long Generation, TaskCompletionSource<bool> Completion) pending = default;
		var pendingLock = new object();
		if (recordTerms != null)
			await recordTerms(new(currentTerms, 0, rejectedTerms == null ? "Opened" : "OpenedWithoutKeywords"), session.Token);

		async Task ReconfigureLoopAsync(CancellationToken token)
		{
			if (resolveTerms == null)
				return;
			while (!token.IsCancellationRequested)
			{
				try { await Task.Delay(TimeSpan.FromSeconds(2), token); }
				catch (OperationCanceledException) { return; }

				var desired = await resolveTerms(token);
				if (desired == null || rejectedTerms?.SequenceEqual(desired, StringComparer.Ordinal) == true)
					continue;
				rejectedTerms = null;
				// Normalize before comparing, or an over-budget list re-sends an empty Configure on every pass.
				if (!HostedDispatchAiLanguages.AllowsKeyterms(desired) || EstimateKeytermTokens(desired) > 500)
					desired = [];
				if (currentTerms.SequenceEqual(desired, StringComparer.Ordinal))
					continue;

				var currentGen = Interlocked.Increment(ref generation);
				var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
				lock (pendingLock)
					pending = (currentGen, completion);

				using var operation = Deadline(token);
				try
				{
					var configure = JsonSerializer.SerializeToUtf8Bytes(new { type = "Configure", keyterms = desired });
					await sendLock.WaitAsync(operation.Token);
					try
					{
						await socket.SendAsync(configure.AsMemory(), WebSocketMessageType.Text, true, operation.Token);
					}
					finally
					{
						sendLock.Release();
					}

					if (!await completion.Task.WaitAsync(operation.Token))
					{
						if (recordTerms != null)
							await recordTerms(new(currentTerms, Volatile.Read(ref audioBytes), "UpdateRejected"), token);
						throw new IOException("Deepgram could not confirm replacement of recognition keywords.");
					}
					currentTerms = desired;
					if (recordTerms != null)
						await recordTerms(new(currentTerms, Volatile.Read(ref audioBytes), "Confirmed"), token);
				}
				catch (OperationCanceledException) when (!token.IsCancellationRequested)
				{
					if (recordTerms != null)
						await recordTerms(new(currentTerms, Volatile.Read(ref audioBytes), "UpdateUnconfirmed"), token);
					throw new TimeoutException("Deepgram did not confirm the recognition keyword update.");
				}
				finally
				{
					lock (pendingLock)
					{
						if (pending.Generation == currentGen)
							pending = default;
					}
				}
			}
		}

		void OnConfigured(bool accepted)
		{
			TaskCompletionSource<bool> target = null;
			lock (pendingLock)
				target = pending.Completion;
			target?.TrySetResult(accepted);
		}

		using var reconfigureCts = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
		var reconfigure = ReconfigureLoopAsync(reconfigureCts.Token);
		var send = SendAudioAsync(socket, sendLock, callerAudio, Sent, session.Token);
		var receive = ReadSegmentsAsync(socket, onSegment, OnConfigured, session.Token);
		try
		{
			var first = resolveTerms == null
				? await Task.WhenAny(send, receive)
				: await Task.WhenAny(send, receive, reconfigure);
			await first;
			if (first == receive && !send.IsCompleted)
				throw new IOException("The recognition stream ended before all caller audio was submitted.");

			await send;
			await reconfigureCts.CancelAsync();
			await receive.WaitAsync(IoTimeout, session.Token);
		}
		finally
		{
			await reconfigureCts.CancelAsync();
			await session.CancelAsync();
			try { await Task.WhenAll(send, receive, reconfigure); }
			catch (Exception) { /* Preserve the failure already surfaced to the caller. */ }
			if (usage != null && departmentId > 0)
			{
				KeyValuePair<DateTime, int>[] snapshot;
				lock (billableBytes)
					snapshot = billableBytes.ToArray();
				foreach (var part in snapshot)
					await usage.RecordAtAsync(departmentId, guidedTurn ? HostedDispatchUsageKind.GuidedRecognitionMilliseconds :
						HostedDispatchUsageKind.CaptionRecognitionMilliseconds, $"{usageAttempt}/{part.Key:yyyyMM}", (part.Value + 7) / 8, part.Key);
			}
		}
	}

	private static ClientWebSocket CreateSocket(string apiKey)
	{
		var socket = new ClientWebSocket();
		socket.Options.CollectHttpResponseDetails = true;
		socket.Options.SetRequestHeader("Authorization", "Token " + apiKey);
		return socket;
	}

	private static async Task SendAudioAsync(WebSocket socket, SemaphoreSlim sendLock, IAsyncEnumerable<ReadOnlyMemory<byte>> audio, Action<int> sent, CancellationToken token)
	{
		await foreach (var frame in audio.WithCancellation(token))
		{
			if (frame.IsEmpty || frame.Length > MaximumFrameBytes)
				throw new InvalidDataException("Caller audio is outside the allowed telephony frame size.");

			using var send = Deadline(token);
			await sendLock.WaitAsync(send.Token);
			try
			{
				await socket.SendAsync(frame, WebSocketMessageType.Binary, true, send.Token);
			}
			finally
			{
				sendLock.Release();
			}
			sent(frame.Length);
		}

		using var finish = Deadline(token);
		await sendLock.WaitAsync(finish.Token);
		try
		{
			await socket.SendAsync("{\"type\":\"CloseStream\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, finish.Token);
		}
		finally
		{
			sendLock.Release();
		}
	}

	internal static async Task ReadSegmentsAsync(WebSocket socket, Func<DispatchSpeechSegment, CancellationToken, ValueTask> onSegment,
		Action<bool> configured, CancellationToken token)
	{
		var buffer = new byte[4096];
		using var message = new MemoryStream();
		while (true)
		{
			var frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
			if (frame.MessageType == WebSocketMessageType.Close)
			{
				if (socket.CloseStatus != WebSocketCloseStatus.NormalClosure)
					throw new IOException("Deepgram closed recognition with an error.");
				return;
			}

			if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > MaximumMessageBytes)
				throw new IOException("Deepgram returned an invalid recognition frame.");

			message.Write(buffer, 0, frame.Count);
			if (!frame.EndOfMessage)
				continue;

			DispatchSpeechSegment segment;
			try
			{
				var payload = message.GetBuffer().AsMemory(0, (int)message.Length);
				using var document = JsonDocument.Parse(payload);
				if (document.RootElement.TryGetProperty("type", out var type) &&
					type.GetString() is "ConfigureSuccess" or "ConfigureFailure")
				{
					configured(type.GetString() == "ConfigureSuccess");
					message.SetLength(0);
					continue;
				}
				segment = ParseSegment(payload);
			}
			// Malformed JSON or a non-string "type" must also surface as IOException so RecognizeAsync trips the regional breaker.
			catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException)
			{
				throw new IOException("Deepgram returned an invalid recognition response.", error);
			}
			message.SetLength(0);
			if (segment != null)
				await onSegment(segment, token);
		}
	}

	public static DispatchSpeechSegment ParseSegment(ReadOnlyMemory<byte> message)
	{
		try
		{
			using var document = JsonDocument.Parse(message);
			var root = document.RootElement;
			var type = root.GetProperty("type").GetString();
			if (type == "Error")
				throw new InvalidDataException("Deepgram returned a recognition error.");
			if (type != "Results")
				return null;

			var result = root.GetProperty("channel").GetProperty("alternatives");
			if (result.GetArrayLength() == 0)
				return null;

			var text = result[0].GetProperty("transcript").GetString();
			if (string.IsNullOrWhiteSpace(text))
				return null;

			var start = root.GetProperty("start").GetDouble();
			var duration = root.GetProperty("duration").GetDouble();
			var confidence = result[0].GetProperty("confidence").GetDouble();
			if (!double.IsFinite(start) || !double.IsFinite(duration) || !double.IsFinite(confidence) ||
				start < 0 || duration < 0 || confidence is < 0 or > 1)
				throw new InvalidDataException("Deepgram returned invalid recognition timing or confidence.");

			return new DispatchSpeechSegment(text, start, duration, confidence, root.GetProperty("is_final").GetBoolean(),
				root.GetProperty("speech_final").GetBoolean());
		}
		catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
		{
			throw new InvalidDataException("Deepgram returned an invalid recognition response.");
		}
	}

	private static CancellationTokenSource Deadline(CancellationToken token)
	{
		var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(IoTimeout);
		return deadline;
	}
}
