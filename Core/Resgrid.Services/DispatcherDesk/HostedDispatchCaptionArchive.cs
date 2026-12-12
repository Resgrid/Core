using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class HostedDispatchCaptionArchive(IHostedDispatchVoiceIntakeService voice, IHostedDispatchLanguageEvidenceRepository ledger,
	IEncryptionService encryption, TimeProvider clock, IDispatcherQueueItemsRepository queue = null,
	IDispatcherDeskNotifier notices = null) : IHostedDispatchCaptionArchive
{
	public const string MediaPrefix = "resgrid-hosted-live-captions-v1|";
	private const string IndexPrefix = "resgrid-hosted-caption-index-v1|";
	private const int MaximumAudio = 1_500_000;

	public async Task<bool> RegisterAsync(int departmentId, int approvalRevision, HostedCaptionArchiveSession session, CancellationToken token)
	{
		if (!HostedDispatchVoiceIntakeService.Sid(session.CallerLeg, "CA") || !Guid.TryParseExact(session.Id, "N", out _))
			return false;
		var key = IndexKey(session.CallerLeg);
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var latest = await ledger.LatestAsync(departmentId, key, token);
			var next = (latest?.Revision ?? 0) + 1;
			var sealedRow = encryption.Encrypt(IndexPrefix + departmentId + "|" + key + "|" + JsonSerializer.Serialize(session));
			if (sealedRow?.StartsWith("enc2:", StringComparison.Ordinal) != true)
				throw new CryptographicException("Caption archive could not be indexed.");
			if (await ledger.TryAppendAsync(new(departmentId, key, next, sealedRow)
			{
				InteractionKey = "voice/" + session.CallerLeg, RecordedOnUtc = session.StartedOnUtc.UtcDateTime
			}, approvalRevision, token))
				return true;
		}
		return false;
	}

	public async Task<HostedCaptionArchivePage> ReviewAsync(HostedDispatchLanguageApprovalActor actor, int callId, string session,
		int? beforeIndex, CancellationToken token)
	{
		if (beforeIndex is <= 0 or > 10000)
			return null;
		var sessions = await SessionsAsync(actor, callId, token);
		if (sessions == null)
			return null;
		var selected = session == null ? sessions.FirstOrDefault() : sessions.SingleOrDefault(entry => entry.Id == session);
		if (selected == null)
			return session == null ? new(sessions, null, [], null) : null;

		const int pageSize = 32;
		var selectedCaptions = await ReadCaptionsAsync(actor.DepartmentId, selected.Id, null, beforeIndex, pageSize + 1, token);
		var captions = selectedCaptions.Take(pageSize).Reverse().ToArray();
		return new(sessions, selected.Id, captions, selectedCaptions.Count > pageSize ? captions[0].Index : null);
	}

	public async Task<byte[]> OriginalAudioAsync(HostedDispatchLanguageApprovalActor actor, int callId, string session, CancellationToken token)
	{
		if (!Guid.TryParseExact(session, "N", out _))
			return null;
		var sessions = await SessionsAsync(actor, callId, token);
		if (sessions?.Any(entry => entry.Id == session && entry.HasAudio) != true)
			return null;

		var key = AudioKey(session);
		var rows = await ledger.ReadAsync(actor.DepartmentId, key, 64, token);
		using var audio = new MemoryStream();
		var expected = 0;
		foreach (var row in rows.Reverse())
		{
			if (row.Revision != ++expected)
				return null;
			var chunk = Read<byte[]>(row, MediaContext(row));
			if (chunk is not { Length: > 0 and <= 41600 } || audio.Length + chunk.Length > MaximumAudio)
				return null;
			audio.Write(chunk);
		}
		return audio.Length > 0 ? G711Audio.ToWave(audio.ToArray()) : null;
	}

	public async Task<HostedCaptionCorrectionPage> ReadCorrectionsAsync(HostedDispatchLanguageApprovalActor actor, int callId, string session,
		int index, int? beforeRevision, CancellationToken token)
	{
		if (!Guid.TryParseExact(session, "N", out _) || index is <= 0 or > 10000 || beforeRevision is <= 0)
			return null;
		var sessions = await SessionsAsync(actor, callId, token);
		var selected = sessions?.SingleOrDefault(entry => entry.Id == session);
		if (selected == null)
			return null;

		var caption = (await ReadCaptionsAsync(actor.DepartmentId, session, index, index + 1, 1, token)).FirstOrDefault();
		if (caption == null)
			return null;

		const int pageSize = 20;
		var key = CorrectionKey(session, index);
		var rows = await ledger.ReadBeforeAsync(actor.DepartmentId, key, beforeRevision, pageSize + 1, token);
		var corrections = rows.Take(pageSize).Select(row =>
		{
			var correction = Read<HostedCaptionCorrection>(row, MediaContext(row));
			return correction != null && correction.Revision == row.Revision
				? correction : throw new CryptographicException("Invalid caption correction.");
		}).ToArray();
		var latest = beforeRevision.HasValue ? await ledger.LatestAsync(actor.DepartmentId, key, token) : rows.FirstOrDefault();
		return new(callId, session, selected.From, selected.To, caption, corrections, latest?.Revision ?? 0,
			rows.Count > pageSize ? corrections.Last().Revision : null);
	}

	public async Task<bool> CorrectAsync(HostedDispatchLanguageApprovalActor actor, int callId, string session, int index,
		int expectedRevision, string text, string reason, CancellationToken token, bool changesDispatchedFact = false)
	{
		if (expectedRevision is < 0 or int.MaxValue || string.IsNullOrWhiteSpace(text) || text.Length > 4096 ||
			string.IsNullOrWhiteSpace(reason) || reason.Length > 300 || ProtectedOutboundGuard.MightContainEnvelope(text) ||
			ProtectedOutboundGuard.MightContainEnvelope(reason))
			return false;

		var current = await ReadCorrectionsAsync(actor, callId, session, index, null, token);
		if (current == null || current.Revision != expectedRevision)
			return false;
		var key = CorrectionKey(session, index);
		var next = new HostedCaptionCorrection(expectedRevision + 1, text.Trim(), reason.Trim(), actor.UserId, clock.GetUtcNow());
		var sealedRow = encryption.Encrypt(MediaContext(actor.DepartmentId, key, next.Revision) + JsonSerializer.Serialize(next));
		if (sealedRow?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Caption correction could not be sealed.");
		var saved = await ledger.TryAppendAsync(new(actor.DepartmentId, key, next.Revision, sealedRow)
		{
			CallId = callId, RecordedOnUtc = next.RecordedOnUtc.UtcDateTime
		}, null, token);
		if (saved && changesDispatchedFact && queue != null && notices != null)
		{
			var item = await queue.GetLatestForCallAsync(actor.DepartmentId, callId, CancellationToken.None);
			if (item is { State: (int)DispatcherQueueItemStates.Accepted } && !string.IsNullOrWhiteSpace(item.AssignedUserId))
				await notices.NotifyIntakeEvidenceReviewAsync(item, item.AssignedUserId, correction: true);
		}
		return saved;
	}

	private async Task<IReadOnlyList<HostedCaptionArchiveSession>> SessionsAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		// The existing evidence read verifies the department, the particular call and review authority and audits the read.
		var history = await voice.ReviewCallAsync(actor, callId, token);
		if (history == null)
			return null;
		var all = new List<HostedCaptionArchiveSession>();
		foreach (var leg in history.Select(row => row.Leg.CallSid).Distinct())
		{
			var key = IndexKey(leg);
			int? beforeRevision = null;
			while (true)
			{
				var entries = await ledger.ReadBeforeAsync(actor.DepartmentId, key, beforeRevision, 64, token);
				foreach (var entry in entries)
				{
					var session = Read<HostedCaptionArchiveSession>(entry, IndexPrefix + actor.DepartmentId + "|" + key + "|");
					if (session == null || session.CallerLeg != leg || !Guid.TryParseExact(session.Id, "N", out _))
						throw new CryptographicException("Invalid caption archive link.");
					var audio = await ledger.LatestAsync(actor.DepartmentId, AudioKey(session.Id), token);
					all.Add(session with { HasAudio = audio != null });
				}
				if (entries.Count < 64)
					break;
				beforeRevision = entries[^1].Revision;
			}
		}
		return all.OrderByDescending(entry => entry.StartedOnUtc).ToArray();
	}

	private T Read<T>(HostedDispatchLanguageEvidenceRow row, string context) where T : class
	{
		var clear = row?.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		return clear?.StartsWith(context, StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<T>(clear[context.Length..]) : null;
	}

	private async Task<List<HostedLiveCaption>> ReadCaptionsAsync(int departmentId, string session, int? firstIndex,
		int? beforeIndex, int limit, CancellationToken token)
	{
		const int batchSize = 64;
		var captions = new List<HostedLiveCaption>(limit);
		var key = SegmentKey(session);
		// Each transcript index can contribute at most two revisions. Use that as an upper bound, then filter decoded indices.
		var beforeRevision = beforeIndex * 2 - 1;
		while (captions.Count < limit)
		{
			var rows = await ledger.ReadBeforeAsync(departmentId, key, beforeRevision, batchSize, token);
			foreach (var row in rows)
			{
				var caption = Read<HostedLiveCaption>(row, MediaContext(row));
				if (caption == null || caption.Index >= beforeIndex || captions.LastOrDefault()?.Index == caption.Index)
					continue;
				if (caption.Index < firstIndex)
					return captions;
				captions.Add(caption);
				if (captions.Count == limit)
					return captions;
			}
			if (rows.Count < batchSize)
				break;
			beforeRevision = rows[^1].Revision;
		}
		return captions;
	}

	public static string MediaContext(int department, string key, int revision) => $"{MediaPrefix}{department}|{key}|{revision}|";
	private static string MediaContext(HostedDispatchLanguageEvidenceRow row) => MediaContext(row.DepartmentId, row.SubjectKey, row.Revision);
	private static string IndexKey(string leg) => "captionIndex/" + leg;
	public static string AudioKey(string session) => "captionAudio/" + session;
	public static string SegmentKey(string session) => "captionSegments/" + session;
	private static string CorrectionKey(string session, int index) => $"captionCorrections/{session}/{index}";
}
