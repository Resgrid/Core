using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Resgrid.Config;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Web.Services.Controllers;

[Route("api/Twilio")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class HostedVoiceCaptionMediaController(HostedDispatchVoiceCaptions captions, DeepgramDispatchRecognizer recognition,
	IServiceScopeFactory scopeFactory, ILogger<HostedVoiceCaptionMediaController> logger) : ControllerBase
{
	[HttpGet(HostedDispatchVoiceCaptions.MediaRoute)]
	public async Task<IActionResult> Connect()
	{
		if (!HostedDispatchLanguageConfig.LiveCaptionsEnabled || !HttpContext.WebSockets.IsWebSocketRequest ||
			!HostedDispatchVoiceMediaController.ValidHandshake(Request, HostedDispatchVoiceCaptions.MediaUrl))
			return Unauthorized();

		using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
		using var session = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
		session.CancelAfter(TimeSpan.FromMinutes(3));
		HostedDispatchVoiceCaptions.CaptionPermission permission = null;
		try
		{
			using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
			{
				handshake.CancelAfter(TimeSpan.FromSeconds(3));
				permission = await StartAsync(socket, handshake.Token);
			}

			if (permission == null || !await captions.IsCurrentAsync(permission.Session, session.Token))
				return new EmptyResult();

			var index = 0;
			var nextProvisionalOn = DateTimeOffset.MinValue;
			// Deepgram sends audio and receives transcripts concurrently. Each loop needs its own scoped unit of work.
			await using var audioScope = scopeFactory.CreateAsyncScope();
			var audioCaptions = audioScope.ServiceProvider.GetRequiredService<HostedDispatchVoiceCaptions>();
			await recognition.RecognizeAsync(permission.DeepgramRegion, permission.Profile.Language,
				permission.KeytermsAllowed ? permission.Profile.Keyterms : null, HostedDispatchLanguageConfig.DeepgramKey,
				AudioAsync(audioCaptions, socket, permission.Session, session.Token), async (segment, token) =>
				{
					if (segment.IsFinal)
						await captions.StoreSegmentAsync(permission, ++index, segment, token);
					else if (DateTimeOffset.UtcNow >= nextProvisionalOn)
					{
						nextProvisionalOn = DateTimeOffset.UtcNow.AddMilliseconds(750);
						await captions.StoreProvisionalAsync(permission, index + 1, segment, token);
					}
				}, session.Token, departmentId: permission.Session.DepartmentId);
		}
		catch (Exception ex)
		{
			logger.LogWarning("Caption operation {Operation} ended with {ErrorType} for session {SessionId}. The call can continue.",
				"Recognize", ex.GetType().Name, permission?.Session.Id);
		}
		finally
		{
			try
			{
				using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
				if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
					await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token);
			}
			catch (Exception ex)
			{
				logger.LogWarning("Caption operation {Operation} failed with {ErrorType} for session {SessionId}.",
					"CloseSocket", ex.GetType().Name, permission?.Session.Id);
			}
			if (permission != null)
			{
				try
				{
					using var retire = new CancellationTokenSource(TimeSpan.FromSeconds(2));
					await captions.EndAsync(permission.Session, retire.Token);
				}
				catch (Exception ex)
				{
					logger.LogWarning("Caption operation {Operation} failed with {ErrorType} for session {SessionId}.",
						"RetireSession", ex.GetType().Name, permission.Session.Id);
				}
			}
		}
		return new EmptyResult();
	}

	private async Task<HostedDispatchVoiceCaptions.CaptionPermission> StartAsync(WebSocket socket, CancellationToken token)
	{
		using var connected = await HostedDispatchVoiceMediaController.ReadAsync(socket, token);
		if (HostedDispatchVoiceMediaController.ReadString(connected?.RootElement, "event") != "connected")
			return null;
		using var start = await HostedDispatchVoiceMediaController.ReadAsync(socket, token);
		if (HostedDispatchVoiceMediaController.ReadString(start?.RootElement, "event") != "start")
			return null;
		var details = start.RootElement.GetProperty("start");
		var format = details.GetProperty("mediaFormat");
		var fields = details.GetProperty("customParameters");
		var sid = HostedDispatchVoiceMediaController.ReadString(details, "streamSid");
		if (sid != HostedDispatchVoiceMediaController.ReadString(start.RootElement, "streamSid") ||
			HostedDispatchVoiceMediaController.ReadString(format, "encoding") != "audio/x-mulaw" ||
			format.GetProperty("sampleRate").GetInt32() != 8000 || format.GetProperty("channels").GetInt32() != 1 ||
			!details.GetProperty("tracks").EnumerateArray().Select(track => track.GetString()).SequenceEqual(["inbound"]) ||
			!int.TryParse(HostedDispatchVoiceMediaController.ReadString(fields, "department"), NumberStyles.None, CultureInfo.InvariantCulture,
				out var dept))
			return null;
		return await captions.ClaimAsync(dept, HostedDispatchVoiceMediaController.ReadString(fields, "item"),
			HostedDispatchVoiceMediaController.ReadString(fields, "challenge"), HostedDispatchVoiceMediaController.ReadString(details, "accountSid"),
			HostedDispatchVoiceMediaController.ReadString(details, "callSid"), sid, token);
	}

	private static async IAsyncEnumerable<ReadOnlyMemory<byte>> AudioAsync(HostedDispatchVoiceCaptions captions, WebSocket socket,
		HostedDispatchVoiceCaptions.CaptionSession session,
		[EnumeratorCancellation] CancellationToken token)
	{
		long chunk = 0;
		var audioIndex = 0;
		var recheck = DateTime.UtcNow.AddSeconds(1);
		using var audio = new MemoryStream(40000);
		try
		{
			while (true)
			{
				using var frame = await HostedDispatchVoiceMediaController.ReadAsync(socket, token);
				var kind = HostedDispatchVoiceMediaController.ReadString(frame?.RootElement, "event");
				if (frame == null || kind == "stop")
					yield break;
				if (HostedDispatchVoiceMediaController.ReadString(frame.RootElement, "streamSid") != session.StreamSid)
					throw new InvalidDataException("Invalid live caption stream.");
				if (kind != "media")
					continue;

				if (DateTime.UtcNow >= recheck)
				{
					if (!await captions.IsCurrentAsync(session, token))
						yield break;
					recheck = DateTime.UtcNow.AddSeconds(1);
				}

				var media = frame.RootElement.GetProperty("media");
				if (HostedDispatchVoiceMediaController.ReadString(media, "track") != "inbound" ||
					!long.TryParse(HostedDispatchVoiceMediaController.ReadString(media, "chunk"), NumberStyles.None, CultureInfo.InvariantCulture,
						out var currentChunk) || currentChunk != ++chunk)
					throw new InvalidDataException("Discontinuous reporter caption audio.");
				var payload = Convert.FromBase64String(HostedDispatchVoiceMediaController.ReadString(media, "payload") ?? "");
				if (payload is not { Length: > 0 and <= 1600 })
					throw new InvalidDataException("Unexpected caption audio frame size.");
				audio.Write(payload);
				if (audio.Length >= 40000)
				{
					if (!await captions.StoreAudioAsync(session, ++audioIndex, audio.ToArray(), token))
						yield break;
					audio.SetLength(0);
				}
				yield return payload;
			}
		}
		finally
		{
			if (audio.Length > 0)
			{
				using var save = new CancellationTokenSource(TimeSpan.FromSeconds(2));
				await captions.StoreAudioAsync(session, ++audioIndex, audio.ToArray(), save.Token);
			}
		}
	}
}
