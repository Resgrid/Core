using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Twilio;
using Twilio.Security;

namespace Resgrid.Web.Services.Controllers;

[Route("api/Twilio")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class HostedDispatchVoiceMediaController(IHostedDispatchVoiceIntakeService voice,
	AzureDispatchSmsTranslator translator, DeepgramDispatchRecognizer recognizer, IHostedDispatchLanguageEvidenceRepository evidence, IServiceScopeFactory scopes = null) : ControllerBase
{
	private const int MaxAudio = 128000;
	private const int MaxFrame = 8192;

	[HttpGet(HostedDispatchVoiceCallFlow.MediaRoute)]
	public async Task<IActionResult> Connect()
	{
		if (!HostedDispatchLanguageConfig.Enabled || !HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled ||
			!HttpContext.WebSockets.IsWebSocketRequest || !ValidHandshake(Request, HostedDispatchVoiceCallFlow.MediaUrl))
			return Unauthorized();

		using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
		deadline.CancelAfter(TimeSpan.FromSeconds(22));

		HostedVoiceStreamGrant stream = null;
		HostedVoiceMediaRun mediaRun = null;
		var admitted = false;
		var frame = new MediaState();
		using var raw = new MemoryStream();
		var segments = new List<string>();
		try
		{
			using (var setup = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
			{
				setup.CancelAfter(TimeSpan.FromSeconds(3));
				stream = await BindAsync(socket, setup.Token);
			}
			if (stream == null)
				return new EmptyResult();

			var receipt = stream.Receipt;
			var interaction = "voice/" + receipt.Leg.CallSid;
			mediaRun = new(evidence, new(receipt.Leg.DepartmentId, receipt.StreamSid[2..].ToLowerInvariant(), interaction,
				HostedVoiceMediaKind.Guided, null, receipt.Turn, receipt.QuestionRetriesUsed + 1, interaction, receipt.Revision,
				stream.CurrentApprovalRevision ?? receipt.ApprovalRevision));
			admitted = await mediaRun.StartAsync(deadline.Token);
			if (!admitted)
				return new EmptyResult();
			var key = HostedDispatchLanguageConfig.DeepgramKey;
			if (string.IsNullOrWhiteSpace(key) ||
				!string.Equals(HostedDispatchLanguageConfig.DeepgramRegion, stream.DeepgramRegion, StringComparison.OrdinalIgnoreCase))
			{
				mediaRun.EndReason = HostedVoiceMediaEnd.ProviderFailed;
				return new EmptyResult();
			}
			if (!await voice.MayProcessAsync(receipt, deadline.Token))
			{
				mediaRun.EndReason = HostedVoiceMediaEnd.AuthorizationEnded;
				return new EmptyResult();
			}

			using var turn = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
			using var listening = new CancellationTokenSource(TimeSpan.FromSeconds(receipt.Question.ResponseSeconds));
			try
			{
				await recognizer.RecognizeAsync(stream.DeepgramRegion, receipt.Profile.Language, stream.SendKeyterms ? receipt.RequestedKeyterms : null,
					key, ReadAudioAsync(socket, receipt, raw, frame, mediaRun, turn, listening.Token, turn.Token), (segment, _) =>
					{
						if (segment.IsFinal && segments.Count < 60)
							segments.Add(segment.Text);
						if (segment.IsSpeechFinal)
							frame.SpeechFinished = true;
						return ValueTask.CompletedTask;
					}, turn.Token, guidedTurn: true, departmentId: receipt.Leg.DepartmentId,
					resolveTerms: scopes == null || !stream.SendKeyterms ? null : token => mediaRun.ResolveRecognitionTermsAsync(scopes, receipt.Profile, receipt.Site, receipt.Question.Key, token),
					recordTerms: scopes == null ? null : (terms, token) => mediaRun.RecordRecognitionTermsAsync(scopes, terms, token));
			}
			catch (OperationCanceledException) when (frame.HumanRequested || frame.CarrierEnded)
			{
				// Already accepted audio is still eligible to be preserved before returning to ordinary routing.
			}
			catch (Exception error)
			{
				Logging.LogWarning("Private guided recognition ended before confirmation (" + error.GetType().Name + ").");
				mediaRun.EndReason ??= HostedVoiceMediaRun.Failure(error, HttpContext.RequestAborted.IsCancellationRequested);
			}

			var original = string.Join(' ', segments);
			using var save = new CancellationTokenSource(TimeSpan.FromSeconds(4));
			var captured = raw.Length > 0 ? await voice.CaptureAsync(receipt, original.Length <= 4096 ? original : null, raw.ToArray(), save.Token) : null;
			if (captured != null)
				mediaRun.StoredBytes = (int)raw.Length;
			else if (raw.Length > 0)
				mediaRun.EndReason ??= HostedVoiceMediaEnd.EvidenceWriteFailed;
			if (mediaRun.EndReason.HasValue)
				return new EmptyResult();
			if (receipt.Question.Settings != null && (frame.Outcome != null || string.IsNullOrWhiteSpace(captured?.Original)))
			{
				var outcome = frame.Outcome ?? (frame.TimedOut ? HostedVoiceOutcomes.TimedOut : HostedVoiceOutcomes.RecognitionFailed);
				frame.Advance = await voice.ResolveQuestionAsync(captured ?? receipt, outcome, save.Token);
				return new EmptyResult();
			}
			if (string.IsNullOrWhiteSpace(captured?.Original))
				return new EmptyResult();

			string translated = null;
			if (await voice.MayProcessAsync(captured, deadline.Token))
			{
				using var translateBudget = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
				translateBudget.CancelAfter(TimeSpan.FromSeconds(3));
				try
				{
					translated = await translator.TranslateRegionalAsync(new(captured.Original, receipt.Profile.Language, receipt.Profile.DispatcherLanguage,
						stream.AzureTranslatorRegion, Guid.NewGuid().ToString("N"), receipt.Leg.DepartmentId, HostedDispatchUsageKind.GuidedTranslationCharacters), translateBudget.Token);
				}
				catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
				{
					Logging.LogWarning("Post-utterance guided translation exceeded the 3-second caller silence budget.");
				}
			}
			using var saveTranslation = new CancellationTokenSource(TimeSpan.FromSeconds(4));
			if (await voice.SaveTranslationAsync(captured, translated, saveTranslation.Token))
				frame.Advance = translated != null;
		}
		catch (Exception error)
		{
			if (mediaRun != null)
				mediaRun.EndReason ??= HostedVoiceMediaRun.Failure(error, HttpContext.RequestAborted.IsCancellationRequested);
			Logging.LogWarning("Private guided intake media ended (" + error.GetType().Name + ").");
		}
		finally
		{
			if (admitted)
				await mediaRun.FinishAsync();
			if (stream != null && !frame.Advance)
			{
				try
				{
					using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
					await voice.StopAsync(stream.Receipt with { Choice = frame.HumanRequested ? "OriginalOnly" : "HumanRoute" }, stop.Token);
					if (frame.CarrierEnded || HttpContext.RequestAborted.IsCancellationRequested)
					{
						var stopped = await voice.ReadAsync(stream.Receipt.Leg, stop.Token);
						if (stopped != null)
							await voice.EnsureGuidedReportAsync(stopped, stop.Token);
					}
				}
				catch (Exception error)
				{
					Logging.LogWarning("Private guided intake could not confirm its stop (" + error.GetType().Name + ").");
				}
			}

			try
			{
				using var close = new CancellationTokenSource(TimeSpan.FromSeconds(1));
				if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
					await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token);
			}
			catch (Exception error) when (error is WebSocketException or OperationCanceledException)
			{
				socket.Abort();
			}
		}

		return new EmptyResult();
	}

	internal static bool ValidHandshake(HttpRequest request, Uri url)
	{
		var signatures = request.Headers["X-Twilio-Signature"];
		var secret = NumberProviderConfig.TwilioAuthToken;
		if (url == null || signatures.Count != 1 || string.IsNullOrWhiteSpace(secret) || request.QueryString.HasValue ||
			!string.Equals(request.Host.Host, url.Host, StringComparison.OrdinalIgnoreCase) ||
			(request.PathBase + request.Path).Value != url.AbsolutePath)
			return false;

		var validator = new RequestValidator(secret);
		var values = new Dictionary<string, string>();
		var https = new UriBuilder(url) { Scheme = "https" }.Uri;
		var signature = signatures[0];
		return validator.Validate(url.AbsoluteUri, values, signature) || validator.Validate(https.AbsoluteUri, values, signature);
	}

	private async Task<HostedVoiceStreamGrant> BindAsync(WebSocket socket, CancellationToken token)
	{
		using var connected = await ReadAsync(socket, token);
		if (ReadString(connected?.RootElement, "event") != "connected")
			return null;

		using var start = await ReadAsync(socket, token);
		if (ReadString(start?.RootElement, "event") != "start")
			return null;
		var details = start.RootElement.GetProperty("start");
		var custom = details.GetProperty("customParameters");
		var format = details.GetProperty("mediaFormat");
		var streamSid = ReadString(details, "streamSid");
		if (streamSid != ReadString(start.RootElement, "streamSid") ||
			ReadString(format, "encoding") != "audio/x-mulaw" || format.GetProperty("sampleRate").GetInt32() != 8000 ||
			format.GetProperty("channels").GetInt32() != 1 ||
			!details.GetProperty("tracks").EnumerateArray().Select(track => track.GetString()).SequenceEqual(["inbound"]) ||
			!int.TryParse(ReadString(custom, "department"), NumberStyles.None, CultureInfo.InvariantCulture, out var department))
			return null;

		return await voice.ClaimAsync(department, ReadString(details, "accountSid"), ReadString(details, "callSid"), streamSid,
			ReadString(custom, "challenge"), token);
	}

	private async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAudioAsync(WebSocket socket, HostedVoiceIntakeReceipt receipt, MemoryStream raw,
		MediaState state, HostedVoiceMediaRun media, CancellationTokenSource turn, CancellationToken listenUntil, [EnumeratorCancellation] CancellationToken token)
	{
		var checkAfter = DateTime.UtcNow.AddSeconds(1);
		using var listening = CancellationTokenSource.CreateLinkedTokenSource(listenUntil, token);
		while (raw.Length < MaxAudio && !state.SpeechFinished)
		{
			JsonDocument frame;
			try
			{
				frame = await ReadAsync(socket, listening.Token);
			}
			catch (OperationCanceledException) when (listenUntil.IsCancellationRequested && !token.IsCancellationRequested)
			{
				state.TimedOut = true;
				break;
			}
			using var message = frame;
			var kind = ReadString(message?.RootElement, "event");
			if (message != null && ReadString(message.RootElement, "streamSid") != receipt.StreamSid)
				throw new InvalidDataException("The audio stream changed its identity.");
			if (message == null || kind == "stop")
			{
				state.CarrierEnded = true;
				media.EndReason = message == null ? HostedVoiceMediaEnd.ConnectionLost : HostedVoiceMediaEnd.CarrierStopped;
				turn.Cancel();
				yield break;
			}
			if (kind == "dtmf")
			{
				var digit = ReadString(message.RootElement.GetProperty("dtmf"), "digit");
				if (digit == "0")
				{
					state.HumanRequested = true;
					media.EndReason = HostedVoiceMediaEnd.CallerBypass;
					turn.Cancel();
					yield break;
				}
				state.Outcome = HostedVoiceOutcomes.ChoiceOutcome(receipt.Question.Settings, digit);
				if (state.Outcome != null)
					yield break;
			}
			if (kind != "media")
				continue;
			if (DateTime.UtcNow >= checkAfter)
			{
				if (!await voice.MayProcessAsync(receipt, token))
				{
					media.EndReason = HostedVoiceMediaEnd.AuthorizationEnded;
					yield break;
				}
				checkAfter = DateTime.UtcNow.AddSeconds(1);
			}

			if (!await media.CheckpointAsync(token) || media.ReadAudio(message.RootElement, MaxAudio) is not { } payload)
				yield break;

			raw.Write(payload);
			yield return payload;
		}
		if (raw.Length == MaxAudio && !state.SpeechFinished)
			media.EndReason = HostedVoiceMediaEnd.AudioLimit;
	}

	internal static async Task<JsonDocument> ReadAsync(WebSocket socket, CancellationToken token)
	{
		var buffer = new byte[MaxFrame];
		var count = 0;
		while (count < buffer.Length)
		{
			var part = await socket.ReceiveAsync(buffer.AsMemory(count), token);
			if (part.MessageType == WebSocketMessageType.Close)
				return null;
			if (part.MessageType != WebSocketMessageType.Text)
				throw new InvalidDataException("Unexpected Twilio media frame.");
			count += part.Count;
			if (part.EndOfMessage)
				return JsonDocument.Parse(buffer.AsMemory(0, count));
		}
		throw new InvalidDataException("Twilio media frame exceeded the size bound.");
	}

	internal static string ReadString(JsonElement? value, string name) =>
		value?.ValueKind == JsonValueKind.Object && value.Value.TryGetProperty(name, out var field) &&
		field.ValueKind == JsonValueKind.String ? field.GetString() : null;

	private sealed class MediaState
	{
		public volatile bool SpeechFinished;
		public bool HumanRequested;
		public bool CarrierEnded;
		public bool TimedOut;
		public string Outcome;
		public bool Advance;
	}
}
