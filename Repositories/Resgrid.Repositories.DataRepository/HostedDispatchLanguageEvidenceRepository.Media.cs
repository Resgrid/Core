using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class HostedDispatchLanguageEvidenceRepository
{
	private const string Media = "HostedDispatchMediaRuns";
	// The carrier listeners checkpoint every two seconds. Twelve seconds allows a short stall but bounds a crashed replica's slot.
	private const int VoiceLeaseSeconds = 12;
	private string MediaUtc => IsPostgres ? "(clock_timestamp() AT TIME ZONE 'UTC')" : "SYSUTCDATETIME()";
	private string MediaLease => IsPostgres ? $"{MediaUtc} + interval '{VoiceLeaseSeconds} seconds'" : $"DATEADD(second, {VoiceLeaseSeconds}, {MediaUtc})";

	public Task<bool> TryStartVoiceMediaAsync(HostedVoiceMediaStart stream, CancellationToken token) => WriteAsync(stream.DepartmentId, async () =>
	{
		if ((await LatestAsync(stream.DepartmentId, stream.AuthorizationSubject, token))?.Revision != stream.AuthorizationRevision)
			return false;
		var call = await BoundCallAsync(stream.DepartmentId, stream.InteractionKey, token);
		if (call.HasValue && (await ReadCaseControlAsync(stream.DepartmentId, call.Value, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return false;

		// The same department transaction serializes the count and insert across all web hosts and with evidence purge.
		var active = await ScalarAsync<int>($"""
			SELECT COUNT(*) FROM {Tbl(Media)} WHERE {Col("DepartmentId")} = {P}DepartmentId
				AND {Col("EndedOnUtc")} IS NULL AND {Col("LeaseUntilUtc")} > {MediaUtc}
			""", new { stream.DepartmentId }, token);
		var allowed = active < Math.Clamp(HostedDispatchLanguageConfig.VoiceMediaStreamsPerDepartment, 0, 16);
		var stored = await ExecuteAsync($"""
			INSERT INTO {Tbl(Media)} ({Cols("DepartmentId", "RunId", "InteractionKey", "Kind", "SessionId", "QuestionIndex", "QuestionAttempt",
				"StartedOnUtc", "ObservedOnUtc", "LeaseUntilUtc", "EndedOnUtc", "EndReason")})
			SELECT {P}DepartmentId, {P}RunId, {P}InteractionKey, {P}Kind, {P}SessionId, {P}QuestionIndex, {P}QuestionAttempt,
				{MediaUtc}, {MediaUtc}, {MediaLease}, CASE WHEN {P}EndReason IS NOT NULL THEN {MediaUtc} ELSE NULL END, {P}EndReason
			WHERE {P}ApprovalRevision = (SELECT MAX({Col("Revision")}) FROM {Tbl("HostedDispatchLanguageApprovals")} WHERE {Col("DepartmentId")} = {P}DepartmentId)
				AND NOT EXISTS (SELECT 1 FROM {Tbl(Media)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RunId")} = {P}RunId)
			""", new
			{
				stream.DepartmentId, stream.RunId, stream.InteractionKey, Kind = (int)stream.Kind, stream.SessionId, stream.QuestionIndex,
				stream.QuestionAttempt, stream.ApprovalRevision, EndReason = allowed ? (int?)null : (int)HostedVoiceMediaEnd.CapacityLimit
			}, token);
		return stored == 1 && allowed;
	}, token);

	public Task<bool> CheckpointVoiceMediaAsync(int departmentId, string runId, HostedVoiceMediaProgress progress, CancellationToken token) =>
		// Admission and renewal must share the lock. An uncommitted renewal must not be counted as an expired slot.
		WriteAsync(departmentId, async () => await WriteVoiceMediaProgressAsync(departmentId, runId, progress, null, token) == 1, token);

	public Task EndVoiceMediaAsync(int departmentId, string runId, HostedVoiceMediaProgress progress, HostedVoiceMediaEnd reason, CancellationToken token) =>
		WriteVoiceMediaProgressAsync(departmentId, runId, progress, reason, token);

	private Task<int> WriteVoiceMediaProgressAsync(int departmentId, string runId, HostedVoiceMediaProgress progress, HostedVoiceMediaEnd? reason,
		CancellationToken token) => ExecuteAsync($"""
			UPDATE {Tbl(Media)} SET {Col("ObservedOnUtc")} = {MediaUtc}, {Col("LeaseUntilUtc")} = {MediaLease},
				{Col("ReceivedBytes")} = {P}ReceivedBytes, {Col("StoredBytes")} = {P}StoredBytes, {Col("LastChunk")} = {P}LastChunk,
				{Col("ObservedChunk")} = {P}ObservedChunk, {Col("EndedOnUtc")} = CASE WHEN {P}Reason IS NULL THEN NULL ELSE {MediaUtc} END,
				{Col("EndReason")} = {P}Reason
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RunId")} = {P}RunId
				AND {Col("EndedOnUtc")} IS NULL AND {Col("LeaseUntilUtc")} > {MediaUtc}
				AND {Col("ReceivedBytes")} <= {P}ReceivedBytes AND {Col("StoredBytes")} <= {P}StoredBytes AND {Col("LastChunk")} <= {P}LastChunk
			""", new { DepartmentId = departmentId, RunId = runId, progress.ReceivedBytes, progress.StoredBytes,
				progress.LastChunk, progress.ObservedChunk, Reason = (int?)reason }, token);

	public async Task<IReadOnlyList<HostedVoiceMediaCoverage>> ReadVoiceMediaAsync(int departmentId, int callId, CancellationToken token) =>
		(await QueryAsync<HostedVoiceMediaCoverage>($"""
			SELECT m.{Col("RunId")}, m.{Col("InteractionKey")}, m.{Col("Kind")}, m.{Col("SessionId")}, m.{Col("QuestionIndex")}, m.{Col("QuestionAttempt")},
				m.{Col("StartedOnUtc")}, m.{Col("ObservedOnUtc")}, m.{Col("ReceivedBytes")}, m.{Col("StoredBytes")}, m.{Col("LastChunk")}, m.{Col("ObservedChunk")},
				COALESCE(m.{Col("EndedOnUtc")}, CASE WHEN m.{Col("LeaseUntilUtc")} <= {MediaUtc} THEN m.{Col("LeaseUntilUtc")} END) AS {Col("EndedOnUtc")},
				COALESCE(m.{Col("EndReason")}, CASE WHEN m.{Col("LeaseUntilUtc")} <= {MediaUtc} THEN {(int)HostedVoiceMediaEnd.LeaseExpired} END) AS {Col("EndReason")}
			FROM {Tbl(Media)} m INNER JOIN {Tbl(Interactions)} i ON i.{Col("DepartmentId")} = m.{Col("DepartmentId")} AND i.{Col("InteractionKey")} = m.{Col("InteractionKey")}
			WHERE i.{Col("DepartmentId")} = {P}DepartmentId AND i.{Col("CallId")} = {P}CallId
			ORDER BY m.{Col("StartedOnUtc")}, m.{Col("RunId")}
			""", new { DepartmentId = departmentId, CallId = callId }, token)).ToArray();

	public async Task<bool?> IsVoiceMediaActiveAsync(int departmentId, string runId, CancellationToken token)
	{
		var state = await ScalarAsync<int?>($"""
			SELECT CASE WHEN {Col("EndedOnUtc")} IS NULL AND {Col("LeaseUntilUtc")} > {MediaUtc} THEN 1 ELSE 0 END
			FROM {Tbl(Media)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RunId")} = {P}RunId
			""", new { DepartmentId = departmentId, RunId = runId }, token);
		return state.HasValue ? state == 1 : null;
	}

	private Task DeleteVoiceMediaForCaseAsync(int departmentId, int callId, CancellationToken token) => ExecuteAsync($"""
		DELETE FROM {Tbl(Media)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("InteractionKey")} IN (
			SELECT {Col("InteractionKey")} FROM {Tbl(Interactions)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId)
		""", new { DepartmentId = departmentId, CallId = callId }, token);
}
