using System;
using Resgrid.Model.WorkforcePay;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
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
		/// <summary>The most ids of one audience kind bound as separate SQL Server parameters (larger lists go as one JSON array).</summary>
		private const int MaxExpandedIds = 200;

		private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ColumnCache = new ConcurrentDictionary<Type, PropertyInfo[]>();

		/// <summary>The citext columns of the Workforce Pro PostgreSQL twins (M0428 onward; text everywhere else). Names are shared across the Workforce Pro
		/// tables: a column listed here is citext in every table that has it.</summary>
		private static readonly HashSet<string> CaseInsensitiveColumns = new HashSet<string>(StringComparer.Ordinal)
		{
			"CreatedBy", "DisplayNumber", "AudienceId", "ClaimedByUserId", "CompletedByUserId", "VerifiedByUserId", "CancelledByUserId", "SubjectUserId",
			// M0429 supervisor review: the submitter, the reviewer (a member id for a Person reviewer; role or group ids are digits) and editors.
			"SubmitterUserId", "ReviewerId", "ReviewedByUserId", "UpdatedBy",
			// M0430 shift logs: who signed the handover off, acknowledged it and finalized the log (its reviewer is ReviewedByUserId, above).
			"HandoverSignedByUserId", "AcknowledgedByUserId", "FinalizedByUserId",
			// M0443 time and pay: the member a pay row, card, entry, punch or ledger line belongs to, and who submitted, approved and locked a card.
			"UserId", "SubmittedByUserId", "ApprovedByUserId", "LockedByUserId",
			// M0457 crew anchors: the SM3 crew label on a shift-log anchor and a task recurrence ("A" matches "a", as the rotations compare it).
			"Crew",
			// SM8 bids and seniority: who recorded a pick, opened and closed a round (the bidder and seniority member are UserId, above).
			"ActorUserId", "OpenedBy", "ClosedBy",
			// M0461 activity points: who decided a correction.
			"DecidedByUserId"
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

		private static string CategoryTable => WorkforceTables.All[typeof(DepartmentTaskCategory)];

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
				else if (value is WorkforceRowRange range)
				{
					if (column.PropertyType != typeof(DateTime) && column.PropertyType != typeof(DateTime?))
						throw new ArgumentException("A range filters a date column only (" + property.Name + ").");
					if (range.From.HasValue) { AddTimestamp(parameters, name + "From", range.From.Value); conditions.Add($"{Col(column.Name)} >= {P}{name}From"); }
					if (range.Until.HasValue) { AddTimestamp(parameters, name + "Until", range.Until.Value); conditions.Add($"{Col(column.Name)} < {P}{name}Until"); }
				}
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

		public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow =>
			ListAsync<T>(departmentId, filter, skip, take, newestFirst, CancellationToken.None);

		public async Task<List<T>> ListAsync<T>(int departmentId, object filter, int skip, int take, bool newestFirst, CancellationToken cancellationToken) where T : WorkforceRow
		{
			if (skip < 0 || take <= 0 || take > MaxPage) throw new ArgumentException("Invalid workforce page.");
			var parameters = new DynamicParameters();
			var where = Where<T>(departmentId, filter, parameters);
			parameters.Add("Skip", skip); parameters.Add("Take", take);
			var order = newestFirst ? "DESC" : "ASC";
			return (await QueryAsync<T>($"SELECT {Select<T>()} FROM {Tbl(Table<T>())} WHERE {where} ORDER BY {Col("CreatedOn")} {order}, {Col("Id")} {order} {Paging()}", parameters,
				cancellationToken)).ToList();
		}

		public async Task<List<WorkforceTimePunch>> EffectivePunchesAsync(int departmentId, string userId, DateTime? fromUtc, DateTime? untilUtc, bool single = false, bool newestFirst = false)
		{
			var table = Tbl(Table<WorkforceTimePunch>());
			var args = new DynamicParameters(new { DepartmentId = departmentId, UserId = userId, Void = false });
			var where = $"p.{Col("DepartmentId")} = {P}DepartmentId AND p.{Equal("UserId", "UserId")} AND p.{Col("IsVoid")} = {P}Void";
			if (fromUtc.HasValue)
			{
				AddTimestamp(args, "FromUtc", fromUtc.Value);
				where += $" AND p.{Col("PunchedOn")} >= {P}FromUtc";
			}
			if (untilUtc.HasValue)
			{
				AddTimestamp(args, "UntilUtc", untilUtc.Value);
				where += $" AND p.{Col("PunchedOn")} < {P}UntilUtc";
			}
			// The replacement may be dated outside the requested window or itself have been voided.
			// Spell out the filtered index predicate so the optimizer can estimate the correction count.
			where += $" AND NOT EXISTS (SELECT 1 FROM {table} r WHERE r.{Col("DepartmentId")} = p.{Col("DepartmentId")} " +
				$"AND r.{Col("ReplacesPunchId")} IS NOT NULL AND r.{Col("ReplacesPunchId")} = p.{Col("Id")})";
			var order = newestFirst ? "DESC" : "ASC";
			var top = single && !IsPostgres ? "TOP (1) " : "";
			var limit = single && IsPostgres ? " LIMIT 1" : "";
			return (await QueryAsync<WorkforceTimePunch>($"SELECT {top}{Select<WorkforceTimePunch>()} FROM {table} p WHERE {where} " +
				$"ORDER BY {Col("PunchedOn")} {order}, {Col("CreatedOn")} {order}, {Col("Id")} {order}{limit}", args)).ToList();
		}

		public async Task<List<T>> ListInRangeAsync<T>(int departmentId, object filter, string dateColumn, DateTime fromInclusive, DateTime untilExclusive, int skip, int take,
			CancellationToken cancellationToken = default) where T : WorkforceRow
		{
			if (skip < 0 || take <= 0 || take > MaxPage) throw new ArgumentException("Invalid workforce page.");
			// The column name is checked against the row type's mapped DateTime columns; only parameters carry values.
			var column = Properties(typeof(T)).FirstOrDefault(p => p.Name == dateColumn && (p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?)))
				?? throw new ArgumentException("Unknown workforce date column " + dateColumn + ".");
			var parameters = new DynamicParameters();
			var where = Where<T>(departmentId, filter, parameters);
			AddTimestamp(parameters, "RangeFrom", fromInclusive); AddTimestamp(parameters, "RangeUntil", untilExclusive);
			parameters.Add("Skip", skip); parameters.Add("Take", take);
			return (await QueryAsync<T>($"SELECT {Select<T>()} FROM {Tbl(Table<T>())} WHERE {where} AND {Col(column.Name)} >= {P}RangeFrom AND {Col(column.Name)} < {P}RangeUntil " +
				$"ORDER BY {Col("CreatedOn")} ASC, {Col("Id")} ASC {Paging()}", parameters, cancellationToken)).ToList();
		}

		public async Task<List<T>> ListOverlappingAsync<T>(int departmentId, string startColumn, string endColumn, DateTime from, DateTime until, int skip = 0, int take = 500,
			bool newestFirst = false, CancellationToken cancellationToken = default) where T : WorkforceRow
		{
			if (skip < 0 || take <= 0 || take > MaxPage) throw new ArgumentException("Invalid workforce page.");
			// The column names are checked against the row type (only parameters carry caller values).
			var columns = Properties(typeof(T)).ToDictionary(p => p.Name, p => p, StringComparer.Ordinal);
			if (!columns.TryGetValue(startColumn ?? string.Empty, out var start) || start.PropertyType != typeof(DateTime)
				|| !columns.TryGetValue(endColumn ?? string.Empty, out var end) || end.PropertyType != typeof(DateTime))
				throw new ArgumentException("Unknown workforce date column.");
			var parameters = new DynamicParameters();
			var where = Where<T>(departmentId, null, parameters);
			AddTimestamp(parameters, "RangeFrom", from);
			AddTimestamp(parameters, "RangeUntil", until);
			parameters.Add("Skip", skip); parameters.Add("Take", take);
			var order = newestFirst ? "DESC" : "ASC";
			return (await QueryAsync<T>($"SELECT {Select<T>()} FROM {Tbl(Table<T>())} WHERE {where} AND {Col(start.Name)} < {P}RangeUntil AND {Col(end.Name)} >= {P}RangeFrom " +
				$"ORDER BY {Col("CreatedOn")} {order}, {Col("Id")} {order} {Paging()}", parameters, cancellationToken)).ToList();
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

		public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow => UpdateColumnsAsync(row, expectedRevision, null);

		public Task<bool> UpdateKeepingColumnsAsync<T>(T row, int? expectedRevision, IReadOnlyCollection<string> keepColumns) where T : WorkforceRow =>
			UpdateColumnsAsync(row, expectedRevision, keepColumns);

		/// <summary>The UPDATE of every writable column but <paramref name="keepColumns"/> (left as stored; checked against the row type, never Revision).</summary>
		private async Task<bool> UpdateColumnsAsync<T>(T row, int? expectedRevision, IReadOnlyCollection<string> keepColumns) where T : WorkforceRow
		{
			if (row == null || row.DepartmentId <= 0 || !ValidId(row.Id)) throw new ArgumentException("A workforce row needs an id and a department.");
			if (WorkforceTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException(Table<T>() + " rows are append-only.");
			var keep = new HashSet<string>(keepColumns ?? Array.Empty<string>(), StringComparer.Ordinal);
			var columns = Properties(typeof(T)).Select(p => p.Name).ToList();
			if (keep.Any(k => !columns.Contains(k) || k == "Revision")) throw new ArgumentException("Unknown workforce column to keep.");
			var names = columns.Where(n => n != "Id" && n != "DepartmentId" && n != "CreatedOn" && n != "CreatedBy" && !keep.Contains(n)).ToArray();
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

		public Task LockDepartmentAsync(int departmentId, CancellationToken cancellationToken) => LockRecordsDepartmentAsync(departmentId, cancellationToken);

		public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states,
			IReadOnlyCollection<(int Kind, string Id)> audiences, string claimedBy, string createdBy, bool unclaimedOnly, string categoryId,
			DateTime? dueBefore, int skip, int take) =>
			QueryTasksAsync(departmentId, new DepartmentTaskRowQuery
			{
				States = states, Audiences = audiences, ClaimedBy = claimedBy, CreatedBy = createdBy, UnclaimedOnly = unclaimedOnly, CategoryId = categoryId, DueBefore = dueBefore
			}, skip, take);

		public async Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, DepartmentTaskRowQuery query, int skip, int take, CancellationToken cancellationToken = default)
		{
			if (skip < 0 || take <= 0 || take > MaxPage) throw new ArgumentException("Invalid workforce page.");
			var parameters = new DynamicParameters();
			var where = TaskConditions(departmentId, query, parameters);
			var total = await ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl(TaskTable)} t WHERE {where}", parameters, cancellationToken);
			if (total == 0 || skip >= total)
				return (new List<DepartmentTask>(), total);

			parameters.Add("Skip", skip); parameters.Add("Take", take);
			// Soonest due first, undated last, then newest created; the id keeps pages stable.
			var sql = $"SELECT {Select<DepartmentTask>()} FROM {Tbl(TaskTable)} t WHERE {where} " +
				$"ORDER BY CASE WHEN {Col("DueOn")} IS NULL THEN 1 ELSE 0 END, {Col("DueOn")} ASC, {Col("CreatedOn")} DESC, {Col("Id")} ASC {Paging()}";
			return ((await QueryAsync<DepartmentTask>(sql, parameters, cancellationToken)).ToList(), total);
		}

		public async Task<List<DepartmentTaskOwnerCount>> TaskOwnerCountsAsync(int departmentId, DepartmentTaskRowQuery query, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			var where = TaskConditions(departmentId, query, parameters);
			var person = (int)DepartmentTaskAudienceKinds.Person;
			// The owner as DepartmentTasksService.OwnerOf names it: the claimer, else the Person audience; null for an unclaimed shared task.
			var owner = $"CASE WHEN {Col("ClaimedByUserId")} IS NOT NULL AND {Col("ClaimedByUserId")} <> '' THEN {Col("ClaimedByUserId")} " +
				$"WHEN {Col("AudienceKind")} = {person} THEN {Col("AudienceId")} ELSE NULL END";
			var sql = $"SELECT o.{Col("OwnerUserId")} AS {Col("OwnerUserId")}, o.{Col("Shared")} AS {Col("Shared")}, COUNT(1) AS {Col("Total")} FROM " +
				$"(SELECT {owner} AS {Col("OwnerUserId")}, CASE WHEN {Col("AudienceKind")} = {person} THEN 0 ELSE 1 END AS {Col("Shared")} FROM {Tbl(TaskTable)} t WHERE {where}) o " +
				$"GROUP BY o.{Col("OwnerUserId")}, o.{Col("Shared")}";
			return (await QueryAsync<OwnerCountRow>(sql, parameters, cancellationToken))
				.Select(r => new DepartmentTaskOwnerCount { OwnerUserId = r.OwnerUserId, Shared = r.Shared != 0, Count = (int)Math.Min(int.MaxValue, Math.Max(0, r.Total ?? 0)) }).ToList();
		}

		private sealed class OwnerCountRow
		{
			public string OwnerUserId { get; set; }
			public int Shared { get; set; }
			public long? Total { get; set; }
		}

		public async Task<List<string>> TaskCategoryIdsAsync(int departmentId, IReadOnlyCollection<int> sourceKinds, CancellationToken cancellationToken = default)
		{
			var kinds = (sourceKinds ?? Array.Empty<int>()).Distinct().ToArray();
			if (kinds.Length == 0) return new List<string>();
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("SourceKinds", InListValue(kinds));
			return (await QueryAsync<string>($"SELECT DISTINCT {Col("CategoryId")} FROM {Tbl(TaskTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("CategoryId")} IS NOT NULL AND {InList("SourceKind", "SourceKinds")}", parameters, cancellationToken)).ToList();
		}

		/// <summary>
		/// The WHERE clause of a task list over "{TaskTable} t": every filter given narrows the list (AND); null means "no limit", an empty list
		/// matches nothing. The SQL shape is built here from the values (never a null parameter tested in SQL, which PostgreSQL cannot type).
		/// </summary>
		private string TaskConditions(int departmentId, DepartmentTaskRowQuery query, DynamicParameters parameters)
		{
			query ??= new DepartmentTaskRowQuery();
			parameters.Add("DepartmentId", departmentId);
			var conditions = new List<string> { $"{Col("DepartmentId")} = {P}DepartmentId" };

			parameters.Add("States", InListValue(query.States ?? ListStates));
			conditions.Add(InList("State", "States"));

			if (query.Audiences != null)
				conditions.Add(AudienceMatch(query.Audiences, parameters));

			if (query.ClaimedBy != null)
			{
				parameters.Add("ClaimedBy", query.ClaimedBy);
				conditions.Add(Equal("ClaimedByUserId", "ClaimedBy"));
			}

			if (query.CreatedBy != null)
			{
				parameters.Add("CreatedBy", query.CreatedBy);
				conditions.Add(Equal("CreatedBy", "CreatedBy"));
			}

			// The member's own work: the Person audience is them, or they claimed it (the Mine lane, one paged read).
			if (query.MineOf != null)
			{
				parameters.Add("MineOf", query.MineOf);
				conditions.Add($"(({Col("AudienceKind")} = {(int)DepartmentTaskAudienceKinds.Person} AND {Equal("AudienceId", "MineOf")}) OR {Equal("ClaimedByUserId", "MineOf")})");
			}

			// A shared task nobody took: a Person task is the member's own whether or not it was started.
			if (query.UnclaimedOnly)
				conditions.Add($"{Col("ClaimedByUserId")} IS NULL AND {Col("AudienceKind")} <> {(int)DepartmentTaskAudienceKinds.Person}");

			// "Created by me for others": a Person task for its own creator is a self task (D35). Both columns are citext on PostgreSQL and use
			// the case-insensitive collation on SQL Server, as the service's comparison does; the IS NOT NULL guards keep the NOT two-valued.
			if (query.ExcludeSelfTasks)
				conditions.Add($"NOT ({Col("AudienceKind")} = {(int)DepartmentTaskAudienceKinds.Person} AND {Col("AudienceId")} IS NOT NULL AND {Col("CreatedBy")} IS NOT NULL " +
					$"AND {Col("AudienceId")} = {Col("CreatedBy")})");

			if (query.CategoryId != null)
			{
				parameters.Add("CategoryId", query.CategoryId);
				conditions.Add($"{Col("CategoryId")} = {P}CategoryId");
			}

			if (query.DueFrom.HasValue)
			{
				AddTimestamp(parameters, "DueFrom", query.DueFrom.Value);
				conditions.Add($"{Col("DueOn")} IS NOT NULL AND {Col("DueOn")} >= {P}DueFrom");
			}

			if (query.DueBefore.HasValue)
			{
				AddTimestamp(parameters, "DueBefore", query.DueBefore.Value);
				conditions.Add($"{Col("DueOn")} IS NOT NULL AND {Col("DueOn")} <= {P}DueBefore");
			}

			// A completion window [CompletedFrom, CompletedBefore): applied before the count and the page, so in-window completions are never
			// crowded out by older ones.
			if (query.CompletedFrom.HasValue)
			{
				AddTimestamp(parameters, "CompletedFrom", query.CompletedFrom.Value);
				conditions.Add($"{Col("CompletedOn")} IS NOT NULL AND {Col("CompletedOn")} >= {P}CompletedFrom");
			}

			if (query.CompletedBefore.HasValue)
			{
				AddTimestamp(parameters, "CompletedBefore", query.CompletedBefore.Value);
				conditions.Add($"{Col("CompletedOn")} IS NOT NULL AND {Col("CompletedOn")} < {P}CompletedBefore");
			}

			// The owner as TaskOwnerCountsAsync names it (the claimer, else the Person audience) is one of the given members.
			if (query.OwnerIn != null)
			{
				var owners = query.OwnerIn.Where(o => !string.IsNullOrWhiteSpace(o)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
				if (owners.Length == 0) conditions.Add("1 = 0");
				else
				{
					var claimed = $"{Col("ClaimedByUserId")} IS NOT NULL AND {Col("ClaimedByUserId")} <> ''";
					var unclaimed = $"({Col("ClaimedByUserId")} IS NULL OR {Col("ClaimedByUserId")} = '')";
					conditions.Add($"(({claimed} AND {IdIn("ClaimedByUserId", owners, "OwnersClaimed", parameters)}) OR ({unclaimed} AND " +
						$"{Col("AudienceKind")} = {(int)DepartmentTaskAudienceKinds.Person} AND {IdIn("AudienceId", owners, "OwnersPerson", parameters)}))");
				}
			}

			// Done is final unless its category requires verification (then it awaits a verifier); other states pass.
			if (query.DoneAwaitingVerificationOnly)
			{
				parameters.Add("Verifying", true);
				conditions.Add($"({Col("State")} <> {(int)DepartmentTaskStates.Done} OR EXISTS (SELECT 1 FROM {Tbl(CategoryTable)} c WHERE c.{Col("DepartmentId")} = t.{Col("DepartmentId")} " +
					$"AND c.{Col("Id")} = t.{Col("CategoryId")} AND c.{Col("RequiresVerification")} = {P}Verifying))");
			}

			return string.Join(" AND ", conditions);
		}

		/// <summary>
		/// (AudienceKind, AudienceId) pairs, ids matched case-insensitively. On SQL Server Dapper expands an IN list into one parameter per id (2,100
		/// per command at most), so a long list (a locked manager's group members) goes as one JSON array read with OPENJSON; PostgreSQL binds any
		/// list as one array parameter already.
		/// </summary>
		private string AudienceMatch(IReadOnlyCollection<(int Kind, string Id)> audiences, DynamicParameters parameters)
		{
			var byKind = audiences.Where(a => !string.IsNullOrWhiteSpace(a.Id)).GroupBy(a => a.Kind).ToList();
			if (byKind.Count == 0) return "1 = 0";
			var alternatives = new List<string>();
			for (var i = 0; i < byKind.Count; i++)
			{
				var ids = byKind[i].Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
				parameters.Add("AudienceKind" + i, byKind[i].Key);
				alternatives.Add($"({Col("AudienceKind")} = {P}AudienceKind{i} AND {IdIn("AudienceId", ids, "AudienceIds" + i, parameters)})");
			}
			return "(" + string.Join(" OR ", alternatives) + ")";
		}

		/// <summary>"col IN (ids)" for a member or audience id column (case-insensitive, citext-cast on PostgreSQL); a list longer than
		/// <see cref="MaxExpandedIds"/> goes to SQL Server as one JSON array read with OPENJSON (Dapper would bind one parameter per id).</summary>
		private string IdIn(string column, string[] ids, string parameterName, DynamicParameters parameters)
		{
			if (!IsPostgres && ids.Length > MaxExpandedIds)
			{
				parameters.Add(parameterName, JsonSerializer.Serialize(ids), System.Data.DbType.String, size: -1);
				return $"{Col(column)} IN (SELECT [value] FROM OPENJSON({P}{parameterName}))";
			}
			parameters.Add(parameterName, InListValue(ids));
			return In(column, parameterName);
		}

		public Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000) => DueTasksPageAsync(departmentId, horizon, null, null, take);

		public async Task<List<DepartmentTask>> DueTasksPageAsync(int departmentId, DateTime horizon, DateTime? afterDueOn, string afterId, int take, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "Horizon", horizon);
			parameters.Add("Skip", 0); parameters.Add("Take", Math.Clamp(take, 1, MaxPage));
			// Keyset paging on the (DueOn, Id) order: the next page starts after the previous page's last task, whatever changed meanwhile.
			var after = string.Empty;
			if (afterDueOn.HasValue && afterId != null)
			{
				AddTimestamp(parameters, "AfterDueOn", afterDueOn.Value);
				parameters.Add("AfterId", afterId);
				after = $"AND ({Col("DueOn")} > {P}AfterDueOn OR ({Col("DueOn")} = {P}AfterDueOn AND {Col("Id")} > {P}AfterId)) ";
			}
			var sql = $"SELECT {Select<DepartmentTask>()} FROM {Tbl(TaskTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("State")} IN ({OpenStateList}) AND {Col("DueOn")} IS NOT NULL AND {Col("DueOn")} <= {P}Horizon {after}" +
				$"ORDER BY {Col("DueOn")} ASC, {Col("Id")} ASC {Paging()}";
			return (await QueryAsync<DepartmentTask>(sql, parameters, cancellationToken)).ToList();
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
			// The newest page (a comment added after the first thousand events still shows), handed back in timeline order.
			var sql = $"SELECT {Select<DepartmentTaskEvent>()} FROM {Tbl(EventTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TaskId")} = {P}TaskId " +
				$"ORDER BY {Col("CreatedOn")} DESC, {Col("Id")} DESC {Paging()}";
			var rows = (await QueryAsync<DepartmentTaskEvent>(sql, parameters)).ToList();
			rows.Reverse();
			return rows;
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

		public async Task<List<Resgrid.Model.ShiftDay>> ShiftDaysAsync(int departmentId, int shiftId, DateTime fromDay, DateTime untilDay)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId); parameters.Add("ShiftId", shiftId);
			AddTimestamp(parameters, "From", fromDay.Date); AddTimestamp(parameters, "Until", untilDay.Date);
			var sql = $"SELECT d.{Col("ShiftDayId")} AS {Col("ShiftDayId")}, d.{Col("Day")} AS {Col("Day")}, d.{Col("StartsOnUtc")} AS {Col("StartsOnUtc")}, d.{Col("EndsOnUtc")} AS {Col("EndsOnUtc")}, " +
				$"s.{Col("StartTime")} AS {Col("StartTime")}, s.{Col("EndTime")} AS {Col("EndTime")}, s.{Col("Hours")} AS {Col("Hours")}, " +
				$"s.{Col("StartMinuteOfDay")} AS {Col("StartMinuteOfDay")}, s.{Col("DurationMinutes")} AS {Col("DurationMinutes")} " +
				$"FROM {Tbl("ShiftDays")} d INNER JOIN {Tbl("Shifts")} s ON s.{Col("ShiftId")} = d.{Col("ShiftId")} " +
				$"WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND s.{Col("ShiftId")} = {P}ShiftId AND d.{Col("Day")} >= {P}From AND d.{Col("Day")} < {P}Until ORDER BY d.{Col("Day")}";
			var rows = (await QueryAsync<ShiftDayRow>(sql, parameters)).ToList();
			if (rows.Count == 0) return new List<Resgrid.Model.ShiftDay>();
			// One shift: its times ride on every day (stored instants first, the times as the fallback, ShiftTimes.UtcWindowIn).
			var first = rows[0];
			var shift = new Resgrid.Model.Shift
			{
				ShiftId = shiftId, DepartmentId = departmentId, StartTime = first.StartTime, EndTime = first.EndTime, Hours = first.Hours,
				StartMinuteOfDay = first.StartMinuteOfDay, DurationMinutes = first.DurationMinutes
			};
			return rows.Select(r => new Resgrid.Model.ShiftDay
			{
				ShiftDayId = r.ShiftDayId, ShiftId = shiftId, Day = r.Day, Shift = shift,
				StartsOnUtc = r.StartsOnUtc.HasValue ? DateTime.SpecifyKind(r.StartsOnUtc.Value, DateTimeKind.Utc) : null,
				EndsOnUtc = r.EndsOnUtc.HasValue ? DateTime.SpecifyKind(r.EndsOnUtc.Value, DateTimeKind.Utc) : null
			}).ToList();
		}

		public async Task<bool> ShiftExistsAsync(int departmentId, int shiftId) =>
			await ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("Shifts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftId")} = {P}ShiftId",
				new { DepartmentId = departmentId, ShiftId = shiftId }) == 1;

		public async Task<List<DepartmentTask>> TasksForReportAsync(int departmentId, DateTime fromUtc, DateTime untilUtc, IReadOnlyCollection<(int Kind, string Id)> audiences, int take,
			CancellationToken cancellationToken = default)
		{
			var columns = Properties(typeof(DepartmentTask)).Select(p => p.Name).Where(n => n != nameof(DepartmentTask.Content)).ToArray();
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "From", fromUtc); AddTimestamp(parameters, "Until", untilUtc);
			parameters.Add("Skip", 0); parameters.Add("Take", Math.Clamp(take, 1, MaxPage * 4 + 1)); // the report reads its cap plus one (Truncated)
			string Within(string column) => $"({Col(column)} >= {P}From AND {Col(column)} < {P}Until)";
			// A locked manager's scope narrows the rows before the limit, so other groups' tasks never fill the report or mark it truncated.
			var scope = audiences == null ? string.Empty : "AND " + AudienceMatch(audiences, parameters) + " ";
			var sql = $"SELECT {Cols(columns)} FROM {Tbl(TaskTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND ({Within("CreatedOn")} OR {Within("DueOn")} OR {Within("CompletedOn")} OR {Within("CancelledOn")}) {scope}ORDER BY {Col("CreatedOn")} ASC, {Col("Id")} ASC {Paging()}";
			return (await QueryAsync<DepartmentTask>(sql, parameters, cancellationToken)).ToList();
		}

		public Task<List<DepartmentTask>> TasksForReportAsync(int departmentId, DateTime fromUtc, DateTime untilUtc, int take) =>
			TasksForReportAsync(departmentId, fromUtc, untilUtc, null, take);

		private sealed class ShiftDayRow
		{
			public DateTime Day { get; set; }
			public string StartTime { get; set; }
			public string EndTime { get; set; }
			public int? Hours { get; set; }
			public int ShiftDayId { get; set; }
			public DateTime? StartsOnUtc { get; set; }
			public DateTime? EndsOnUtc { get; set; }
			public int? StartMinuteOfDay { get; set; }
			public int? DurationMinutes { get; set; }
		}

		private sealed class SentStepRow
		{
			public string TaskId { get; set; }
			public int Kind { get; set; }
			public int Step { get; set; }
		}
	}
}
