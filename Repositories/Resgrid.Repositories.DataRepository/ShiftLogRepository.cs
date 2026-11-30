using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.WorkOrders;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// The shift log sweep's cross-department work list (M0430 ShiftLogAnchors, IX_ShiftLogAnchors_IsActive_DepartmentId) and the review queue
	/// of finalized, unreviewed links, plus the activity digest's work orders closed in a window (by closing time). The member-id columns are citext on PostgreSQL (WorkforceRowRepository's list), so the not-equal test
	/// casts its parameter the same way.
	/// </summary>
	public sealed class ShiftLogRepository : RmsRepositoryBase<DepartmentTask>, IShiftLogRepository
	{
		private const int MaxPage = 5000;

		/// <summary>The ShiftLogLinks columns: the link's writable, mapped properties, as the generic Workforce Pro store reads them.</summary>
		private static readonly string[] LinkColumns = typeof(ShiftLogLink).GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(p => p.CanRead && p.CanWrite && !Attribute.IsDefined(p, typeof(NotMappedAttribute))).Select(p => p.Name).ToArray();

		public ShiftLogRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<int>> DepartmentsWithActiveAnchorsAsync(int afterDepartmentId, int take = 500)
		{
			var count = Math.Clamp(take, 1, MaxPage);
			var top = IsPostgres ? "" : $"TOP ({count}) ";
			var limit = IsPostgres ? $" LIMIT {count}" : "";
			var active = IsPostgres ? "true" : "1";
			var parameters = new DynamicParameters();
			parameters.Add("After", afterDepartmentId);
			var sql = $"SELECT DISTINCT {top}{Col("DepartmentId")} FROM {Tbl("ShiftLogAnchors")} WHERE {Col("IsActive")} = {active} AND {Col("DepartmentId")} > {P}After " +
				$"ORDER BY {Col("DepartmentId")}{limit}";
			return (await QueryAsync<int>(sql, parameters)).ToList();
		}

		public async Task<(List<ShiftLogLink> Items, int Total)> AwaitingReviewAsync(int departmentId, DateTime finalizedSinceUtc, IReadOnlyCollection<int> groupIds, string excludeUserId, int take)
		{
			if (groupIds != null && groupIds.Count == 0) return (new List<ShiftLogLink>(), 0);
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Since", DatabaseTimestamp(finalizedSinceUtc), System.Data.DbType.DateTime2);
			var conditions = new List<string>
			{
				$"{Col("DepartmentId")} = {P}DepartmentId", $"{Col("FinalizedOn")} IS NOT NULL", $"{Col("FinalizedOn")} >= {P}Since", $"{Col("ReviewedOn")} IS NULL"
			};
			if (groupIds != null)
			{
				parameters.Add("Groups", InListValue(groupIds.Distinct()));
				conditions.Add(InList("GroupId", "Groups"));
			}
			if (!string.IsNullOrWhiteSpace(excludeUserId))
			{
				// Separation of duties: the handover's signer and the finalizer never review the log.
				parameters.Add("Me", excludeUserId);
				conditions.Add($"({Col("HandoverSignedByUserId")} IS NULL OR {Col("HandoverSignedByUserId")} <> {CaseInsensitive("Me")})");
				conditions.Add($"({Col("FinalizedByUserId")} IS NULL OR {Col("FinalizedByUserId")} <> {CaseInsensitive("Me")})");
			}
			var where = string.Join(" AND ", conditions);
			var total = await ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("ShiftLogLinks")} WHERE {where}", parameters);
			if (total == 0) return (new List<ShiftLogLink>(), 0);
			parameters.Add("Skip", 0); parameters.Add("Take", Math.Clamp(take, 1, MaxPage));
			var sql = $"SELECT {Cols(LinkColumns)} FROM {Tbl("ShiftLogLinks")} WHERE {where} ORDER BY {Col("FinalizedOn")} ASC, {Col("Id")} ASC {Paging()}";
			return ((await QueryAsync<ShiftLogLink>(sql, parameters)).ToList(), total);
		}

		public async Task<(List<WorkOrder> Items, bool Truncated)> ClosedWorkOrdersAsync(int departmentId, int groupId, IReadOnlyCollection<int> unitIds, DateTime fromUtc,
			DateTime untilUtc, int take, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (untilUtc <= fromUtc) return (new List<WorkOrder>(), false);
			var limit = Math.Clamp(take, 1, MaxPage);
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Closed", (int)WorkOrderStatus.Closed);
			parameters.Add("GroupId", groupId);
			parameters.Add("From", DatabaseTimestamp(fromUtc), System.Data.DbType.DateTime2);
			parameters.Add("Until", DatabaseTimestamp(untilUtc), System.Data.DbType.DateTime2);
			var units = (unitIds ?? Array.Empty<int>()).Distinct().ToArray();
			var target = $"{Col("TargetGroupId")} = {P}GroupId";
			if (units.Length > 0)
			{
				parameters.Add("Units", InListValue(units));
				target = $"({target} OR {InList("TargetUnitId", "Units")})";
			}
			// Live orders only (IsDeleted, as the work-order list reads them); the department filter leads, like every work-order read.
			var where = $"{Col("DepartmentId")} = {P}DepartmentId AND {Col("IsDeleted")} = {(IsPostgres ? "false" : "0")} AND {Col("Status")} = {P}Closed " +
				$"AND {Col("ClosedOn")} IS NOT NULL AND {Col("ClosedOn")} >= {P}From AND {Col("ClosedOn")} < {P}Until AND {target}";
			// One statement, one row past the page: a row beyond it says more match. A separate count would read a later snapshot (an order closed
			// or reopened after the page read) and could equal the page size while a matching order sits beyond the cap.
			parameters.Add("Skip", 0); parameters.Add("Take", limit + 1);
			var rows = (await QueryAsync<WorkOrder>($"SELECT {Cols("Id", "DepartmentId", "ClosedOn")} FROM {Tbl("WorkOrders")} WHERE {where} ORDER BY {Col("ClosedOn")} ASC, {Col("Id")} ASC {Paging()}",
				parameters, cancellationToken)).ToList();
			return rows.Count > limit ? (rows.Take(limit).ToList(), true) : (rows, false);
		}
	}
}
