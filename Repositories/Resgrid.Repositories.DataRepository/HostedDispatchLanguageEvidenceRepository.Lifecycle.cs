using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using System.Text.Json;
using Resgrid.Model.Services;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class HostedDispatchLanguageEvidenceRepository
{
	private const string Merges = "HostedDispatchEvidenceMerges";
	internal const string Closures = "HostedDispatchEvidenceClosures";

	public async Task<IReadOnlyList<HostedQuarantinedRecording>> GetQuarantinedRecordingsAsync(int departmentId, int callId, CancellationToken token)
	{
		if (!await OwnsCallAsync(departmentId, callId, token) ||
			(await ReadCaseControlAsync(departmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return [];
		return (await QueryAsync<HostedQuarantinedRecording>($"""
			SELECT {Col("CallAttachmentId")} AS AttachmentId, {Col("Timestamp")} AS RecordedOnUtc, {Col("Size")}
			FROM {Tbl("CallAttachments")} WHERE {Col("CallId")} = {P}CallId
				AND {Col("IsUnverifiedVoiceRecording")} = {(IsPostgres ? "TRUE" : "1")}
				AND {Col("IsPrivateVoiceRecording")} = {(IsPostgres ? "FALSE" : "0")}
			ORDER BY {Col("CallAttachmentId")}
			""", new { CallId = callId }, token)).ToArray();
	}

	public Task<bool> VerifyHistoricalRecordingAsync(int departmentId, int callId, int attachmentId, CancellationToken token) =>
		WriteAsync(departmentId, async () =>
		{
			if (attachmentId <= 0 || !(await ReadHistoricalRecordingSourcesAsync(departmentId, callId, token))
				.Any(source => source.RecordingCallAttachmentId == attachmentId && source.RecordingSid is { Length: 34 } sid &&
					sid.StartsWith("RE", StringComparison.Ordinal) && sid.Skip(2).All(char.IsAsciiHexDigit)))
				return false;
			return await ExecuteAsync($"""
				UPDATE {Tbl("CallAttachments")} SET {Col("IsPrivateVoiceRecording")} = {(IsPostgres ? "TRUE" : "1")}
				WHERE {Col("CallId")} = {P}CallId AND {Col("CallAttachmentId")} = {P}Id
					AND {Col("IsUnverifiedVoiceRecording")} = {(IsPostgres ? "TRUE" : "1")}
				""", new { CallId = callId, Id = attachmentId }, token) == 1;
		}, token);

	public Task<bool> MergeRecordingCasesAsync(HostedEvidenceMerge merge, CancellationToken token) =>
		WriteAsync(merge.DepartmentId, async () =>
		{
			if (merge.SourceCallId <= 0 || merge.TargetCallId <= 0 || merge.SourceCallId == merge.TargetCallId ||
				await IsDepartmentClosedAsync(merge.DepartmentId, token))
				return false;
			var edges = await ReadMergesAsync(merge.DepartmentId, token);
			var prior = edges.FirstOrDefault(row => row.SourceCallId == merge.SourceCallId);
			if (prior != null)
				return prior.TargetCallId == merge.TargetCallId;
			if (Reachable(edges, merge.TargetCallId, reverse: false).Contains(merge.SourceCallId) ||
				!await OwnsCallAsync(merge.DepartmentId, merge.SourceCallId, token) ||
				!await OwnsCallAsync(merge.DepartmentId, merge.TargetCallId, token))
				return false;

			merge = merge with { MergedOnUtc = DatabaseTimestamp(merge.MergedOnUtc) };
			await HostedEvidenceRetentionJournal.UpdateAsync(merge.DepartmentId, snapshot => snapshot.WithMerge(merge), token);
			await InsertMergeAsync(merge, token);
			return true;
		}, token);

	public async Task<IReadOnlyList<int>> GetRecordingOriginsAsync(int departmentId, int callId, CancellationToken token)
	{
		if (HostedDispatchLanguageConfig.EvidenceRestoreInProgress || await IsDepartmentClosedAsync(departmentId, token))
			return [];
		var edges = await ReadMergesAsync(departmentId, token);
		return Reachable(edges, callId, reverse: true).Order().ToArray();
	}

	public async Task<bool> IsDepartmentClosedAsync(int departmentId, CancellationToken token) =>
		departmentId > 0 && ((await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token))?.ClosedOnUtc != null ||
			await ReadClosureAsync(departmentId, token) != null);

	public async Task<IReadOnlyList<Resgrid.Model.VoiceIntakeSession>> ReadHistoricalRecordingSourcesAsync(int departmentId, int callId, CancellationToken token)
	{
		if (!await HasTableAsync(Closures, token) || (await ReadCaseControlAsync(departmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return [];
		return (await QueryAsync<Resgrid.Model.VoiceIntakeSession>($"""
			SELECT s.{Col("DepartmentId")}, s.{Col("CallId")}, s.{Col("ProviderCallId")}, s.{Col("StartedOn")},
				s.{Col("RecordingSid")}, s.{Col("RecordingDurationSeconds")}, s.{Col("RecordingCallAttachmentId")}
			FROM {Tbl("VoiceIntakeSessions")} s INNER JOIN {Tbl("CallAttachments")} a
				ON a.{Col("CallAttachmentId")} = s.{Col("RecordingCallAttachmentId")} AND a.{Col("CallId")} = s.{Col("CallId")}
			INNER JOIN {Tbl("Calls")} c ON c.{Col("CallId")} = s.{Col("CallId")} AND c.{Col("DepartmentId")} = s.{Col("DepartmentId")}
			WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND s.{Col("CallId")} = {P}CallId AND s.{Col("RecordingSid")} IS NOT NULL
			UNION
			SELECT r.{Col("DepartmentId")}, l.{Col("CallId")}, r.{Col("CallSid")}, l.{Col("StartedOnUtc")}, r.{Col("RecordingSid")},
				r.{Col("DurationSeconds")}, r.{Col("AttachmentId")}
			FROM {Tbl("VoiceCarrierRecordings")} r INNER JOIN {Tbl("VoiceCarrierRecordingLegs")} l
				ON l.{Col("AccountSid")} = r.{Col("AccountSid")} AND l.{Col("CallSid")} = r.{Col("CallSid")} AND l.{Col("DepartmentId")} = r.{Col("DepartmentId")}
			INNER JOIN {Tbl("CallAttachments")} a ON a.{Col("CallAttachmentId")} = r.{Col("AttachmentId")} AND a.{Col("CallId")} = l.{Col("CallId")}
			INNER JOIN {Tbl("Calls")} c ON c.{Col("CallId")} = l.{Col("CallId")} AND c.{Col("DepartmentId")} = l.{Col("DepartmentId")}
			WHERE l.{Col("DepartmentId")} = {P}DepartmentId AND l.{Col("CallId")} = {P}CallId
			""", new { DepartmentId = departmentId, CallId = callId }, token)).ToList();
	}

	public Task SeedRetentionJournalAsync(int departmentId, CancellationToken token) =>
		WriteAsync(departmentId, async () =>
		{
			if (!HostedEvidenceRetentionJournal.Configured)
				throw new InvalidOperationException("Configure the independent recording retention journal before seeding it.");
			var controls = (await QueryAsync<HostedDispatchEvidenceCaseControl>($"""
				SELECT * FROM {Tbl(Controls)} WHERE {Col("DepartmentId")} = {P}DepartmentId
				""", new { DepartmentId = departmentId }, token)).ToArray();
			var merges = await ReadStoredMergesAsync(departmentId, token);
			var closure = await ReadClosureAsync(departmentId, token);
			var carrier = await ReadJournalCarrierReferencesAsync(departmentId, null, token);
			var revocations = await ReadExistingRevocationsAsync(departmentId, token);
			await HostedEvidenceRetentionJournal.UpdateAsync(departmentId, snapshot =>
			{
				foreach (var control in controls)
					snapshot = snapshot.WithControl(control);
				foreach (var merge in merges)
					snapshot = snapshot.WithMerge(merge);
				foreach (var reference in carrier)
					snapshot = snapshot.WithCarrier(reference);
				foreach (var approval in revocations.WithdrawnApprovals)
					snapshot = snapshot.WithApprovalWithdrawal(approval);
				foreach (var delegation in revocations.RevokedDelegations)
					snapshot = snapshot.WithDelegationRevocation(delegation);
				foreach (var withdrawal in revocations.ParticipantWithdrawals)
					snapshot = snapshot.WithParticipantWithdrawal(withdrawal);
				return closure.HasValue ? snapshot with { ClosedOnUtc = snapshot.ClosedOnUtc ?? closure } : snapshot;
			}, token);
			return true;
		}, token);

	public IReadOnlyList<int> GetRecoveryJournalDepartments() => HostedEvidenceRetentionJournal.GetDepartments();

	public bool HasJournalWithdrawalOrClosure(int departmentId, int? sinceRevision = null)
	{
		if (departmentId <= 0 || !HostedEvidenceRetentionJournal.Configured)
			return false;
		var snapshot = HostedEvidenceRetentionJournal.Read(departmentId);
		if (snapshot == null)
			return false;
		if (snapshot.ClosedOnUtc != null)
			return true;
		var withdrawals = snapshot.WithdrawnApprovals ?? [];
		return sinceRevision.HasValue
			? withdrawals.Any(row => row.Revision > sinceRevision.Value)
			: withdrawals.Length > 0;
	}

	public Task<int> ReplayRetentionJournalAsync(int departmentId, CancellationToken token) =>
		WriteAsync(departmentId, async () =>
		{
			if (!HostedDispatchLanguageConfig.EvidenceRestoreInProgress || !HostedEvidenceRetentionJournal.Configured)
				throw new InvalidOperationException("Enable the restore gate and configure the independent recording retention journal before replay.");
			var snapshot = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token)
				?? throw new InvalidOperationException("The requested department has no signed recording retention journal.");
			var applied = 0;
			foreach (var control in snapshot.Controls.OrderBy(row => row.CallId).ThenBy(row => row.Revision))
			{
				if (!await OwnsCallAsync(departmentId, control.CallId, token))
					continue;
				var stored = await ReadStoredCaseControlAsync(departmentId, control.CallId, token);
				if (stored?.Revision == control.Revision && stored != control)
					throw new InvalidOperationException("A restored recording control has a conflicting revision.");
				if ((stored?.Revision ?? 0) < control.Revision)
				{
					applied += await InsertControlAsync(control, token);
				}
				if (control.State == HostedDispatchEvidenceCaseState.Expired && (stored?.Revision ?? 0) <= control.Revision)
					await PurgeExpiredCaseContentsAsync(departmentId, control.CallId, token);
			}
			var existing = await ReadStoredMergesAsync(departmentId, token);
			foreach (var merge in snapshot.Merges)
			{
				var prior = existing.FirstOrDefault(row => row.SourceCallId == merge.SourceCallId);
				if (prior != null && prior.TargetCallId != merge.TargetCallId)
					throw new InvalidOperationException("A restored recording merge has a conflicting target.");
				if (prior == null && await OwnsCallAsync(departmentId, merge.SourceCallId, token) &&
					await OwnsCallAsync(departmentId, merge.TargetCallId, token))
					applied += await InsertMergeAsync(merge, token);
			}
			var expiredCases = snapshot.Controls.Where(row => row.State == HostedDispatchEvidenceCaseState.Expired).Select(row => row.CallId).ToHashSet();
			var withdrawnLegs = (snapshot.ParticipantWithdrawals ?? []).Select(row => row.SubjectKey).ToHashSet(StringComparer.Ordinal);
			foreach (var reference in snapshot.Carrier ?? [])
			{
				if (snapshot.ClosedOnUtc.HasValue || reference.CarrierDeletedOnUtc.HasValue || withdrawnLegs.Contains("carrier/" + reference.CallSid) ||
					reference.CallId is int caseId && expiredCases.Contains(caseId))
					applied += await RestoreCarrierReferenceAsync(reference, token);
			}
			applied += await ReplayRevocationsAsync(snapshot, token);
			if (snapshot.ClosedOnUtc is DateTime closed)
			{
				applied += await InsertClosureAsync(departmentId, closed, token);
				applied += await PurgeClosedDepartmentEvidenceAsync(departmentId, token);
				await HostedEvidenceDepartmentClosure.RecordAsync(UnitOfWork.Connection, UnitOfWork.Transaction, departmentId,
					IsPostgres ? DatabaseTypes.Postgres : DatabaseTypes.SqlServer, token, replay: true);
			}
			// A backup can predate a call or department present in the journal. Keep their IDs retired.
			var highestCaseId = snapshot.Controls.Select(row => row.CallId)
				.Concat(snapshot.Merges.SelectMany(row => new[] { row.SourceCallId, row.TargetCallId }))
				.Concat((snapshot.Carrier ?? []).Where(row => row.CallId.HasValue).Select(row => row.CallId.Value)).DefaultIfEmpty(0).Max();
			await ReserveRestoredIdentityAsync("Calls", "CallId", highestCaseId, token);
			await ReserveRestoredIdentityAsync("Departments", "DepartmentId", departmentId, token);
			return applied;
		}, token, allowDuringRestore: true, requireDepartment: false);

	private Task<IReadOnlyList<HostedEvidenceCarrierReference>> ReadJournalCarrierReferencesAsync(int departmentId, int? callId, CancellationToken token) =>
		HostedEvidenceDepartmentClosure.ReadCarrierReferencesAsync(UnitOfWork.Connection, UnitOfWork.Transaction, departmentId, callId,
			IsPostgres ? DatabaseTypes.Postgres : DatabaseTypes.SqlServer, token);

	private async Task<int> RestoreCarrierReferenceAsync(HostedEvidenceCarrierReference reference, CancellationToken token)
	{
		var values = new
		{
			reference.DepartmentId, reference.AccountSid, reference.CallSid, reference.SessionId, reference.CallId, reference.RecordingSid,
			reference.HostedConsentRevision, reference.HostedApprovalRevision, reference.HostedNumberId,
			StartedOnUtc = DatabaseTimestamp(reference.StartedOnUtc), Now = DatabaseTimestamp(DateTime.UtcNow),
			Deleted = reference.CarrierDeletedOnUtc is DateTime deleted ? DatabaseTimestamp(deleted) : (DateTime?)null
		};
		var legKey = $"{Col("AccountSid")} = {P}AccountSid AND {Col("CallSid")} = {P}CallSid";
		var count = await ExecuteAsync($"""
			INSERT INTO {Tbl(RecordingLegs)} ({Cols("AccountSid", "CallSid", "DepartmentId", "SessionId", "CallId", "StartedOnUtc",
				"HostedConsentRevision", "HostedApprovalRevision", "HostedNumberId", "HostedRecordingSid")})
			SELECT {P}AccountSid, {P}CallSid, {P}DepartmentId, {P}SessionId, {P}CallId, {P}StartedOnUtc,
				{P}HostedConsentRevision, {P}HostedApprovalRevision, {P}HostedNumberId, {P}RecordingSid
			WHERE NOT EXISTS (SELECT 1 FROM {Tbl(RecordingLegs)} WHERE {legKey})
			""", values, token);
		var leg = await GetLegAsync(reference.AccountSid, reference.CallSid, token);
		if (leg.DepartmentId != reference.DepartmentId || leg.SessionId != reference.SessionId ||
			leg.CallId.HasValue && reference.CallId.HasValue && leg.CallId != reference.CallId)
			throw new InvalidOperationException("A restored carrier leg has a conflicting case binding.");
		if (reference.RecordingSid == null)
			return count;

		count += await ExecuteAsync($"""
			INSERT INTO {Tbl(Recordings)} ({Cols("AccountSid", "RecordingSid", "CallSid", "DepartmentId", "State", "NextAttemptOnUtc", "CarrierDeletedOnUtc")})
			SELECT {P}AccountSid, {P}RecordingSid, {P}CallSid, {P}DepartmentId, {(int)VoiceCarrierRecordingState.Available}, {P}Now, {P}Deleted
			WHERE NOT EXISTS (SELECT 1 FROM {Tbl(Recordings)} WHERE {Col("AccountSid")} = {P}AccountSid AND {Col("RecordingSid")} = {P}RecordingSid)
			""", values, token);
		if (await ReadRecordingAsync(reference.AccountSid, reference.RecordingSid, reference.CallSid, reference.DepartmentId, token) == null)
			throw new InvalidOperationException("A restored carrier recording has a conflicting leg binding.");
		if (reference.CarrierDeletedOnUtc.HasValue)
			await ExecuteAsync($"""
				UPDATE {Tbl(Recordings)} SET {Col("CarrierDeletedOnUtc")} = COALESCE({Col("CarrierDeletedOnUtc")}, {P}Deleted),
					{Col("Lease")} = NULL WHERE {RecordingKey}
				""", values, token);
		return count;
	}

	private Task<int> ReserveRestoredIdentityAsync(string table, string column, int floor, CancellationToken token)
	{
		if (floor <= 0)
			return Task.FromResult(0);
		var relation = Tbl(table);
		var sql = IsPostgres ? $"""
			WITH sequence_name AS (SELECT pg_get_serial_sequence('{relation}', '{Col(column)}')::regclass AS seq)
			SELECT setval(seq, GREATEST({P}Floor, nextval(seq), COALESCE((SELECT MAX({Col(column)}) FROM {relation}), 0)), true)
			FROM sequence_name WHERE seq IS NOT NULL
			""" : $"""
			IF COLUMNPROPERTY(OBJECT_ID('{relation}'), '{column}', 'IsIdentity') = 1
				AND IDENT_CURRENT('{relation}') < {P}Floor
			BEGIN
				DECLARE @IdentityFloor bigint = CASE WHEN (SELECT MAX({Col(column)}) FROM {relation}) > {P}Floor
					THEN (SELECT MAX({Col(column)}) FROM {relation}) ELSE CONVERT(bigint, {P}Floor) + 1 END;
				DBCC CHECKIDENT ('{relation}', RESEED, @IdentityFloor) WITH NO_INFOMSGS;
			END
			""";
		return ExecuteAsync(sql, new { Floor = floor }, token);
	}

	private async Task<bool> HasRecordingFamilyHoldAsync(int departmentId, int callId, CancellationToken token)
	{
		foreach (var id in await RecordingFamilyAsync(departmentId, callId, token))
			if ((await ReadCaseControlAsync(departmentId, id, token))?.State == HostedDispatchEvidenceCaseState.Held)
				return true;
		return false;
	}

	private async Task<bool> HasOpenRecordingFamilyCallAsync(int departmentId, int callId, CancellationToken token)
	{
		foreach (var id in await RecordingFamilyAsync(departmentId, callId, token))
			if (id != callId && await ScalarAsync<int>($"""
				SELECT COUNT(*) FROM {Tbl("Calls")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId
					AND c.{Col("CallId")} = {P}Id AND NOT {ClosedCall("c")}
				""", new { DepartmentId = departmentId, Id = id }, token) != 0)
				return true;
		return false;
	}

	private async Task<HashSet<int>> RecordingFamilyAsync(int departmentId, int callId, CancellationToken token)
	{
		var edges = await ReadMergesAsync(departmentId, token);
		var family = new HashSet<int> { callId };
		var pending = new Queue<int>();
		pending.Enqueue(callId);
		while (pending.TryDequeue(out var current))
			foreach (var edge in edges.Where(row => row.SourceCallId == current || row.TargetCallId == current))
			{
				var relative = edge.SourceCallId == current ? edge.TargetCallId : edge.SourceCallId;
				if (family.Add(relative))
					pending.Enqueue(relative);
			}
		return family;
	}

	private async Task<HostedEvidenceMerge[]> ReadMergesAsync(int departmentId, CancellationToken token)
	{
		var stored = await ReadStoredMergesAsync(departmentId, token);
		var journal = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token);
		foreach (var merge in journal?.Merges ?? [])
		{
			var prior = stored.FirstOrDefault(row => row.SourceCallId == merge.SourceCallId);
			if (prior == null)
			{
				if (await OwnsCallAsync(departmentId, merge.SourceCallId, token) && await OwnsCallAsync(departmentId, merge.TargetCallId, token))
					stored = [.. stored, merge];
			}
			else if (prior.TargetCallId != merge.TargetCallId)
				throw new InvalidOperationException("Recording case links disagree with the retention journal.");
		}
		return stored;
	}

	private async Task<HostedEvidenceMerge[]> ReadStoredMergesAsync(int departmentId, CancellationToken token) =>
		await HasTableAsync(Merges, token) ? (await QueryAsync<HostedEvidenceMerge>($"""
			SELECT * FROM {Tbl(Merges)} WHERE {Col("DepartmentId")} = {P}DepartmentId
			""", new { DepartmentId = departmentId }, token)).ToArray() : [];

	private Task<int> InsertMergeAsync(HostedEvidenceMerge merge, CancellationToken token) => ExecuteAsync($"""
		INSERT INTO {Tbl(Merges)} ({Cols("DepartmentId", "SourceCallId", "TargetCallId", "MergedOnUtc")})
		VALUES ({P}DepartmentId, {P}SourceCallId, {P}TargetCallId, {P}MergedOnUtc)
		""", merge with { MergedOnUtc = DatabaseTimestamp(merge.MergedOnUtc) }, token);

	private async Task<DateTime?> ReadClosureAsync(int departmentId, CancellationToken token) =>
		await HasTableAsync(Closures, token) ? await ScalarAsync<DateTime?>($"""
		SELECT {Col("ClosedOnUtc")} FROM {Tbl(Closures)} WHERE {Col("DepartmentId")} = {P}DepartmentId
		""", new { DepartmentId = departmentId }, token) : null;

	private Task<int> InsertClosureAsync(int departmentId, DateTime closed, CancellationToken token) => ExecuteAsync($"""
		INSERT INTO {Tbl(Closures)} ({Cols("DepartmentId", "ClosedOnUtc")})
		SELECT {P}DepartmentId, {P}Closed
		WHERE NOT EXISTS (SELECT 1 FROM {Tbl(Closures)} WHERE {Col("DepartmentId")} = {P}DepartmentId)
		""", new { DepartmentId = departmentId, Closed = DatabaseTimestamp(closed) }, token);

	private async Task<bool> OwnsCallAsync(int departmentId, int callId, CancellationToken token) => await ScalarAsync<int>($"""
		SELECT COUNT(*) FROM {Tbl("Calls")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId
		""", new { DepartmentId = departmentId, CallId = callId }, token) == 1;

	private static HashSet<int> Reachable(HostedEvidenceMerge[] merges, int callId, bool reverse)
	{
		var index = merges.ToLookup(row => reverse ? row.TargetCallId : row.SourceCallId,
			row => reverse ? row.SourceCallId : row.TargetCallId);
		var visited = new HashSet<int> { callId };
		var pending = new Queue<int>();
		pending.Enqueue(callId);
		while (pending.TryDequeue(out var next))
			foreach (var related in index[next])
				if (visited.Add(related))
					pending.Enqueue(related);
		return visited;
	}

	private Task<int> DeletePrivateVoiceFilesAsync(int departmentId, int? callId, CancellationToken token) =>
		ExecuteAsync($"""
			DELETE FROM {Tbl("CallAttachments")} WHERE {Col("IsPrivateVoiceRecording")} = {(IsPostgres ? "TRUE" : "1")}
				AND {Col("CallId")} IN (SELECT {Col("CallId")} FROM {Tbl("Calls")} WHERE {Col("DepartmentId")} = {P}DepartmentId
					AND ({P}CallId IS NULL OR {Col("CallId")} = {P}CallId))
			""", new { DepartmentId = departmentId, CallId = callId }, token);

	private async Task<int> PurgeClosedDepartmentEvidenceAsync(int departmentId, CancellationToken token)
	{
		var key = $"{Col("DepartmentId")} = {P}DepartmentId";
		var values = new { DepartmentId = departmentId };
		await ExecuteAsync($"DELETE FROM {Tbl("HostedDispatchMediaRuns")} WHERE {key}", values, token);
		await ExecuteAsync($"DELETE FROM {Tbl("HostedDispatchLanguageApprovals")} WHERE {key}", values, token);
		await ExecuteAsync($"DELETE FROM {Tbl(Interactions)} WHERE {key}", values, token);
		await ExecuteAsync($"DELETE FROM {Tbl("VoiceIntakeSessions")} WHERE {key}", values, token);
		await ExecuteAsync($"DELETE FROM {Tbl("HostedDispatchLanguageDelegations")} WHERE {key}", values, token);
		return await ExecuteAsync($"DELETE FROM {Tbl(Table)} WHERE {key}", values, token);
	}
}
