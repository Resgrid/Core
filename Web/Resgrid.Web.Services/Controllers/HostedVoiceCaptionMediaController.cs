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
using Resgrid.Model;
using Resgrid.Model.Repositories;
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

		var maxMinutes = Math.Clamp(HostedDispatchLanguageConfig.LiveCaptionMaxDurationMinutes, 1, 120);
		using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
		using var session = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
		session.CancelAfter(TimeSpan.FromMinutes(maxMinutes));
		// Audio checkpoints and transcript writes run concurrently and require separate units of work.
		await using var audioScope = scopeFactory.CreateAsyncScope();
		HostedDispatchVoiceCaptions.CaptionPermission permission = null;
		HostedVoiceMediaRun mediaRun = null;
		var admitted = false;
		try
		{
			using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(session.Token))
			{
				handshake.CancelAfter(TimeSpan.FromSeconds(3));
				permission = await StartAsync(socket, handshake.Token);
			}

			if (permission == null)
				return new EmptyResult();
			var capturedSession = permission.Session;
			mediaRun = new(audioScope.ServiceProvider.GetRequiredService<IHostedDispatchLanguageEvidenceRepository>(),
				new(capturedSession.DepartmentId, capturedSession.StreamSid[2..].ToLowerInvariant(), "voice/" + capturedSession.CallerLeg,
				HostedVoiceMediaKind.Captions, capturedSession.Id, null, null, "captions/" + capturedSession.ItemId, capturedSession.Revision, capturedSession.ApprovalRevision));
			admitted = await mediaRun.StartAsync(session.Token);
			if (!admitted)
				return new EmptyResult();
			if (!await captions.IsCurrentAsync(capturedSession, session.Token))
			{
				mediaRun.EndReason = HostedVoiceMediaEnd.AuthorizationEnded;
				return new EmptyResult();
			}

			var index = 0;
			var nextProvisionalOn = DateTimeOffset.MinValue;
			var audioCaptions = audioScope.ServiceProvider.GetRequiredService<HostedDispatchVoiceCaptions>();
			await recognition.RecognizeAsync(permission.DeepgramRegion, permission.Profile.Language,
				permission.Session.RequestedKeyterms, HostedDispatchLanguageConfig.DeepgramKey,
				AudioAsync(audioCaptions, socket, permission.Session, mediaRun, session.Token), async (segment, token) =>
				{
					if (segment.IsFinal)
						await captions.StoreSegmentAsync(permission, ++index, segment, token);
					else if (DateTimeOffset.UtcNow >= nextProvisionalOn)
					{
						nextProvisionalOn = DateTimeOffset.UtcNow.AddMilliseconds(750);
						await captions.StoreProvisionalAsync(permission, index + 1, segment, token);
					}
				}, session.Token, departmentId: permission.Session.DepartmentId,
				resolveTerms: permission.SendKeyterms ? token => mediaRun.ResolveRecognitionTermsAsync(scopeFactory, permission.Profile, permission.Site, null, token) : null,
				recordTerms: (terms, token) => mediaRun.RecordRecognitionTermsAsync(scopeFactory, terms, token));
		}
		catch (Exception ex)
		{
			if (mediaRun != null)
				mediaRun.EndReason ??= HostedVoiceMediaRun.Failure(ex, HttpContext.RequestAborted.IsCancellationRequested);
			logger.LogWarning("Caption recognition ended with {ErrorType}. The call can continue.", ex.GetType().Name);
		}
		finally
		{
			if (admitted)
			{
				if (session.IsCancellationRequested)
					mediaRun.EndReason ??= HttpContext.RequestAborted.IsCancellationRequested ? HostedVoiceMediaEnd.ConnectionLost : HostedVoiceMediaEnd.DeadlineExceeded;
				await mediaRun.FinishAsync();
			}
			try
			{
				using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
				if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
					await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token);
			}
			catch (Exception ex)
			{
				logger.LogWarning("Closing the caption socket failed with {ErrorType}.", ex.GetType().Name);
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
					logger.LogWarning("Ending the caption session failed with {ErrorType}.", ex.GetType().Name);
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
		HostedDispatchVoiceCaptions.CaptionSession session, HostedVoiceMediaRun mediaRun,
		[EnumeratorCancellation] CancellationToken token)
	{
		var maximumAudio = Math.Clamp(HostedDispatchLanguageConfig.LiveCaptionMaxDurationMinutes, 1, 120) * 60 * 8000; // Inbound 8 kHz μ-law.
		var audioIndex = 0;
		var incompleteWrite = false;
		var recheck = DateTime.UtcNow.AddSeconds(1);
		using var audio = new MemoryStream(40000);
		try
		{
			while (true)
			{
				using var frame = await HostedDispatchVoiceMediaController.ReadAsync(socket, token);
				var kind = HostedDispatchVoiceMediaController.ReadString(frame?.RootElement, "event");
				if (frame != null && HostedDispatchVoiceMediaController.ReadString(frame.RootElement, "streamSid") != session.StreamSid)
					throw new InvalidDataException("Invalid live caption stream.");
				if (frame == null || kind == "stop")
				{
					mediaRun.EndReason = frame == null ? HostedVoiceMediaEnd.ConnectionLost : HostedVoiceMediaEnd.CarrierStopped;
					yield break;
				}
				if (kind != "media")
					continue;

				if (DateTime.UtcNow >= recheck)
				{
					if (!await captions.IsCurrentAsync(session, token))
					{
						mediaRun.EndReason = HostedVoiceMediaEnd.AuthorizationEnded;
						yield break;
					}
					recheck = DateTime.UtcNow.AddSeconds(1);
				}

				if (!await mediaRun.CheckpointAsync(token) || mediaRun.ReadAudio(frame.RootElement, maximumAudio) is not { } payload)
					yield break;
				audio.Write(payload);
				if (audio.Length >= 40000)
				{
					incompleteWrite = true;
					if (!await captions.StoreAudioAsync(session, audioIndex + 1, audio.ToArray(), token))
						yield break;
					audioIndex++;
					mediaRun.StoredBytes += (int)audio.Length;
					incompleteWrite = false;
					audio.SetLength(0);
				}
				yield return payload;
			}
		}
		finally
		{
			if (incompleteWrite)
				mediaRun.EndReason ??= HostedVoiceMediaEnd.EvidenceWriteFailed;
			else if (audio.Length > 0)
			{
				try
				{
					using var save = new CancellationTokenSource(TimeSpan.FromSeconds(2));
					if (await captions.StoreAudioAsync(session, audioIndex + 1, audio.ToArray(), save.Token))
						mediaRun.StoredBytes += (int)audio.Length;
					else
						mediaRun.EndReason ??= HostedVoiceMediaEnd.EvidenceWriteFailed;
				}
				catch
				{
					mediaRun.EndReason ??= HostedVoiceMediaEnd.EvidenceWriteFailed;
					throw;
				}
			}
		}
	}
}
