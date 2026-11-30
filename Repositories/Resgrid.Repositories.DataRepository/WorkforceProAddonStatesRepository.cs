using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// What the Workforce Pro gate last saw of each department's add-on (M0423), one row per department (a unique index): the
	/// LmsAddonStatesRepository's upsert. LastNotifiedState (M0428) is written only by <see cref="TrySetLastNotifiedStateAsync"/>, never by
	/// the save, so the gate's upsert cannot undo the sweep's announcement.
	/// </summary>
	public class WorkforceProAddonStatesRepository : RmsRepositoryBase<WorkforceProAddonState>, IWorkforceProAddonStatesRepository
	{
		private static readonly string[] Columns = { "DepartmentId", "Packs", "PaidThroughUtc", "RenewalCancelled", "LastActiveOn", "LapsedSinceUtc", "UpdatedOn" };

		public WorkforceProAddonStatesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<WorkforceProAddonState> GetForDepartmentAsync(int departmentId) =>
			QueryFirstOrDefaultAsync<WorkforceProAddonState>(
				$"SELECT {Cols("WorkforceProAddonStateId", "DepartmentId", "Packs", "PaidThroughUtc", "RenewalCancelled", "LastActiveOn", "LapsedSinceUtc", "UpdatedOn", "LastNotifiedState")} " +
				$"FROM {Tbl("WorkforceProAddonStates")} WHERE {Col("DepartmentId")} = {P}DepartmentId",
				new { DepartmentId = departmentId });

		public async Task<System.Collections.Generic.List<int>> DepartmentIdsAsync(int afterDepartmentId, int take = 500)
		{
			var count = Math.Clamp(take, 1, 5000);
			var top = IsPostgres ? "" : $"TOP ({count}) ";
			var limit = IsPostgres ? $" LIMIT {count}" : "";
			return (await QueryAsync<int>($"SELECT {top}{Col("DepartmentId")} FROM {Tbl("WorkforceProAddonStates")} WHERE {Col("DepartmentId")} > {P}After ORDER BY {Col("DepartmentId")}{limit}",
				new { After = afterDepartmentId })).ToList();
		}

		public async Task<bool> TrySetLastNotifiedStateAsync(int departmentId, int? expected, int state)
		{
			// Separate statements for the null and the value case: a null parameter tested with IS NULL has no type on PostgreSQL (42P08).
			var match = expected.HasValue ? $"{Col("LastNotifiedState")} = {P}Expected" : $"{Col("LastNotifiedState")} IS NULL";
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("State", state);
			if (expected.HasValue)
				parameters.Add("Expected", expected.Value);
			return await ExecuteAsync($"UPDATE {Tbl("WorkforceProAddonStates")} SET {Col("LastNotifiedState")} = {P}State WHERE {Col("DepartmentId")} = {P}DepartmentId AND {match}",
				parameters) == 1;
		}

		public async Task SaveForDepartmentAsync(WorkforceProAddonState state, CancellationToken cancellationToken = default)
		{
			if (state == null || state.DepartmentId <= 0)
				return;

			var parameters = Parameters(state);
			var update = $"UPDATE {Tbl("WorkforceProAddonStates")} SET {string.Join(", ", Columns.Where(c => c != "DepartmentId").Select(c => $"{Col(c)} = {P}{c}"))} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId";
			if (await ExecuteAsync(update, parameters, cancellationToken) > 0)
				return;

			try
			{
				await ExecuteAsync($"INSERT INTO {Tbl("WorkforceProAddonStates")} ({Cols(Columns)}) VALUES ({string.Join(", ", Columns.Select(c => P + c))})", parameters, cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// Another request inserted the department's row first: write over it.
				await ExecuteAsync(update, parameters, cancellationToken);
			}
		}

		private static DynamicParameters Parameters(WorkforceProAddonState state)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", state.DepartmentId);
			parameters.Add("Packs", state.Packs);
			parameters.Add("PaidThroughUtc", state.PaidThroughUtc.HasValue ? DatabaseTimestamp(state.PaidThroughUtc.Value) : (DateTime?)null, System.Data.DbType.DateTime2);
			parameters.Add("RenewalCancelled", state.RenewalCancelled);
			parameters.Add("LastActiveOn", state.LastActiveOn.HasValue ? DatabaseTimestamp(state.LastActiveOn.Value) : (DateTime?)null, System.Data.DbType.DateTime2);
			parameters.Add("LapsedSinceUtc", state.LapsedSinceUtc.HasValue ? DatabaseTimestamp(state.LapsedSinceUtc.Value) : (DateTime?)null, System.Data.DbType.DateTime2);
			parameters.Add("UpdatedOn", DatabaseTimestamp(state.UpdatedOn), System.Data.DbType.DateTime2);
			return parameters;
		}
	}
}
