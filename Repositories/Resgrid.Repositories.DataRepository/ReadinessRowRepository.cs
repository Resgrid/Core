using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Readiness;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Generic Dapper access to the readiness register tables (fire-protection impairments and watches, scan labels; M0424-M0426). Column
	/// lists come from the row type's writable, mapped properties; filter names are checked against them, so caller text never reaches SQL.
	/// </summary>
	public sealed class ReadinessRowRepository : RmsRepositoryBase<ReadinessLabel>, IReadinessRowRepository
	{
		private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ColumnCache = new ConcurrentDictionary<Type, PropertyInfo[]>();

		public ReadinessRowRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		private static PropertyInfo[] Properties(Type type) => ColumnCache.GetOrAdd(type, t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(p => p.CanWrite && p.CanRead && !Attribute.IsDefined(p, typeof(NotMappedAttribute)))
			.OrderBy(p => p.Name == "Id" ? 0 : 1).ToArray());

		private static string Table<T>() where T : ReadinessRow => ReadinessTables.All[typeof(T)];

		private DynamicParameters Parameters<T>(T row) where T : ReadinessRow
		{
			var parameters = new DynamicParameters();
			foreach (var property in Properties(typeof(T)))
			{
				var value = property.GetValue(row);
				if (value is DateTime date) parameters.Add(property.Name, DatabaseTimestamp(date), System.Data.DbType.DateTime2);
				else if (property.PropertyType == typeof(DateTime?)) parameters.Add(property.Name, value is DateTime d ? DatabaseTimestamp(d) : (DateTime?)null, System.Data.DbType.DateTime2);
				else parameters.Add(property.Name, value);
			}
			return parameters;
		}

		private string Where<T>(int departmentId, object filter, DynamicParameters parameters) where T : ReadinessRow
		{
			parameters.Add("DepartmentId", departmentId);
			var conditions = new List<string> { $"{Col("DepartmentId")} = {P}DepartmentId" };
			if (filter == null) return string.Join(" AND ", conditions);
			var columns = Properties(typeof(T)).ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);
			var index = 0;
			foreach (var property in filter.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
			{
				if (!columns.TryGetValue(property.Name, out var column) || property.Name == "DepartmentId")
					throw new ArgumentException("Unknown readiness column " + property.Name + ".");
				var value = property.GetValue(filter);
				var name = "F" + index++;
				if (value == null) conditions.Add($"{Col(column.Name)} IS NULL");
				else if (value is string || !(value is IEnumerable sequence))
				{
					if (value is DateTime date) parameters.Add(name, DatabaseTimestamp(date), System.Data.DbType.DateTime2);
					else parameters.Add(name, value is Enum ? Convert.ToInt32(value) : value);
					conditions.Add($"{Col(column.Name)} = {P}{name}");
				}
				else
				{
					var items = sequence.Cast<object>().ToList();
					if (items.Count == 0) { conditions.Add("1 = 0"); continue; }
					if (items.All(i => i is string)) parameters.Add(name, items.Cast<string>().ToArray());
					else parameters.Add(name, items.Select(i => Convert.ToInt32(i)).ToArray());
					conditions.Add(InList(column.Name, name));
				}
			}
			return string.Join(" AND ", conditions);
		}

		public Task<T> GetAsync<T>(int departmentId, string id) where T : ReadinessRow
		{
			if (string.IsNullOrWhiteSpace(id) || id.Length > 64) return Task.FromResult<T>(null);
			return QueryFirstOrDefaultAsync<T>($"SELECT {Cols(Properties(typeof(T)).Select(p => p.Name).ToArray())} FROM {Tbl(Table<T>())} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Id")} = {P}Id",
				new { DepartmentId = departmentId, Id = id });
		}

		public async Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : ReadinessRow
		{
			if (skip < 0 || take <= 0 || take > 5000) throw new ArgumentException("Invalid readiness page.");
			var parameters = new DynamicParameters();
			var where = Where<T>(departmentId, filter, parameters);
			parameters.Add("Skip", skip); parameters.Add("Take", take);
			var order = newestFirst ? "DESC" : "ASC";
			return (await QueryAsync<T>($"SELECT {Cols(Properties(typeof(T)).Select(p => p.Name).ToArray())} FROM {Tbl(Table<T>())} WHERE {where} ORDER BY {Col("CreatedOn")} {order}, {Col("Id")} {order} {Paging()}", parameters)).ToList();
		}

		public async Task<int> CountAsync<T>(int departmentId, object filter = null) where T : ReadinessRow
		{
			var parameters = new DynamicParameters();
			var where = Where<T>(departmentId, filter, parameters);
			return await ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl(Table<T>())} WHERE {where}", parameters);
		}

		public async Task InsertAsync<T>(T row) where T : ReadinessRow
		{
			if (row == null || row.DepartmentId <= 0 || string.IsNullOrWhiteSpace(row.Id)) throw new ArgumentException("A readiness row needs an id and a department.");
			var names = Properties(typeof(T)).Select(p => p.Name).ToArray();
			await ExecuteAsync($"INSERT INTO {Tbl(Table<T>())} ({Cols(names)}) VALUES ({string.Join(", ", names.Select(n => P + n))})", Parameters(row));
		}

		public async Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : ReadinessRow
		{
			if (row == null || row.DepartmentId <= 0 || string.IsNullOrWhiteSpace(row.Id)) throw new ArgumentException("A readiness row needs an id and a department.");
			if (ReadinessTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException(Table<T>() + " rows are append-only.");
			var names = Properties(typeof(T)).Select(p => p.Name).Where(n => n != "Id" && n != "DepartmentId" && n != "CreatedOn" && n != "CreatedBy").ToArray();
			var parameters = Parameters(row);
			var sql = $"UPDATE {Tbl(Table<T>())} SET {string.Join(", ", names.Select(n => $"{Col(n)} = {P}{n}"))} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Id")} = {P}Id";
			if (expectedRevision.HasValue)
			{
				if (!names.Contains("Revision")) throw new InvalidOperationException(Table<T>() + " has no revision.");
				parameters.Add("ExpectedRevision", expectedRevision.Value);
				sql += $" AND {Col("Revision")} = {P}ExpectedRevision";
			}
			return await ExecuteAsync(sql, parameters) == 1;
		}

		public async Task<int> DeleteAsync<T>(int departmentId, string id) where T : ReadinessRow
		{
			if (ReadinessTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException(Table<T>() + " rows are append-only.");
			return await ExecuteAsync($"DELETE FROM {Tbl(Table<T>())} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Id")} = {P}Id", new { DepartmentId = departmentId, Id = id });
		}

		public Task LockDepartmentAsync(int departmentId) => LockRecordsDepartmentAsync(departmentId, default);

		public async Task<List<int>> OpenFireProtectionDepartmentsAsync(int afterDepartmentId, int take = 500)
		{
			var top = IsPostgres ? "" : $"TOP ({Math.Clamp(take, 1, 5000)}) ";
			var limit = IsPostgres ? $" LIMIT {Math.Clamp(take, 1, 5000)}" : "";
			var sql = $"SELECT {top}d.{Col("DepartmentId")} FROM (" +
				$"SELECT {Col("DepartmentId")} FROM {Tbl("FireImpairments")} WHERE {Col("State")} IN ({(int)FireImpairmentState.Active}, {(int)FireImpairmentState.Suspended}) " +
				$"UNION SELECT {Col("DepartmentId")} FROM {Tbl("FireWatches")} WHERE {Col("State")} = {(int)FireWatchState.Active}) d " +
				$"WHERE d.{Col("DepartmentId")} > {P}After ORDER BY d.{Col("DepartmentId")}{limit}";
			return (await QueryAsync<int>(sql, new { After = afterDepartmentId })).ToList();
		}

		public async Task<List<int>> AssetDueDepartmentsAsync(DateTime horizon, int afterDepartmentId, int take = 500)
		{
			var top = IsPostgres ? "" : $"TOP ({Math.Clamp(take, 1, 5000)}) ";
			var limit = IsPostgres ? $" LIMIT {Math.Clamp(take, 1, 5000)}" : "";
			var yes = IsPostgres ? "true" : "1";
			var sql = $"SELECT DISTINCT {top}{Col("DepartmentId")} FROM {Tbl("AssetRequirementStates")} WHERE {Col("Applies")} = {yes} AND {Col("NextDueOn")} <= {P}Horizon " +
				$"AND ({Col("DueEmittedFor")} IS NULL OR {Col("DueEmittedFor")} <> {Col("NextDueOn")}) AND {Col("DepartmentId")} > {P}After ORDER BY {Col("DepartmentId")}{limit}";
			var parameters = new DynamicParameters();
			parameters.Add("Horizon", DatabaseTimestamp(horizon), System.Data.DbType.DateTime2); parameters.Add("After", afterDepartmentId);
			return (await QueryAsync<int>(sql, parameters)).ToList();
		}

		public Task<ReadinessLabel> LabelByCodeAsync(string code)
		{
			if (string.IsNullOrWhiteSpace(code) || code.Length > 32) return Task.FromResult<ReadinessLabel>(null);
			return QueryFirstOrDefaultAsync<ReadinessLabel>($"SELECT {Cols(Properties(typeof(ReadinessLabel)).Select(p => p.Name).ToArray())} FROM {Tbl("ReadinessLabels")} WHERE {Col("Code")} = {P}Code",
				new { Code = code });
		}
	}
}
