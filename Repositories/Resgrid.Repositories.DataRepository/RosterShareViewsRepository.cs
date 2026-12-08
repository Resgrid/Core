using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Per-day view counts of live roster links and station displays (M0455; shifts plan §12.3: a count per day, never viewer data). The count is
	/// one atomic statement per engine on the unique (token, day) index: MERGE WITH (HOLDLOCK) on SQL Server, INSERT … ON CONFLICT on PostgreSQL,
	/// so two views at the same moment never lose one or create a second row. No foreign keys; rows go with the department
	/// (UnlinkedDepartmentCleanup).
	/// </summary>
	public class RosterShareViewsRepository : RmsRepositoryBase<RosterShareView>, IRosterShareViewsRepository
	{
		public RosterShareViewsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<int> IncrementAsync(int rosterShareTokenId, int departmentId, DateTime day, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("TokenId", rosterShareTokenId);
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Day", DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified), DbType.Date);

			string sql;
			if (IsPostgres)
				sql = $"INSERT INTO {Tbl("RosterShareViews")} AS v ({Cols("RosterShareTokenId", "DepartmentId", "Day", "Views")}) " +
					  $"VALUES ({P}TokenId, {P}DepartmentId, {P}Day, 1) " +
					  $"ON CONFLICT ({Cols("RosterShareTokenId", "Day")}) DO UPDATE SET {Col("Views")} = v.{Col("Views")} + 1 " +
					  $"RETURNING {Col("Views")}";
			else
				sql = $"MERGE {Tbl("RosterShareViews")} WITH (HOLDLOCK) AS t " +
					  $"USING (SELECT {P}TokenId AS RosterShareTokenId, {P}DepartmentId AS DepartmentId, {P}Day AS [Day]) AS s " +
					  "ON t.[RosterShareTokenId] = s.RosterShareTokenId AND t.[Day] = s.[Day] " +
					  "WHEN MATCHED THEN UPDATE SET [Views] = t.[Views] + 1 " +
					  "WHEN NOT MATCHED THEN INSERT ([RosterShareTokenId], [DepartmentId], [Day], [Views]) VALUES (s.RosterShareTokenId, s.DepartmentId, s.[Day], 1) " +
					  "OUTPUT inserted.[Views];";

			return await ScalarAsync<int>(sql, parameters, cancellationToken);
		}

		public async Task<List<RosterShareView>> GetForDepartmentAsync(int departmentId, DateTime fromDay)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("FromDay", DateTime.SpecifyKind(fromDay.Date, DateTimeKind.Unspecified), DbType.Date);
			return (await QueryAsync<RosterShareView>(
				$"SELECT * FROM {Tbl("RosterShareViews")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Day")} >= {P}FromDay " +
				$"ORDER BY {Col("Day")}, {Col("RosterShareTokenId")}",
				parameters)).ToList();
		}

		public async Task<List<RosterShareView>> GetForTokenAsync(int departmentId, int rosterShareTokenId, DateTime fromDay)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("TokenId", rosterShareTokenId);
			parameters.Add("FromDay", DateTime.SpecifyKind(fromDay.Date, DateTimeKind.Unspecified), DbType.Date);
			return (await QueryAsync<RosterShareView>(
				$"SELECT * FROM {Tbl("RosterShareViews")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RosterShareTokenId")} = {P}TokenId " +
				$"AND {Col("Day")} >= {P}FromDay ORDER BY {Col("Day")}",
				parameters)).ToList();
		}
	}
}
