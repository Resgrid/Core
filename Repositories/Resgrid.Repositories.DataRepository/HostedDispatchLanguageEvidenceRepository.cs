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

public sealed class HostedDispatchLanguageEvidenceRepository(IConnectionProvider connections, SqlConfiguration configuration,
	IUnitOfWork unitOfWork, IQueryFactory queryFactory)
	: RmsRepositoryBase<DepartmentMember>(connections, configuration, unitOfWork, queryFactory), IHostedDispatchLanguageEvidenceRepository
{
	private const string Table = "HostedDispatchLanguageEvidence";

	public async Task<HostedDispatchLanguageEvidenceRow> LatestAsync(int departmentId, string subjectKey, CancellationToken cancellationToken) =>
		(await ReadAsync(departmentId, subjectKey, 1, cancellationToken)).SingleOrDefault();

	public async Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadAsync(int departmentId, string subjectKey, int limit,
		CancellationToken cancellationToken)
	{
		var paging = IsPostgres ? $"LIMIT {P}Limit" : $"OFFSET 0 ROWS FETCH NEXT {P}Limit ROWS ONLY";
		var sql = $"""
			SELECT {Cols("DepartmentId", "SubjectKey", "Revision", "Evidence")} FROM {Tbl(Table)}
			WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey
			ORDER BY {Col("Revision")} DESC {paging}
			""";
		return (await QueryAsync<HostedDispatchLanguageEvidenceRow>(sql,
			new { DepartmentId = departmentId, SubjectKey = subjectKey, Limit = Math.Clamp(limit, 1, 64) }, cancellationToken)).ToList();
	}

	public async Task<bool> TryAppendAsync(HostedDispatchLanguageEvidenceRow row, int? approvalRevision, CancellationToken cancellationToken)
	{
		if (UnitOfWork.Transaction != null)
			throw new InvalidOperationException("Language evidence writes require an independent transaction.");

		await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
		try
		{
			await LockRecordsDepartmentAsync(row.DepartmentId, cancellationToken);
			var sql = $"""
				INSERT INTO {Tbl(Table)} ({Cols("DepartmentId", "SubjectKey", "Revision", "Evidence")})
				SELECT {P}DepartmentId, {P}SubjectKey, {P}Revision, {P}Evidence
				WHERE {P}Expected = (
					SELECT COALESCE(MAX({Col("Revision")}), 0) FROM {Tbl(Table)}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectKey")} = {P}SubjectKey
				)
				AND ({P}ApprovalRevision IS NULL OR {P}ApprovalRevision = (
					SELECT MAX({Col("Revision")}) FROM {Tbl("HostedDispatchLanguageApprovals")} WHERE {Col("DepartmentId")} = {P}DepartmentId
				))
				""";
			var changed = await ExecuteAsync(sql, new { row.DepartmentId, row.SubjectKey, row.Revision, row.Evidence,
				Expected = row.Revision - 1, ApprovalRevision = approvalRevision }, cancellationToken);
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
