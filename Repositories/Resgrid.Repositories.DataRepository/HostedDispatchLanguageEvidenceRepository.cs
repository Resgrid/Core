using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using CommandDefinition = Dapper.CommandDefinition;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class HostedDispatchLanguageEvidenceRepository(IConnectionProvider connections, SqlConfiguration configuration,
	IUnitOfWork unitOfWork, IQueryFactory queryFactory, IEncryptionService journalEncryption = null)
	: RmsRepositoryBase<DepartmentMember>(connections, configuration, unitOfWork, queryFactory), IHostedDispatchLanguageEvidenceRepository, IVoiceCarrierRecordingRepository, IHostedCarrierRecordingRepository, IHostedEvidenceLifecycleRepository
{
	private readonly IEncryptionService _journalEncryption = journalEncryption;
	private const string Table = "HostedDispatchLanguageEvidence";
	private const string Controls = "HostedDispatchEvidenceControls";
	private const string Interactions = "HostedDispatchEvidenceInteractions";

	internal static async Task<bool> HasDepartmentHoldAsync(DbConnection connection, DbTransaction transaction, int departmentId,
		DatabaseTypes type, CancellationToken token)
	{
		if (!await DepartmentCleanupCommands.ExistsAsync(connection, transaction, type, Controls, token))
			return false;

		string Q(string name) => DepartmentCleanupCommands.Q(type, name);
		var parameters = new { DepartmentId = departmentId, Held = (int)HostedDispatchEvidenceCaseState.Held };
		// The evidence writer takes this same lock before it can place or release a hold.
		await connection.ExecuteScalarAsync<int?>(new CommandDefinition(type == DatabaseTypes.Postgres
			? "SELECT departmentid FROM departments WHERE departmentid=@DepartmentId FOR UPDATE"
			: "SELECT DepartmentId FROM Departments WITH (UPDLOCK,HOLDLOCK) WHERE DepartmentId=@DepartmentId",
			parameters, transaction, cancellationToken: token));
		var journal = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token);
		if (journal?.Controls.GroupBy(row => row.CallId).Any(group =>
			group.MaxBy(row => row.Revision)?.State == HostedDispatchEvidenceCaseState.Held) == true)
			return true;
		return await connection.ExecuteScalarAsync<int>(new CommandDefinition($"""
			SELECT COUNT(*) FROM {Q(Controls)} c
			WHERE c.{Q("DepartmentId")} = @DepartmentId AND c.{Q("State")} = @Held AND c.{Q("Revision")} = (
				SELECT MAX(h.{Q("Revision")}) FROM {Q(Controls)} h
				WHERE h.{Q("DepartmentId")} = @DepartmentId AND h.{Q("CallId")} = c.{Q("CallId")})
			""", parameters, transaction, cancellationToken: token)) > 0;
	}

	public async Task<HostedDispatchLanguageEvidenceRow> LatestAsync(int departmentId, string subjectKey, CancellationToken cancellationToken) =>
		(await ReadAsync(departmentId, subjectKey, 1, cancellationToken)).SingleOrDefault();

	public async Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> LatestForSubjectsAsync(int departmentId, IEnumerable<string> subjects, CancellationToken token)
	{
		var result = new List<HostedDispatchLanguageEvidenceRow>();
		var filter = IsPostgres ? $"= ANY({P}Keys)" : $"IN {P}Keys";
		foreach (var batch in subjects.Distinct().Chunk(250))
		{
			var rows = await QueryAsync<HostedDispatchLanguageEvidenceRow>($"""
				SELECT s.{Col("DepartmentId")}, s.{Col("SubjectKey")}, s.{Col("Revision")}, s.{Col("Evidence")}
				FROM {Tbl(Table)} s
				WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND s.{Col("SubjectKey")} {filter}
					AND NOT EXISTS (SELECT 1 FROM {Tbl(Table)} n WHERE n.{Col("DepartmentId")} = s.{Col("DepartmentId")}
						AND n.{Col("SubjectKey")} = s.{Col("SubjectKey")} AND n.{Col("Revision")} > s.{Col("Revision")})
				""", new { DepartmentId = departmentId, Keys = batch }, token);
			result.AddRange(rows);
		}
		return result;
	}

	public Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadAsync(int departmentId, string subjectKey, int limit,
		CancellationToken cancellationToken) => ReadBeforeAsync(departmentId, subjectKey, null, limit, cancellationToken);

	public async Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadBeforeAsync(int departmentId, string subjectKey, int? beforeRevision, int limit,
		CancellationToken cancellationToken)
	{
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		var sql = $"""
			SELECT {Cols("DepartmentId", "SubjectKey", "Revision", "Evidence", "ExpiresOnUtc")} FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey
				AND ({P}Before IS NULL OR {Col("Revision")} < {P}Before)
			ORDER BY {Col("Revision")} DESC {paging}
			""";
		return (await QueryAsync<HostedDispatchLanguageEvidenceRow>(sql,
			new { DepartmentId = departmentId, SubjectKey = subjectKey, Before = beforeRevision, Limit = Math.Clamp(limit, 1, 64) }, cancellationToken)).ToList();
	}

	public async Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadSmsThreadAsync(int departmentId, string threadId, string afterKey,
		int afterRevision, int limit, CancellationToken cancellationToken)
	{
		if (departmentId <= 0 || !Guid.TryParseExact(threadId, "D", out _))
			return [];
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		var sql = $"""
			SELECT {Cols("DepartmentId", "SubjectKey", "Revision", "Evidence")} FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId
				AND ({Col("SubjectKey")} = {P}Reporter OR {Col("SubjectKey")} LIKE {P}Source OR {Col("SubjectKey")} LIKE {P}Reply
					OR {Col("SubjectKey")} LIKE {P}English OR {Col("SubjectKey")} LIKE {P}Spanish)
				AND ({P}AfterKey IS NULL OR {Col("SubjectKey")} > {P}AfterKey OR
					({Col("SubjectKey")} = {P}AfterKey AND {Col("Revision")} > {P}AfterRevision))
			ORDER BY {Col("SubjectKey")}, {Col("Revision")} {paging}
			""";
		return (await QueryAsync<HostedDispatchLanguageEvidenceRow>(sql, new
		{
			DepartmentId = departmentId, Reporter = $"reporter/{threadId}", Source = $"source/{threadId}/%", Reply = $"reply/{threadId}/%",
			English = $"renderen/{threadId}/%", Spanish = $"renderes/{threadId}/%", AfterKey = afterKey, AfterRevision = afterRevision,
			Limit = Math.Clamp(limit, 1, 101)
		}, cancellationToken)).ToList();
	}

	public async Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadAfterAsync(int departmentId, string subjectKey,
		int revision, int limit, CancellationToken cancellationToken)
	{
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		var sql = $"""
			SELECT {Cols("DepartmentId", "SubjectKey", "Revision", "Evidence")} FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey AND {Col("Revision")} > {P}Revision
			ORDER BY {Col("Revision")} {paging}
			""";
		return (await QueryAsync<HostedDispatchLanguageEvidenceRow>(sql, new
		{
			DepartmentId = departmentId, SubjectKey = subjectKey, Revision = revision, Limit = Math.Clamp(limit, 1, 64)
		}, cancellationToken)).ToList();
	}

	public async Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadCaseAsync(int departmentId, int callId, string prefix,
		string afterKey, int afterRevision, int limit, CancellationToken token)
	{
		if (departmentId <= 0 || callId <= 0 || prefix is not { Length: > 0 and <= 32 } || !prefix.All(c => char.IsAsciiLetterOrDigit(c) || c == '/'))
			return [];
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		return (await QueryAsync<HostedDispatchLanguageEvidenceRow>($"""
			SELECT {Cols("DepartmentId", "SubjectKey", "Revision", "Evidence", "RecordedOnUtc")} FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId AND {Col("SubjectKey")} LIKE {P}Prefix
				AND ({P}AfterKey IS NULL OR {Col("SubjectKey")} > {P}AfterKey
					OR ({Col("SubjectKey")} = {P}AfterKey AND {Col("Revision")} > {P}AfterRevision))
			ORDER BY {Col("SubjectKey")}, {Col("Revision")} {paging}
			""", new { DepartmentId = departmentId, CallId = callId, Prefix = prefix + "%", AfterKey = afterKey, AfterRevision = afterRevision,
				Limit = Math.Clamp(limit, 1, 128) }, token)).ToList();
	}

	public async Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadIntakeTimelineAsync(int departmentId, int[] callIds,
		string[] subjects, HostedIntakeHistoryCursor after, int limit, CancellationToken token)
	{
		if (departmentId <= 0 || callIds is not { Length: > 0 and <= 1000 } || callIds.Any(call => call <= 0) ||
			subjects is not { Length: > 0 and <= 24 } ||
			subjects.Any(prefix => prefix is not { Length: > 0 and <= 32 } || !prefix.All(c => char.IsAsciiLetterOrDigit(c) || c == '/')))
			return [];
		var scope = string.Join(" OR ", subjects.Select((_, index) => $"{Col("SubjectKey")} LIKE {P}Scope{index}"));
		var values = new DynamicParameters(new { DepartmentId = departmentId, CallIds = callIds,
			RecordedAfter = after == null ? (DateTime?)null : DatabaseTimestamp(after.RecordedOnUtc), SubjectKey = after?.SubjectKey,
			SourceRevision = after?.Revision ?? 0, Limit = Math.Clamp(limit, 1, 40) });
		for (var index = 0; index < subjects.Length; index++)
			values.Add($"Scope{index}", subjects[index] + "%");
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		var caseScope = IsPostgres ? $"= ANY({P}CallIds)" : $"IN {P}CallIds";
		return (await QueryAsync<HostedDispatchLanguageEvidenceRow>($"""
			SELECT {Cols("DepartmentId", "SubjectKey", "Revision", "Evidence", "RecordedOnUtc", "CallId")} FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} {caseScope} AND ({scope})
				AND {Col("RecordedOnUtc")} IS NOT NULL
				AND ({P}RecordedAfter IS NULL OR {Col("RecordedOnUtc")} > {P}RecordedAfter
					OR ({Col("RecordedOnUtc")} = {P}RecordedAfter AND ({Col("SubjectKey")} > {P}SubjectKey OR
						({Col("SubjectKey")} = {P}SubjectKey AND {Col("Revision")} > {P}SourceRevision))))
			ORDER BY {Col("RecordedOnUtc")}, {Col("SubjectKey")}, {Col("Revision")} {paging}
			""", values, token)).ToArray();
	}

	public Task<bool> TryAppendAsync(HostedDispatchLanguageEvidenceRow row, int? approvalRevision, CancellationToken cancellationToken) =>
		AppendAsync(row, approvalRevision, null, null, cancellationToken);

	public Task<bool> TryAppendIfCurrentAsync(HostedDispatchLanguageEvidenceRow row, int approvalRevision, string currentSubject,
		int currentRevision, CancellationToken cancellationToken) => AppendAsync(row, approvalRevision, currentSubject, currentRevision, cancellationToken);

	public Task<bool> TryAppendAuditAsync(HostedDispatchLanguageEvidenceRow row, CancellationToken cancellationToken) =>
		AppendAsync(row, null, null, null, cancellationToken, allocateRevision: true);

	public Task<bool> TryAppendCaseProjectionAsync(HostedDispatchLanguageEvidenceRow row, string sourceSubject, int sourceRevision, CancellationToken token) =>
		AppendAsync(row, null, sourceSubject, sourceRevision, token);

	public Task<bool> TryAppendBeforeAsync(HostedDispatchLanguageEvidenceRow row, int? approvalRevision, DateTime deadlineUtc,
		CancellationToken cancellationToken) => AppendAsync(row, approvalRevision, null, null, cancellationToken, deadlineUtc: deadlineUtc);

	private Task<bool> AppendAsync(HostedDispatchLanguageEvidenceRow row, int? approvalRevision, string currentSubject,
		int? currentRevision, CancellationToken cancellationToken, bool allocateRevision = false, DateTime? deadlineUtc = null) =>
		WriteAsync(row.DepartmentId, async () =>
		{
			if (currentSubject != null && (await LatestAsync(row.DepartmentId, currentSubject, cancellationToken))?.Revision != currentRevision)
				return false;
			if (allocateRevision)
				row = row with { Revision = checked(((await LatestAsync(row.DepartmentId, row.SubjectKey, cancellationToken))?.Revision ?? 0) + 1) };
			var callId = row.CallId;
			if (row.InteractionKey != null)
			{
				var bound = await BoundCallAsync(row.DepartmentId, row.InteractionKey, cancellationToken);
				if (bound.HasValue && callId.HasValue && bound != callId)
					return false;
				callId ??= bound;
			}
			if (callId.HasValue && (await ReadCaseControlAsync(row.DepartmentId, callId.Value, cancellationToken))?.State == HostedDispatchEvidenceCaseState.Expired)
				return false;
			var recoveryColumn = row.NextGuidedReportAttemptOnUtc.HasValue ? $", {Col("NextGuidedReportAttemptOnUtc")}" : string.Empty;
			var recoveryValue = row.NextGuidedReportAttemptOnUtc.HasValue ? $", {P}NextGuidedReportAttemptOn" : string.Empty;
			var sql = $"""
				INSERT INTO {Tbl(Table)} ({Cols("DepartmentId", "SubjectKey", "Revision", "Evidence", "CallId", "InteractionKey", "RecordedOnUtc", "ExpiresOnUtc")}{recoveryColumn})
				SELECT {P}DepartmentId, {P}SubjectKey, {P}Revision, {P}Evidence, {P}CallId, {P}InteractionKey, {P}RecordedOn, {P}ExpiresOn{recoveryValue}
				WHERE {P}Expected = (
					SELECT COALESCE(MAX({Col("Revision")}), 0) FROM {Tbl(Table)}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey
				)
				AND ({P}ApprovalRevision IS NULL OR {P}ApprovalRevision = (
					SELECT MAX({Col("Revision")}) FROM {Tbl("HostedDispatchLanguageApprovals")} WHERE {Col("DepartmentId")} = {P}DepartmentId
				))
				AND ({P}DepartmentId <> 0 OR {P}Revision = 1 OR EXISTS (
					SELECT 1 FROM {Tbl(Table)} q WHERE q.{Col("DepartmentId")} = 0 AND q.{Col("SubjectKey")} = {P}SubjectKey
						AND q.{Col("Revision")} = 1 AND q.{Col("ExpiresOnUtc")} > {P}RecordedOn))
				""";
			if (deadlineUtc.HasValue)
				sql += $" AND {P}DeadlineUtc > {(IsPostgres ? "(clock_timestamp() AT TIME ZONE 'UTC')" : "SYSUTCDATETIME()")}";
			var changed = await ExecuteAsync(sql, new
			{
				row.DepartmentId, row.SubjectKey, row.Revision, row.Evidence, CallId = callId, row.InteractionKey,
				RecordedOn = row.RecordedOnUtc.HasValue ? DatabaseTimestamp(row.RecordedOnUtc.Value) : (DateTime?)null,
				ExpiresOn = row.ExpiresOnUtc.HasValue ? DatabaseTimestamp(row.ExpiresOnUtc.Value) : (DateTime?)null,
				NextGuidedReportAttemptOn = row.NextGuidedReportAttemptOnUtc.HasValue ? DatabaseTimestamp(row.NextGuidedReportAttemptOnUtc.Value) : (DateTime?)null,
				Expected = row.Revision - 1, ApprovalRevision = approvalRevision,
				DeadlineUtc = deadlineUtc.HasValue ? DatabaseTimestamp(deadlineUtc.Value) : (DateTime?)null
			}, cancellationToken);
			if (changed == 1 && row.RevokesParticipantAssistance)
				await RecordParticipantWithdrawalAsync(row.DepartmentId, row.SubjectKey, row.RecordedOnUtc ?? DateTime.UtcNow, cancellationToken);
			if (changed == 1 && row.RecordingWithdrawalOnUtc is DateTime withdrawn)
				await RecordParticipantWithdrawalAsync(row.DepartmentId, "carrier/" + row.SubjectKey["voice/".Length..], withdrawn, cancellationToken);
			return changed == 1;
		}, cancellationToken);

	public Task<int> ExpireUnassignedSmsAsync(DateTime nowUtc, int limit, CancellationToken token) => WriteAsync(0, async () =>
	{
		// Keep the first revision's key to deduplicate Twilio retries and scrub sensitive details from every staging revision.
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		var sql = $"""
			UPDATE {Tbl(Table)} SET {Col("Evidence")} = 'expired', {Col("ExpiresOnUtc")} = NULL, {Col("InteractionKey")} = NULL
			WHERE {Col("DepartmentId")} = 0 AND {Col("Evidence")} <> 'expired' AND {Col("SubjectKey")} IN (
				SELECT {Col("SubjectKey")} FROM {Tbl(Table)}
				WHERE {Col("DepartmentId")} = 0 AND {Col("Revision")} = 1 AND {Col("ExpiresOnUtc")} <= {P}Now AND {Col("SubjectKey")} LIKE 'unassignedSms/%'
				ORDER BY {Col("ExpiresOnUtc")}, {Col("SubjectKey")} {paging})
			""";
		var parameters = new { Now = DatabaseTimestamp(nowUtc), Limit = Math.Clamp(limit, 1, 200) };
		var expired = await ExecuteAsync(sql, parameters, token);
		await ExecuteAsync($"""
			DELETE FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = 0 AND {Col("SubjectKey")} IN (
				SELECT {Col("SubjectKey")} FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = 0
					AND {Col("ExpiresOnUtc")} <= {P}Now AND {Col("SubjectKey")} LIKE 'smsRecoveryAccess/%'
				ORDER BY {Col("ExpiresOnUtc")}, {Col("SubjectKey")} {paging})
			""", parameters, token);
		return expired;
	}, token);

	public async Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> FindUnassignedSmsAsync(string senderKey, DateTime nowUtc, CancellationToken token)
	{
		if (senderKey is not { Length: 64 } || !senderKey.All(char.IsAsciiHexDigit))
			return [];
		var paging = IsPostgres ? "LIMIT 20" : "OFFSET 0 ROWS FETCH NEXT 20 ROWS ONLY";
		return (await QueryAsync<HostedDispatchLanguageEvidenceRow>($"""
			SELECT s.{Col("DepartmentId")}, s.{Col("SubjectKey")}, s.{Col("Revision")}, s.{Col("RecordedOnUtc")}, s.{Col("ExpiresOnUtc")}
			FROM {Tbl(Table)} s WHERE s.{Col("DepartmentId")} = 0 AND s.{Col("InteractionKey")} = {P}SenderKey
				AND s.{Col("Revision")} = 1 AND s.{Col("ExpiresOnUtc")} > {P}Now AND s.{Col("SubjectKey")} LIKE 'unassignedSms/%'
				AND NOT EXISTS (SELECT 1 FROM {Tbl(Table)} r WHERE r.{Col("DepartmentId")} = 0
					AND r.{Col("SubjectKey")} = s.{Col("SubjectKey")} AND r.{Col("Revision")} = 3)
			ORDER BY s.{Col("RecordedOnUtc")} DESC, s.{Col("SubjectKey")} {paging}
			""", new { SenderKey = senderKey, Now = DatabaseTimestamp(nowUtc) }, token)).ToList();
	}

	public async Task<IReadOnlyList<VoiceIntakeSession>> ListLinkedLegacyRecordingsAsync(int departmentId, int maxBytes, int limit, CancellationToken token)
	{
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		return (await QueryAsync<VoiceIntakeSession>($"""
			SELECT s.{Col("VoiceIntakeSessionId")}, s.{Col("DepartmentId")}, s.{Col("CallId")}, s.{Col("ProviderCallId")}, s.{Col("StartedOn")},
				s.{Col("RecordingSid")}, s.{Col("RecordingDurationSeconds")}, s.{Col("RecordingCallAttachmentId")}
			FROM {Tbl("VoiceIntakeSessions")} s
			INNER JOIN {Tbl("CallAttachments")} a ON a.{Col("CallAttachmentId")} = s.{Col("RecordingCallAttachmentId")}
			INNER JOIN {Tbl("Calls")} c ON c.{Col("CallId")} = a.{Col("CallId")} AND c.{Col("CallId")} = s.{Col("CallId")}
			WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND c.{Col("DepartmentId")} = {P}DepartmentId
				AND {VoiceIntakeSessionsRepository.LegacyArchiveCandidate("s", IsPostgres, Tbl, P)}
			ORDER BY s.{Col("StartedOn")}, s.{Col("VoiceIntakeSessionId")} {paging}
			""", new { DepartmentId = departmentId, MaxBytes = maxBytes, Limit = Math.Clamp(limit, 1, 50) }, token)).ToList();
	}

	public Task<bool> RemoveArchivedRecordingAttachmentAsync(VoiceIntakeSession session, byte[] verifiedBytes, CancellationToken token) =>
		WriteAsync(session.DepartmentId, async () =>
		{
			if (session.CallId is not > 0 || session.RecordingCallAttachmentId is not > 0 || verifiedBytes is not { Length: > 0 } ||
				(await ReadCaseControlAsync(session.DepartmentId, session.CallId.Value, token)) is { State: not HostedDispatchEvidenceCaseState.Released } ||
				await HasRecordingFamilyHoldAsync(session.DepartmentId, session.CallId.Value, token) ||
				await LatestAsync(session.DepartmentId, $"legacyRecordingIndex/{session.CallId}", token) == null)
				return false;

			return await ExecuteAsync($"""
				DELETE FROM {Tbl("CallAttachments")} WHERE {Col("CallAttachmentId")} = {P}AttachmentId AND {Col("Data")} = {P}VerifiedBytes
				AND EXISTS (SELECT 1 FROM {Tbl("VoiceIntakeSessions")} s
					INNER JOIN {Tbl("Calls")} c ON c.{Col("CallId")} = s.{Col("CallId")} AND c.{Col("DepartmentId")} = s.{Col("DepartmentId")}
					INNER JOIN {Tbl("CallAttachments")} a ON a.{Col("CallAttachmentId")} = s.{Col("RecordingCallAttachmentId")} AND a.{Col("CallId")} = c.{Col("CallId")}
					WHERE s.{Col("VoiceIntakeSessionId")} = {P}SessionId AND s.{Col("CallId")} = {P}CallId
						AND s.{Col("DepartmentId")} = {P}DepartmentId AND s.{Col("RecordingCallAttachmentId")} = {P}AttachmentId
						AND s.{Col("ProviderCallId")} = {P}ProviderCallId AND s.{Col("RecordingSid")} = {P}RecordingSid
						AND {VoiceIntakeSessionsRepository.LegacyArchiveCandidate("s", IsPostgres, Tbl, P)})
				""", new { session.DepartmentId, session.CallId, session.ProviderCallId, session.RecordingSid,
				AttachmentId = session.RecordingCallAttachmentId, SessionId = session.VoiceIntakeSessionId, VerifiedBytes = verifiedBytes,
				MaxBytes = IHostedDispatchLegacyRecordingArchive.MaximumAudioBytes }, token) == 1;
		}, token);

	public Task<bool> TryApplyIncidentPointAsync(HostedDispatchLanguageEvidenceRow observation, string itemId, int itemVersion,
		string operatorId, string coordinates, CancellationToken token) => WriteAsync(observation.DepartmentId, async () =>
	{
		if (!observation.CallId.HasValue || observation.Revision < 2 ||
			(await ReadCaseControlAsync(observation.DepartmentId, observation.CallId.Value, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return false;

		var args = new
		{
			observation.DepartmentId, observation.CallId, observation.SubjectKey, observation.Revision, observation.Evidence, ItemId = itemId,
			ItemVersion = itemVersion, OperatorId = operatorId, Coordinates = coordinates, Expected = observation.Revision - 1,
			RecordedOn = DatabaseTimestamp(observation.RecordedOnUtc.Value), Accepted = (int)DispatcherQueueItemStates.Accepted
		};
		var expected = await ScalarAsync<int>($"""
			SELECT COALESCE(MAX({Col("Revision")}), 0) FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey AND {Col("CallId")} = {P}CallId
			""", args, token);
		if (expected != args.Expected)
			return false;

		var no = IsPostgres ? "FALSE" : "0";
		var applied = await ExecuteAsync($"""
			UPDATE {Tbl("Calls")} SET {Col("GeoLocationData")} = {P}Coordinates
			WHERE {Col("CallId")} = {P}CallId AND {Col("DepartmentId")} = {P}DepartmentId AND COALESCE({Col("IsDeleted")}, {no}) = {no}
				AND {Col("State")} IN ({(int)CallStates.Active}, {(int)CallStates.Pending})
				AND COALESCE({Col("GeoLocationData")}, '') = '' AND COALESCE({Col("Address")}, '') = ''
				AND {Col("LocationPoiId")} IS NULL AND COALESCE({Col("IndoorMapZoneId")}, '') = '' AND COALESCE({Col("IndoorMapFloorId")}, '') = ''
				AND NOT EXISTS (SELECT 1 FROM {Tbl("DepartmentDataProtectionPolicies")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} <> {(int)DepartmentDataProtectionState.Disabled})
				AND EXISTS (SELECT 1 FROM {Tbl("DispatcherQueueItems")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId AND {Col("DispatcherQueueItemId")} = {P}ItemId
						AND {Col("Version")} = {P}ItemVersion AND {Col("State")} = {P}Accepted AND {Col("AssignedUserId")} = {CaseInsensitive("OperatorId")})
			""", args, token);
		if (applied != 1)
			return false;

		if (await ExecuteAsync($"""
			INSERT INTO {Tbl(Table)} ({Cols("DepartmentId", "SubjectKey", "Revision", "Evidence", "CallId", "RecordedOnUtc")})
			VALUES ({P}DepartmentId, {P}SubjectKey, {P}Revision, {P}Evidence, {P}CallId, {P}RecordedOn)
			""", args, token) != 1)
			throw new InvalidOperationException("The incident point could not be audited.");
		return true;
	}, token);

	public Task<bool> BindInteractionAsync(int departmentId, string interactionKey, int callId, CancellationToken token) =>
		WriteAsync(departmentId, async () =>
		{
			var prior = await BoundCallAsync(departmentId, interactionKey, token);
			if (prior.HasValue)
				return prior == callId && (await ReadCaseControlAsync(departmentId, callId, token))?.State != HostedDispatchEvidenceCaseState.Expired;
			if ((await ReadCaseControlAsync(departmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
				return false;

			var values = new { DepartmentId = departmentId, InteractionKey = interactionKey, CallId = callId };
			var linked = await ExecuteAsync($"""
				INSERT INTO {Tbl(Interactions)} ({Cols("DepartmentId", "InteractionKey", "CallId")})
				SELECT {P}DepartmentId, {P}InteractionKey, {P}CallId
				WHERE EXISTS (SELECT 1 FROM {Tbl("Calls")} WHERE {Col("CallId")} = {P}CallId AND {Col("DepartmentId")} = {P}DepartmentId)
				""", values, token);
			if (linked != 1)
				return false;
			await ExecuteAsync($"""
				UPDATE {Tbl(Table)} SET {Col("CallId")} = {P}CallId
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("InteractionKey")} = {P}InteractionKey AND {Col("CallId")} IS NULL
				""", values, token);
			return true;
		}, token);

	public Task<int?> GetBoundCallAsync(int departmentId, string interactionKey, CancellationToken token) => BoundCallAsync(departmentId, interactionKey, token);

	public async Task<IReadOnlyList<HostedGuidedReportRecovery>> ListDueGuidedReportsAsync(DateTime nowUtc, int limit, CancellationToken token)
	{
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		return (await QueryAsync<HostedGuidedReportRecovery>($"""
			SELECT {Cols("DepartmentId", "SubjectKey")} FROM {Tbl(Table)}
			WHERE {Col("NextGuidedReportAttemptOnUtc")} <= {P}Now AND {Col("DepartmentId")} > 0
			ORDER BY {Col("NextGuidedReportAttemptOnUtc")}, {Col("DepartmentId")}, {Col("SubjectKey")} {paging}
			""", new { Now = DatabaseTimestamp(nowUtc), Limit = Math.Clamp(limit, 1, 100) }, token)).ToList();
	}

	public async Task SetGuidedReportRetryAsync(int departmentId, string subjectKey, DateTime? nextAttemptUtc, CancellationToken token)
	{
		await ExecuteAsync($"""
			UPDATE {Tbl(Table)} SET {Col("NextGuidedReportAttemptOnUtc")} = {P}NextAttempt
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey
				AND {Col("NextGuidedReportAttemptOnUtc")} IS NOT NULL
			""", new { DepartmentId = departmentId, SubjectKey = subjectKey,
				NextAttempt = nextAttemptUtc.HasValue ? DatabaseTimestamp(nextAttemptUtc.Value) : (DateTime?)null }, token);
	}

	private Task<int?> BoundCallAsync(int departmentId, string interactionKey, CancellationToken token) =>
		ScalarAsync<int?>($"""
			SELECT {Col("CallId")} FROM {Tbl(Interactions)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("InteractionKey")} = {P}InteractionKey
			""", new { DepartmentId = departmentId, InteractionKey = interactionKey }, token);

	public async Task<HostedDispatchEvidenceCaseControl> ReadCaseControlAsync(int departmentId, int callId, CancellationToken token)
	{
		if (Config.HostedDispatchLanguageConfig.EvidenceRestoreInProgress || await IsDepartmentClosedAsync(departmentId, token))
			return new(departmentId, callId, 0, HostedDispatchEvidenceCaseState.Expired, null);

		var local = await ReadStoredCaseControlAsync(departmentId, callId, token);
		var recorded = (await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token))?.Controls
			.Where(row => row.CallId == callId).MaxBy(row => row.Revision);
		if (local != null && recorded != null && (recorded.Revision == local.Revision && recorded != local ||
			recorded.State == HostedDispatchEvidenceCaseState.Expired && local.Revision > recorded.Revision))
			throw new InvalidOperationException("Recording retention state disagrees with the journal.");
		return recorded != null && (recorded.State == HostedDispatchEvidenceCaseState.Expired || recorded.Revision > (local?.Revision ?? 0))
			? recorded : local;
	}

	private async Task<HostedDispatchEvidenceCaseControl> ReadStoredCaseControlAsync(int departmentId, int callId, CancellationToken token)
	{
		var paging = IsPostgres ? "LIMIT 1" : "OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY";
		return (await QueryAsync<HostedDispatchEvidenceCaseControl>($"""
			SELECT {Cols("DepartmentId", "CallId", "Revision", "State", "Evidence")} FROM {Tbl(Controls)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId ORDER BY {Col("Revision")} DESC {paging}
			""", new { DepartmentId = departmentId, CallId = callId }, token)).SingleOrDefault();
	}

	public Task<bool> TrySetCaseHoldAsync(HostedDispatchEvidenceCaseControl control, CancellationToken token) =>
		WriteAsync(control.DepartmentId, async () =>
		{
			var prior = await ReadCaseControlAsync(control.DepartmentId, control.CallId, token);
			if (prior?.State == HostedDispatchEvidenceCaseState.Expired || control.State == HostedDispatchEvidenceCaseState.Expired ||
				control.Revision != (prior?.Revision ?? 0) + 1)
				return false;
			var stored = await ReadStoredCaseControlAsync(control.DepartmentId, control.CallId, token);
			if (prior != stored || await InsertControlAsync(control, token) != 1)
				return false;
			await HostedEvidenceRetentionJournal.UpdateAsync(control.DepartmentId, snapshot => snapshot.WithControl(control), token);
			return true;
		}, token);

	public async Task<IReadOnlyList<HostedDispatchEvidenceCase>> ListDueCasesAsync(DateTime cutoffUtc, int limit, CancellationToken token)
	{
		limit = Math.Clamp(limit, 1, 100);
		var paging = IsPostgres ? $"LIMIT {P}Batch OFFSET {P}Offset" : $"OFFSET {P}Offset ROWS FETCH NEXT {P}Batch ROWS ONLY";
		var sources = await CaseRetentionSourcesAsync(token);
		var cases = new List<HostedDispatchEvidenceCase>(limit);
		const int batch = 100;
		for (var offset = 0; cases.Count < limit; offset += batch)
		{
			var rows = (await QueryAsync<HostedDispatchEvidenceCase>($"""
				SELECT e.{Col("DepartmentId")}, e.{Col("CallId")} FROM ({sources}) e
				INNER JOIN {Tbl("Calls")} c ON e.{Col("DepartmentId")} = c.{Col("DepartmentId")} AND e.{Col("CallId")} = c.{Col("CallId")}
				WHERE {ClosedCall("c")} AND NOT EXISTS (
					SELECT 1 FROM {Tbl(Controls)} h
					WHERE h.{Col("DepartmentId")} = e.{Col("DepartmentId")} AND h.{Col("CallId")} = e.{Col("CallId")}
						AND h.{Col("State")} <> 0 AND h.{Col("Revision")} = (
							SELECT MAX(a.{Col("Revision")}) FROM {Tbl(Controls)} a
							WHERE a.{Col("DepartmentId")} = e.{Col("DepartmentId")} AND a.{Col("CallId")} = e.{Col("CallId")}))
				GROUP BY e.{Col("DepartmentId")}, e.{Col("CallId")}
				HAVING MAX(e.{Col("RecordedOnUtc")}) <= {P}Cutoff
				ORDER BY MAX(e.{Col("RecordedOnUtc")}), e.{Col("DepartmentId")}, e.{Col("CallId")} {paging}
				""", new { Cutoff = DatabaseTimestamp(cutoffUtc), Batch = batch, Offset = offset }, token)).ToArray();
			foreach (var row in rows)
			{
				if (await HasRecordingFamilyHoldAsync(row.DepartmentId, row.CallId, token) ||
					await HasOpenRecordingFamilyCallAsync(row.DepartmentId, row.CallId, token))
					continue;
				cases.Add(row);
				if (cases.Count == limit)
					break;
			}
			if (rows.Length < batch)
				break;
		}
		return cases;
	}

	public Task<int> TryPurgeCaseAsync(HostedDispatchEvidenceCaseControl marker, DateTime cutoffUtc, CancellationToken token) =>
		WriteAsync(marker.DepartmentId, async () =>
		{
			var prior = await ReadCaseControlAsync(marker.DepartmentId, marker.CallId, token);
			if (prior != null && prior.State != HostedDispatchEvidenceCaseState.Released ||
				await HasRecordingFamilyHoldAsync(marker.DepartmentId, marker.CallId, token) ||
				await HasOpenRecordingFamilyCallAsync(marker.DepartmentId, marker.CallId, token) ||
				marker.State != HostedDispatchEvidenceCaseState.Expired || marker.Revision != (prior?.Revision ?? 0) + 1)
				return 0;

			var values = new { marker.DepartmentId, marker.CallId, Cutoff = DatabaseTimestamp(cutoffUtc) };
			var writeLock = IsPostgres ? string.Empty : "WITH (UPDLOCK, HOLDLOCK)";
			var lockSuffix = IsPostgres ? "FOR UPDATE" : string.Empty;
			var closedCall = await ScalarAsync<int?>($"""
				SELECT c.{Col("CallId")} FROM {Tbl("Calls")} c {writeLock}
				WHERE c.{Col("DepartmentId")} = {P}DepartmentId AND c.{Col("CallId")} = {P}CallId AND {ClosedCall("c")}
				{lockSuffix}
				""", values, token);
			if (!closedCall.HasValue)
				return 0;

			var sources = await CaseRetentionSourcesAsync(token);
			var due = await ScalarAsync<int>($"""
				SELECT CASE WHEN EXISTS (
					SELECT 1 FROM ({sources}) source WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId
					GROUP BY {Col("DepartmentId")}, {Col("CallId")} HAVING MAX({Col("RecordedOnUtc")}) <= {P}Cutoff
				) THEN 1 ELSE 0 END
				""", values, token);
			if (due != 1 || prior != await ReadStoredCaseControlAsync(marker.DepartmentId, marker.CallId, token) ||
				await InsertControlAsync(marker, token) != 1)
				return 0;
			if (HostedEvidenceRetentionJournal.Configured)
			{
				var carrier = await ReadJournalCarrierReferencesAsync(marker.DepartmentId, marker.CallId, token);
				await HostedEvidenceRetentionJournal.UpdateAsync(marker.DepartmentId, snapshot =>
				{
					foreach (var reference in carrier)
						snapshot = snapshot.WithCarrier(reference);
					return snapshot.WithControl(marker);
				}, token);
			}
			return await PurgeExpiredCaseContentsAsync(marker.DepartmentId, marker.CallId, token);
		}, token);

	private async Task<int> PurgeExpiredCaseContentsAsync(int departmentId, int callId, CancellationToken token)
	{
		var values = new { DepartmentId = departmentId, CallId = callId, PurgedLink = HostedDispatchEvidenceFormats.PurgedSmsCaseLink, Now = DatabaseTimestamp(DateTime.UtcNow) };
		await DeleteVoiceMediaForCaseAsync(departmentId, callId, token);
		if (await HasTableAsync(Closures, token))
			await DeletePrivateVoiceFilesAsync(departmentId, callId, token);
		if (await HasTableAsync(Recordings, token) && await HasTableAsync(RecordingLegs, token))
		{
			// Wake pending carrier recording cleanup immediately once the case expires.
			await ExecuteAsync($"""
				UPDATE {Tbl(Recordings)} SET {Col("NextAttemptOnUtc")} = {P}Now
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CarrierDeletedOnUtc")} IS NULL
					AND EXISTS (SELECT 1 FROM {Tbl(RecordingLegs)} l
						WHERE l.{Col("DepartmentId")} = {Tbl(Recordings)}.{Col("DepartmentId")}
							AND l.{Col("AccountSid")} = {Tbl(Recordings)}.{Col("AccountSid")}
							AND l.{Col("CallSid")} = {Tbl(Recordings)}.{Col("CallSid")}
							AND l.{Col("CallId")} = {P}CallId)
				""", values, token);
		}
		var current = Col(Table);
		// A purged revision marker is only needed while a link to the same message survives.
		await ExecuteAsync($"""
			DELETE FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} IS NULL
				AND {Col("SubjectKey")} LIKE 'smsCaseLink/%' AND {Col("Evidence")} = {P}PurgedLink
				AND EXISTS (SELECT 1 FROM {Tbl(Table)} expired WHERE expired.{Col("DepartmentId")} = {P}DepartmentId
					AND expired.{Col("SubjectKey")} = {current}.{Col("SubjectKey")} AND expired.{Col("CallId")} = {P}CallId)
				AND NOT EXISTS (SELECT 1 FROM {Tbl(Table)} surviving WHERE surviving.{Col("DepartmentId")} = {P}DepartmentId
					AND surviving.{Col("SubjectKey")} = {current}.{Col("SubjectKey")} AND surviving.{Col("CallId")} <> {P}CallId)
			""", values, token);
		// Remove the target case binding and payload while preserving the revision for older links.
		var redacted = await ExecuteAsync($"""
			UPDATE {Tbl(Table)} SET {Col("CallId")} = NULL, {Col("RecordedOnUtc")} = NULL, {Col("Evidence")} = {P}PurgedLink
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId AND {Col("SubjectKey")} LIKE 'smsCaseLink/%'
				AND NOT EXISTS (SELECT 1 FROM {Tbl(Table)} newer WHERE newer.{Col("DepartmentId")} = {P}DepartmentId
					AND newer.{Col("SubjectKey")} = {current}.{Col("SubjectKey")} AND newer.{Col("Revision")} > {current}.{Col("Revision")})
				AND EXISTS (SELECT 1 FROM {Tbl(Table)} older WHERE older.{Col("DepartmentId")} = {P}DepartmentId
					AND older.{Col("SubjectKey")} = {current}.{Col("SubjectKey")} AND older.{Col("CallId")} <> {P}CallId
					AND older.{Col("Revision")} < {current}.{Col("Revision")})
			""", values, token);
		return redacted + await ExecuteAsync($"""
			DELETE FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId
			""", values, token);
	}

	private async Task<string> CaseRetentionSourcesAsync(CancellationToken token)
	{
		var archived = $"SELECT {Cols("DepartmentId", "CallId", "RecordedOnUtc")} FROM {Tbl(Table)}";
		if (!await HasTableAsync(Closures, token))
			return archived;
		return $"""
			{archived}
			UNION ALL SELECT c.{Col("DepartmentId")}, a.{Col("CallId")}, COALESCE(a.{Col("Timestamp")}, c.{Col("LoggedOn")})
				FROM {Tbl("CallAttachments")} a JOIN {Tbl("Calls")} c ON c.{Col("CallId")} = a.{Col("CallId")}
				WHERE a.{Col("IsPrivateVoiceRecording")} = {(IsPostgres ? "TRUE" : "1")}
			""";
	}

	private string ClosedCall(string alias) => $"({alias}.{Col("State")} NOT IN ({(int)CallStates.Active}, {(int)CallStates.Pending}) OR {alias}.{Col("IsDeleted")} = {(IsPostgres ? "TRUE" : "1")})";

	private Task<int> InsertControlAsync(HostedDispatchEvidenceCaseControl control, CancellationToken token) =>
		ExecuteAsync($"""
			INSERT INTO {Tbl(Controls)} ({Cols("DepartmentId", "CallId", "Revision", "State", "Evidence")})
			SELECT {P}DepartmentId, {P}CallId, {P}Revision, {P}State, {P}Evidence
			WHERE EXISTS (SELECT 1 FROM {Tbl("Calls")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId)
			""", control, token);

	private async Task<T> WriteAsync<T>(int departmentId, Func<Task<T>> write, CancellationToken token,
		bool allowDuringRestore = false, bool requireDepartment = true)
	{
		if (Config.HostedDispatchLanguageConfig.EvidenceRestoreInProgress && !allowDuringRestore)
			throw new InvalidOperationException("Hosted dispatch evidence writes are paused during retention replay.");

		if (UnitOfWork.Transaction != null)
			throw new InvalidOperationException("Language evidence writes require an independent transaction.");

		await UnitOfWork.CreateOrGetConnectionAsync(token);
		try
		{
			if (departmentId == 0)
				await LockRegionalInboxAsync(token);
			else
				await LockRecordsDepartmentAsync(departmentId, token, requireDepartment);
			var result = await write();
			await UnitOfWork.CommitChangesAsync(token);
			return result;
		}
		catch
		{
			try
			{
				UnitOfWork.DiscardChanges();
			}
			catch (Exception rollbackError)
			{
				Framework.Logging.LogError(rollbackError, $"Rolling back a language evidence write failed for department {departmentId}.");
			}
			throw;
		}
	}

	private async Task LockRegionalInboxAsync(CancellationToken token)
	{
		if (IsPostgres)
		{
			await ExecuteAsync("SELECT pg_advisory_xact_lock(484, 0)", null, token);
			return;
		}

		var result = await ScalarAsync<int>("""
			DECLARE @Result int;
			EXEC @Result = sp_getapplock @Resource = 'HostedDispatchEvidence:RegionalInbox',
				@LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 3000;
			SELECT @Result;
			""", null, token);
		if (result < 0)
			throw new TimeoutException("Could not lock the regional dispatch inbox.");
	}
}
