using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class HostedDispatchLanguageEvidenceRepository
{
	private const string RecordingLegs = "VoiceCarrierRecordingLegs";
	private const string Recordings = "VoiceCarrierRecordings";

	public Task<bool> AuthorizeLegAsync(VoiceCarrierRecordingLeg leg, CancellationToken token) => WriteAsync(leg.DepartmentId, async () =>
	{
		if (await IsDepartmentClosedAsync(leg.DepartmentId, token))
			return false;
		if (await ScalarAsync<int>($"""
			SELECT COUNT(*) FROM {Tbl(RecordingLegs)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SessionId")} = {P}SessionId AND {Col("AccountSid")} <> {P}AccountSid
			""", leg, token) > 0)
			return false;
		var values = new { leg.AccountSid, leg.CallSid, leg.DepartmentId, leg.SessionId, leg.CallId, Started = DatabaseTimestamp(leg.StartedOnUtc) };
		var readLock = IsPostgres ? "" : "WITH (UPDLOCK,HOLDLOCK)";
		var conflict = IsPostgres ? $"ON CONFLICT ({Cols("AccountSid", "CallSid")}) DO NOTHING" : "";
		await ExecuteAsync($"""
			INSERT INTO {Tbl(RecordingLegs)} ({Cols("AccountSid", "CallSid", "DepartmentId", "SessionId", "CallId", "StartedOnUtc")})
			SELECT {P}AccountSid, {P}CallSid, {P}DepartmentId, {P}SessionId, {P}CallId, {P}Started
			WHERE NOT EXISTS (SELECT 1 FROM {Tbl(RecordingLegs)} {readLock}
				WHERE {Col("AccountSid")} = {P}AccountSid AND {Col("CallSid")} = {P}CallSid)
			{conflict}
			""", values, token);
		var current = await GetLegAsync(leg.AccountSid, leg.CallSid, token);
		return current?.DepartmentId == leg.DepartmentId && current.SessionId == leg.SessionId;
	}, token);

	public Task<VoiceCarrierRecordingLeg> GetLegAsync(string accountSid, string callSid, CancellationToken token) =>
		QueryFirstOrDefaultAsync<VoiceCarrierRecordingLeg>($"""
			SELECT * FROM {Tbl(RecordingLegs)} WHERE {Col("AccountSid")} = {P}AccountSid AND {Col("CallSid")} = {P}CallSid
			""", new { AccountSid = accountSid, CallSid = callSid }, token);

	public Task<VoiceCarrierRecording> ObserveAsync(VoiceCarrierRecordingLeg leg, string recordingSid, VoiceCarrierRecordingState state,
		DateTime? coverageStart, int? durationSeconds, DateTime nextAttemptOn, CancellationToken token) => WriteAsync(leg.DepartmentId, async () =>
	{
		var current = await GetLegAsync(leg.AccountSid, leg.CallSid, token);
		if (current?.DepartmentId != leg.DepartmentId || current.SessionId != leg.SessionId)
			return null;

		var values = new
		{
			leg.AccountSid, leg.CallSid, leg.DepartmentId, RecordingSid = recordingSid, State = (int)state,
			CoverageStart = coverageStart.HasValue ? DatabaseTimestamp(coverageStart.Value) : (DateTime?)null,
			Duration = durationSeconds, NextAttempt = DatabaseTimestamp(nextAttemptOn)
		};
		var readLock = IsPostgres ? "" : "WITH (UPDLOCK,HOLDLOCK)";
		var conflict = IsPostgres ? $"ON CONFLICT ({Cols("AccountSid", "RecordingSid")}) DO NOTHING" : "";
		await ExecuteAsync($"""
			INSERT INTO {Tbl(Recordings)} ({Cols("AccountSid", "RecordingSid", "CallSid", "DepartmentId", "State", "CoverageStartedOnUtc", "DurationSeconds", "NextAttemptOnUtc")})
			SELECT {P}AccountSid, {P}RecordingSid, {P}CallSid, {P}DepartmentId, {P}State, {P}CoverageStart, {P}Duration, {P}NextAttempt
			WHERE NOT EXISTS (SELECT 1 FROM {Tbl(Recordings)} {readLock}
				WHERE {Col("AccountSid")} = {P}AccountSid AND {Col("RecordingSid")} = {P}RecordingSid)
			{conflict}
			""", values, token);
		await ExecuteAsync($"""
			UPDATE {Tbl(Recordings)}
			SET {Col("CoverageStartedOnUtc")} = COALESCE({Col("CoverageStartedOnUtc")}, {P}CoverageStart),
				{Col("DurationSeconds")} = COALESCE({Col("DurationSeconds")}, {P}Duration),
				{Col("NextAttemptOnUtc")} = CASE WHEN {Col("State")} = 0 AND {P}State <> 0 AND {Col("Lease")} IS NULL
					THEN {P}NextAttempt ELSE {Col("NextAttemptOnUtc")} END,
				{Col("State")} = CASE WHEN {Col("State")} = 0 THEN {P}State ELSE {Col("State")} END
			WHERE {RecordingKey} AND {Col("CarrierDeletedOnUtc")} IS NULL
			""", values, token);
		var recording = await ReadRecordingAsync(leg.AccountSid, recordingSid, leg.CallSid, leg.DepartmentId, token);
		if (recording != null)
		{
			await SetRecordingCaseAsync(recording, token);
			if (recording.CaseExpired)
				await RecordCarrierReferenceAsync(recording, recording.CarrierDeletedOnUtc, token);
		}
		return recording;
	}, token, requireDepartment: false);

	public async Task<IReadOnlyList<VoiceCarrierRecording>> ListDueAsync(string accountSid, DateTime now, bool deleteEnabled, int limit, CancellationToken token)
	{
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		return (await QueryAsync<VoiceCarrierRecording>($"""
			{RecordingSelect}
			WHERE r.{Col("AccountSid")} = {P}AccountSid AND r.{Col("CarrierDeletedOnUtc")} IS NULL
				AND r.{Col("NextAttemptOnUtc")} <= {P}Now
				AND (r.{Col("State")} IN (0,1,5) OR ({P}DeleteEnabled = 1 AND r.{Col("State")} IN (2,3,6)))
			ORDER BY r.{Col("NextAttemptOnUtc")}, r.{Col("RecordingSid")} {paging}
			""", new { AccountSid = accountSid, Now = DatabaseTimestamp(now), DeleteEnabled = deleteEnabled ? 1 : 0, Limit = Math.Clamp(limit, 1, 200) }, token)).ToArray();
	}

	public Task<VoiceCarrierRecording> ClaimAsync(VoiceCarrierRecording recording, DateTime now, DateTime until, string lease, CancellationToken token) =>
		WriteAsync<VoiceCarrierRecording>(recording.DepartmentId, async () =>
		{
			var values = new
			{
				recording.AccountSid, recording.RecordingSid, recording.CallSid, recording.DepartmentId,
				Now = DatabaseTimestamp(now), Until = DatabaseTimestamp(until), Lease = lease
			};
			if (await ExecuteAsync($"""
				UPDATE {Tbl(Recordings)} SET {Col("Lease")} = {P}Lease, {Col("NextAttemptOnUtc")} = {P}Until
				WHERE {RecordingKey} AND {Col("CarrierDeletedOnUtc")} IS NULL AND {Col("NextAttemptOnUtc")} <= {P}Now
				""", values, token) != 1)
				return null;

			var current = await ReadRecordingAsync(recording.AccountSid, recording.RecordingSid, recording.CallSid, recording.DepartmentId, token);
			await SetRecordingCaseAsync(current, token);
			return current.HasAmbiguousCase ? null : current;
		}, token, requireDepartment: false);

	public Task<bool> SaveOutcomeAsync(VoiceCarrierRecording recording, VoiceCarrierRecordingState state, int? attachmentId, string sha256,
		DateTime nextAttemptOn, string lease, CancellationToken token, int? archiveChunks = null) => WriteAsync(recording.DepartmentId, async () =>
	{
		var values = new
		{
			recording.AccountSid, recording.RecordingSid, recording.CallSid, recording.DepartmentId, State = (int)state,
			AttachmentId = attachmentId, Digest = sha256, ArchiveChunks = archiveChunks, NextAttempt = DatabaseTimestamp(nextAttemptOn), Lease = lease
		};
		return await ExecuteAsync($"""
			UPDATE {Tbl(Recordings)}
			SET {Col("State")} = {P}State, {Col("NextAttemptOnUtc")} = {P}NextAttempt, {Col("Lease")} = NULL,
				{Col("AttachmentId")} = {P}AttachmentId, {Col("Sha256")} = {P}Digest, {Col("ArchiveChunks")} = {P}ArchiveChunks,
				{Col("CarrierDeletedOnUtc")} = CASE WHEN {P}State = {(int)VoiceCarrierRecordingState.MissingAtCarrier} THEN {P}NextAttempt END
			WHERE {RecordingKey} AND {Col("CarrierDeletedOnUtc")} IS NULL
				AND (({P}Lease IS NULL AND {Col("Lease")} IS NULL AND {Col("State")} IN (0,1,5))
					OR ({P}Lease IS NOT NULL AND {Col("Lease")} = {P}Lease))
			""", values, token) == 1;
	}, token);

	public Task<bool> DeleteIfEligibleAsync(VoiceCarrierRecording recording, DateTime now, DateTime abandonBefore,
		Func<CancellationToken, Task<bool>> delete, CancellationToken token) => WriteAsync(recording.DepartmentId, async () =>
	{
		var current = await ReadRecordingAsync(recording.AccountSid, recording.RecordingSid, recording.CallSid, recording.DepartmentId, token);
		if (current == null)
			return false;
		if (current.CarrierDeletedOnUtc.HasValue)
			return true;

		var closed = await IsDepartmentClosedAsync(current.DepartmentId, token);
		var binding = closed ? (CallId: (int?)null, Ambiguous: false) : await ResolveAndBindRecordingCallAsync(current, token);
		if (binding.Ambiguous)
			return false;

		if (binding.CallId is int callId)
		{
			var control = await ReadCaseControlAsync(current.DepartmentId, callId, token);
			if (await HasRecordingFamilyHoldAsync(current.DepartmentId, callId, token))
				return false;
			var outsideConsent = current.HostedConsentRevision.HasValue && current.ConsentWithdrawnOnUtc.HasValue &&
				current.State == VoiceCarrierRecordingState.ConsentBoundaryUnverified;
			if (control?.State != HostedDispatchEvidenceCaseState.Expired && !outsideConsent && !await HasRecordingCopyAsync(current, callId, token))
				return false;
		}
		else
		{
			if (!closed && (current.HostedConsentRevision.HasValue && current.State != VoiceCarrierRecordingState.ConsentBoundaryUnverified ||
				!current.HostedConsentRevision.HasValue && current.StartedOnUtc > abandonBefore ||
				await HasUnresolvedRecordingReviewAsync(current, token)))
				return false;
			// With no unambiguous case anchor, a department hold may be the only remaining way to protect this leg.
			if (await HasDepartmentHoldAsync(UnitOfWork.Connection, UnitOfWork.Transaction, current.DepartmentId,
				IsPostgres ? Config.DatabaseTypes.Postgres : Config.DatabaseTypes.SqlServer, token))
				return false;
		}

		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(TimeSpan.FromSeconds(5));
		// Hold placement and expiration take this same department lock. Keep it until the bounded carrier request returns.
		if (!await delete(deadline.Token))
			return false;

		await RecordCarrierReferenceAsync(current, now, token);
		var values = new { current.AccountSid, current.RecordingSid, current.CallSid, current.DepartmentId, Deleted = DatabaseTimestamp(now) };
		return await ExecuteAsync($"""
			UPDATE {Tbl(Recordings)} SET {Col("CarrierDeletedOnUtc")} = {P}Deleted, {Col("Lease")} = NULL
			WHERE {RecordingKey}
			""", values, token) == 1;
	}, token, requireDepartment: false);

	private Task RecordCarrierReferenceAsync(VoiceCarrierRecording recording, DateTime? deleted, CancellationToken token) =>
		HostedEvidenceRetentionJournal.UpdateAsync(recording.DepartmentId, snapshot => snapshot.WithCarrier(new(
			recording.DepartmentId, recording.AccountSid, recording.CallSid, recording.SessionId, recording.CallId,
			recording.StartedOnUtc, recording.RecordingSid, deleted)), token);

	private string RecordingKey => $"""
		{Col("AccountSid")} = {P}AccountSid AND {Col("RecordingSid")} = {P}RecordingSid
		AND {Col("CallSid")} = {P}CallSid AND {Col("DepartmentId")} = {P}DepartmentId
		""";

	private string RecordingSelect => $"""
		SELECT r.*, l.{Col("SessionId")}, l.{Col("CallId")}, l.{Col("StartedOnUtc")},
			l.{Col("HostedConsentRevision")}, l.{Col("ConsentWithdrawnOnUtc")}, l.{Col("CaptureEndedOnUtc")}, l.{Col("CarrierExpiryOnUtc")}
		FROM {Tbl(Recordings)} r INNER JOIN {Tbl(RecordingLegs)} l
		ON l.{Col("AccountSid")} = r.{Col("AccountSid")} AND l.{Col("CallSid")} = r.{Col("CallSid")} AND l.{Col("DepartmentId")} = r.{Col("DepartmentId")}
		""";

	private Task<VoiceCarrierRecording> ReadRecordingAsync(string accountSid, string recordingSid, string callSid, int departmentId, CancellationToken token) =>
		QueryFirstOrDefaultAsync<VoiceCarrierRecording>($"""
			{RecordingSelect}
			WHERE r.{Col("AccountSid")} = {P}AccountSid AND r.{Col("RecordingSid")} = {P}RecordingSid
				AND r.{Col("CallSid")} = {P}CallSid AND r.{Col("DepartmentId")} = {P}DepartmentId
			""", new { AccountSid = accountSid, RecordingSid = recordingSid, CallSid = callSid, DepartmentId = departmentId }, token);

	private async Task SetRecordingCaseAsync(VoiceCarrierRecording recording, CancellationToken token)
	{
		if (await IsDepartmentClosedAsync(recording.DepartmentId, token))
		{
			recording.CaseExpired = true;
			return;
		}
		var binding = await ResolveAndBindRecordingCallAsync(recording, token);
		recording.HasAmbiguousCase = binding.Ambiguous;
		recording.CaseExpired = binding.CallId is int callId &&
			(await ReadCaseControlAsync(recording.DepartmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Expired;
	}

	private async Task<(int? CallId, bool Ambiguous)> ResolveAndBindRecordingCallAsync(VoiceCarrierRecording recording, CancellationToken token)
	{
		var values = new { recording.DepartmentId, recording.SessionId, recording.CallSid, Interaction = "voice/" + recording.CallSid };
		var candidates = await QueryAsync<int?>($"""
			SELECT {Col("CallId")} FROM {Tbl("VoiceIntakeSessions")}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VoiceIntakeSessionId")} = {P}SessionId AND {Col("ProviderCallId")} = {P}CallSid
			UNION SELECT {Col("CallId")} FROM {Tbl(Interactions)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("InteractionKey")} = {P}Interaction
			UNION SELECT {Col("CallId")} FROM {Tbl("IntakeMessages")}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ProviderMessageId")} = {P}CallSid
				AND {Col("ChannelType")} = {(int)IntakeChannelTypes.Voice}
			UNION SELECT {Col("CallId")} FROM {Tbl("Calls")}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SourceIdentifier")} = {P}CallSid AND {Col("CallSource")} = {(int)CallSources.VoiceIntake}
			""", values, token);
		var ids = candidates.Append(recording.CallId).Where(id => id is > 0).Distinct().Take(2).ToArray();
		if (ids.Length != 1)
			return (null, ids.Length > 1);
		if (recording.CallId == null)
		{
			await ExecuteAsync($"""
				UPDATE {Tbl(RecordingLegs)} SET {Col("CallId")} = {P}Id
				WHERE {Col("AccountSid")} = {P}AccountSid AND {Col("CallSid")} = {P}CallSid AND {Col("DepartmentId")} = {P}DepartmentId
					AND {Col("CallId")} IS NULL
				""", new { recording.AccountSid, recording.CallSid, recording.DepartmentId, Id = ids[0] }, token);
			recording.CallId = ids[0];
		}
		return (ids[0], false);
	}

	private async Task<bool> HasUnresolvedRecordingReviewAsync(VoiceCarrierRecording recording, CancellationToken token) =>
		await ScalarAsync<int>($"""
			SELECT CASE WHEN EXISTS (
				SELECT 1 FROM {Tbl("IntakeMessages")}
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ProviderMessageId")} = {P}CallSid
					AND {Col("ChannelType")} = {(int)IntakeChannelTypes.Voice}
					AND ({Col("CallId")} IS NOT NULL OR {Col("NextDeskRecoveryOnUtc")} IS NOT NULL OR {Col("State")} = {(int)IntakeMessageStates.Received})
			OR EXISTS (
				SELECT 1 FROM {Tbl("VoiceIntakeSessions")}
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VoiceIntakeSessionId")} = {P}SessionId
					AND {Col("ProviderCallId")} = {P}CallSid) THEN 1 ELSE 0 END
			""", new { recording.DepartmentId, recording.CallSid, recording.SessionId }, token) == 1;

	private async Task<bool> HasRecordingCopyAsync(VoiceCarrierRecording recording, int callId, CancellationToken token)
	{
		if (recording.State == VoiceCarrierRecordingState.Archived && recording.Sha256?.Length == 64 && recording.ArchiveChunks is > 0)
			return await ScalarAsync<int>($"""
				SELECT COUNT(*) FROM {Tbl(Table)}
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId AND {Col("SubjectKey")} = {P}AudioKey
				""", new { recording.DepartmentId, CallId = callId, AudioKey = $"legacyRecordingAudio/{callId}/{recording.RecordingSid}" }, token) == recording.ArchiveChunks;

		return recording.State == VoiceCarrierRecordingState.Attached && recording.AttachmentId is > 0 &&
			await ScalarAsync<int>($"""
				SELECT COUNT(*) FROM {Tbl("CallAttachments")} a INNER JOIN {Tbl("Calls")} c ON c.{Col("CallId")} = a.{Col("CallId")}
				WHERE c.{Col("DepartmentId")} = {P}DepartmentId AND a.{Col("CallId")} = {P}CallId
					AND a.{Col("CallAttachmentId")} = {P}AttachmentId AND a.{Col("CallAttachmentType")} = {(int)CallAttachmentTypes.File}
					AND COALESCE(a.{Col("IsDeleted")}, {(IsPostgres ? "FALSE" : "0")}) = {(IsPostgres ? "FALSE" : "0")}
					AND {(IsPostgres ? "octet_length" : "DATALENGTH")}(a.{Col("Data")}) > 0
				""", new { recording.DepartmentId, CallId = callId, recording.AttachmentId }, token) > 0;
	}
}
