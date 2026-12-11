using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
public sealed class DeepgramDispatchRecognizer(IHostedDispatchUsage usage = null, HostedDispatchProviderCapacity capacity = null)
{
	private const int MaximumFrameBytes = 1600;
	private const int MaximumMessageBytes = 64 * 1024;
	private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(3);
	private static readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
	{
		AllowAutoRedirect = false,
		UseCookies = false,
		ConnectTimeout = IoTimeout
	});

	public static Uri Endpoint(string region, string language, IReadOnlyList<string> approvedKeyterms, bool guidedTurn = false)
	{
		var host = region?.ToLowerInvariant() switch
		{
			"us" => "api.us.deepgram.com",
			"eu" => "api.eu.deepgram.com",
			_ => throw new ArgumentException("An approved Deepgram region is required.", nameof(region))
		};
		if (!HostedDispatchAiLanguages.Allows(language))
			throw new ArgumentException("Select English or Spanish before opening the stream.", nameof(language));

		var endpoint = $"wss://{host}/v1/listen?model={HostedDispatchAiLanguages.RecognitionModel}&language={language}&encoding=mulaw&sample_rate=8000" +
			"&channels=1&interim_results=true&punctuate=true&mip_opt_out=true&redact_usage=true";
		if (guidedTurn)
			endpoint += "&endpointing=750";
		if (approvedKeyterms == null)
			return new Uri(endpoint);

		if (!HostedDispatchAiLanguages.AllowsKeyterms(approvedKeyterms))
			throw new ArgumentException("The approved recognition terms exceed the stream budget.", nameof(approvedKeyterms));
		return new Uri(endpoint + string.Concat(approvedKeyterms.Select(term => "&keyterm=" + Uri.EscapeDataString(term))));
	}

	public async Task RecognizeAsync(string region, string language, IReadOnlyList<string> approvedKeyterms, string apiKey,
		IAsyncEnumerable<ReadOnlyMemory<byte>> callerAudio, Func<DispatchSpeechSegment, CancellationToken, ValueTask> onSegment,
		CancellationToken cancellationToken, bool guidedTurn = false, int departmentId = 0)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
		ArgumentNullException.ThrowIfNull(callerAudio);
		ArgumentNullException.ThrowIfNull(onSegment);
		var endpoint = Endpoint(region, language, approvedKeyterms, guidedTurn);
		using var work = capacity?.TryStart(HostedDispatchProvider.Recognition, region.ToLowerInvariant());
		if (capacity != null && work == null)
			throw new IOException("Regional speech recognition is temporarily unavailable.");
		try
		{
			await RecognizeCoreAsync(endpoint, apiKey, callerAudio, onSegment, cancellationToken, departmentId);
			work?.Succeed();
		}
		catch (Exception ex) when (ex is WebSocketException or IOException or HttpRequestException ||
			ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
		{
			work?.Fail();
			throw;
		}
	}

	private async Task RecognizeCoreAsync(Uri endpoint, string apiKey, IAsyncEnumerable<ReadOnlyMemory<byte>> callerAudio,
		Func<DispatchSpeechSegment, CancellationToken, ValueTask> onSegment, CancellationToken cancellationToken, int departmentId)
	{
		using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		session.CancelAfter(TimeSpan.FromMinutes(10));
		using var socket = new ClientWebSocket();
		socket.Options.SetRequestHeader("Authorization", "Token " + apiKey);
		using (var connect = Deadline(session.Token))
			await socket.ConnectAsync(endpoint, Transport, connect.Token);

		var audioBytes = 0;
		var send = SendAudioAsync(socket, callerAudio, count => audioBytes += count, session.Token);
		var receive = ReadSegmentsAsync(socket, onSegment, session.Token);
		try
		{
			var first = await Task.WhenAny(send, receive);
			await first;
			if (first == receive && !send.IsCompleted)
				throw new IOException("The recognition stream ended before all caller audio was submitted.");

			await send;
			await receive.WaitAsync(IoTimeout, session.Token);
		}
		finally
		{
			await session.CancelAsync();
			try { await Task.WhenAll(send, receive); }
			catch (Exception) { /* Preserve the failure already surfaced to the caller. */ }
			if (usage != null && departmentId > 0 && audioBytes > 0)
				await usage.RecordAsync(departmentId, HostedDispatchUsageKind.RecognitionMilliseconds, Guid.NewGuid().ToString("N"), (audioBytes + 7) / 8);
		}
	}

	private static async Task SendAudioAsync(WebSocket socket, IAsyncEnumerable<ReadOnlyMemory<byte>> audio, Action<int> sent, CancellationToken token)
	{
		await foreach (var frame in audio.WithCancellation(token))
		{
			if (frame.IsEmpty || frame.Length > MaximumFrameBytes)
				throw new InvalidDataException("Caller audio is outside the allowed telephony frame size.");

			using var send = Deadline(token);
			await socket.SendAsync(frame, WebSocketMessageType.Binary, true, send.Token);
			sent(frame.Length);
		}

		using var finish = Deadline(token);
		await socket.SendAsync("{\"type\":\"CloseStream\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, finish.Token);
	}

	private static async Task ReadSegmentsAsync(WebSocket socket, Func<DispatchSpeechSegment, CancellationToken, ValueTask> onSegment,
		CancellationToken token)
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
				throw new InvalidDataException("Deepgram returned an invalid recognition frame.");

			message.Write(buffer, 0, frame.Count);
			if (!frame.EndOfMessage)
				continue;

			var segment = ParseSegment(message.GetBuffer().AsMemory(0, (int)message.Length));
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
