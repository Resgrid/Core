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

	public async Task<IReadOnlyList<HostedDispatchLanguageApprovalRow>> ReadAsync(int departmentId, int? beforeRevision, int limit,
		CancellationToken cancellationToken)
	{
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		var before = beforeRevision.HasValue ? $"AND {Col("Revision")} < {P}Before" : "";
		var sql = $"""
			SELECT {Cols("DepartmentId", "Revision", "DecisionId", "Evidence")} FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId {before}
			ORDER BY {Col("Revision")} DESC {paging}
			""";
		var rows = await QueryAsync<HostedDispatchLanguageApprovalRow>(sql,
			new { DepartmentId = departmentId, Before = beforeRevision, Limit = Math.Clamp(limit, 1, 50) }, cancellationToken);
		return rows.ToList();
	}

	public async Task<bool> TryAppendAsync(HostedDispatchLanguageApprovalRow row, string actorUserId, string approvedNumberId,
		CancellationToken cancellationToken)
	{
		if (row.Revision <= 0)
			return false;

		if (UnitOfWork.Transaction != null)
			throw new InvalidOperationException("A language processing decision has its own transaction.");

		await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
		try
		{
			await LockRecordsDepartmentAsync(row.DepartmentId, cancellationToken);
			var notSet = IsPostgres ? "FALSE" : "0";
			var sql = $"""
				INSERT INTO {Tbl(Table)} ({Cols("DepartmentId", "Revision", "DecisionId", "Evidence")})
				SELECT {P}DepartmentId, {P}Revision, {P}DecisionId, {P}Evidence
				WHERE EXISTS (
					SELECT 1 FROM {Tbl("Departments")} d
					INNER JOIN {Tbl("DepartmentMembers")} m ON m.{Col("DepartmentId")} = d.{Col("DepartmentId")}
					WHERE d.{Col("DepartmentId")} = {P}DepartmentId
						AND d.{Col("ManagingUserId")} = {CaseInsensitive("ActorUserId")}
						AND m.{Col("UserId")} = {CaseInsensitive("ActorUserId")}
						AND COALESCE(m.{Col("IsDeleted")}, {notSet}) = {notSet}
						AND COALESCE(m.{Col("IsDisabled")}, {notSet}) = {notSet}
				)
				AND ({P}NumberId IS NULL OR EXISTS (
					SELECT 1 FROM {Tbl("DepartmentPhoneNumbers")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DepartmentPhoneNumberId")} = {P}NumberId
						AND {Col("Status")} = {P}ActiveStatus
				))
				AND {P}PreviousRevision = (
					SELECT COALESCE(MAX({Col("Revision")}), 0) FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId
				)
				""";
			var changed = await ExecuteAsync(sql, new
			{
				row.DepartmentId,
				row.Revision,
				row.DecisionId,
				row.Evidence,
				ActorUserId = actorUserId,
				NumberId = approvedNumberId,
				ActiveStatus = (int)DepartmentPhoneNumberStatuses.Active,
				PreviousRevision = row.Revision - 1
			}, cancellationToken);
			await UnitOfWork.CommitChangesAsync(cancellationToken);
			return changed == 1;
		}
		catch
		{
			UnitOfWork.DiscardChanges();
			throw;
		}
	}
}
