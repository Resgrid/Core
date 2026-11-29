using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Generic Dapper access to the Workforce Pro tables (SM10 tasks, M0428), the twin of <see cref="ReadinessRowRepository"/>. Column lists
	/// come from the row type's writable, mapped properties; filter names are checked against them, so caller text never reaches SQL (only
	/// parameters do). On PostgreSQL the member-id columns, the audience id and the display number are citext, so their string parameters
	/// are cast to citext for the case-insensitive, indexed match SQL Server's collation gives.
	/// </summary>
	public sealed class WorkforceRowRepository : RmsRepositoryBase<DepartmentTask>, IWorkforceRowRepository
	{
		private const int MaxPage = 5000;
		private const int ListChunk = 1000;

		private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ColumnCache = new ConcurrentDictionary<Type, PropertyInfo[]>();

		/// <summary>The citext columns of the M0428 and M0429 PostgreSQL twins (text everywhere else). Names are shared across the Workforce Pro
		/// tables: a column listed here is citext in every table that has it.</summary>
		private static readonly HashSet<string> CaseInsensitiveColumns = new HashSet<string>(StringComparer.Ordinal)
		{
			"CreatedBy", "DisplayNumber", "AudienceId", "ClaimedByUserId", "CompletedByUserId", "VerifiedByUserId", "CancelledByUserId", "SubjectUserId",
			// M0429 supervisor review: the submitter, the reviewer (a member id for a Person reviewer; role or group ids are digits) and editors.
			"SubmitterUserId", "ReviewerId", "ReviewedByUserId", "UpdatedBy",
			// M0430 shift logs: who signed the handover off, acknowledged it and finalized the log (its reviewer is ReviewedByUserId, above).
			"HandoverSignedByUserId", "AcknowledgedByUserId", "FinalizedByUserId"
		};

		private static readonly int[] OpenStates =
		{
			(int)DepartmentTaskStates.Open, (int)DepartmentTaskStates.InProgress, (int)DepartmentTaskStates.Blocked
		};

		private static readonly int[] ListStates =
		{
			(int)DepartmentTaskStates.Open, (int)DepartmentTaskStates.InProgress, (int)DepartmentTaskStates.Blocked, (int)DepartmentTaskStates.Done
		};

		public WorkforceRowRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		private static PropertyInfo[] Properties(Type type) => ColumnCache.GetOrAdd(type, t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(p => p.CanWrite && p.CanRead && !Attribute.IsDefined(p, typeof(NotMappedAttribute)))
			.OrderBy(p => p.Name == "Id" ? 0 : 1).ToArray());

		private static string Table<T>() where T : WorkforceRow => WorkforceTables.All[typeof(T)];

		private static string Select<T>() where T : WorkforceRow => Cols(Properties(typeof(T)).Select(p => p.Name).ToArray());

		private static string TaskTable => WorkforceTables.All[typeof(DepartmentTask)];

		private static string EventTable => WorkforceTables.All[typeof(DepartmentTaskEvent)];

		private static string OpenStateList => string.Join(", ", OpenStates);

		private static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 64;

		/// <summary>"col = @p" (cast to citext on PostgreSQL for the citext columns).</summary>
		private string Equal(string column, string parameterName) =>
			CaseInsensitiveColumns.Contains(column) ? $"{Col(column)} = {CaseInsensitive(parameterName)}" : $"{Col(column)} = {P}{parameterName}";

		/// <summary>"col IN @p" / "col = ANY(@p)" (citext-cast on PostgreSQL for the citext columns).</summary>
		private string In(string column, string parameterName) =>
			CaseInsensitiveColumns.Contains(column) ? CaseInsensitiveInList(column, parameterName) : InList(column, parameterName);

		private static void AddTimestamp(DynamicParameters parameters, string name, DateTime value) =>
			parameters.Add(name, DatabaseTimestamp(value), System.Data.DbType.DateTime2);

		private static DynamicParameters Parameters<T>(T row) where T : WorkforceRow
		{
			var parameters = new DynamicParameters();
			foreach (var property in Properties(typeof(T)))
			{
				var value = property.GetValue(row);
				if (value is DateTime date) AddTimestamp(parameters, property.Name, date);
				else if (property.PropertyType == typeof(DateTime?)) parameters.Add(property.Name, (DateTime?)null, System.Data.DbType.DateTime2);
				else parameters.Add(property.Name, value);
			}
			return parameters;
		}

		private string Where<T>(int departmentId, object filter, DynamicParameters parameters) where T : WorkforceRow
		{
			parameters.Add("DepartmentId", departmentId);
			var conditions = new List<string> { $"{Col("DepartmentId")} = {P}DepartmentId" };
			if (filter == null) return string.Join(" AND ", conditions);
			var columns = Properties(typeof(T)).ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);
			var index = 0;
			foreach (var property in filter.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
			{
				if (!columns.TryGetValue(property.Name, out var column) || property.Name == "DepartmentId")
					throw new ArgumentException("Unknown workforce column " + property.Name + ".");
				var value = property.GetValue(filter);
				var name = "F" + index++;
				if (value == null) conditions.Add($"{Col(column.Name)} IS NULL");
				else if (value is string || !(value is IEnumerable sequence))
				{
					if (value is DateTime date) AddTimestamp(parameters, name, date);
					else parameters.Add(name, value is Enum ? Convert.ToInt32(value) : value);
					conditions.Add(value is string ? Equal(column.Name, name) : $"{Col(column.Name)} = {P}{name}");
				}
				else
				{
					var items = sequence.Cast<object>().ToList();
					if (items.Count == 0) { conditions.Add("1 = 0"); continue; }
					if (items.All(i => i is string))
					{
						parameters.Add(name, items.Cast<string>().ToArray());
						conditions.Add(In(column.Name, name));
					}
					else
					{
						parameters.Add(name, items.Select(i => Convert.ToInt32(i)).ToArray());
						conditions.Add(InList(column.Name, name));
					}
				}
			}
			return string.Join(" AND ", conditions);
		}

		public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow
		{
			if (!ValidId(id)) return Task.FromResult<T>(null);
			return QueryFirstOrDefaultAsync<T>($"SELECT {Select<T>()} FROM {Tbl(Table<T>())} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Id")} = {P}Id",
				new { DepartmentId = departmentId, Id = id });
		}

		public async Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow
		{
			var wanted = (ids ?? Array.Empty<string>()).Where(ValidId).Distinct(StringComparer.Ordinal).ToList();
			var rows = new List<T>();
			for (var start = 0; start < wanted.Count; start += ListChunk)
			{
				var parameters = new DynamicParameters();
				parameters.Add("DepartmentId", departmentId);
				parameters.Add("Ids", InListValue(wanted.Skip(start).Take(ListChunk)));
				rows.AddRange(await QueryAsync<T>($"SELECT {Select<T>()} FROM {Tbl(Table<T>())} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("Id", "Ids")}", parameters));
			}
			return rows;
		}

		public async Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow
		{
			if (skip < 0 || take <= 0 || take > MaxPage) throw new ArgumentException("Invalid workforce page.");
			var parameters = new DynamicParameters();
			var where = Where<T>(departmentId, filter, parameters);
			parameters.Add("Skip", skip); parameters.Add("Take", take);
			var order = newestFirst ? "DESC" : "ASC";
			return (await QueryAsync<T>($"SELECT {Select<T>()} FROM {Tbl(Table<T>())} WHERE {where} ORDER BY {Col("CreatedOn")} {order}, {Col("Id")} {order} {Paging()}", parameters)).ToList();
		}

		public async Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow
		{
			var parameters = new DynamicParameters();
			var where = Where<T>(departmentId, filter, parameters);
			return await ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl(Table<T>())} WHERE {where}", parameters);
		}

		public async Task InsertAsync<T>(T row) where T : WorkforceRow
		{
			if (row == null || row.DepartmentId <= 0 || !ValidId(row.Id)) throw new ArgumentException("A workforce row needs an id and a department.");
			var names = Properties(typeof(T)).Select(p => p.Name).ToArray();
			await ExecuteAsync($"INSERT INTO {Tbl(Table<T>())} ({Cols(names)}) VALUES ({string.Join(", ", names.Select(n => P + n))})", Parameters(row));
		}

		public async Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow
		{
			if (row == null || row.DepartmentId <= 0 || !ValidId(row.Id)) throw new ArgumentException("A workforce row needs an id and a department.");
			if (WorkforceTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException(Table<T>() + " rows are append-only.");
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

		public async Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow
		{
			if (WorkforceTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException(Table<T>() + " rows are append-only.");
			if (!ValidId(id)) return 0;
			return await ExecuteAsync($"DELETE FROM {Tbl(Table<T>())} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Id")} = {P}Id", new { DepartmentId = departmentId, Id = id });
		}

		public Task LockDepartmentAsync(int departmentId) => LockRecordsDepartmentAsync(departmentId, default);

		public async Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states,
			IReadOnlyCollection<(int Kind, string Id)> audiences, string claimedBy, string createdBy, bool unclaimedOnly, string categoryId,
			DateTime? dueBefore, int skip, int take)
		{
			if (skip < 0 || take <= 0 || take > MaxPage) throw new ArgumentException("Invalid workforce page.");
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			var conditions = new List<string> { $"{Col("DepartmentId")} = {P}DepartmentId" };

			// Every filter given narrows the list (AND); null means "no limit", an empty list matches nothing.
			parameters.Add("States", InListValue(states ?? ListStates));
			conditions.Add(InList("State", "States"));

			if (audiences != null)
			{
				var byKind = audiences.Where(a => !string.IsNullOrWhiteSpace(a.Id)).GroupBy(a => a.Kind).ToList();
				if (byKind.Count == 0)
					conditions.Add("1 = 0");
				else
				{
					var alternatives = new List<string>();
					for (var i = 0; i < byKind.Count; i++)
					{
						parameters.Add("AudienceKind" + i, byKind[i].Key);
						parameters.Add("AudienceIds" + i, InListValue(byKind[i].Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase)));
						alternatives.Add($"({Col("AudienceKind")} = {P}AudienceKind{i} AND {In("AudienceId", "AudienceIds" + i)})");
					}
					conditions.Add("(" + string.Join(" OR ", alternatives) + ")");
				}
			}

			if (claimedBy != null)
			{
				parameters.Add("ClaimedBy", claimedBy);
				conditions.Add(Equal("ClaimedByUserId", "ClaimedBy"));
			}

			if (createdBy != null)
			{
				parameters.Add("CreatedBy", createdBy);
				conditions.Add(Equal("CreatedBy", "CreatedBy"));
			}

			// A shared task nobody took: a Person task is the member's own whether or not it was started.
			if (unclaimedOnly)
				conditions.Add($"{Col("ClaimedByUserId")} IS NULL AND {Col("AudienceKind")} <> {(int)DepartmentTaskAudienceKinds.Person}");

			if (categoryId != null)
			{
				parameters.Add("CategoryId", categoryId);
				conditions.Add($"{Col("CategoryId")} = {P}CategoryId");
			}

			if (dueBefore.HasValue)
			{
				AddTimestamp(parameters, "DueBefore", dueBefore.Value);
				conditions.Add($"{Col("DueOn")} IS NOT NULL AND {Col("DueOn")} <= {P}DueBefore");
			}

			var where = string.Join(" AND ", conditions);
			var total = await ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl(TaskTable)} WHERE {where}", parameters);
			if (total == 0 || skip >= total)
				return (new List<DepartmentTask>(), total);

			parameters.Add("Skip", skip); parameters.Add("Take", take);
			// Soonest due first, undated last, then newest created; the id keeps pages stable.
			var sql = $"SELECT {Select<DepartmentTask>()} FROM {Tbl(TaskTable)} WHERE {where} " +
				$"ORDER BY CASE WHEN {Col("DueOn")} IS NULL THEN 1 ELSE 0 END, {Col("DueOn")} ASC, {Col("CreatedOn")} DESC, {Col("Id")} ASC {Paging()}";
			return ((await QueryAsync<DepartmentTask>(sql, parameters)).ToList(), total);
		}

		public async Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "Horizon", horizon);
			parameters.Add("Skip", 0); parameters.Add("Take", Math.Clamp(take, 1, MaxPage));
			var sql = $"SELECT {Select<DepartmentTask>()} FROM {Tbl(TaskTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("State")} IN ({OpenStateList}) AND {Col("DueOn")} IS NOT NULL AND {Col("DueOn")} <= {P}Horizon " +
				$"ORDER BY {Col("DueOn")} ASC, {Col("Id")} ASC {Paging()}";
			return (await QueryAsync<DepartmentTask>(sql, parameters)).ToList();
		}

		public async Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500)
		{
			var count = Math.Clamp(take, 1, MaxPage);
			var top = IsPostgres ? "" : $"TOP ({count}) ";
			var limit = IsPostgres ? $" LIMIT {count}" : "";
			var parameters = new DynamicParameters();
			AddTimestamp(parameters, "Horizon", horizon);
			parameters.Add("After", afterDepartmentId);
			var sql = $"SELECT DISTINCT {top}{Col("DepartmentId")} FROM {Tbl(TaskTable)} WHERE {Col("State")} IN ({OpenStateList}) " +
				$"AND {Col("DueOn")} IS NOT NULL AND {Col("DueOn")} <= {P}Horizon AND {Col("DepartmentId")} > {P}After ORDER BY {Col("DepartmentId")}{limit}";
			return (await QueryAsync<int>(sql, parameters)).ToList();
		}

		public async Task<int> NextTaskNumberAsync(int departmentId, int year)
		{
			var max = await ScalarAsync<int?>($"SELECT MAX({Col("NumberSequence")}) FROM {Tbl(TaskTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("NumberYear")} = {P}Year",
				new { DepartmentId = departmentId, Year = year });
			return (max ?? 0) + 1;
		}

		public async Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000)
		{
			if (!ValidId(taskId)) return new List<DepartmentTaskEvent>();
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("TaskId", taskId);
			parameters.Add("Skip", 0); parameters.Add("Take", Math.Clamp(take, 1, MaxPage));
			var sql = $"SELECT {Select<DepartmentTaskEvent>()} FROM {Tbl(EventTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TaskId")} = {P}TaskId " +
				$"ORDER BY {Col("CreatedOn")} ASC, {Col("Id")} ASC {Paging()}";
			return (await QueryAsync<DepartmentTaskEvent>(sql, parameters)).ToList();
		}

		public async Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds)
		{
			var wanted = (taskIds ?? Array.Empty<string>()).Where(ValidId).Distinct(StringComparer.Ordinal).ToList();
			var sent = new List<(string TaskId, int Kind, int Step)>();
			var kinds = $"{(int)DepartmentTaskEventKinds.ReminderSent}, {(int)DepartmentTaskEventKinds.Escalated}";
			for (var start = 0; start < wanted.Count; start += ListChunk)
			{
				var parameters = new DynamicParameters();
				parameters.Add("DepartmentId", departmentId);
				parameters.Add("TaskIds", InListValue(wanted.Skip(start).Take(ListChunk)));
				var rows = await QueryAsync<SentStepRow>($"SELECT DISTINCT {Cols("TaskId", "Kind", "Step")} FROM {Tbl(EventTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
					$"AND {Col("Kind")} IN ({kinds}) AND {InList("TaskId", "TaskIds")}", parameters);
				sent.AddRange(rows.Select(r => (r.TaskId, r.Kind, r.Step)));
			}
			return sent;
		}

		private static string ReviewTable => WorkforceTables.All[typeof(ChecklistReview)];

		public async Task<List<ChecklistReview>> DueReviewsAsync(int departmentId, DateTime horizon, int take = 1000)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "Horizon", horizon);
			parameters.Add("Skip", 0); parameters.Add("Take", Math.Clamp(take, 1, MaxPage));
			var sql = $"SELECT {Select<ChecklistReview>()} FROM {Tbl(ReviewTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("State")} = {(int)ChecklistReviewStates.Pending} AND {Col("DueOn")} IS NOT NULL AND {Col("DueOn")} <= {P}Horizon AND {Col("OverdueRaisedOn")} IS NULL " +
				$"ORDER BY {Col("DueOn")} ASC, {Col("Id")} ASC {Paging()}";
			return (await QueryAsync<ChecklistReview>(sql, parameters)).ToList();
		}

		public async Task<List<int>> DepartmentsWithDueReviewsAsync(DateTime horizon, int afterDepartmentId, int take = 500)
		{
			var count = Math.Clamp(take, 1, MaxPage);
			var top = IsPostgres ? "" : $"TOP ({count}) ";
			var limit = IsPostgres ? $" LIMIT {count}" : "";
			var parameters = new DynamicParameters();
			AddTimestamp(parameters, "Horizon", horizon);
			parameters.Add("After", afterDepartmentId);
			var sql = $"SELECT DISTINCT {top}{Col("DepartmentId")} FROM {Tbl(ReviewTable)} WHERE {Col("State")} = {(int)ChecklistReviewStates.Pending} " +
				$"AND {Col("DueOn")} IS NOT NULL AND {Col("DueOn")} <= {P}Horizon AND {Col("OverdueRaisedOn")} IS NULL AND {Col("DepartmentId")} > {P}After " +
				$"ORDER BY {Col("DepartmentId")}{limit}";
			return (await QueryAsync<int>(sql, parameters)).ToList();
		}

		// ---------------------------------------------------------------- SM10b recurrence and files (M0431)

		private static string RecurrenceTable => WorkforceTables.All[typeof(DepartmentTaskRecurrence)];

		private static string FileTable => WorkforceTables.All[typeof(DepartmentTaskFile)];

		public async Task<List<int>> DepartmentsWithActiveRecurrencesAsync(int afterDepartmentId, int take = 500)
		{
			var count = Math.Clamp(take, 1, MaxPage);
			var top = IsPostgres ? "" : $"TOP ({count}) ";
			var limit = IsPostgres ? $" LIMIT {count}" : "";
			var parameters = new DynamicParameters();
			parameters.Add("After", afterDepartmentId);
			parameters.Add("Active", true);
			var sql = $"SELECT DISTINCT {top}{Col("DepartmentId")} FROM {Tbl(RecurrenceTable)} WHERE {Col("IsActive")} = {P}Active AND {Col("DepartmentId")} > {P}After " +
				$"ORDER BY {Col("DepartmentId")}{limit}";
			return (await QueryAsync<int>(sql, parameters)).ToList();
		}

		public async Task<List<DepartmentTaskFile>> FileMetadataForTaskAsync(int departmentId, string taskId)
		{
			if (!ValidId(taskId)) return new List<DepartmentTaskFile>();
			var columns = Properties(typeof(DepartmentTaskFile)).Select(p => p.Name).Where(n => n != nameof(DepartmentTaskFile.Data)).ToArray();
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("TaskId", taskId);
			parameters.Add("Skip", 0); parameters.Add("Take", DepartmentTaskRules.MaxFilesPerTask * 4);
			var sql = $"SELECT {Cols(columns)} FROM {Tbl(FileTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TaskId")} = {P}TaskId " +
				$"ORDER BY {Col("CreatedOn")} ASC, {Col("Id")} ASC {Paging()}";
			return (await QueryAsync<DepartmentTaskFile>(sql, parameters)).ToList();
		}

		public async Task<List<DateTime>> WorkshiftStartsAsync(int departmentId, string workshiftId, DateTime fromUtc, DateTime untilUtc)
		{
			if (!ValidId(workshiftId)) return new List<DateTime>();
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId); parameters.Add("Id", workshiftId);
			AddTimestamp(parameters, "From", fromUtc); AddTimestamp(parameters, "Until", untilUtc);
			var sql = $"SELECT {Col("Day")} FROM {Tbl("WorkshiftDays")} WHERE {Col("WorkshiftId")} IN (SELECT {Col("WorkshiftId")} FROM {Tbl("Workshifts")} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("WorkshiftId")} = {P}Id AND {Col("DeletedOn")} IS NULL) AND {Col("Day")} >= {P}From AND {Col("Day")} < {P}Until ORDER BY {Col("Day")}";
			return (await QueryAsync<DateTime>(sql, parameters)).ToList();
		}

		public async Task<bool> WorkshiftExistsAsync(int departmentId, string workshiftId)
		{
			if (!ValidId(workshiftId)) return false;
			return await ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("Workshifts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("WorkshiftId")} = {P}Id AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, Id = workshiftId }) == 1;
		}

		public async Task<List<(DateTime Day, string StartTime, string EndTime, int? Hours)>> ShiftDaysAsync(int departmentId, int shiftId, DateTime fromDay, DateTime untilDay)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId); parameters.Add("ShiftId", shiftId);
			AddTimestamp(parameters, "From", fromDay.Date); AddTimestamp(parameters, "Until", untilDay.Date);
			var sql = $"SELECT d.{Col("Day")} AS {Col("Day")}, s.{Col("StartTime")} AS {Col("StartTime")}, s.{Col("EndTime")} AS {Col("EndTime")}, s.{Col("Hours")} AS {Col("Hours")} " +
				$"FROM {Tbl("ShiftDays")} d INNER JOIN {Tbl("Shifts")} s ON s.{Col("ShiftId")} = d.{Col("ShiftId")} " +
				$"WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND s.{Col("ShiftId")} = {P}ShiftId AND d.{Col("Day")} >= {P}From AND d.{Col("Day")} < {P}Until ORDER BY d.{Col("Day")}";
			return (await QueryAsync<ShiftDayRow>(sql, parameters)).Select(r => (r.Day, r.StartTime, r.EndTime, r.Hours)).ToList();
		}

		public async Task<bool> ShiftExistsAsync(int departmentId, int shiftId) =>
			await ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("Shifts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftId")} = {P}ShiftId",
				new { DepartmentId = departmentId, ShiftId = shiftId }) == 1;

		public async Task<List<DepartmentTask>> TasksForReportAsync(int departmentId, DateTime fromUtc, DateTime untilUtc, int take)
		{
			var columns = Properties(typeof(DepartmentTask)).Select(p => p.Name).Where(n => n != nameof(DepartmentTask.Content)).ToArray();
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "From", fromUtc); AddTimestamp(parameters, "Until", untilUtc);
			parameters.Add("Skip", 0); parameters.Add("Take", Math.Clamp(take, 1, MaxPage * 4));
			string Within(string column) => $"({Col(column)} >= {P}From AND {Col(column)} < {P}Until)";
			var sql = $"SELECT {Cols(columns)} FROM {Tbl(TaskTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND ({Within("CreatedOn")} OR {Within("DueOn")} OR {Within("CompletedOn")} OR {Within("CancelledOn")}) ORDER BY {Col("CreatedOn")} ASC, {Col("Id")} ASC {Paging()}";
			return (await QueryAsync<DepartmentTask>(sql, parameters)).ToList();
		}

		private sealed class ShiftDayRow
		{
			public DateTime Day { get; set; }
			public string StartTime { get; set; }
			public string EndTime { get; set; }
			public int? Hours { get; set; }
		}

		private sealed class SentStepRow
		{
			public string TaskId { get; set; }
			public int Kind { get; set; }
			public int Step { get; set; }
		}
	}
}
