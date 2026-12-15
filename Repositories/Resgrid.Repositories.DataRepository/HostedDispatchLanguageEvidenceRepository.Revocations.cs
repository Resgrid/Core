using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class HostedDispatchLanguageEvidenceRepository
{
	private const string ParticipantWithdrawals = "HostedDispatchParticipantWithdrawals";
	private const string ApprovalRecords = "HostedDispatchLanguageApprovals";
	private const string DelegationRecords = "HostedDispatchLanguageDelegations";

	public async Task<DateTime?> ReadParticipantWithdrawalAsync(int departmentId, string subjectKey, CancellationToken token)
	{
		var journal = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token);
		foreach (var row in journal?.ParticipantWithdrawals ?? [])
			if (row.SubjectKey == subjectKey)
				return row.WithdrawnOnUtc;
		if (!await HasTableAsync(ParticipantWithdrawals, token))
			return null;
		return await ScalarAsync<DateTime?>($"""
			SELECT {Col("WithdrawnOnUtc")} FROM {Tbl(ParticipantWithdrawals)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey
			""", new { DepartmentId = departmentId, SubjectKey = subjectKey }, token);
	}

	private async Task RecordParticipantWithdrawalAsync(int departmentId, string subjectKey, DateTime withdrawn, CancellationToken token)
	{
		var row = new HostedEvidenceParticipantWithdrawal(departmentId, subjectKey, withdrawn);
		await HostedEvidenceRetentionJournal.UpdateAsync(departmentId, snapshot => snapshot.WithParticipantWithdrawal(row), token);
		await InsertParticipantWithdrawalAsync(row, token);
	}

	private Task<int> InsertParticipantWithdrawalAsync(HostedEvidenceParticipantWithdrawal row, CancellationToken token) => ExecuteAsync($"""
		INSERT INTO {Tbl(ParticipantWithdrawals)} ({Cols("DepartmentId", "SubjectKey", "WithdrawnOnUtc")})
		SELECT {P}DepartmentId, {P}SubjectKey, {P}WithdrawnOnUtc
		WHERE NOT EXISTS (SELECT 1 FROM {Tbl(ParticipantWithdrawals)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey)
		""", row with { WithdrawnOnUtc = DatabaseTimestamp(row.WithdrawnOnUtc) }, token);

	private async Task<HostedEvidenceJournalSnapshot> ReadExistingRevocationsAsync(int departmentId, CancellationToken token)
	{
		var values = new { DepartmentId = departmentId };
		var approvals = new List<HostedDispatchLanguageApprovalRow>();
		var participants = new List<HostedEvidenceParticipantWithdrawal>();
		var delegates = (await QueryAsync<HostedDispatchLanguageDelegation>($"""
			SELECT {Cols("DepartmentId", "DepartmentMemberId", "Revision", "Active", "GrantedBy", "RecordedOnUtc")}
			FROM {Tbl(DelegationRecords)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Active")} = {(IsPostgres ? "FALSE" : "0")}
			""", values, token)).ToArray();
		if (await HasTableAsync(ParticipantWithdrawals, token))
			participants.AddRange(await QueryAsync<HostedEvidenceParticipantWithdrawal>($"""
				SELECT {Cols("DepartmentId", "SubjectKey", "WithdrawnOnUtc")} FROM {Tbl(ParticipantWithdrawals)}
				WHERE {Col("DepartmentId")} = {P}DepartmentId
				""", values, token));
		if (await HasTableAsync("AuditLogs", token))
			approvals.AddRange(await QueryAsync<HostedDispatchLanguageApprovalRow>($"""
				SELECT p.{Col("DepartmentId")}, p.{Col("Revision")}, p.{Col("DecisionId")}, p.{Col("Evidence")}
				FROM {Tbl(ApprovalRecords)} p WHERE p.{Col("DepartmentId")} = {P}DepartmentId AND EXISTS (
					SELECT 1 FROM {Tbl("AuditLogs")} a WHERE a.{Col("DepartmentId")} = p.{Col("DepartmentId")}
						AND a.{Col("ObjectId")} = p.{Col("DecisionId")} AND a.{Col("Message")} = 'Withdrew language processing approval')
				""", values, token));

		var stopped = await QueryAsync<HostedEvidenceParticipantWithdrawal>($"""
			SELECT {Col("DepartmentId")}, CONCAT('carrier/', {Col("CallSid")}) AS SubjectKey,
				{Col("ConsentWithdrawnOnUtc")} AS WithdrawnOnUtc FROM {Tbl(RecordingLegs)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ConsentWithdrawnOnUtc")} IS NOT NULL
			""", values, token);
		participants.AddRange(stopped);

		if (_journalEncryption != null)
		{
			// Migrations before participant withdrawal markers stored the choice in a sealed receipt.
			var latest = await QueryAsync<HostedDispatchLanguageEvidenceRow>($"""
				SELECT e.{Col("DepartmentId")}, e.{Col("SubjectKey")}, e.{Col("Revision")}, e.{Col("Evidence")}
				FROM {Tbl(Table)} e
				WHERE e.{Col("DepartmentId")} = {P}DepartmentId AND (e.{Col("SubjectKey")} LIKE 'voice/%' OR e.{Col("SubjectKey")} LIKE 'reporter/%')
					AND NOT EXISTS (SELECT 1 FROM {Tbl(Table)} newer WHERE newer.{Col("DepartmentId")} = e.{Col("DepartmentId")}
						AND newer.{Col("SubjectKey")} = e.{Col("SubjectKey")} AND newer.{Col("Revision")} > e.{Col("Revision")})
				""", values, token);
			foreach (var row in latest)
			{
				var plaintext = _journalEncryption.Decrypt(row.Evidence);
				var start = plaintext?.IndexOf('{') ?? -1;
				if (start < 0)
					throw new InvalidOperationException("A historical consent receipt could not be read for seeding.");
				using var receipt = JsonDocument.Parse(plaintext[start..]);
				var fields = receipt.RootElement;
				var kind = fields.TryGetProperty("Kind", out var choice) && choice.ValueKind == JsonValueKind.Number ? choice.GetInt32() : -1;
				var step = fields.TryGetProperty("Step", out var phase) && phase.ValueKind == JsonValueKind.Number ? phase.GetInt32() : -1;
				var voice = row.SubjectKey.StartsWith("voice/", StringComparison.Ordinal);
				var optedOut = voice ? step == (int)Resgrid.Model.HostedVoiceStep.OriginalOnly : kind == 4;
				if (optedOut)
					participants.Add(new(departmentId, row.SubjectKey, ReadTime(fields, voice ? "RecordedOnUtc" : "WhenUtc") ?? DateTime.UtcNow));
				if (voice && ReadTime(fields, "CarrierWithdrawalRequestedOnUtc") is DateTime withdrawn)
					participants.Add(new(departmentId, "carrier/" + row.SubjectKey["voice/".Length..], withdrawn));
			}
		}
		return new(departmentId, [], [], null, WithdrawnApprovals: approvals.ToArray(),
			RevokedDelegations: delegates, ParticipantWithdrawals: participants.ToArray());
	}

	private static DateTime? ReadTime(JsonElement receipt, string property) =>
		receipt.TryGetProperty(property, out var date) && date.ValueKind == JsonValueKind.String && date.TryGetDateTimeOffset(out var at)
			? at.UtcDateTime : null;

	private async Task<int> ReplayRevocationsAsync(HostedEvidenceJournalSnapshot snapshot, CancellationToken token)
	{
		var count = 0;
		foreach (var row in snapshot.ParticipantWithdrawals ?? [])
		{
			if (!row.SubjectKey.StartsWith("smsStop/", StringComparison.Ordinal))
				continue;
			count += await InsertParticipantWithdrawalAsync(row, token);
			await ExecuteAsync($"""
				UPDATE {Tbl("IntakeConversations")} SET {Col("OptedOut")} = {(IsPostgres ? "TRUE" : "1")},
					{Col("State")} = {(int)IntakeConversationStates.Closed}, {Col("ClosedOn")} = COALESCE({Col("ClosedOn")}, {P}Withdrawn),
					{Col("CloseReason")} = COALESCE({Col("CloseReason")}, 'Reporter opt-out')
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IntakeConversationId")} = {P}Thread
				""", new { row.DepartmentId, Thread = row.SubjectKey["smsStop/".Length..], Withdrawn = DatabaseTimestamp(row.WithdrawnOnUtc) }, token);
		}
		if (snapshot.ClosedOnUtc.HasValue)
			return count;
		foreach (var row in snapshot.WithdrawnApprovals ?? [])
		{
			var key = $"{Col("DepartmentId")} = {P}DepartmentId AND {Col("Revision")} = {P}Revision";
			var prior = await ScalarAsync<string>($"SELECT {Col("Evidence")} FROM {Tbl(ApprovalRecords)} WHERE {key}", row, token);
			if (prior != null && prior != row.Evidence)
				throw new InvalidOperationException("A restored approval conflicts with a journaled withdrawal.");
			if (prior == null)
				count += await ExecuteAsync($"""
					INSERT INTO {Tbl(ApprovalRecords)} ({Cols("DepartmentId", "Revision", "DecisionId", "Evidence")})
					VALUES ({P}DepartmentId, {P}Revision, {P}DecisionId, {P}Evidence)
					""", row, token);
		}
		foreach (var row in snapshot.RevokedDelegations ?? [])
		{
			var values = row with { RecordedOnUtc = DatabaseTimestamp(row.RecordedOnUtc) };
			var key = $"{Col("DepartmentId")} = {P}DepartmentId AND {Col("DepartmentMemberId")} = {P}DepartmentMemberId AND {Col("Revision")} = {P}Revision";
			var active = await ScalarAsync<bool?>($"SELECT {Col("Active")} FROM {Tbl(DelegationRecords)} WHERE {key}", values, token);
			if (active == true)
				throw new InvalidOperationException("A restored delegation conflicts with a journaled revocation.");
			if (!active.HasValue)
				count += await ExecuteAsync($"""
					INSERT INTO {Tbl(DelegationRecords)} ({Cols("DepartmentId", "DepartmentMemberId", "Revision", "Active", "GrantedBy", "RecordedOnUtc")})
					VALUES ({P}DepartmentId, {P}DepartmentMemberId, {P}Revision, {P}Active, {P}GrantedBy, {P}RecordedOnUtc)
					""", values, token);
		}
		foreach (var row in snapshot.ParticipantWithdrawals ?? [])
		{
			if (row.SubjectKey.StartsWith("smsStop/", StringComparison.Ordinal))
				continue;
			count += await InsertParticipantWithdrawalAsync(row, token);
			if (!row.SubjectKey.StartsWith("carrier/", StringComparison.Ordinal))
				continue;
			await ExecuteAsync($"""
				UPDATE {Tbl(RecordingLegs)} SET {Col("ConsentWithdrawnOnUtc")} = COALESCE({Col("ConsentWithdrawnOnUtc")}, {P}Withdrawn),
					{Col("ControlDueOnUtc")} = {P}Withdrawn
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallSid")} = {P}CallSid
					AND {Col("HostedConsentRevision")} IS NOT NULL AND {Col("CaptureEndedOnUtc")} IS NULL
				""", new { row.DepartmentId, CallSid = row.SubjectKey["carrier/".Length..], Withdrawn = DatabaseTimestamp(row.WithdrawnOnUtc) }, token);
		}
		return count;
	}
}
