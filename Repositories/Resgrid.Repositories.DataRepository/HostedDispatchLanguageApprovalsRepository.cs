using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository;

public sealed class HostedDispatchLanguageApprovalsRepository(IConnectionProvider connections, SqlConfiguration configuration,
	IUnitOfWork unitOfWork, IQueryFactory queryFactory)
	: RmsRepositoryBase<DepartmentMember>(connections, configuration, unitOfWork, queryFactory), IHostedDispatchLanguageApprovalsRepository
{
	private const string Table = "HostedDispatchLanguageApprovals";
	private const string Delegations = "HostedDispatchLanguageDelegations";
	private string Off => IsPostgres ? "FALSE" : "0";
	private string On => IsPostgres ? "TRUE" : "1";

	public async Task<IReadOnlyList<HostedDispatchLanguageApprovalRow>> ReadAsync(int departmentId, int? beforeRevision, int limit,
		CancellationToken cancellationToken)
	{
		if (departmentId <= 0)
			return [];
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		var before = beforeRevision.HasValue ? $"AND {Col("Revision")} < {P}Before" : "";
		var sql = $"""
			SELECT {Cols("DepartmentId", "Revision", "DecisionId", "Evidence")} FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId {before}
			ORDER BY {Col("Revision")} DESC {paging}
			""";
		var rows = await QueryAsync<HostedDispatchLanguageApprovalRow>(sql,
			new { DepartmentId = departmentId, Before = beforeRevision, Limit = Math.Clamp(limit, 1, 50) }, cancellationToken);
		var snapshot = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, cancellationToken);
		return rows.Concat((snapshot?.WithdrawnApprovals ?? []).Where(row => !beforeRevision.HasValue || row.Revision < beforeRevision.Value))
			.GroupBy(row => row.Revision).Select(group => group.Last()).OrderByDescending(row => row.Revision).Take(Math.Clamp(limit, 1, 50)).ToList();
	}

	public Task<bool> TryAppendAsync(HostedDispatchLanguageApprovalRow row, string actorUserId, string approvedNumberId,
		CancellationToken token) => AppendDecisionAsync(row, actorUserId, approvedNumberId, null, token);

	public Task<bool> TryAppendAsDelegateAsync(HostedDispatchLanguageApprovalRow row, string actorUserId, string approvedNumberId,
		HostedDispatchLanguageDelegation delegation, CancellationToken token) => delegation?.DepartmentId == row.DepartmentId && delegation.Active
		? AppendDecisionAsync(row, actorUserId, approvedNumberId, delegation, token) : Task.FromResult(false);

	public async Task<HostedDispatchLanguageDelegation> ReadDelegationAsync(int departmentId, int departmentMemberId, CancellationToken token)
	{
		if (departmentId <= 0 || departmentMemberId <= 0)
			return null;
		var paging = IsPostgres ? "LIMIT 1" : "OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY";
		var local = await QueryFirstOrDefaultAsync<HostedDispatchLanguageDelegation>($"""
			SELECT {Cols("DepartmentId", "DepartmentMemberId", "Revision", "Active", "GrantedBy", "RecordedOnUtc")}
			FROM {Tbl(Delegations)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DepartmentMemberId")} = {P}DepartmentMemberId
			ORDER BY {Col("Revision")} DESC {paging}
			""", new { DepartmentId = departmentId, DepartmentMemberId = departmentMemberId }, token);
		var snapshot = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token);
		var revoked = snapshot?.RevokedDelegations?.Where(row => row.DepartmentMemberId == departmentMemberId).MaxBy(row => row.Revision);
		return revoked != null && revoked.Revision >= (local?.Revision ?? 0) ? revoked : local;
	}

	public async Task<IReadOnlyList<HostedDispatchLanguageDelegation>> ReadLatestDelegationsAsync(int departmentId, CancellationToken token)
	{
		if (departmentId <= 0)
			return [];
		var stored = (await QueryAsync<HostedDispatchLanguageDelegation>($"""
			SELECT {Cols("DepartmentId", "DepartmentMemberId", "Revision", "Active", "GrantedBy", "RecordedOnUtc")}
			FROM {Tbl(Delegations)} g WHERE g.{Col("DepartmentId")} = {P}DepartmentId
				AND NOT EXISTS (SELECT 1 FROM {Tbl(Delegations)} newer
					WHERE newer.{Col("DepartmentId")} = g.{Col("DepartmentId")}
						AND newer.{Col("DepartmentMemberId")} = g.{Col("DepartmentMemberId")} AND newer.{Col("Revision")} > g.{Col("Revision")})
			""", new { DepartmentId = departmentId }, token)).ToList();
		var snapshot = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token);
		if (snapshot?.RevokedDelegations is not { Length: > 0 })
			return stored;
		var byMember = stored.ToDictionary(row => row.DepartmentMemberId);
		foreach (var revoked in snapshot.RevokedDelegations)
		{
			if (!byMember.TryGetValue(revoked.DepartmentMemberId, out var current) || revoked.Revision >= current.Revision)
				byMember[revoked.DepartmentMemberId] = revoked;
		}
		return byMember.Values.ToList();
	}

	public Task<bool> TryChangeDelegationAsync(HostedDispatchLanguageDelegation change, CancellationToken token) =>
		WriteAsync(change.DepartmentId, async () =>
		{
			var changed = await ExecuteAsync($"""
				INSERT INTO {Tbl(Delegations)} ({Cols("DepartmentId", "DepartmentMemberId", "Revision", "Active", "GrantedBy", "RecordedOnUtc")})
				SELECT {P}DepartmentId, {P}DepartmentMemberId, {P}Revision, {P}Active, {P}ActorUserId, {P}RecordedOnUtc
				FROM {Tbl("Departments")} d
				WHERE d.{Col("DepartmentId")} = {P}DepartmentId AND {OwnerCondition()}
				AND ({P}Active = {Off} OR EXISTS (SELECT 1 FROM {Tbl("DepartmentMembers")} m
					WHERE m.{Col("DepartmentId")} = {P}DepartmentId AND m.{Col("DepartmentMemberId")} = {P}DepartmentMemberId
					AND m.{Col("UserId")} <> {CaseInsensitive("ActorUserId")} AND m.{Col("IsAdmin")} = {On} AND {CurrentMember("m")}))
				AND {P}Previous = (SELECT COALESCE(MAX({Col("Revision")}), 0) FROM {Tbl(Delegations)}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DepartmentMemberId")} = {P}DepartmentMemberId)
				""", new
			{
				change.DepartmentId, change.DepartmentMemberId, change.Revision, change.Active, ActorUserId = change.GrantedBy,
				RecordedOnUtc = DatabaseTimestamp(change.RecordedOnUtc), Previous = change.Revision - 1
			}, token);
			if (changed == 1)
				await TryAuditAsync(change.DepartmentId, change.GrantedBy, change.DepartmentMemberId.ToString(System.Globalization.CultureInfo.InvariantCulture),
					change.Active ? "Granted language approval delegation" : "Revoked language approval delegation", tolerateFailure: !change.Active, token);
			if (changed == 1 && !change.Active)
				await HostedEvidenceRetentionJournal.UpdateAsync(change.DepartmentId, snapshot => snapshot.WithDelegationRevocation(change), token);
			return changed == 1;
		}, token);

	private Task<bool> AppendDecisionAsync(HostedDispatchLanguageApprovalRow row, string actorUserId, string approvedNumberId,
		HostedDispatchLanguageDelegation delegation, CancellationToken token)
	{
		if (row.Revision <= 0)
			return Task.FromResult(false);
		return WriteAsync(row.DepartmentId, async () =>
		{
			var authorized = delegation == null ? OwnerCondition() : $"""
				EXISTS (SELECT 1 FROM {Tbl(Delegations)} g INNER JOIN {Tbl("DepartmentMembers")} m
					ON m.{Col("DepartmentMemberId")} = g.{Col("DepartmentMemberId")} AND m.{Col("DepartmentId")} = g.{Col("DepartmentId")}
					WHERE g.{Col("DepartmentId")} = d.{Col("DepartmentId")} AND g.{Col("DepartmentMemberId")} = {P}DelegateId
					AND g.{Col("GrantedBy")} = d.{Col("ManagingUserId")} AND g.{Col("Active")} = {On} AND g.{Col("Revision")} = {P}DelegateRevision
					AND m.{Col("UserId")} = {CaseInsensitive("ActorUserId")} AND m.{Col("IsAdmin")} = {On} AND {CurrentMember("m")}
					AND NOT EXISTS (SELECT 1 FROM {Tbl(Delegations)} newer WHERE newer.{Col("DepartmentId")} = g.{Col("DepartmentId")}
						AND newer.{Col("DepartmentMemberId")} = g.{Col("DepartmentMemberId")} AND newer.{Col("Revision")} > g.{Col("Revision")}))
				""";
			var changed = await ExecuteAsync($"""
				INSERT INTO {Tbl(Table)} ({Cols("DepartmentId", "Revision", "DecisionId", "Evidence")})
				SELECT {P}DepartmentId, {P}Revision, {P}DecisionId, {P}Evidence
				FROM {Tbl("Departments")} d WHERE d.{Col("DepartmentId")} = {P}DepartmentId AND {authorized}
				AND ({P}NumberId IS NULL OR EXISTS (SELECT 1 FROM {Tbl("DepartmentPhoneNumbers")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DepartmentPhoneNumberId")} = {P}NumberId AND {Col("Status")} = {P}ActiveStatus))
				AND {P}PreviousRevision = (SELECT COALESCE(MAX({Col("Revision")}), 0) FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId)
				""", new
			{
				row.DepartmentId, row.Revision, row.DecisionId, row.Evidence, ActorUserId = actorUserId, NumberId = approvedNumberId,
				ActiveStatus = (int)DepartmentPhoneNumberStatuses.Active, PreviousRevision = row.Revision - 1,
				DelegateId = delegation?.DepartmentMemberId, DelegateRevision = delegation?.Revision
			}, token);
			if (changed == 1)
				await TryAuditAsync(row.DepartmentId, actorUserId, row.DecisionId,
					approvedNumberId == null ? "Withdrew language processing approval" : "Approved language processing", tolerateFailure: approvedNumberId == null, token);
			if (changed == 1 && approvedNumberId == null)
				await HostedEvidenceRetentionJournal.UpdateAsync(row.DepartmentId, snapshot => snapshot.WithApprovalWithdrawal(row), token);
			return changed == 1;
		}, token);
	}

	private async Task ReplayUnappliedRevocationsAsync(int departmentId, CancellationToken token)
	{
		var snapshot = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token);
		if (snapshot?.ClosedOnUtc.HasValue == true)
			throw new InvalidOperationException("Language processing has been retired for this department.");
		if (snapshot == null)
			return;
		foreach (var withdrawal in snapshot.WithdrawnApprovals ?? [])
			if (await ScalarAsync<int>($"SELECT COALESCE(MAX({Col("Revision")}), 0) FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId",
				new { DepartmentId = departmentId }, token) < withdrawal.Revision)
				throw new InvalidOperationException("Replay the language approval withdrawal before changing language approvals.");
		foreach (var revocation in snapshot.RevokedDelegations ?? [])
			if (await ScalarAsync<int>($"""
				SELECT COALESCE(MAX({Col("Revision")}), 0) FROM {Tbl(Delegations)}
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DepartmentMemberId")} = {P}DepartmentMemberId
				""", revocation, token) < revocation.Revision)
				throw new InvalidOperationException("Replay the delegation revocation before changing language approvals.");
	}

	private string CurrentMember(string alias) => $"COALESCE({alias}.{Col("IsDeleted")}, {Off}) = {Off} AND " +
		$"COALESCE({alias}.{Col("IsDisabled")}, {Off}) = {Off} AND COALESCE({alias}.{Col("ImportActivationState")}, 0) NOT IN (1, 2)";

	private string OwnerCondition() => $"""
		d.{Col("ManagingUserId")} = {CaseInsensitive("ActorUserId")} AND EXISTS (SELECT 1 FROM {Tbl("DepartmentMembers")} m
			WHERE m.{Col("DepartmentId")} = d.{Col("DepartmentId")} AND m.{Col("UserId")} = {CaseInsensitive("ActorUserId")} AND {CurrentMember("m")})
		""";

	private async Task TryAuditAsync(int departmentId, string actor, string objectId, string message, bool tolerateFailure, CancellationToken token)
	{
		try
		{
			await AuditAsync(departmentId, actor, objectId, message, token);
		}
		catch (Exception ex) when (tolerateFailure && (ex is not OperationCanceledException || !token.IsCancellationRequested))
		{
			Framework.Logging.LogException(ex, $"Language revocation audit log write failed for department {departmentId}; revocation kept.");
		}
	}

	private Task<int> AuditAsync(int departmentId, string actor, string objectId, string message, CancellationToken token) =>
		ExecuteAsync($"""
			INSERT INTO {Tbl("AuditLogs")} ({Cols("DepartmentId", "ObjectDepartmentId", "UserId", "ObjectId", "LogType", "Message", "Successful", "LoggedOn")})
			VALUES ({P}DepartmentId, {P}DepartmentId, {P}Actor, {P}ObjectId, {P}Type, {P}Message, {On}, {P}LoggedOn)
			""", new { DepartmentId = departmentId, Actor = actor, ObjectId = objectId, Type = (int)AuditLogTypes.DepartmentConfigurationChanged, Message = message,
			LoggedOn = DatabaseTimestamp(System.DateTime.UtcNow) }, token);

	private async Task<bool> WriteAsync(int departmentId, Func<Task<bool>> write, CancellationToken cancellationToken)
	{
		if (Config.HostedDispatchLanguageConfig.EvidenceRestoreInProgress || UnitOfWork.Transaction != null)
			throw new InvalidOperationException("Language approvals require an independent transaction outside retention replay.");

		await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
		try
		{
			await LockRecordsDepartmentAsync(departmentId, cancellationToken);
			await ReplayUnappliedRevocationsAsync(departmentId, cancellationToken);
			var result = await write();
			await UnitOfWork.CommitChangesAsync(cancellationToken);
			return result;
		}
		catch
		{
			UnitOfWork.DiscardChanges();
			throw;
		}
	}
}
