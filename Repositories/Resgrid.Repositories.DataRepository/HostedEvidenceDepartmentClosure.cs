using System;
using System.Data.Common;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using CommandDefinition = Dapper.CommandDefinition;
using Resgrid.Config;
using Resgrid.Model;

namespace Resgrid.Repositories.DataRepository;

internal static class HostedEvidenceDepartmentClosure
{
	internal static async Task RecordAsync(DbConnection connection, DbTransaction transaction, int departmentId, DatabaseTypes type, CancellationToken token, bool replay = false)
	{
		DepartmentCleanupCommands.RequireTransaction(connection, transaction, departmentId, "Hosted recording");
		const string legs = "VoiceCarrierRecordingLegs";
		const string recordings = "VoiceCarrierRecordings";
		var closures = HostedDispatchLanguageEvidenceRepository.Closures;
		if (!await DepartmentCleanupCommands.ExistsAsync(connection, transaction, type, closures, token))
			return;

		string Q(string name) => DepartmentCleanupCommands.Q(type, name);
		var now = DateTime.UtcNow;
		var values = new { DepartmentId = departmentId, Now = type == DatabaseTypes.Postgres ? DateTime.SpecifyKind(now, DateTimeKind.Unspecified) : now };
		CommandDefinition Statement(string sql) => new(sql, values, transaction, cancellationToken: token);
		var hasEvidence = await connection.ExecuteScalarAsync<int>(Statement($"""
			SELECT CASE WHEN EXISTS (SELECT 1 FROM {Q(legs)} WHERE {Q("DepartmentId")} = @DepartmentId)
				OR EXISTS (SELECT 1 FROM {Q("HostedDispatchLanguageEvidence")} WHERE {Q("DepartmentId")} = @DepartmentId)
				OR EXISTS (SELECT 1 FROM {Q("HostedDispatchEvidenceControls")} WHERE {Q("DepartmentId")} = @DepartmentId)
				OR EXISTS (SELECT 1 FROM {Q("HostedDispatchLanguageApprovals")} WHERE {Q("DepartmentId")} = @DepartmentId)
				OR EXISTS (SELECT 1 FROM {Q("CallAttachments")} a JOIN {Q("Calls")} c ON c.{Q("CallId")} = a.{Q("CallId")}
					WHERE c.{Q("DepartmentId")} = @DepartmentId
						AND (a.{Q("IsPrivateVoiceRecording")} = {(type == DatabaseTypes.Postgres ? "TRUE" : "1")}
							OR a.{Q("IsUnverifiedVoiceRecording")} = {(type == DatabaseTypes.Postgres ? "TRUE" : "1")}))
			THEN 1 ELSE 0 END
			"""));
		if (hasEvidence == 0)
			return;
		if (HostedDispatchLanguageConfig.EvidenceRestoreInProgress && !replay)
			throw new DepartmentDeletionDeferredException("Hosted recording retention replay is in progress.");

		if (!replay && HostedEvidenceRetentionJournal.Configured)
		{
			var references = await ReadCarrierReferencesAsync(connection, transaction, departmentId, null, type, token);
			await HostedEvidenceRetentionJournal.UpdateAsync(departmentId, snapshot =>
			{
				foreach (var reference in references)
					snapshot = snapshot.WithCarrier(reference);
				return snapshot with { ClosedOnUtc = snapshot.ClosedOnUtc ?? now };
			}, token);
		}
		await connection.ExecuteAsync(Statement($"""
			INSERT INTO {Q(closures)} ({Q("DepartmentId")}, {Q("ClosedOnUtc")})
			SELECT @DepartmentId, @Now
			WHERE NOT EXISTS (SELECT 1 FROM {Q(closures)} WHERE {Q("DepartmentId")} = @DepartmentId)
			"""));
		await connection.ExecuteAsync(Statement($"""
			UPDATE {Q(recordings)} SET {Q("NextAttemptOnUtc")} = @Now, {Q("Lease")} = NULL,
				{Q("AttachmentId")} = NULL, {Q("Sha256")} = NULL, {Q("ArchiveChunks")} = NULL
			WHERE {Q("DepartmentId")} = @DepartmentId
			"""));
		await connection.ExecuteAsync(Statement($"""
			UPDATE {Q(legs)} SET {Q("AlertDueOnUtc")} = NULL, {Q("ControlDueOnUtc")} = NULL
			WHERE {Q("DepartmentId")} = @DepartmentId
			"""));
		var marked = type == DatabaseTypes.Postgres ? "TRUE" : "1";
		await connection.ExecuteAsync(Statement($"""
			DELETE FROM {Q("CallAttachments")}
			WHERE ({Q("IsPrivateVoiceRecording")} = {marked} OR {Q("IsUnverifiedVoiceRecording")} = {marked})
				AND {Q("CallId")} IN (SELECT {Q("CallId")} FROM {Q("Calls")} WHERE {Q("DepartmentId")} = @DepartmentId)
			"""));
		// Keep callback identities and deletion markers. A delayed callback cannot revive a confirmed deletion.
		// Legs without a carrier SID may still receive a delayed authenticated callback.
	}
	internal static async Task<IReadOnlyList<HostedEvidenceCarrierReference>> ReadCarrierReferencesAsync(DbConnection connection,
		DbTransaction transaction, int departmentId, int? callId, DatabaseTypes type, CancellationToken token)
	{
		string Q(string name) => DepartmentCleanupCommands.Q(type, name);
		return (await connection.QueryAsync<HostedEvidenceCarrierReference>(new CommandDefinition($"""
			SELECT l.{Q("DepartmentId")}, l.{Q("AccountSid")}, l.{Q("CallSid")}, l.{Q("SessionId")}, l.{Q("CallId")},
				l.{Q("StartedOnUtc")}, COALESCE(r.{Q("RecordingSid")}, l.{Q("HostedRecordingSid")}) AS RecordingSid, r.{Q("CarrierDeletedOnUtc")},
				l.{Q("HostedConsentRevision")}, l.{Q("HostedApprovalRevision")}, l.{Q("HostedNumberId")}
			FROM {Q("VoiceCarrierRecordingLegs")} l LEFT JOIN {Q("VoiceCarrierRecordings")} r
				ON l.{Q("DepartmentId")} = r.{Q("DepartmentId")} AND l.{Q("AccountSid")} = r.{Q("AccountSid")} AND l.{Q("CallSid")} = r.{Q("CallSid")}
			WHERE l.{Q("DepartmentId")} = @DepartmentId AND (@CallId IS NULL OR l.{Q("CallId")} = @CallId)
			""", new { DepartmentId = departmentId, CallId = callId }, transaction, cancellationToken: token))).ToArray();
	}

}
