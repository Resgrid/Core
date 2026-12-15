using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Repositories;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class HostedDispatchLanguageEvidenceRepository
{
	public Task<bool> TryAuthorizeHostedLegAsync(VoiceCarrierRecordingLeg leg, CancellationToken token) =>
		WriteAsync(leg.DepartmentId, async () =>
		{
			if (await IsDepartmentClosedAsync(leg.DepartmentId, token) ||
				await ReadParticipantWithdrawalAsync(leg.DepartmentId, "carrier/" + leg.CallSid, token) != null)
				return false;
			var values = new
			{
				leg.AccountSid, leg.CallSid, leg.DepartmentId, leg.SessionId, leg.HostedConsentRevision,
				leg.HostedApprovalRevision, leg.HostedNumberId, Subject = "voice/" + leg.CallSid,
				Started = DatabaseTimestamp(leg.StartedOnUtc), ControlDue = DatabaseTimestamp(leg.ControlDueOnUtc.Value),
				AlertDue = DatabaseTimestamp(leg.AlertDueOnUtc.Value), Expiry = DatabaseTimestamp(leg.CarrierExpiryOnUtc.Value)
			};
			var lockHint = IsPostgres ? "" : "WITH (UPDLOCK,HOLDLOCK)";
			var conflict = IsPostgres ? $"ON CONFLICT ({Cols("AccountSid", "CallSid")}) DO NOTHING" : "";
			return await ExecuteAsync($"""
				INSERT INTO {Tbl(RecordingLegs)} ({Cols("AccountSid", "CallSid", "DepartmentId", "SessionId", "StartedOnUtc",
					"HostedConsentRevision", "HostedApprovalRevision", "HostedNumberId", "ControlDueOnUtc", "AlertDueOnUtc", "CarrierExpiryOnUtc")})
				SELECT {P}AccountSid, {P}CallSid, {P}DepartmentId, {P}SessionId, {P}Started, {P}HostedConsentRevision,
					{P}HostedApprovalRevision, {P}HostedNumberId, {P}ControlDue, {P}AlertDue, {P}Expiry
				WHERE {P}HostedConsentRevision = (
					SELECT MAX({Col("Revision")}) FROM {Tbl(Table)}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}Subject)
					AND {P}HostedApprovalRevision = (SELECT MAX({Col("Revision")}) FROM {Tbl("HostedDispatchLanguageApprovals")}
						WHERE {Col("DepartmentId")} = {P}DepartmentId)
					AND NOT EXISTS (SELECT 1 FROM {Tbl(RecordingLegs)} {lockHint}
						WHERE {Col("AccountSid")} = {P}AccountSid AND {Col("CallSid")} = {P}CallSid)
				{conflict}
				""", values, token) == 1;
		}, token);

	public Task<VoiceCarrierRecordingLeg> WithdrawAsync(VoiceCarrierRecordingLeg leg, DateTime now, string actor, CancellationToken token) =>
		WriteAsync(leg.DepartmentId, async () =>
		{
			var changed = await ExecuteAsync($"""
				UPDATE {Tbl(RecordingLegs)}
				SET {Col("ConsentWithdrawnOnUtc")} = {P}Now, {Col("ConsentWithdrawnBy")} = {P}Actor, {Col("ControlDueOnUtc")} = {P}Now
				WHERE {HostedLegKey} AND {Col("ConsentWithdrawnOnUtc")} IS NULL AND {Col("CaptureEndedOnUtc")} IS NULL
				""", new { leg.AccountSid, leg.CallSid, leg.DepartmentId, Now = DatabaseTimestamp(now), Actor = actor }, token);
			var current = await GetLegAsync(leg.AccountSid, leg.CallSid, token);
			if (changed == 1 && current?.DepartmentId == leg.DepartmentId && current.ConsentWithdrawnOnUtc.HasValue)
			{
				await HostedEvidenceRetentionJournal.UpdateAsync(leg.DepartmentId, snapshot => snapshot.WithCarrier(new(
					current.DepartmentId, current.AccountSid, current.CallSid, current.SessionId, current.CallId, current.StartedOnUtc,
					current.HostedRecordingSid, null, current.HostedConsentRevision, current.HostedApprovalRevision, current.HostedNumberId)), token);
				await RecordParticipantWithdrawalAsync(leg.DepartmentId, "carrier/" + leg.CallSid, current.ConsentWithdrawnOnUtc.Value, token);
			}
			return current?.DepartmentId == leg.DepartmentId && current.HostedConsentRevision.HasValue ? current : null;
		}, token);

	public Task<bool> SaveHostedCarrierStatusAsync(VoiceCarrierRecordingLeg leg, string sid, DateTime? endedOn, CancellationToken token) =>
		WriteAsync(leg.DepartmentId, async () => await ExecuteAsync($"""
			UPDATE {Tbl(RecordingLegs)}
			SET {Col("HostedRecordingSid")} = COALESCE({Col("HostedRecordingSid")}, {P}Sid),
				{Col("CaptureEndedOnUtc")} = COALESCE({Col("CaptureEndedOnUtc")}, {P}Ended),
				{Col("ControlDueOnUtc")} = CASE WHEN {P}Ended IS NULL THEN {Col("ControlDueOnUtc")} END
			WHERE {HostedLegKey} AND ({P}Sid IS NULL OR {Col("HostedRecordingSid")} IS NULL OR {Col("HostedRecordingSid")} = {P}Sid)
			""", new { leg.AccountSid, leg.CallSid, leg.DepartmentId, Sid = sid, Ended = endedOn.HasValue ? DatabaseTimestamp(endedOn.Value) : (DateTime?)null }, token) == 1, token, requireDepartment: false);

	public async Task<IReadOnlyList<VoiceCarrierRecordingLeg>> ListHostedControlsAsync(string accountSid, DateTime now, int limit, CancellationToken token) =>
		(await QueryAsync<VoiceCarrierRecordingLeg>($"""
			SELECT * FROM {Tbl(RecordingLegs)}
			WHERE {Col("AccountSid")} = {P}AccountSid AND {Col("ControlDueOnUtc")} <= {P}Now AND {Col("CaptureEndedOnUtc")} IS NULL
			ORDER BY {Col("ControlDueOnUtc")}, {Col("CallSid")} {HostedLegPaging}
			""", new { AccountSid = accountSid, Now = DatabaseTimestamp(now), Limit = Math.Clamp(limit, 1, 100) }, token)).ToArray();

	public Task<bool> ClaimHostedControlAsync(VoiceCarrierRecordingLeg leg, DateTime now, DateTime nextAttempt, CancellationToken token) =>
		WriteAsync(leg.DepartmentId, async () => await ExecuteAsync($"""
			UPDATE {Tbl(RecordingLegs)} SET {Col("ControlDueOnUtc")} = {P}NextAttempt
			WHERE {HostedLegKey} AND {Col("ControlDueOnUtc")} <= {P}Now AND {Col("CaptureEndedOnUtc")} IS NULL
			""", new { leg.AccountSid, leg.CallSid, leg.DepartmentId, Now = DatabaseTimestamp(now), NextAttempt = DatabaseTimestamp(nextAttempt) }, token) == 1, token);

	public async Task<IReadOnlyList<VoiceCarrierRecordingLeg>> ListHostedAlertsAsync(string accountSid, DateTime now, int limit, CancellationToken token) =>
		(await QueryAsync<VoiceCarrierRecordingLeg>($"""
			SELECT l.* FROM {Tbl(RecordingLegs)} l
			WHERE l.{Col("AccountSid")} = {P}AccountSid AND l.{Col("AlertDueOnUtc")} <= {P}Now
				AND {HostedPendingRecovery}
			ORDER BY l.{Col("AlertDueOnUtc")}, l.{Col("CallSid")} {HostedLegPaging}
			""", new { AccountSid = accountSid, Now = DatabaseTimestamp(now), Limit = Math.Clamp(limit, 1, 100) }, token)).ToArray();

	public async Task<IReadOnlyList<VoiceCarrierRecordingLeg>> ListHostedRecoveryAsync(int departmentId, int limit, CancellationToken token) =>
		(await QueryAsync<VoiceCarrierRecordingLeg>($"""
			SELECT l.* FROM {Tbl(RecordingLegs)} l
			WHERE l.{Col("DepartmentId")} = {P}DepartmentId AND l.{Col("HostedRecordingSid")} IS NOT NULL
				AND l.{Col("CaptureEndedOnUtc")} IS NOT NULL AND {HostedPendingRecovery}
			ORDER BY l.{Col("CarrierExpiryOnUtc")}, l.{Col("CallSid")} {HostedLegPaging}
			""", new { DepartmentId = departmentId, Limit = Math.Clamp(limit, 1, 100) }, token)).ToArray();

	private string HostedPendingRecovery => $"""
		NOT EXISTS (SELECT 1 FROM {Tbl(Recordings)} r
			WHERE r.{Col("AccountSid")} = l.{Col("AccountSid")} AND r.{Col("CallSid")} = l.{Col("CallSid")}
				AND r.{Col("RecordingSid")} = l.{Col("HostedRecordingSid")}
				AND (r.{Col("CarrierDeletedOnUtc")} IS NOT NULL OR r.{Col("State")} IN
					({(int)VoiceCarrierRecordingState.Archived}, {(int)VoiceCarrierRecordingState.Attached})))
		""";

	public Task SetHostedAlertDueAsync(VoiceCarrierRecordingLeg leg, DateTime? nextAttempt, CancellationToken token) =>
		WriteAsync(leg.DepartmentId, () => ExecuteAsync($"""
			UPDATE {Tbl(RecordingLegs)} SET {Col("AlertDueOnUtc")} = {P}NextAttempt
			WHERE {HostedLegKey} AND {Col("AlertDueOnUtc")} IS NOT NULL
			""", new { leg.AccountSid, leg.CallSid, leg.DepartmentId, NextAttempt = nextAttempt.HasValue ? DatabaseTimestamp(nextAttempt.Value) : (DateTime?)null }, token), token);

	private string HostedLegKey => $"""
		{Col("AccountSid")} = {P}AccountSid AND {Col("CallSid")} = {P}CallSid AND {Col("DepartmentId")} = {P}DepartmentId
		AND {Col("HostedConsentRevision")} IS NOT NULL
		""";

	private string HostedLegPaging => IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
}
