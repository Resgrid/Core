using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Shared plumbing for the Records (RMS) repositories: unit-of-work-aware connection handling, the
	/// dialect ternary (lowercase unquoted identifiers on PostgreSQL, bracketed PascalCase on SQL Server),
	/// and the IN-list form each dialect needs (Dapper does not expand IN @list on Npgsql). Every query
	/// here begins at DepartmentId; there is no ID-only lookup (RMS plan section 5.8).
	/// </summary>
	public abstract class RmsRepositoryBase<T> : RepositoryBase<T> where T : class, IEntity
	{
		protected readonly IConnectionProvider ConnectionProvider;
		protected readonly SqlConfiguration SqlConfiguration;
		protected readonly IUnitOfWork UnitOfWork;

		public override async Task<T> InsertAsync(T entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			if (entity is RmsOperationalRecord || entity is RmsIncidentReport) return await WritePreservingHoldsAsync(entity, true, firstLevelOnly, cancellationToken);
			var guarded = RmsRetentionRepository.ContentTables.Contains(entity.TableName) || entity.TableName == "RmsRevisions" || entity.TableName == "RmsIncidentAnalyses" || entity.TableName == "RmsSubmissions" || entity.TableName == "RmsSubmissionExchanges";
			if (!guarded) return await base.InsertAsync(entity, cancellationToken, firstLevelOnly);
			var recordId = (string)entity.GetType().GetProperty(entity.TableName == "RmsIncidentAnalyses" ? "IncidentReportId" : "RecordId").GetValue(entity);
			var departmentId = (int)entity.GetType().GetProperty("DepartmentId").GetValue(entity);
			var owns = UnitOfWork.Transaction == null;
			UnitOfWork.CreateOrGetConnection();
			try
			{
				await LockLiveContentParentAsync(departmentId, recordId, cancellationToken);
				var result = await base.InsertAsync(entity, cancellationToken, firstLevelOnly);
				if (owns) UnitOfWork.CommitChanges();
				return result;
			}
			catch { if (owns) UnitOfWork.DiscardChanges(); throw; }
		}

		public override Task<T> UpdateAsync(T entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> entity is RmsOperationalRecord || entity is RmsIncidentReport ? WritePreservingHoldsAsync(entity, false, firstLevelOnly, cancellationToken) : base.UpdateAsync(entity, cancellationToken, firstLevelOnly);

		private async Task<T> WritePreservingHoldsAsync(T entity, bool insert, bool firstLevelOnly, CancellationToken ct)
		{
			var op = entity as RmsOperationalRecord; var incident = entity as RmsIncidentReport;
			var department = op?.DepartmentId ?? incident.DepartmentId; var id = op?.RmsOperationalRecordId ?? incident.RmsIncidentReportId;
			var owns = UnitOfWork.Transaction == null; UnitOfWork.CreateOrGetConnection();
			try
			{
				await LockRecordsDepartmentAsync(department, ct);
				if (!insert) await PreserveCurrentHoldMembershipAsync(department, id, op != null, ct);
				var result = insert ? await base.InsertAsync(entity, ct, firstLevelOnly) : await base.UpdateAsync(entity, ct, firstLevelOnly);
				await PreserveCurrentHoldMembershipAsync(department, id, op != null, ct);
				if (owns) UnitOfWork.CommitChanges(); return result;
			}
			catch { if (owns) UnitOfWork.DiscardChanges(); throw; }
		}

		protected async Task PreserveCurrentHoldMembershipAsync(int department, string recordId, bool operational, CancellationToken ct)
		{
			var table = operational ? "RmsOperationalRecords" : "RmsIncidentReports"; var id = operational ? "RmsOperationalRecordId" : "RmsIncidentReportId";
			var occurred = $"COALESCE(r.{Col(operational ? "StartedOn" : "CallCreatedOn")}, r.{Col("CreatedOn")})";
			var recordFilter = recordId == null ? "" : $" AND r.{Col(id)}={P}Id";
			await ExecuteAsync($@"INSERT INTO {Tbl("RmsRecordLegalHoldMembers")} ({Cols("DepartmentId", "HoldId", "RecordId", "MatchedOn")})
SELECT h.{Col("DepartmentId")},h.{Col("RmsRecordLegalHoldId")},r.{Col(id)},{P}Now FROM {Tbl("RmsRecordLegalHolds")} h JOIN {Tbl(table)} r ON r.{Col("DepartmentId")}=h.{Col("DepartmentId")}
WHERE h.{Col("DepartmentId")}={P}DepartmentId {recordFilter} AND r.{Col("PurgedOn")} IS NULL AND r.{Col("DeletedOn")} IS NULL AND h.{Col("ReleasedOn")} IS NULL
AND (h.{Col("RecordId")}=r.{Col(id)} OR (h.{Col("RecordId")} IS NULL AND (h.{Col("DefinitionKey")} IS NULL OR h.{Col("DefinitionKey")}=r.{Col("DefinitionKey")}) AND (h.{Col("PeriodStart")} IS NULL OR {occurred}>=h.{Col("PeriodStart")}) AND (h.{Col("PeriodEnd")} IS NULL OR {occurred}<=h.{Col("PeriodEnd")})))
AND NOT EXISTS (SELECT 1 FROM {Tbl("RmsRecordLegalHoldMembers")} m WHERE m.{Col("DepartmentId")}=h.{Col("DepartmentId")} AND m.{Col("HoldId")}=h.{Col("RmsRecordLegalHoldId")} AND m.{Col("RecordId")}=r.{Col(id)})", new { DepartmentId = department, Id = recordId, Now = DateTime.UtcNow }, ct);
		}

		protected async Task LockLiveContentParentAsync(int departmentId, string recordId, CancellationToken cancellationToken)
		{
			await LockRecordsDepartmentAsync(departmentId, cancellationToken);
			var key = new { DepartmentId = departmentId, Id = recordId };
			foreach (var table in new[] { "RmsOperationalRecords", "RmsIncidentReports" })
			{
				var id = table == "RmsOperationalRecords" ? "RmsOperationalRecordId" : "RmsIncidentReportId";
				if (await ExecuteAsync($"UPDATE {Tbl(table)} SET {Col("RowVersion")} = {Col("RowVersion")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col(id)} = {P}Id AND {Col("PurgedOn")} IS NULL AND {Col("DeletedOn")} IS NULL", key, cancellationToken) == 1) return;
			}
			var parent = await QueryFirstOrDefaultAsync<RmsIncidentAnalysis>($"SELECT {Cols("IncidentReportId")} FROM {Tbl("RmsIncidentAnalyses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsIncidentAnalysisId")} = {P}Id AND {Col("DeletedOn")} IS NULL", key, cancellationToken);
			if (parent != null)
			{
				await LockLiveContentParentAsync(departmentId, parent.IncidentReportId, cancellationToken);
				if (await ExecuteAsync($"UPDATE {Tbl("RmsIncidentAnalyses")} SET {Col("RowVersion")} = {Col("RowVersion")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsIncidentAnalysisId")} = {P}Id AND {Col("DeletedOn")} IS NULL", key, cancellationToken) == 1) return;
			}
			throw new InvalidOperationException("Content cannot be written to a missing or purged RMS record.");
		}

		protected RmsRepositoryBase(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			ConnectionProvider = connectionProvider;
			SqlConfiguration = sqlConfiguration;
			UnitOfWork = unitOfWork;
		}

		protected static bool IsPostgres => DataConfig.DatabaseType == DatabaseTypes.Postgres;

		/// <summary>PostgreSQL 23505 or SQL Server 2601/2627: the one insert failure an insert-then-update race is allowed to absorb.</summary>
		protected internal static bool IsUniqueViolation(Exception ex)
		{
			if (ex is Npgsql.PostgresException postgres)
				return postgres.SqlState == "23505";
			if (ex is Microsoft.Data.SqlClient.SqlException sql)
				return sql.Number == 2601 || sql.Number == 2627;
			return false;
		}

		// Records store UTC clock values in PostgreSQL timestamp columns without a time zone.
		// DateTime2 preserves precision on both providers, but Npgsql requires an Unspecified kind.
		protected static DateTime DatabaseTimestamp(DateTime value)
			=> IsPostgres ? DateTime.SpecifyKind(value, DateTimeKind.Unspecified) : value;

		protected string P => SqlConfiguration.ParameterNotation;

		/// <summary>Schema-qualified table reference in the dialect's identifier style.</summary>
		protected string Tbl(string name)
		{
			return IsPostgres
				? $"{SqlConfiguration.SchemaName}.{name.ToLowerInvariant()}"
				: $"{SqlConfiguration.SchemaName}.[{name}]";
		}

		/// <summary>Column reference in the dialect's identifier style.</summary>
		protected static string Col(string name)
		{
			return IsPostgres ? name.ToLowerInvariant() : $"[{name}]";
		}

		/// <summary>Column list for an explicit SELECT (never SELECT * when a column must be excluded).</summary>
		protected static string Cols(params string[] names)
		{
			return string.Join(", ", names.Select(Col));
		}

		/// <summary>"col IN @Param" on SQL Server; "col = ANY(@Param)" on PostgreSQL.</summary>
		protected string InList(string column, string parameterName, string alias = null)
		{
			var col = alias == null ? Col(column) : alias + "." + Col(column);
			return IsPostgres
				? $"{col} = ANY({P}{parameterName})"
				: $"{col} IN {P}{parameterName}";
		}

		/// <summary>
		/// A string parameter compared with a citext column: "@Param::citext" on PostgreSQL, "@Param" on SQL Server. Npgsql binds a
		/// C# string as text, and citext = text resolves to text = text, which is case-sensitive and cannot use the column's
		/// index; the cast gives the case-insensitive, indexed match SQL Server's collation gives.
		/// </summary>
		protected string CaseInsensitive(string parameterName)
		{
			return IsPostgres ? $"{P}{parameterName}::citext" : $"{P}{parameterName}";
		}

		/// <summary><see cref="InList"/> against a citext column (see <see cref="CaseInsensitive"/>).</summary>
		protected string CaseInsensitiveInList(string column, string parameterName, string alias = null)
		{
			var col = alias == null ? Col(column) : alias + "." + Col(column);
			return IsPostgres
				? $"{col} = ANY({P}{parameterName}::citext[])"
				: $"{col} IN {P}{parameterName}";
		}

		/// <summary>Keep the declared parameter type enumerable so Dapper expands SQL Server lists; Npgsql binds the same array to ANY.</summary>
		protected static int[] InListValue(IEnumerable<int> values) => (values ?? Enumerable.Empty<int>()).ToArray();

		protected static string[] InListValue(IEnumerable<string> values) => (values ?? Enumerable.Empty<string>()).ToArray();

		protected static string Concat(params string[] parts)
		{
			return string.Join(IsPostgres ? " || " : " + ", parts);
		}

		protected static string YearOf(string columnExpression)
		{
			return IsPostgres ? $"EXTRACT(YEAR FROM {columnExpression})::int" : $"YEAR({columnExpression})";
		}

		/// <summary>
		/// A list filter on a department-formatted number: <paramref name="numberExpression"/> holds the search's letter and digit
		/// runs in that order, ignoring case (IdentifierSearchKeys.ContainsParts), so "WO-26-0007", "26 0007" or "0007" find
		/// WO26-0007 whatever separators the pattern uses. The runs hold only letters and digits, so nothing in them is a LIKE
		/// wildcard. Null when the search has no letters or digits: the caller adds no clause.
		/// </summary>
		protected string NumberContains(string numberExpression, string search, DynamicParameters parameters, string name = "NumberSearch")
		{
			var parts = IdentifierSearchKeys.TypedParts(search);
			if (parts.Count == 0)
				return null;

			parameters.Add(name, "%" + string.Join("%", parts) + "%");
			return $"{numberExpression} {(IsPostgres ? "ILIKE" : "LIKE")} {P}{name}";
		}

		/// <summary>An integer column as text, for a number filter over rows that predate their stored DisplayNumber.</summary>
		protected static string IntegerAsText(string columnExpression)
		{
			return IsPostgres ? $"CAST({columnExpression} AS text)" : $"CAST({columnExpression} AS nvarchar(20))";
		}

		/// <summary>
		/// The numbering years among <paramref name="windows"/> that <paramref name="dateExpression"/> falls in for some live row
		/// of the department, newest first: a department-local or fiscal year is a window, not a YEAR() of the stored UTC date.
		/// </summary>
		protected Task<IEnumerable<int>> NumberingYearsAsync(string table, string dateExpression, int departmentId, IReadOnlyList<NumberingYearWindow> windows)
		{
			if (windows == null || windows.Count == 0)
				return Task.FromResult<IEnumerable<int>>(new List<int>());

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			var year = new StringBuilder("CASE");
			for (var i = 0; i < windows.Count; i++)
			{
				year.Append($" WHEN {dateExpression} >= {P}YearFrom{i} AND {dateExpression} < {P}YearBefore{i} THEN {windows[i].Year.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
				parameters.Add("YearFrom" + i, DatabaseTimestamp(windows[i].FromUtc), System.Data.DbType.DateTime2);
				parameters.Add("YearBefore" + i, DatabaseTimestamp(windows[i].BeforeUtc), System.Data.DbType.DateTime2);
			}
			year.Append(" END");

			return QueryAsync<int>(
				$"SELECT DISTINCT y FROM (SELECT {year} AS y FROM {Tbl(table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DeletedOn")} IS NULL) w WHERE y IS NOT NULL ORDER BY y DESC",
				parameters);
		}

		protected static string Paging()
		{
			return IsPostgres ? "OFFSET @Skip LIMIT @Take" : "OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY";
		}

		/// <summary>Serializes retention, policy changes, and legal-hold writes in the current transaction.</summary>
		protected async Task LockRecordsDepartmentAsync(int departmentId, CancellationToken cancellationToken, bool requireExisting = true)
		{
			if (UnitOfWork?.Transaction == null) throw new InvalidOperationException("A transaction is required for the RMS retention lock.");
			var sql = IsPostgres ? $"SELECT {Col("DepartmentId")} FROM {Tbl("Departments")} WHERE {Col("DepartmentId")} = {P}Id FOR UPDATE"
				: $"SELECT {Col("DepartmentId")} FROM {Tbl("Departments")} WITH (UPDLOCK,HOLDLOCK) WHERE {Col("DepartmentId")} = {P}Id";
			var lockedDepartment = await ScalarAsync<int>(sql, new { Id = departmentId }, cancellationToken);
			if (requireExisting && lockedDepartment != departmentId) throw new InvalidOperationException("The department does not exist.");
		}

		protected static string UtcNowSql => IsPostgres ? "(CURRENT_TIMESTAMP AT TIME ZONE 'UTC')" : "SYSUTCDATETIME()";

		protected async Task<bool> HasTableAsync(string table, CancellationToken ct)
		{
			var result = await ScalarAsync<int>(IsPostgres ? "SELECT CASE WHEN to_regclass(@Name) IS NULL THEN 0 ELSE 1 END"
				: "SELECT CASE WHEN OBJECT_ID(@Name, 'U') IS NOT NULL THEN 1 WHEN HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION')=1 THEN 0 ELSE -1 END",
				new { Name = SqlConfiguration.SchemaName + "." + (IsPostgres ? table.ToLowerInvariant() : table) }, ct);
			if (result < 0) throw new InvalidOperationException("The database principal cannot verify whether the protection admission schema is absent.");
			return result == 1;
		}

		/// <summary>Decision 18 admission barrier; a confirmed absent schema is different from a failed lookup.</summary>
		protected async Task GuardUnprotectedRmsActivationAsync(int departmentId, CancellationToken ct)
		{
			await LockRecordsDepartmentAsync(departmentId, ct);
			if (await HasTableAsync("DepartmentDataProtectionPolicies", ct) && await ScalarAsync<int>(
				$"SELECT COUNT(*) FROM {Tbl("DepartmentDataProtectionPolicies")} WHERE {Col("DepartmentId")}={P}DepartmentId AND {Col("State")}<>{(int)DepartmentDataProtectionState.Disabled}", new { DepartmentId = departmentId }, ct) > 0)
				throw new InvalidOperationException("RMS activation requires completed protected RMS support before this department can use Advanced Data Protection.");
		}

		protected async Task GuardProtectionEnrollmentWithoutRmsAsync(int departmentId, CancellationToken ct)
		{
			await LockRecordsDepartmentAsync(departmentId, ct);
			var blocked = await HasTableAsync("RmsDepartmentCutovers", ct) && await ScalarAsync<int>(
				$"SELECT COUNT(*) FROM {Tbl("RmsDepartmentCutovers")} WHERE {Col("DepartmentId")}={P}DepartmentId AND {Col("State")}={(int)RmsDepartmentCutoverState.Active}", new { DepartmentId = departmentId }, ct) > 0;
			foreach (var table in new[] { "RmsOperationalRecords", "RmsIncidentReports" })
				if (await HasTableAsync(table, ct) && await ScalarAsync<int>($"SELECT COUNT(*) FROM {Tbl(table)} WHERE {Col("DepartmentId")}={P}DepartmentId AND {Col("PurgedOn")} IS NULL", new { DepartmentId = departmentId }, ct) > 0) blocked = true;
			if (blocked) throw new InvalidOperationException("Advanced Data Protection enrollment requires protected RMS support for departments with active Records or retained RMS content.");
		}

		/// <summary>A materialized share anchor cannot outlive its live, tenant-bound grant.</summary>
		protected string EffectiveGroupScope(string alias) =>
			$"({alias}.{Col("AnchorType")} <> {(int)RmsGroupScopeAnchorType.Share} OR EXISTS (SELECT 1 FROM {Tbl("RmsRecordShares")} liveShare WHERE liveShare.{Col("DepartmentId")} = {alias}.{Col("DepartmentId")} AND liveShare.{Col("RecordId")} = {alias}.{Col("RecordId")} AND liveShare.{Col("DepartmentGroupId")} = {alias}.{Col("DepartmentGroupId")} AND liveShare.{Col("RevokedOn")} IS NULL AND (liveShare.{Col("ExpiresOn")} IS NULL OR liveShare.{Col("ExpiresOn")} > {UtcNowSql})))";

		/// <summary>Same live header, participant, and effective group exceptions as RecordsAuthorizationService.</summary>
		protected string VisibleRecord(string alias, string idColumn, List<int> groups, bool operational)
		{
			if (groups == null) return "1=1";
			var identity = $"{alias}.{Col("AuthorUserId")} = {P}Viewer OR {alias}.{Col("OwnerUserId")} = {P}Viewer OR {alias}.{Col("ReviewerUserId")} = {P}Viewer";
			if (operational) identity += $" OR {alias}.{Col("ApproverUserId")} = {P}Viewer OR EXISTS (SELECT 1 FROM {Tbl("RmsRecordParticipants")} v WHERE v.{Col("DepartmentId")} = {alias}.{Col("DepartmentId")} AND v.{Col("RecordId")} = {alias}.{Col(idColumn)} AND v.{Col("RevisionId")} IS NULL AND v.{Col("DeletedOn")} IS NULL AND v.{Col("UserId")} = {P}Viewer)";
			if (groups.Count > 0) identity += $" OR EXISTS (SELECT 1 FROM {Tbl("RmsRecordGroupScopes")} g WHERE g.{Col("DepartmentId")} = {alias}.{Col("DepartmentId")} AND g.{Col("RecordId")} = {alias}.{Col(idColumn)} AND {InList("DepartmentGroupId", "VisibleGroupIds", "g")} AND {EffectiveGroupScope("g")})";
			return "(" + identity + ")";
		}

		protected async Task<TResult> RunAsync<TResult>(Func<DbConnection, Task<TResult>> work, CancellationToken cancellationToken = default)
		{
			try
			{
				if (UnitOfWork?.Connection == null)
				{
					using var connection = ConnectionProvider.Create();
					await connection.OpenAsync(cancellationToken);
					return await work(connection);
				}

				return await work(UnitOfWork.CreateOrGetConnection());
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				// The caller gave up (an aborted page request, a stopping worker); that is not a database fault. A
				// cancellation nobody asked for still falls through and is logged.
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				throw;
			}
		}

		protected async Task<IEnumerable<TRow>> QueryAsync<TRow>(string sql, object parameters, CancellationToken cancellationToken = default)
		{
			var rows = await RunAsync(c => c.QueryAsync<TRow>(new Dapper.CommandDefinition(sql, parameters, UnitOfWork.Transaction, cancellationToken: cancellationToken)), cancellationToken);
			// A split-content row comes back whole: a plaintext private part is merged into Content here, and a sealed one
			// waits for the module's reveal (adp-catalog-review-2026-10-17 §8).
			if (typeof(ISplitContentRow).IsAssignableFrom(typeof(TRow)))
				foreach (var row in rows)
					SplitContent.MergeStored(row as ISplitContentRow);
			return rows;
		}

		protected async Task<TRow> QueryFirstOrDefaultAsync<TRow>(string sql, object parameters, CancellationToken cancellationToken = default)
		{
			return (await QueryAsync<TRow>(sql, parameters, cancellationToken)).FirstOrDefault();
		}

		/// <summary>
		/// Runs a write with every split-content row in its stored shape (metadata in Content, private members in
		/// ProtectedContent), whichever path built the row, and puts the merged document back on the row afterwards.
		/// </summary>
		protected static async Task WriteStoredShapeAsync(IEnumerable<object> rows, Func<Task> write)
		{
			var restore = new List<(ISplitContentRow Row, string Content)>();
			foreach (var row in rows)
				if (row is ISplitContentRow split)
					restore.Add((split, SplitContent.EnsureSplitForStore(split)));
			try
			{
				await write();
			}
			finally
			{
				foreach (var (row, content) in restore)
					row.Content = content;
			}
		}

		protected Task<int> ExecuteAsync(string sql, object parameters, CancellationToken cancellationToken = default)
		{
			return RunAsync(c => c.ExecuteAsync(new Dapper.CommandDefinition(sql, parameters, UnitOfWork.Transaction, cancellationToken: cancellationToken)), cancellationToken);
		}

		protected Task<TScalar> ScalarAsync<TScalar>(string sql, object parameters, CancellationToken cancellationToken = default)
		{
			return RunAsync(c => c.ExecuteScalarAsync<TScalar>(new Dapper.CommandDefinition(sql, parameters, UnitOfWork.Transaction, cancellationToken: cancellationToken)), cancellationToken);
		}

		/// <summary>
		/// Highest sequence issued as prefix + digits + suffix, over Records and incident reports together: a department
		/// pattern can leave out {PREFIX}, and then both tables draw on one sequence. Deleted rows count, because the
		/// number stays theirs. The sequence is read as a number, so a change of digit width never restarts it.
		/// </summary>
		protected async Task<int> GetMaxRecordNumberSequenceAcrossRecordsAsync(int departmentId, string numberPrefix, string numberSuffix)
		{
			numberPrefix ??= string.Empty;
			numberSuffix ??= string.Empty;
			string Matching(string table) => $"SELECT {Col("RecordNumber")} AS n FROM {Tbl(table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordNumber")} LIKE {P}Pattern ESCAPE '!'";
			var numbers = Matching("RmsOperationalRecords") + " UNION ALL " + Matching("RmsIncidentReports");
			// The CASE keeps SUBSTRING from seeing a negative length when the prefix and suffix overlap in a short number.
			var sql = IsPostgres
				? $"SELECT MAX(CAST(x.mid AS BIGINT)) FROM (SELECT CASE WHEN CHAR_LENGTH(r.n) > {P}PrefixLength + {P}SuffixLength THEN SUBSTRING(r.n FROM {P}PrefixLength + 1 FOR CHAR_LENGTH(r.n) - {P}PrefixLength - {P}SuffixLength) END AS mid FROM ({numbers}) r) x WHERE x.mid ~ '^[0-9]{{1,18}}$'"
				: $"SELECT MAX(TRY_CAST(x.mid AS BIGINT)) FROM (SELECT CASE WHEN LEN(r.n) > {P}PrefixLength + {P}SuffixLength THEN SUBSTRING(r.n, {P}PrefixLength + 1, LEN(r.n) - {P}PrefixLength - {P}SuffixLength) END AS mid FROM ({numbers}) r) x WHERE LEN(x.mid) BETWEEN 1 AND 18 AND x.mid NOT LIKE '%[^0-9]%'";
			var max = await ScalarAsync<long?>(sql, new
			{
				DepartmentId = departmentId,
				Pattern = Queries.Calls.SearchCallsQuery.EscapeLike(numberPrefix) + "%" + Queries.Calls.SearchCallsQuery.EscapeLike(numberSuffix),
				PrefixLength = numberPrefix.Length,
				SuffixLength = numberSuffix.Length
			});

			return (int)Math.Min(Math.Max(max ?? 0, 0), int.MaxValue - 1);
		}
	}

	public class RmsOperationalRecordsRepository : RmsRepositoryBase<RmsOperationalRecord>, IRmsOperationalRecordsRepository
	{
		public RmsOperationalRecordsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<RmsOperationalRecord> GetByIdForDepartmentAsync(int departmentId, string recordId)
		{
			return QueryFirstOrDefaultAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsOperationalRecordId")} = {P}RecordId",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public Task<RmsOperationalRecord> GetByIdempotencyKeyAsync(int departmentId, string idempotencyKey)
		{
			return QueryFirstOrDefaultAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IdempotencyKey")} = {P}Key",
				new { DepartmentId = departmentId, Key = idempotencyKey });
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetByCallAsync(int departmentId, int callId)
		{
			var snapshotCall = IsPostgres ? $"CAST(v.{Col("SnapshotJson")} AS jsonb)->>'CallId'" : $"JSON_VALUE(v.{Col("SnapshotJson")}, '$.CallId')";
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT r.* FROM {Tbl("RmsOperationalRecords")} r LEFT JOIN {Tbl("RmsRevisions")} v ON v.{Col("RmsRevisionId")} = r.{Col("CurrentRevisionId")} AND v.{Col("DepartmentId")} = r.{Col("DepartmentId")} WHERE r.{Col("DepartmentId")} = {P}DepartmentId AND (r.{Col("CallId")} = {P}CallId OR {snapshotCall} = {P}CallText) AND r.{Col("DeletedOn")} IS NULL ORDER BY r.{Col("CreatedOn")} DESC",
				new { DepartmentId = departmentId, CallId = callId, CallText = callId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetByDefinitionAndStartedRangeAsync(int departmentId, string definitionKey, IEnumerable<int> states, DateTime start, DateTime end)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("DefinitionKey", definitionKey);
			parameters.Add("States", InListValue(states));
			parameters.Add("Start", start);
			parameters.Add("End", end);
			var finalizedStart = IsPostgres ? $"CAST(CAST(v.{Col("SnapshotJson")} AS jsonb)->>'StartedOn' AS timestamp)" : $"TRY_CONVERT(datetime2, JSON_VALUE(v.{Col("SnapshotJson")}, '$.StartedOn'), 127)";
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT r.* FROM {Tbl("RmsOperationalRecords")} r JOIN {Tbl("RmsRevisions")} v ON v.{Col("RmsRevisionId")} = r.{Col("CurrentRevisionId")} AND v.{Col("DepartmentId")} = r.{Col("DepartmentId")} WHERE r.{Col("DepartmentId")} = {P}DepartmentId AND r.{Col("DefinitionKey")} = {P}DefinitionKey AND {InList("State", "States")} AND {finalizedStart} >= {P}Start AND {finalizedStart} <= {P}End AND r.{Col("DeletedOn")} IS NULL AND r.{Col("PurgedOn")} IS NULL ORDER BY {finalizedStart}",
				parameters);
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetByOwnerAndStatesAsync(int departmentId, string ownerUserId, IEnumerable<int> states)
		{
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("OwnerUserId")} = {P}OwnerUserId AND {InList("State", "States")} AND {Col("DeletedOn")} IS NULL ORDER BY {Col("ModifiedOn")} DESC",
				new { DepartmentId = departmentId, OwnerUserId = ownerUserId, States = InListValue(states) });
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetByDefinitionVersionAsync(int departmentId, string definitionKey, int definitionVersion, IEnumerable<int> states)
		{
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DefinitionKey")} = {P}DefinitionKey AND {Col("DefinitionVersion")} = {P}DefinitionVersion AND {InList("State", "States")} AND {Col("DeletedOn")} IS NULL AND {Col("PurgedOn")} IS NULL ORDER BY {Col("CreatedOn")}",
				new { DepartmentId = departmentId, DefinitionKey = definitionKey, DefinitionVersion = definitionVersion, States = InListValue(states) });
		}

		public async Task<IEnumerable<RmsOperationalRecord>> GetByIdsAsync(int departmentId, IEnumerable<string> recordIds)
		{
			// Dapper expands the SQL Server IN list into one parameter per id and a report run can pass thousands, so
			// chunk below the 2100-parameter limit the way the other id lookups in this file do.
			var rows = new List<RmsOperationalRecord>();
			foreach (var ids in (recordIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(1000))
				rows.AddRange(await QueryAsync<RmsOperationalRecord>(
					$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("RmsOperationalRecordId", "Ids")} AND {Col("DeletedOn")} IS NULL AND {Col("PurgedOn")} IS NULL",
					new { DepartmentId = departmentId, Ids = ids }));
			return rows;
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetByDepartmentAndStatesAsync(int departmentId, IEnumerable<int> states, int? year, int skip, int take)
		{
			var yearClause = year.HasValue ? $" AND {YearOf($"COALESCE({Col("StartedOn")}, {Col("CreatedOn")})")} = {P}Year" : string.Empty;
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("State", "States")}{yearClause} AND {Col("DeletedOn")} IS NULL ORDER BY {Col("CreatedOn")} DESC, {Col("RmsOperationalRecordId")} {Paging()}",
				new { DepartmentId = departmentId, States = InListValue(states), Year = year, Skip = skip, Take = take });
		}

		public Task<int> CountByDepartmentAsync(int departmentId, IEnumerable<int> states)
		{
			return ScalarAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("State", "States")} AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, States = InListValue(states) });
		}

		public Task<int> CountVisibleAsync(int departmentId, IEnumerable<int> states, List<int> visibleGroupIds, string userId) =>
			ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("RmsOperationalRecords")} r WHERE r.{Col("DepartmentId")} = {P}DepartmentId AND {InList("State", "States", "r")} AND r.{Col("DeletedOn")} IS NULL AND r.{Col("PurgedOn")} IS NULL AND {VisibleRecord("r", "RmsOperationalRecordId", visibleGroupIds, true)}",
				new { DepartmentId = departmentId, States = InListValue(states), VisibleGroupIds = InListValue(visibleGroupIds), Viewer = userId });

		public Task<IEnumerable<RmsOperationalRecord>> GetOpenAsync(int departmentId)
		{
			var open = new[] { (int)RmsRecordState.Draft, (int)RmsRecordState.ReadyForReview, (int)RmsRecordState.Returned, (int)RmsRecordState.Approved };
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("State", "States")} AND {Col("DeletedOn")} IS NULL ORDER BY {Col("CreatedOn")} ASC",
				new { DepartmentId = departmentId, States = InListValue(open) });
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetFinalizedSinceAsync(int departmentId, DateTime sinceUtc)
		{
			var states = new[] { (int)RmsRecordState.Finalized, (int)RmsRecordState.Amended };
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("State", "States")} AND {Col("FinalizedOn")} >= {P}Since AND {Col("DeletedOn")} IS NULL ORDER BY {Col("FinalizedOn")} DESC",
				new { DepartmentId = departmentId, States = InListValue(states), Since = sinceUtc });
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetFinalizedInRangeAsync(int departmentId, IEnumerable<int> states, DateTime startUtc, DateTime endUtc, int take)
		{
			// Occurrence = StartedOn when the author recorded one, else the finalization instant: a Record with no
			// start still belongs to the period it was filed in rather than vanishing from every dashboard.
			var occurred = $"COALESCE({Col("StartedOn")}, {Col("FinalizedOn")})";
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("States", InListValue(states));
			parameters.Add("Start", startUtc);
			parameters.Add("End", endUtc);
			parameters.Add("Skip", 0);
			parameters.Add("Take", take <= 0 ? 5000 : Math.Min(take, 200000));
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("State", "States")} AND {occurred} >= {P}Start AND {occurred} < {P}End AND {Col("DeletedOn")} IS NULL AND {Col("PurgedOn")} IS NULL ORDER BY {occurred}, {Col("RmsOperationalRecordId")} {Paging()}",
				parameters);
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetCreatedSinceAsync(int departmentId, DateTime sinceUtc, int take)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Since", sinceUtc);
			parameters.Add("Skip", 0);
			parameters.Add("Take", take <= 0 ? 5000 : Math.Min(take, 200000));
			return QueryAsync<RmsOperationalRecord>(
				$"SELECT * FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CreatedOn")} >= {P}Since AND {Col("DeletedOn")} IS NULL ORDER BY {Col("CreatedOn")} DESC, {Col("RmsOperationalRecordId")} {Paging()}",
				parameters);
		}

		public Task<IEnumerable<RmsOperationalRecord>> GetRetentionCandidatesAsync(int departmentId, DateTime cutoffUtc, int take, string afterId = null)
		{
			// Closed states only: a Record still being authored or reviewed is never a retention candidate, however old.
			var states = new[] { (int)RmsRecordState.Finalized, (int)RmsRecordState.Amended, (int)RmsRecordState.Voided, (int)RmsRecordState.Cancelled };
			// A Record cancelled before it was ever finalized closes on CancelledOn, so an abandoned draft is purged on the same
			// schedule as a finished one instead of keeping its content forever.
			return QueryAsync<RmsOperationalRecord>(
				$@"SELECT * FROM {Tbl("RmsOperationalRecords")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("State", "States")}
					AND (({Col("FinalizedOn")} IS NOT NULL AND {Col("FinalizedOn")} < {P}Cutoff)
						OR ({Col("FinalizedOn")} IS NULL AND {Col("State")} = {P}Cancelled AND {Col("CancelledOn")} IS NOT NULL AND {Col("CancelledOn")} < {P}Cutoff))
					AND {Col("DeletedOn")} IS NULL
					AND {Col("PurgedOn")} IS NULL AND ({P}AfterId IS NULL OR {Col("RmsOperationalRecordId")} > {P}AfterId)
					ORDER BY {Col("RmsOperationalRecordId")} {Paging()}",
				new { DepartmentId = departmentId, States = InListValue(states), Cutoff = cutoffUtc, Cancelled = (int)RmsRecordState.Cancelled, AfterId = afterId, Skip = 0, Take = Math.Clamp(take, 1, 10000) });
		}

		public Task<int> CountAllAsync(int departmentId)
		{
			return ScalarAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId });
		}

		public Task<int> CountWithoutGroupScopeAsync(int departmentId)
		{
			return ScalarAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("RmsOperationalRecords")} r WHERE r.{Col("DepartmentId")} = {P}DepartmentId AND r.{Col("DeletedOn")} IS NULL " +
				$"AND NOT EXISTS (SELECT 1 FROM {Tbl("RmsRecordGroupScopes")} s WHERE s.{Col("DepartmentId")} = r.{Col("DepartmentId")} AND s.{Col("RecordId")} = r.{Col("RmsOperationalRecordId")})",
				new { DepartmentId = departmentId });
		}

		public Task<int> CountCreatedSinceAsync(int departmentId, DateTime sinceUtc)
		{
			return ScalarAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CreatedOn")} >= {P}Since",
				new { DepartmentId = departmentId, Since = sinceUtc });
		}

		public Task<int> CountFinalizedSinceAsync(int departmentId, DateTime sinceUtc)
		{
			return ScalarAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CreatedOn")} >= {P}Since AND {Col("RevisionCount")} > 0",
				new { DepartmentId = departmentId, Since = sinceUtc });
		}

		public Task<IEnumerable<int>> GetYearsAsync(int departmentId)
		{
			var expr = YearOf($"COALESCE({Col("StartedOn")}, {Col("CreatedOn")})");
			return QueryAsync<int>(
				$"SELECT DISTINCT {expr} AS y FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DeletedOn")} IS NULL ORDER BY y DESC",
				new { DepartmentId = departmentId });
		}

		public async Task<Dictionary<string, int>> GetMaxRecordNumberSequencesAsync(int departmentId, IReadOnlyCollection<RecordNumberScope> scopes)
		{
			var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			if (scopes.Count == 0)
				return result;

			var numbered = scopes.Select((scope, index) => new
			{
				Index = index, PrefixLength = scope.Prefix.Length, SuffixLength = scope.Suffix.Length,
				Pattern = Queries.Calls.SearchCallsQuery.EscapeLike(scope.Prefix) + "%" + Queries.Calls.SearchCallsQuery.EscapeLike(scope.Suffix)
			}).ToArray();
			var keys = scopes.Select(scope => scope.Key).ToArray();
			var rows = IsPostgres
				? """jsonb_to_recordset(CAST(@Scopes AS jsonb)) AS s("Index" int, "PrefixLength" int, "SuffixLength" int, "Pattern" text)"""
				: """OPENJSON(@Scopes) WITH ([Index] int, PrefixLength int, SuffixLength int, Pattern nvarchar(128)) s""";
			var index = IsPostgres ? """ s."Index" """ : "s.[Index]";
			var prefix = IsPostgres ? """ s."PrefixLength" """ : "s.PrefixLength";
			var suffix = IsPostgres ? """ s."SuffixLength" """ : "s.SuffixLength";
			var pattern = IsPostgres ? """ s."Pattern" """ : "s.Pattern";
			var length = IsPostgres ? "CHAR_LENGTH(n.number)" : "LEN(n.number)";
			var requested = $"{length} - {prefix} - {suffix}";
			var mid = $"SUBSTRING(n.number, {prefix} + 1, CASE WHEN {requested} > 0 THEN {requested} ELSE 0 END)";
			var value = IsPostgres ? $"CASE WHEN {mid} ~ '^[0-9]{{1,18}}$' THEN CAST({mid} AS bigint) END"
				: $"CASE WHEN LEN({mid}) BETWEEN 1 AND 18 AND {mid} NOT LIKE '%[^0-9]%' THEN TRY_CAST({mid} AS bigint) END";
			string Source(string table) => $"SELECT {Col("RecordNumber")} AS number FROM {Tbl(table)} WHERE {Col("DepartmentId")} = @DepartmentId";
			var results = await QueryAsync<RecordScopeMaximum>($"SELECT {index} AS ScopeIndex, MAX({value}) AS Maximum FROM {rows} " +
				$"INNER JOIN ({Source("RmsOperationalRecords")} UNION ALL {Source("RmsIncidentReports")}) n ON n.number LIKE {pattern} ESCAPE '!' GROUP BY {index}",
				new { DepartmentId = departmentId, Scopes = System.Text.Json.JsonSerializer.Serialize(numbered) });
			foreach (var row in results)
				result[keys[row.ScopeIndex]] = (int)Math.Min(row.Maximum ?? 0, int.MaxValue - 1L);
			return result;
		}

		private sealed class RecordScopeMaximum
		{
			public int ScopeIndex { get; set; }
			public long? Maximum { get; set; }
		}

		public Task<int> GetMaxRecordNumberSequenceAsync(int departmentId, string numberPrefix, string numberSuffix)
		{
			return GetMaxRecordNumberSequenceAcrossRecordsAsync(departmentId, numberPrefix, numberSuffix);
		}

		public async Task<bool> TryBumpRowVersionAsync(int departmentId, string recordId, long expectedRowVersion, CancellationToken cancellationToken = default)
		{
			await LockRecordsDepartmentAsync(departmentId, cancellationToken);
			await PreserveCurrentHoldMembershipAsync(departmentId, recordId, true, cancellationToken);
			var affected = await ExecuteAsync(
				$"UPDATE {Tbl("RmsOperationalRecords")} SET {Col("RowVersion")} = {Col("RowVersion")} + 1, {Col("ModifiedOn")} = {P}Now WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsOperationalRecordId")} = {P}RecordId AND {Col("RowVersion")} = {P}Expected AND {Col("PurgedOn")} IS NULL AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, RecordId = recordId, Expected = expectedRowVersion, Now = DateTime.UtcNow }, cancellationToken);

			return affected == 1;
		}
	}

	public class RmsOperationalRecordDetailsRepository : RmsRepositoryBase<RmsOperationalRecordDetail>, IRmsOperationalRecordDetailsRepository
	{
		public RmsOperationalRecordDetailsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<RmsOperationalRecordDetail>> GetDraftsForRecordsAsync(int departmentId, IEnumerable<string> recordIds)
		{
			var ids = (recordIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
			if (ids.Count == 0)
				return Task.FromResult<IEnumerable<RmsOperationalRecordDetail>>(new List<RmsOperationalRecordDetail>());

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Ids", IsPostgres ? (object)ids.ToArray() : ids);
			return QueryAsync<RmsOperationalRecordDetail>(
				$"SELECT * FROM {Tbl("RmsOperationalRecordDetails")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("RecordId", "Ids")} AND {Col("RevisionId")} IS NULL",
				parameters);
		}

		public Task<RmsOperationalRecordDetail> GetDraftAsync(int departmentId, string recordId)
		{
			return QueryFirstOrDefaultAsync<RmsOperationalRecordDetail>(
				$"SELECT * FROM {Tbl("RmsOperationalRecordDetails")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("RevisionId")} IS NULL",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public Task<RmsOperationalRecordDetail> GetByRevisionAsync(int departmentId, string recordId, string revisionId)
		{
			return QueryFirstOrDefaultAsync<RmsOperationalRecordDetail>(
				$"SELECT * FROM {Tbl("RmsOperationalRecordDetails")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("RevisionId")} = {P}RevisionId",
				new { DepartmentId = departmentId, RecordId = recordId, RevisionId = revisionId });
		}

		public async Task<IEnumerable<RmsRecordCallContext>> GetCallContextForRevisionsAsync(int departmentId, IEnumerable<string> revisionIds)
		{
			// Explicit column list: the narrative and the Coroner restricted section never leave the table for analytics.
			var rows = new List<RmsRecordCallContext>();
			foreach (var ids in (revisionIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(1000))
				rows.AddRange(await QueryAsync<RmsRecordCallContext>(
					$"SELECT {Col("RecordId")} AS RecordId, {Col("RevisionId")} AS RevisionId, {Col("CallType")} AS CallType, {Col("CallPriority")} AS CallPriority, {Col("CallLoggedOn")} AS CallLoggedOn, {Col("UnitId")} AS UnitId, {Col("ActivityOn")} AS ActivityOn FROM {Tbl("RmsOperationalRecordDetails")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("RevisionId", "Ids")}",
					new { DepartmentId = departmentId, Ids = InListValue(ids) }));
			return rows;
		}
	}

	public class RmsRecordParticipantsRepository : RmsRepositoryBase<RmsRecordParticipant>, IRmsRecordParticipantsRepository
	{
		public RmsRecordParticipantsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<RmsRecordParticipant>> GetForRecordsAsync(int departmentId, IEnumerable<string> recordIds)
		{
			var ids = (recordIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
			if (ids.Count == 0)
				return Task.FromResult<IEnumerable<RmsRecordParticipant>>(new List<RmsRecordParticipant>());

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Ids", IsPostgres ? (object)ids.ToArray() : ids);
			return QueryAsync<RmsRecordParticipant>(
				$"SELECT * FROM {Tbl("RmsRecordParticipants")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("RecordId", "Ids")} AND {Col("RevisionId")} IS NULL AND {Col("DeletedOn")} IS NULL ORDER BY {Col("RecordId")}, {Col("Ordinal")}",
				parameters);
		}

		public async Task<IEnumerable<RmsRecordParticipant>> GetForRevisionsAsync(int departmentId, IEnumerable<string> revisionIds)
		{
			var rows = new List<RmsRecordParticipant>();
			foreach (var ids in (revisionIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(1000))
				rows.AddRange(await QueryAsync<RmsRecordParticipant>(
					$"SELECT * FROM {Tbl("RmsRecordParticipants")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("RevisionId", "Ids")} AND {Col("DeletedOn")} IS NULL ORDER BY {Col("RecordId")}, {Col("Ordinal")}",
					new { DepartmentId = departmentId, Ids = InListValue(ids) }));
			return rows;
		}

		public Task<IEnumerable<RmsRecordParticipant>> GetForRecordAsync(int departmentId, string recordId, string revisionId)
		{
			var revisionClause = revisionId == null ? $"{Col("RevisionId")} IS NULL" : $"{Col("RevisionId")} = {P}RevisionId";
			return QueryAsync<RmsRecordParticipant>(
				$"SELECT * FROM {Tbl("RmsRecordParticipants")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {revisionClause} AND {Col("DeletedOn")} IS NULL ORDER BY {Col("Ordinal")}",
				new { DepartmentId = departmentId, RecordId = recordId, RevisionId = revisionId });
		}

		public Task<IEnumerable<RmsRecordParticipant>> GetByUserAsync(int departmentId, string userId)
		{
			return QueryAsync<RmsRecordParticipant>(
				$"SELECT * FROM {Tbl("RmsRecordParticipants")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {P}UserId AND {Col("RevisionId")} IS NULL AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, UserId = userId });
		}

		public Task<int> DeleteDraftForRecordAsync(int departmentId, string recordId, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync(
				$"DELETE FROM {Tbl("RmsRecordParticipants")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("RevisionId")} IS NULL",
				new { DepartmentId = departmentId, RecordId = recordId }, cancellationToken);
		}
	}

	public class RmsRecordUnitResponsesRepository : RmsRepositoryBase<RmsRecordUnitResponse>, IRmsRecordUnitResponsesRepository
	{
		public RmsRecordUnitResponsesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<RmsRecordUnitResponse>> GetForRecordsAsync(int departmentId, IEnumerable<string> recordIds)
		{
			var ids = (recordIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
			if (ids.Count == 0)
				return Task.FromResult<IEnumerable<RmsRecordUnitResponse>>(new List<RmsRecordUnitResponse>());

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Ids", IsPostgres ? (object)ids.ToArray() : ids);
			return QueryAsync<RmsRecordUnitResponse>(
				$"SELECT * FROM {Tbl("RmsRecordUnitResponses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("RecordId", "Ids")} AND {Col("RevisionId")} IS NULL AND {Col("DeletedOn")} IS NULL ORDER BY {Col("RecordId")}",
				parameters);
		}

		public async Task<IEnumerable<RmsRecordUnitResponse>> GetForRevisionsAsync(int departmentId, IEnumerable<string> revisionIds)
		{
			var rows = new List<RmsRecordUnitResponse>();
			foreach (var ids in (revisionIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(1000))
				rows.AddRange(await QueryAsync<RmsRecordUnitResponse>(
					$"SELECT * FROM {Tbl("RmsRecordUnitResponses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("RevisionId", "Ids")} AND {Col("DeletedOn")} IS NULL ORDER BY {Col("RecordId")}, {Col("Ordinal")}",
					new { DepartmentId = departmentId, Ids = InListValue(ids) }));
			return rows;
		}

		public Task<IEnumerable<RmsRecordUnitResponse>> GetForRecordAsync(int departmentId, string recordId, string revisionId)
		{
			var revisionClause = revisionId == null ? $"{Col("RevisionId")} IS NULL" : $"{Col("RevisionId")} = {P}RevisionId";
			return QueryAsync<RmsRecordUnitResponse>(
				$"SELECT * FROM {Tbl("RmsRecordUnitResponses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {revisionClause} AND {Col("DeletedOn")} IS NULL ORDER BY {Col("Ordinal")}",
				new { DepartmentId = departmentId, RecordId = recordId, RevisionId = revisionId });
		}

		public Task<IEnumerable<RmsRecordUnitResponse>> GetByUnitAsync(int departmentId, int unitId)
		{
			return QueryAsync<RmsRecordUnitResponse>(
				$"SELECT * FROM {Tbl("RmsRecordUnitResponses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UnitId")} = {P}UnitId AND {Col("RevisionId")} IS NULL AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, UnitId = unitId });
		}

		public Task<int> DeleteDraftForRecordAsync(int departmentId, string recordId, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync(
				$"DELETE FROM {Tbl("RmsRecordUnitResponses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("RevisionId")} IS NULL",
				new { DepartmentId = departmentId, RecordId = recordId }, cancellationToken);
		}
	}

	public class RmsRecordAttachmentsRepository : RmsRepositoryBase<RmsRecordAttachment>, IRmsRecordAttachmentsRepository
	{
		public Task<RmsRecordAttachment> GetHistoricalByIdForDepartmentAsync(int departmentId, string attachmentId) => QueryFirstOrDefaultAsync<RmsRecordAttachment>(
			$"SELECT * FROM {Tbl("RmsRecordAttachments")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsRecordAttachmentId")} = {P}AttachmentId",
			new { DepartmentId = departmentId, AttachmentId = attachmentId });
		public async Task<bool> ApplyScanResultAsync(int departmentId, string attachmentId, long expectedVersion, RmsAttachmentScanState state, DateTime now, CancellationToken cancellationToken = default)
		{
			if (state != RmsAttachmentScanState.Clean && state != RmsAttachmentScanState.Rejected) return false;
			var rejected = state == RmsAttachmentScanState.Rejected;
			var erase = rejected ? $", {Col("Data")} = NULL, {Col("StorageReference")} = NULL, {Col("DeletedOn")} = {P}Now" : string.Empty;
			return await ExecuteAsync($"UPDATE {Tbl("RmsRecordAttachments")} SET {Col("ScanState")} = {P}State, {Col("ModifiedOn")} = {P}Now, {Col("RowVersion")} = {Col("RowVersion")} + 1 {erase} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsRecordAttachmentId")} = {P}Id AND {Col("RowVersion")} = {P}Version AND {Col("DeletedOn")} IS NULL AND {Col("ScanState")} = {(int)RmsAttachmentScanState.Pending}",
				new { DepartmentId = departmentId, Id = attachmentId, Version = expectedVersion, State = (int)state, Now = now }, cancellationToken) == 1;
		}
		private static readonly string[] MetadataColumns =
		{
			"RmsRecordAttachmentId", "DepartmentId", "ProtectionId", "RecordId", "FileName", "ContentType", "ByteSize", "Checksum",
			"StorageReference", "Description", "UploadedByUserId", "UploadedOn", "ScanState", "MetadataStripped", "MediaLocationRetained", "IsProtected",
			"ProtectedCatalogVersion", "Classification", "CreatedOn", "ModifiedOn", "RowVersion", "DeletedOn"
		};

		public RmsRecordAttachmentsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<RmsRecordAttachment>> GetMetadataForRecordAsync(int departmentId, string recordId)
		{
			return QueryAsync<RmsRecordAttachment>(
				$"SELECT {Cols(MetadataColumns)} FROM {Tbl("RmsRecordAttachments")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("DeletedOn")} IS NULL ORDER BY {Col("UploadedOn")}",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public Task<int> CountByScanStateAsync(int departmentId, int scanState)
		{
			return ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("RmsRecordAttachments")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ScanState")} = {P}ScanState AND {Col("DeletedOn")} IS NULL", new { DepartmentId = departmentId, ScanState = scanState });
		}

		public Task<IEnumerable<RmsRecordAttachment>> GetPendingScanAsync(int departmentId, int take)
		{
			// Metadata only: the rescan loads bytes one attachment at a time so a sweep never holds a batch of them.
			return QueryAsync<RmsRecordAttachment>(
				$@"SELECT {Cols(MetadataColumns)} FROM {Tbl("RmsRecordAttachments")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ScanState")} = {P}ScanState AND {Col("DeletedOn")} IS NULL
					ORDER BY {Col("UploadedOn")} {Paging()}",
				new { DepartmentId = departmentId, ScanState = (int)RmsAttachmentScanState.Pending, Skip = 0, Take = Math.Clamp(take, 1, 1000) });
		}

		public Task<RmsRecordAttachment> GetByIdForDepartmentAsync(int departmentId, string attachmentId)
		{
			return QueryFirstOrDefaultAsync<RmsRecordAttachment>(
				$"SELECT * FROM {Tbl("RmsRecordAttachments")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsRecordAttachmentId")} = {P}AttachmentId AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, AttachmentId = attachmentId });
		}
	}

	public class RmsExternalReferencesRepository : RmsRepositoryBase<RmsExternalReference>, IRmsExternalReferencesRepository
	{
		public RmsExternalReferencesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<RmsExternalReference>> GetForRecordAsync(int departmentId, string recordId)
		{
			return QueryAsync<RmsExternalReference>(
				$"SELECT * FROM {Tbl("RmsExternalReferences")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("DeletedOn")} IS NULL ORDER BY {Col("CapturedOn")}",
				new { DepartmentId = departmentId, RecordId = recordId });
		}
	}

	public class DomainEventOutboxRepository : RmsRepositoryBase<DomainEventOutboxEntry>, IDomainEventOutboxRepository
	{
		public async Task<bool> InitializeChecklistPayloadAsync(DomainEventOutboxEntry entry, CancellationToken cancellationToken = default)
		{
			if (UnitOfWork.Transaction == null) throw new InvalidOperationException("Checklist event initialization requires the producer transaction.");
			return await ExecuteAsync($"UPDATE {Tbl("DomainEventOutbox")} SET {Col("PayloadJson")} = {P}Payload WHERE {Col("DomainEventOutboxId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {Col("EventId")} = {P}EventId AND {InList("ProducerSubsystem", "Producers")} AND {Col("State")} = {P}Pending AND {Col("LeaseOwner")} IS NULL AND {Col("PayloadJson")} = '{{}}'",
				new { Id = entry.DomainEventOutboxId, entry.DepartmentId, entry.EventId, Payload = entry.PayloadJson, Producers = InListValue(Resgrid.Model.Checklists.ChecklistWorkflowPayload.ReadinessProducers), Pending = (int)DomainEventOutboxState.Pending }, cancellationToken) == 1;
		}
		public async Task<bool> ReplaceChecklistPayloadAsync(DomainEventOutboxEntry entry, string safePayload, CancellationToken cancellationToken = default)
		{
			return await ExecuteAsync($"UPDATE {Tbl("DomainEventOutbox")} SET {Col("PayloadJson")} = {P}Payload, {Col("LastError")} = {P}LastError WHERE {Col("DomainEventOutboxId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {InList("ProducerSubsystem", "Producers")} AND {Col("State")} = {P}Pending AND {Col("LeaseOwner")} = {P}Owner AND {Col("Attempts")} = {P}Attempts AND {Col("LeaseExpiresOn")} > {P}Now",
				new { Id = entry.DomainEventOutboxId, entry.DepartmentId, Payload = safePayload, entry.LastError, Producers = InListValue(Resgrid.Model.Checklists.ChecklistWorkflowPayload.ReadinessProducers), Pending = (int)DomainEventOutboxState.Pending, Owner = entry.LeaseOwner, entry.Attempts, Now = DateTime.UtcNow }, cancellationToken) == 1;
		}
		public DomainEventOutboxRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public override async Task<DomainEventOutboxEntry> InsertAsync(DomainEventOutboxEntry entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			// The live-content guard only makes sense when AggregateId names a Record. Records-subsystem events about
			// definitions, disclosures, export templates, inspections, permits or scope-only legal holds carry their own
			// aggregate id, which has no row in the Record tables and must not be reported as "missing or purged".
			if (entity?.ProducerSubsystem != DomainEventProducers.Records || !DomainEventProducers.IsRecordContentAggregate(entity.AggregateType))
				return await base.InsertAsync(entity, cancellationToken, firstLevelOnly);
			var owns = UnitOfWork.Transaction == null;
			UnitOfWork.CreateOrGetConnection();
			try
			{
				await LockLiveContentParentAsync(entity.DepartmentId, entity.AggregateId, cancellationToken);
				var result = await base.InsertAsync(entity, cancellationToken, firstLevelOnly);
				if (owns) UnitOfWork.CommitChanges();
				return result;
			}
			catch { if (owns) UnitOfWork.DiscardChanges(); throw; }
		}

		public override Task<DomainEventOutboxEntry> UpdateAsync(DomainEventOutboxEntry entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("Outbox payloads are immutable; use the dedicated delivery-state operations.");

		public Task<long> GetNextSequenceAsync(int departmentId, string aggregateId)
		{
			return ScalarAsync<long>(
				$"SELECT COALESCE(MAX({Col("Sequence")}), 0) + 1 FROM {Tbl("DomainEventOutbox")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("AggregateId")} = {P}AggregateId",
				new { DepartmentId = departmentId, AggregateId = aggregateId });
		}

		public Task<IEnumerable<DomainEventOutboxEntry>> ClaimPendingBatchAsync(string leaseOwner, TimeSpan leaseDuration, int batchSize, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var until = utcNow.Add(leaseDuration);
			var pending = (int)DomainEventOutboxState.Pending;

			var sql = IsPostgres
				? $"UPDATE {Tbl("DomainEventOutbox")} SET {Col("LeaseOwner")} = {P}Owner, {Col("LeaseExpiresOn")} = {P}Until, {Col("Attempts")} = {Col("Attempts")} + 1 " +
				  $"WHERE {Col("DomainEventOutboxId")} IN (SELECT {Col("DomainEventOutboxId")} FROM {Tbl("DomainEventOutbox")} WHERE {Col("State")} = {P}Pending " +
				  $"AND ({Col("NextAttemptOn")} IS NULL OR {Col("NextAttemptOn")} <= {P}Now) AND ({Col("LeaseExpiresOn")} IS NULL OR {Col("LeaseExpiresOn")} < {P}Now) " +
				  $"ORDER BY {Col("DomainEventOutboxId")} LIMIT {P}BatchSize FOR UPDATE SKIP LOCKED) RETURNING *"
				: $"UPDATE TOP ({P}BatchSize) {Tbl("DomainEventOutbox")} WITH (READPAST) SET {Col("LeaseOwner")} = {P}Owner, {Col("LeaseExpiresOn")} = {P}Until, {Col("Attempts")} = {Col("Attempts")} + 1 " +
				  $"OUTPUT inserted.* WHERE {Col("State")} = {P}Pending AND ({Col("NextAttemptOn")} IS NULL OR {Col("NextAttemptOn")} <= {P}Now) AND ({Col("LeaseExpiresOn")} IS NULL OR {Col("LeaseExpiresOn")} < {P}Now)";

			return QueryAsync<DomainEventOutboxEntry>(sql, new { Owner = leaseOwner, Until = until, Now = utcNow, BatchSize = batchSize, Pending = pending }, cancellationToken);
		}

		public async Task<DomainEventOutboxEntry> ClaimByIdAsync(long domainEventOutboxId, string leaseOwner, TimeSpan leaseDuration, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var until = utcNow.Add(leaseDuration);
			var pending = (int)DomainEventOutboxState.Pending;
			var sql = IsPostgres
				? $"UPDATE {Tbl("DomainEventOutbox")} SET {Col("LeaseOwner")} = {P}Owner, {Col("LeaseExpiresOn")} = {P}Until, {Col("Attempts")} = {Col("Attempts")} + 1 WHERE {Col("DomainEventOutboxId")} = {P}Id AND {Col("State")} = {P}Pending AND ({Col("LeaseExpiresOn")} IS NULL OR {Col("LeaseExpiresOn")} < {P}Now) RETURNING *"
				: $"UPDATE {Tbl("DomainEventOutbox")} SET {Col("LeaseOwner")} = {P}Owner, {Col("LeaseExpiresOn")} = {P}Until, {Col("Attempts")} = {Col("Attempts")} + 1 OUTPUT inserted.* WHERE {Col("DomainEventOutboxId")} = {P}Id AND {Col("State")} = {P}Pending AND ({Col("LeaseExpiresOn")} IS NULL OR {Col("LeaseExpiresOn")} < {P}Now)";

			return await QueryFirstOrDefaultAsync<DomainEventOutboxEntry>(sql, new { Id = domainEventOutboxId, Owner = leaseOwner, Until = until, Now = utcNow, Pending = pending }, cancellationToken);
		}

		public async Task<bool> MarkDispatchedAsync(long domainEventOutboxId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var affected = await ExecuteAsync(
				$"UPDATE {Tbl("DomainEventOutbox")} SET {Col("State")} = {P}State, {Col("DispatchedOn")} = {P}Now, {Col("LeaseOwner")} = NULL, {Col("LeaseExpiresOn")} = NULL, {Col("LastError")} = NULL WHERE {Col("DomainEventOutboxId")} = {P}Id",
				new { Id = domainEventOutboxId, Now = utcNow, State = (int)DomainEventOutboxState.Dispatched }, cancellationToken);
			return affected == 1;
		}

		public async Task<bool> MarkFailedAsync(long domainEventOutboxId, string error, DateTime? nextAttemptOn, bool terminal, CancellationToken cancellationToken = default)
		{
			var state = terminal ? (int)DomainEventOutboxState.Failed : (int)DomainEventOutboxState.Pending;
			var affected = await ExecuteAsync(
				$"UPDATE {Tbl("DomainEventOutbox")} SET {Col("State")} = {P}State, {Col("NextAttemptOn")} = {P}Next, {Col("LastError")} = {P}Error, {Col("LeaseOwner")} = NULL, {Col("LeaseExpiresOn")} = NULL WHERE {Col("DomainEventOutboxId")} = {P}Id AND {Col("DispatchedOn")} IS NULL AND {Col("State")}={P}Pending",
				new { Id = domainEventOutboxId, State = state, Pending = (int)DomainEventOutboxState.Pending, Next = nextAttemptOn, Error = error }, cancellationToken);
			return affected == 1;
		}

		public Task<int> CountByStateAsync(int state)
		{
			return ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("DomainEventOutbox")} WHERE {Col("State")} = {P}State", new { State = state });
		}

		public Task<DateTime?> GetOldestPendingCreatedOnAsync()
		{
			return ScalarAsync<DateTime?>($"SELECT MIN({Col("CreatedOn")}) FROM {Tbl("DomainEventOutbox")} WHERE {Col("State")} = {P}State", new { State = (int)DomainEventOutboxState.Pending });
		}

		public Task<int> CountByStateForDepartmentAsync(int departmentId, int state)
		{
			return ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("DomainEventOutbox")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {P}State", new { DepartmentId = departmentId, State = state });
		}

		public Task<DateTime?> GetOldestPendingCreatedOnForDepartmentAsync(int departmentId)
		{
			return ScalarAsync<DateTime?>($"SELECT MIN({Col("CreatedOn")}) FROM {Tbl("DomainEventOutbox")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {P}State", new { DepartmentId = departmentId, State = (int)DomainEventOutboxState.Pending });
		}

		public Task<int> PurgeDispatchedOlderThanAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync(
				$"DELETE FROM {Tbl("DomainEventOutbox")} WHERE {Col("State")} = {P}State AND {Col("DispatchedOn")} < {P}Cutoff",
				new { State = (int)DomainEventOutboxState.Dispatched, Cutoff = cutoffUtc }, cancellationToken);
		}
	}

	public class RmsDepartmentCutoversRepository : RmsRepositoryBase<RmsDepartmentCutover>, IRmsDepartmentCutoversRepository
	{
		public RmsDepartmentCutoversRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public override Task<RmsDepartmentCutover> InsertAsync(RmsDepartmentCutover entity, CancellationToken ct, bool firstLevelOnly = false) => WriteAdmittedAsync(entity, true, ct, firstLevelOnly);
		public override Task<RmsDepartmentCutover> UpdateAsync(RmsDepartmentCutover entity, CancellationToken ct, bool firstLevelOnly = false) => WriteAdmittedAsync(entity, false, ct, firstLevelOnly);

		private async Task<RmsDepartmentCutover> WriteAdmittedAsync(RmsDepartmentCutover entity, bool insert, CancellationToken ct, bool firstLevelOnly)
		{
			var owns = UnitOfWork.Transaction == null; UnitOfWork.CreateOrGetConnection();
			try
			{
				await LockRecordsDepartmentAsync(entity.DepartmentId, ct);
				if (entity.IsActive) await GuardUnprotectedRmsActivationAsync(entity.DepartmentId, ct);
				var result = insert ? await base.InsertAsync(entity, ct, firstLevelOnly) : await base.UpdateAsync(entity, ct, firstLevelOnly);
				if (owns) UnitOfWork.CommitChanges(); return result;
			}
			catch { if (owns) UnitOfWork.DiscardChanges(); throw; }
		}

		/// <summary>
		/// Active cutovers of departments that still exist. Department deletion does not remove RMS rows, and every sweep
		/// over this list takes the department row lock, which throws for a deleted department on every pass.
		/// </summary>
		public Task<IEnumerable<RmsDepartmentCutover>> GetActiveAsync()
		{
			return QueryAsync<RmsDepartmentCutover>(
				$"SELECT c.* FROM {Tbl("RmsDepartmentCutovers")} c WHERE c.{Col("State")} = {P}State AND EXISTS (SELECT 1 FROM {Tbl("Departments")} d WHERE d.{Col("DepartmentId")} = c.{Col("DepartmentId")}) ORDER BY c.{Col("DepartmentId")}",
				new { State = (int)RmsDepartmentCutoverState.Active });
		}

		public Task<RmsDepartmentCutover> GetByDepartmentIdAsync(int departmentId)
		{
			return QueryFirstOrDefaultAsync<RmsDepartmentCutover>(
				$"SELECT * FROM {Tbl("RmsDepartmentCutovers")} WHERE {Col("DepartmentId")} = {P}DepartmentId",
				new { DepartmentId = departmentId });
		}
	}

	public class RmsDepartmentCutoverEventsRepository : RmsRepositoryBase<RmsDepartmentCutoverEvent>, IRmsDepartmentCutoverEventsRepository
	{
		public RmsDepartmentCutoverEventsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<RmsDepartmentCutoverEvent>> GetForCutoverAsync(int departmentId, int cutoverId)
		{
			return QueryAsync<RmsDepartmentCutoverEvent>(
				$"SELECT * FROM {Tbl("RmsDepartmentCutoverEvents")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsDepartmentCutoverId")} = {P}CutoverId ORDER BY {Col("OccurredOn")}",
				new { DepartmentId = departmentId, CutoverId = cutoverId });
		}
	}

	public class RmsRevisionsRepository : RmsRepositoryBase<RmsRevision>, IRmsRevisionsRepository
	{
		public async Task<IEnumerable<RmsRevision>> GetByIdsForDepartmentAsync(int departmentId, IEnumerable<string> revisionIds)
		{
			var rows = new List<RmsRevision>();
			foreach (var ids in (revisionIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(1000))
				rows.AddRange(await QueryAsync<RmsRevision>($"SELECT * FROM {Tbl("RmsRevisions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("RmsRevisionId", "Ids")}", new { DepartmentId = departmentId, Ids = ids }));
			return rows;
		}

		public RmsRevisionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<RmsRevision>> GetForRecordAsync(int departmentId, string recordId)
		{
			return QueryAsync<RmsRevision>(
				$"SELECT * FROM {Tbl("RmsRevisions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId ORDER BY {Col("RevisionNumber")} DESC",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public Task<IEnumerable<RmsRevisionTransitionRow>> GetTransitionsInRangeAsync(int departmentId, DateTime startUtc, DateTime endUtc, int take)
		{
			// Header columns only: the snapshot is the attested content and analytics never needs it.
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Start", startUtc);
			parameters.Add("End", endUtc);
			parameters.Add("Skip", 0);
			parameters.Add("Take", take <= 0 ? 5000 : Math.Min(take, 200000));
			return QueryAsync<RmsRevisionTransitionRow>(
				$"SELECT {Col("RmsRevisionId")} AS RmsRevisionId, {Col("RecordId")} AS RecordId, {Col("RecordKind")} AS RecordKind, {Col("Transition")} AS Transition, {Col("DefinitionKey")} AS DefinitionKey, {Col("ActorUserId")} AS ActorUserId, {Col("CreatedOn")} AS CreatedOn FROM {Tbl("RmsRevisions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CreatedOn")} >= {P}Start AND {Col("CreatedOn")} < {P}End ORDER BY {Col("CreatedOn")}, {Col("RmsRevisionId")} {Paging()}",
				parameters);
		}

		public Task<RmsRevision> GetByIdForDepartmentAsync(int departmentId, string revisionId)
		{
			return QueryFirstOrDefaultAsync<RmsRevision>(
				$"SELECT * FROM {Tbl("RmsRevisions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsRevisionId")} = {P}RevisionId",
				new { DepartmentId = departmentId, RevisionId = revisionId });
		}
	}

	public class RmsAccessAuditsRepository : RmsRepositoryBase<RmsAccessAudit>, IRmsAccessAuditsRepository
	{
		public RmsAccessAuditsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public override async Task<RmsAccessAudit> InsertAsync(RmsAccessAudit entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			if (string.IsNullOrWhiteSpace(entity?.RecordId)) return await base.InsertAsync(entity, cancellationToken, firstLevelOnly);
			var owns = UnitOfWork.Transaction == null;
			UnitOfWork.CreateOrGetConnection();
			try
			{
				await LockRecordsDepartmentAsync(entity.DepartmentId, cancellationToken);
				var key = new { entity.DepartmentId, Id = entity.RecordId };
				var live = await ScalarAsync<int>($"SELECT COUNT(1) FROM (SELECT {Col("RmsOperationalRecordId")} AS id FROM {Tbl("RmsOperationalRecords")} WHERE {Col("DepartmentId")}={P}DepartmentId AND {Col("RmsOperationalRecordId")}={P}Id AND {Col("PurgedOn")} IS NULL AND {Col("DeletedOn")} IS NULL UNION ALL SELECT {Col("RmsIncidentReportId")} AS id FROM {Tbl("RmsIncidentReports")} WHERE {Col("DepartmentId")}={P}DepartmentId AND {Col("RmsIncidentReportId")}={P}Id AND {Col("PurgedOn")} IS NULL AND {Col("DeletedOn")} IS NULL UNION ALL SELECT a.{Col("RmsIncidentAnalysisId")} AS id FROM {Tbl("RmsIncidentAnalyses")} a JOIN {Tbl("RmsIncidentReports")} r ON r.{Col("DepartmentId")}=a.{Col("DepartmentId")} AND r.{Col("RmsIncidentReportId")}=a.{Col("IncidentReportId")} WHERE a.{Col("DepartmentId")}={P}DepartmentId AND a.{Col("RmsIncidentAnalysisId")}={P}Id AND a.{Col("DeletedOn")} IS NULL AND r.{Col("PurgedOn")} IS NULL AND r.{Col("DeletedOn")} IS NULL) live", key, cancellationToken);
				var stored = entity;
				if (live == 0)
				{
					// A delayed audit cannot repopulate a purged record's free text after the purge inventory ran.
					stored = new RmsAccessAudit { DepartmentId = entity.DepartmentId, RecordId = entity.RecordId, RevisionId = entity.RevisionId,
						Action = entity.Action, ActorUserId = entity.ActorUserId, OriginClient = entity.OriginClient, Successful = entity.Successful,
						OccurredOn = entity.OccurredOn, Purpose = "Audit for unavailable record" };
				}
				var result = await base.InsertAsync(stored, cancellationToken, firstLevelOnly);
				if (owns) UnitOfWork.CommitChanges();
				return result;
			}
			catch { if (owns) UnitOfWork.DiscardChanges(); throw; }
		}

		public override Task<RmsAccessAudit> UpdateAsync(RmsAccessAudit entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("RMS access audits are append-only; retention uses its explicit erasure inventory.");

		public Task<int> CountByActionSinceAsync(int departmentId, int action, DateTime sinceUtc)
		{
			return ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("RmsAccessAudits")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Action")} = {P}Action AND {Col("OccurredOn")} >= {P}Since", new { DepartmentId = departmentId, Action = action, Since = sinceUtc });
		}

		/// <summary>
		/// Prevention and investigation aggregates are not Records, so RecordsPreventionGate.AuditAsync leaves RecordId
		/// null and rides the aggregate id on CorrelationId. Match on that column: RecordId never carries a case id.
		/// </summary>
		public Task<IEnumerable<RmsAccessAudit>> GetForAggregateAsync(int departmentId, string aggregateId, int take)
		{
			return QueryAsync<RmsAccessAudit>($"SELECT * FROM {Tbl("RmsAccessAudits")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CorrelationId")} = {P}Id ORDER BY {Col("OccurredOn")} DESC, {Col("RmsAccessAuditId")} DESC {Paging()}", new { DepartmentId = departmentId, Id = aggregateId, Skip = 0, Take = Math.Clamp(take, 1, 1000) });
		}

		public Task<IEnumerable<RmsAccessAudit>> GetForRecordAsync(int departmentId, string recordId, int take)
		{
			return QueryAsync<RmsAccessAudit>(
				$"SELECT * FROM {Tbl("RmsAccessAudits")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId ORDER BY {Col("OccurredOn")} DESC {Paging()}",
				new { DepartmentId = departmentId, RecordId = recordId, Skip = 0, Take = take });
		}
	}

	public class RmsRecordSearchProjectionsRepository : RmsRepositoryBase<RmsRecordSearchProjection>, IRmsRecordSearchProjectionsRepository
	{
		public RmsRecordSearchProjectionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<RmsRecordSearchProjection> GetByRecordIdAsync(int departmentId, string recordId)
		{
			return QueryFirstOrDefaultAsync<RmsRecordSearchProjection>(
				$"SELECT * FROM {Tbl("RmsRecordSearchProjections")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsRecordSearchProjectionId")} = {P}RecordId",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public Task<IEnumerable<RmsRecordSearchProjection>> QueryAsync(int departmentId, RmsRecordQuery query)
		{
			var (where, parameters) = BuildWhere(departmentId, query);
			return QueryAsync<RmsRecordSearchProjection>(
				$"SELECT p.* FROM {Tbl("RmsRecordSearchProjections")} p WHERE {where} ORDER BY COALESCE(p.{Col("OccurredOn")}, p.{Col("RecordCreatedOn")}) DESC, p.{Col("RmsRecordSearchProjectionId")} DESC {Paging()}",
				parameters);
		}

		public Task<int> CountAsync(int departmentId, RmsRecordQuery query)
		{
			var (where, parameters) = BuildWhere(departmentId, query);
			return ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("RmsRecordSearchProjections")} p WHERE {where}", parameters);
		}

		public Task<IEnumerable<int>> GetYearsAsync(int departmentId)
		{
			var expr = YearOf($"COALESCE({Col("OccurredOn")}, {Col("RecordCreatedOn")})");
			return QueryAsync<int>(
				$"SELECT DISTINCT {expr} AS y FROM {Tbl("RmsRecordSearchProjections")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DeletedOn")} IS NULL ORDER BY y DESC",
				new { DepartmentId = departmentId });
		}

		public Task<IEnumerable<int>> GetNumberingYearsAsync(int departmentId, IReadOnlyList<NumberingYearWindow> windows)
		{
			return NumberingYearsAsync("RmsRecordSearchProjections", $"COALESCE({Col("OccurredOn")}, {Col("RecordCreatedOn")})", departmentId, windows);
		}

		/// <summary>
		/// Visibility is a join, never a post-filter, so paging counts cannot leak (plan section 5.7.1).
		/// The always-visible cases (author, owner, reviewer, named participant) resolve inside the query.
		/// </summary>
		public Task<IEnumerable<RmsRecordSearchProjection>> GetModifiedSinceAsync(int departmentId, DateTime? since, int take, string sinceId = null)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Skip", 0);
			parameters.Add("Take", take <= 0 ? 500 : Math.Min(take, 5000));
			var sinceClause = string.Empty;
			if (since.HasValue)
			{
				// The predicate has to match the ordering, tie-breaker included, or the rows that share the cursor's
				// timestamp and sort after it are dropped on the next page.
				if (string.IsNullOrWhiteSpace(sinceId))
				{
					sinceClause = $" AND {Col("ModifiedOn")} > {P}Since";
				}
				else
				{
					sinceClause = $" AND ({Col("ModifiedOn")} > {P}Since OR ({Col("ModifiedOn")} = {P}Since AND {Col("RmsRecordSearchProjectionId")} > {P}SinceId))";
					parameters.Add("SinceId", sinceId);
				}

				parameters.Add("Since", DatabaseTimestamp(since.Value), System.Data.DbType.DateTime2);
			}

			return QueryAsync<RmsRecordSearchProjection>(
				$"SELECT * FROM {Tbl("RmsRecordSearchProjections")} WHERE {Col("DepartmentId")} = {P}DepartmentId{sinceClause} ORDER BY {Col("ModifiedOn")} ASC, {Col("RmsRecordSearchProjectionId")} ASC {Paging()}",
				parameters);
		}

		public async Task<IEnumerable<RmsRecordSearchProjection>> GetByIdsAsync(int departmentId, IEnumerable<string> recordIds)
		{
			var rows = new List<RmsRecordSearchProjection>();
			foreach (var ids in (recordIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(1000))
			{
				var parameters = new DynamicParameters();
				parameters.Add("DepartmentId", departmentId);
				parameters.Add("Ids", IsPostgres ? (object)ids : ids.ToList());
				rows.AddRange(await QueryAsync<RmsRecordSearchProjection>(
					$"SELECT * FROM {Tbl("RmsRecordSearchProjections")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DeletedOn")} IS NULL AND {InList("RmsRecordSearchProjectionId", "Ids")}",
					parameters));
			}
			return rows;
		}

		private (string, DynamicParameters) BuildWhere(int departmentId, RmsRecordQuery query)
		{
			query = query ?? new RmsRecordQuery();
			var sb = new StringBuilder();
			var parameters = new DynamicParameters();

			sb.Append($"p.{Col("DepartmentId")} = {P}DepartmentId AND p.{Col("DeletedOn")} IS NULL");
			parameters.Add("DepartmentId", departmentId);

			if (!query.IncludeLegacy)
			{
				sb.Append($" AND p.{Col("IsLegacy")} = {P}NotLegacy");
				parameters.Add("NotLegacy", false);
			}

			if (query.States != null && query.States.Count > 0)
			{
				sb.Append($" AND {InList("State", "States", "p")}");
				parameters.Add("States", InListValue(query.States));
			}

			if (!string.IsNullOrWhiteSpace(query.DefinitionKey))
			{
				sb.Append($" AND p.{Col("DefinitionKey")} = {P}DefinitionKey");
				parameters.Add("DefinitionKey", query.DefinitionKey);
			}

			if (query.OccurredFrom.HasValue || query.OccurredBefore.HasValue)
			{
				if (query.OccurredFrom.HasValue)
				{
					sb.Append($" AND COALESCE(p.{Col("OccurredOn")}, p.{Col("RecordCreatedOn")}) >= {P}OccurredFrom");
					parameters.Add("OccurredFrom", DatabaseTimestamp(query.OccurredFrom.Value), System.Data.DbType.DateTime2);
				}
				if (query.OccurredBefore.HasValue)
				{
					sb.Append($" AND COALESCE(p.{Col("OccurredOn")}, p.{Col("RecordCreatedOn")}) < {P}OccurredBefore");
					parameters.Add("OccurredBefore", DatabaseTimestamp(query.OccurredBefore.Value), System.Data.DbType.DateTime2);
				}
			}
			else if (query.Year.HasValue)
			{
				sb.Append($" AND {YearOf($"COALESCE(p.{Col("OccurredOn")}, p.{Col("RecordCreatedOn")})")} = {P}Year");
				parameters.Add("Year", query.Year.Value);
			}

			if (query.OccurredSince.HasValue)
			{
				sb.Append($" AND COALESCE(p.{Col("FinalizedOn")}, p.{Col("OccurredOn")}, p.{Col("RecordCreatedOn")}) >= {P}OccurredSince");
				parameters.Add("OccurredSince", DatabaseTimestamp(query.OccurredSince.Value), System.Data.DbType.DateTime2);
			}

			if (query.CallId.HasValue)
			{
				sb.Append($" AND p.{Col("CallId")} = {P}CallId");
				parameters.Add("CallId", query.CallId.Value);
			}

			if (!string.IsNullOrWhiteSpace(query.AuthorUserId))
			{
				sb.Append($" AND p.{Col("AuthorUserId")} = {P}AuthorUserId");
				parameters.Add("AuthorUserId", query.AuthorUserId);
			}

			if (!string.IsNullOrWhiteSpace(query.OwnerUserId))
			{
				sb.Append($" AND p.{Col("OwnerUserId")} = {P}OwnerUserId");
				parameters.Add("OwnerUserId", query.OwnerUserId);
			}

			if (query.StationGroupId.HasValue)
			{
				sb.Append($" AND p.{Col("StationGroupId")} = {P}StationGroupId");
				parameters.Add("StationGroupId", query.StationGroupId.Value);
			}

			if (query.VisibleGroupIds != null)
			{
				var viewer = query.ViewerUserId ?? string.Empty;
				var participantCsv = Concat("','", $"COALESCE(p.{Col("ParticipantUserIds")}, '')", "','");
				sb.Append(" AND (")
					.Append($"p.{Col("AuthorUserId")} = {P}Viewer OR p.{Col("OwnerUserId")} = {P}Viewer OR p.{Col("ReviewerUserId")} = {P}Viewer")
					.Append($" OR ({participantCsv}) LIKE {P}ViewerCsvPattern")
					.Append($" OR EXISTS (SELECT 1 FROM {Tbl("RmsRecordGroupScopes")} s WHERE s.{Col("DepartmentId")} = p.{Col("DepartmentId")} AND s.{Col("RecordId")} = p.{Col("RmsRecordSearchProjectionId")} AND {InList("DepartmentGroupId", "VisibleGroupIds", "s")} AND {EffectiveGroupScope("s")})")
					.Append(")");
				parameters.Add("Viewer", viewer);
				parameters.Add("ViewerCsvPattern", "%," + viewer + ",%");
				parameters.Add("VisibleGroupIds", InListValue(query.VisibleGroupIds));
			}

			parameters.Add("Skip", query.Skip);
			parameters.Add("Take", query.Take <= 0 ? 50 : Math.Min(query.Take, 500));

			return (sb.ToString(), parameters);
		}
	}

	public class RmsSearchIndexStatesRepository : RmsRepositoryBase<RmsSearchIndexState>, IRmsSearchIndexStatesRepository
	{
		public RmsSearchIndexStatesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<RmsSearchIndexState> GetAsync(int departmentId, string indexName)
		{
			return QueryFirstOrDefaultAsync<RmsSearchIndexState>(
				$"SELECT * FROM {Tbl("RmsSearchIndexStates")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IndexName")} = {P}IndexName",
				new { DepartmentId = departmentId, IndexName = indexName });
		}

		public async Task<List<int>> GetDeletedDepartmentIdsAsync(CancellationToken cancellationToken = default)
		{
			return (await QueryAsync<int>(
				$"SELECT DISTINCT s.{Col("DepartmentId")} FROM {Tbl("RmsSearchIndexStates")} s WHERE NOT EXISTS (SELECT 1 FROM {Tbl("Departments")} d WHERE d.{Col("DepartmentId")} = s.{Col("DepartmentId")}) ORDER BY s.{Col("DepartmentId")}",
				null, cancellationToken)).ToList();
		}

		public Task<int> DeleteForDeletedDepartmentAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync(
				$"DELETE FROM {Tbl("RmsSearchIndexStates")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND NOT EXISTS (SELECT 1 FROM {Tbl("Departments")} d WHERE d.{Col("DepartmentId")} = {P}DepartmentId)",
				new { DepartmentId = departmentId }, cancellationToken);
		}
	}

	public class RmsRecordGroupScopesRepository : RmsRepositoryBase<RmsRecordGroupScope>, IRmsRecordGroupScopesRepository
	{
		public RmsRecordGroupScopesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		private sealed class GroupCountRow
		{
			public int DepartmentGroupId { get; set; }
			public int RecordCount { get; set; }
		}

		public async Task<IDictionary<int, int>> CountRecordsByGroupAsync(int departmentId)
		{
			var rows = await QueryAsync<GroupCountRow>(
				$"SELECT s.{Col("DepartmentGroupId")} AS {Col("DepartmentGroupId")}, COUNT(DISTINCT s.{Col("RecordId")}) AS {Col("RecordCount")} " +
				$"FROM {Tbl("RmsRecordGroupScopes")} s INNER JOIN {Tbl("RmsOperationalRecords")} r ON r.{Col("RmsOperationalRecordId")} = s.{Col("RecordId")} AND r.{Col("DepartmentId")} = s.{Col("DepartmentId")} " +
				$"WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND r.{Col("DeletedOn")} IS NULL AND r.{Col("PurgedOn")} IS NULL AND {EffectiveGroupScope("s")} GROUP BY s.{Col("DepartmentGroupId")}",
				new { DepartmentId = departmentId });

			return (rows ?? Enumerable.Empty<GroupCountRow>()).ToDictionary(x => x.DepartmentGroupId, x => x.RecordCount);
		}

		public async Task<IEnumerable<RmsRecordGroupScope>> GetForRecordsAsync(int departmentId, IEnumerable<string> recordIds)
		{
			var rows = new List<RmsRecordGroupScope>();
			foreach (var ids in (recordIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(1000))
				rows.AddRange(await QueryAsync<RmsRecordGroupScope>($"SELECT s.* FROM {Tbl("RmsRecordGroupScopes")} s WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND {InList("RecordId", "Ids", "s")} AND {EffectiveGroupScope("s")}", new { DepartmentId = departmentId, Ids = ids }));
			return rows;
		}

		public Task<IEnumerable<RmsRecordGroupScope>> GetForRecordAsync(int departmentId, string recordId)
		{
			return QueryAsync<RmsRecordGroupScope>(
				$"SELECT s.* FROM {Tbl("RmsRecordGroupScopes")} s WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND s.{Col("RecordId")} = {P}RecordId AND {EffectiveGroupScope("s")}",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public async Task<IEnumerable<RmsRecordShare>> GetEffectiveSharesAsync(int departmentId, IEnumerable<int> groupIds)
		{
			var shares = new List<RmsRecordShare>();
			foreach (var ids in (groupIds ?? Enumerable.Empty<int>()).Distinct().Chunk(1000))
				shares.AddRange(await QueryAsync<RmsRecordShare>(
					$"SELECT {Cols("RmsRecordShareId", "DepartmentId", "RecordId", "DepartmentGroupId", "ExpiresOn", "RowVersion")} FROM {Tbl("RmsRecordShares")} WHERE {Col("DepartmentId")}={P}DepartmentId AND {InList("DepartmentGroupId", "Ids")} AND {Col("RevokedOn")} IS NULL AND ({Col("ExpiresOn")} IS NULL OR {Col("ExpiresOn")} > {UtcNowSql})",
					new { DepartmentId = departmentId, Ids = ids }));
			return shares;
		}

		public async Task ReplaceForRecordAsync(int departmentId, string recordId, IEnumerable<RmsRecordGroupScope> scopes, CancellationToken cancellationToken = default)
		{
			await ExecuteAsync(
				$"DELETE FROM {Tbl("RmsRecordGroupScopes")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId",
				new { DepartmentId = departmentId, RecordId = recordId }, cancellationToken);

			foreach (var scope in scopes ?? Enumerable.Empty<RmsRecordGroupScope>())
			{
				scope.DepartmentId = departmentId;
				scope.RecordId = recordId;
				if (scope.CreatedOn == default)
					scope.CreatedOn = DateTime.UtcNow;

				await InsertAsync(scope, cancellationToken, true);
			}
		}
	}

	public class RmsRecordSharesRepository : RmsRepositoryBase<RmsRecordShare>, IRmsRecordSharesRepository
	{
		public RmsRecordSharesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IEnumerable<RmsRecordShare>> GetForRecordAsync(int departmentId, string recordId)
		{
			return QueryAsync<RmsRecordShare>(
				$"SELECT * FROM {Tbl("RmsRecordShares")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId ORDER BY {Col("GrantedOn")} DESC",
				new { DepartmentId = departmentId, RecordId = recordId });
		}
	}

	/// <summary>
	/// Immutable evidence artifacts (registry M0169, RMS-3). No update path: a correction supersedes rather than
	/// edits, so a stored checksum keeps meaning what it meant when it was attested to.
	/// </summary>
	public class RmsEvidenceArtifactsRepository : RmsRepositoryBase<RmsEvidenceArtifact>, IRmsEvidenceArtifactsRepository
	{
		public Task<IEnumerable<RmsEvidenceArtifact>> GetHistoryAsync(int departmentId, string recordId, int skip, int take) => QueryAsync<RmsEvidenceArtifact>(
			$@"SELECT {string.Join(",", new[] { "RmsEvidenceArtifactId", "DepartmentId", "RecordId", "RecordKind", "RevisionId", "Title", "CaptureReason", "Checksum", "SourceVersion", "CapturedOn", "SourceItemCount", "Classification", "SupersededOn" }.Select(Col))}
			FROM {Tbl("RmsEvidenceArtifacts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("DeletedOn")} IS NULL
			ORDER BY {Col("CapturedOn")} DESC, {Col("RmsEvidenceArtifactId")} DESC {Paging()}",
			new { DepartmentId = departmentId, RecordId = recordId, Skip = Math.Max(0, skip), Take = Math.Clamp(take, 1, 200) });

		public RmsEvidenceArtifactsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<RmsEvidenceArtifact> GetByIdForDepartmentAsync(int departmentId, string artifactId)
		{
			return QueryFirstOrDefaultAsync<RmsEvidenceArtifact>(
				$"SELECT * FROM {Tbl("RmsEvidenceArtifacts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsEvidenceArtifactId")} = {P}ArtifactId",
				new { DepartmentId = departmentId, ArtifactId = artifactId });
		}

		public Task<IEnumerable<RmsEvidenceArtifact>> GetForRecordAsync(int departmentId, string recordId, string revisionId, bool includeSuperseded)
		{
			var revisionClause = revisionId == null ? $"{Col("RevisionId")} IS NULL" : $"{Col("RevisionId")} = {P}RevisionId";
			var supersededClause = includeSuperseded ? string.Empty : $" AND {Col("SupersededOn")} IS NULL";
			return QueryAsync<RmsEvidenceArtifact>(
				$@"SELECT * FROM {Tbl("RmsEvidenceArtifacts")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {revisionClause}
					AND {Col("DeletedOn")} IS NULL{supersededClause}
					ORDER BY {Col("Kind")}, {Col("CapturedOn")}",
				new { DepartmentId = departmentId, RecordId = recordId, RevisionId = revisionId });
		}

		public Task<RmsEvidenceArtifact> GetCurrentDraftOfKindAsync(int departmentId, string recordId, RmsEvidenceKind kind, string sourceEntityId)
		{
			// A source-scoped kind (a promoted chat set, one run card activation) can have several current
			// artifacts, one per source row; a whole-record kind has at most one.
			var sourceClause = sourceEntityId == null ? string.Empty : $" AND {Col("SourceEntityId")} = {P}SourceEntityId";
			return QueryFirstOrDefaultAsync<RmsEvidenceArtifact>(
				$@"SELECT * FROM {Tbl("RmsEvidenceArtifacts")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("RevisionId")} IS NULL
					AND {Col("Kind")} = {P}Kind AND {Col("SupersededOn")} IS NULL AND {Col("DeletedOn")} IS NULL{sourceClause}",
				new { DepartmentId = departmentId, RecordId = recordId, Kind = (int)kind, SourceEntityId = sourceEntityId });
		}

		public Task<int> BindDraftToRevisionAsync(int departmentId, string recordId, string revisionId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync(
				$@"UPDATE {Tbl("RmsEvidenceArtifacts")} SET {Col("RevisionId")} = {P}RevisionId, {Col("ModifiedOn")} = {P}Now
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("RevisionId")} IS NULL AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, RecordId = recordId, RevisionId = revisionId, Now = utcNow }, cancellationToken);
		}

		public Task<int> CountForRecordAsync(int departmentId, string recordId)
		{
			return ScalarAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("RmsEvidenceArtifacts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public Task<IEnumerable<RmsEvidenceArtifactHeader>> GetHeadersByKindInRangeAsync(int departmentId, RmsEvidenceKind kind, DateTime startUtc, DateTime endUtc, int take)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Kind", (int)kind);
			parameters.Add("Start", startUtc);
			parameters.Add("End", endUtc);
			parameters.Add("Skip", 0);
			parameters.Add("Take", take <= 0 ? 5000 : Math.Min(take, 200000));
			return QueryAsync<RmsEvidenceArtifactHeader>(
				$"SELECT {Col("RmsEvidenceArtifactId")} AS RmsEvidenceArtifactId, {Col("RecordId")} AS RecordId, {Col("RecordKind")} AS RecordKind, {Col("RevisionId")} AS RevisionId, {Col("Kind")} AS Kind, {Col("Classification")} AS Classification, {Col("CapturedOn")} AS CapturedOn, {Col("SupersededOn")} AS SupersededOn FROM {Tbl("RmsEvidenceArtifacts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Kind")} = {P}Kind AND {Col("CapturedOn")} >= {P}Start AND {Col("CapturedOn")} < {P}End AND {Col("DeletedOn")} IS NULL ORDER BY {Col("CapturedOn")}, {Col("RmsEvidenceArtifactId")} {Paging()}",
				parameters);
		}
	}

	/// <summary>Due state per (Record, obligation) — registry M0170, RMS-3.</summary>
	public class RmsRecordDueStatesRepository : RmsRepositoryBase<RmsRecordDueState>, IRmsRecordDueStatesRepository
	{
		public RmsRecordDueStatesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<RmsRecordDueState> GetAsync(int departmentId, string recordId, RmsRecordObligation obligation)
		{
			return QueryFirstOrDefaultAsync<RmsRecordDueState>(
				$"SELECT * FROM {Tbl("RmsRecordDueStates")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("Obligation")} = {P}Obligation",
				new { DepartmentId = departmentId, RecordId = recordId, Obligation = (int)obligation });
		}

		public Task<IEnumerable<RmsRecordDueState>> GetForRecordAsync(int departmentId, string recordId)
		{
			return QueryAsync<RmsRecordDueState>(
				$"SELECT * FROM {Tbl("RmsRecordDueStates")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId ORDER BY {Col("Obligation")}",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public Task<IEnumerable<RmsRecordDueState>> GetOpenForDepartmentAsync(int departmentId, int take)
		{
			return QueryAsync<RmsRecordDueState>(
				$@"SELECT * FROM {Tbl("RmsRecordDueStates")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LastEmittedState")} <> {P}Cleared
					ORDER BY {Col("DueOn")} {Paging()}",
				new { DepartmentId = departmentId, Cleared = (int)RmsDueState.Cleared, Skip = 0, Take = Math.Clamp(take, 1, 10000) });
		}

		public Task<int> CountOverdueAsync(int departmentId)
		{
			return ScalarAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("RmsRecordDueStates")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LastEmittedState")} = {P}Overdue",
				new { DepartmentId = departmentId, Overdue = (int)RmsDueState.Overdue });
		}

		public Task<int> CountVisibleOverdueAsync(int departmentId, List<int> visibleGroupIds, string userId)
		{
			var operational = $"EXISTS (SELECT 1 FROM {Tbl("RmsOperationalRecords")} r WHERE r.{Col("DepartmentId")} = d.{Col("DepartmentId")} AND r.{Col("RmsOperationalRecordId")} = d.{Col("RecordId")} AND r.{Col("DeletedOn")} IS NULL AND r.{Col("PurgedOn")} IS NULL AND {VisibleRecord("r", "RmsOperationalRecordId", visibleGroupIds, true)})";
			var incident = $"EXISTS (SELECT 1 FROM {Tbl("RmsIncidentReports")} r WHERE r.{Col("DepartmentId")} = d.{Col("DepartmentId")} AND r.{Col("RmsIncidentReportId")} = d.{Col("RecordId")} AND r.{Col("DeletedOn")} IS NULL AND r.{Col("PurgedOn")} IS NULL AND {VisibleRecord("r", "RmsIncidentReportId", visibleGroupIds, false)})";
			var analysis = $"EXISTS (SELECT 1 FROM {Tbl("RmsIncidentAnalyses")} a JOIN {Tbl("RmsIncidentReports")} r ON r.{Col("DepartmentId")} = a.{Col("DepartmentId")} AND r.{Col("RmsIncidentReportId")} = a.{Col("IncidentReportId")} WHERE a.{Col("DepartmentId")} = d.{Col("DepartmentId")} AND a.{Col("RmsIncidentAnalysisId")} = d.{Col("RecordId")} AND a.{Col("DeletedOn")} IS NULL AND r.{Col("DeletedOn")} IS NULL AND r.{Col("PurgedOn")} IS NULL AND {VisibleRecord("r", "RmsIncidentReportId", visibleGroupIds, false)})";
			return ScalarAsync<int>($"SELECT COUNT(1) FROM {Tbl("RmsRecordDueStates")} d WHERE d.{Col("DepartmentId")} = {P}DepartmentId AND d.{Col("LastEmittedState")} = {P}Overdue AND ({operational} OR {incident} OR {analysis})",
				new { DepartmentId = departmentId, Overdue = (int)RmsDueState.Overdue, VisibleGroupIds = InListValue(visibleGroupIds), Viewer = userId });
		}

		public Task<IEnumerable<RmsRecordDueState>> GetLastEmittedInRangeAsync(int departmentId, DateTime startUtc, DateTime endUtc, int take)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Start", startUtc);
			parameters.Add("End", endUtc);
			parameters.Add("Skip", 0);
			parameters.Add("Take", take <= 0 ? 5000 : Math.Min(take, 200000));
			return QueryAsync<RmsRecordDueState>(
				$"SELECT * FROM {Tbl("RmsRecordDueStates")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LastEmittedOn")} >= {P}Start AND {Col("LastEmittedOn")} < {P}End ORDER BY {Col("LastEmittedOn")}, {Col("RmsRecordDueStateId")} {Paging()}",
				parameters);
		}

		public Task<int> ClearForRecordAsync(int departmentId, string recordId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync(
				$@"UPDATE {Tbl("RmsRecordDueStates")} SET {Col("LastEmittedState")} = {P}Cleared, {Col("ModifiedOn")} = {P}Now
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId AND {Col("LastEmittedState")} <> {P}Cleared",
				new { DepartmentId = departmentId, RecordId = recordId, Cleared = (int)RmsDueState.Cleared, Now = utcNow }, cancellationToken);
		}
	}

	/// <summary>Public-records requests — registry M0171, RMS-3.</summary>
	public class RmsDisclosureRequestsRepository : RmsRepositoryBase<RmsDisclosureRequest>, IRmsDisclosureRequestsRepository
	{
		public async Task<bool> TryBumpRowVersionAsync(int departmentId, string requestId, long expectedVersion, CancellationToken cancellationToken = default) =>
			await ExecuteAsync($"UPDATE {Tbl("RmsDisclosureRequests")} SET {Col("RowVersion")} = {Col("RowVersion")} + 1 WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsDisclosureRequestId")} = {P}Id AND {Col("RowVersion")} = {P}Version AND {Col("DeletedOn")} IS NULL AND {Col("ClosedOn")} IS NULL", new { DepartmentId = departmentId, Id = requestId, Version = expectedVersion }, cancellationToken) == 1;
		public RmsDisclosureRequestsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<RmsDisclosureRequest> GetByIdForDepartmentAsync(int departmentId, string requestId)
		{
			return QueryFirstOrDefaultAsync<RmsDisclosureRequest>(
				$"SELECT * FROM {Tbl("RmsDisclosureRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsDisclosureRequestId")} = {P}RequestId",
				new { DepartmentId = departmentId, RequestId = requestId });
		}

		public Task<IEnumerable<RmsDisclosureRequest>> GetForDepartmentAsync(int departmentId, IEnumerable<int> states, string number, int skip, int take)
		{
			var stateList = states?.ToList();
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Skip", Math.Max(0, skip));
			parameters.Add("Take", Math.Clamp(take, 1, 1000));

			var where = $"{Col("DepartmentId")} = {P}DepartmentId AND {Col("DeletedOn")} IS NULL";
			if (stateList != null && stateList.Count > 0)
			{
				where += $" AND {InList("State", "States")}";
				parameters.Add("States", InListValue(stateList));
			}
			var numberMatch = NumberContains(Col("RequestNumber"), number, parameters);
			if (numberMatch != null)
				where += " AND " + numberMatch;

			// Oldest deadline first: the request closest to breaching its statutory clock is the one that matters.
			return QueryAsync<RmsDisclosureRequest>(
				$"SELECT * FROM {Tbl("RmsDisclosureRequests")} WHERE {where} ORDER BY {Col("StatutoryDueOn")}, {Col("ReceivedOn")} {Paging()}", parameters);
		}

		public Task<int> CountByStateAsync(int departmentId, RmsDisclosureState state)
		{
			return ScalarAsync<int>(
				$"SELECT COUNT(1) FROM {Tbl("RmsDisclosureRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {P}State AND {Col("DeletedOn")} IS NULL",
				new { DepartmentId = departmentId, State = (int)state });
		}

		public Task<int> CountOverdueAsync(int departmentId, DateTime utcNow)
		{
			return ScalarAsync<int>(
				$@"SELECT COUNT(1) FROM {Tbl("RmsDisclosureRequests")}
					WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DeletedOn")} IS NULL AND {Col("ClosedOn")} IS NULL
					AND {Col("StatutoryDueOn")} IS NOT NULL AND {Col("StatutoryDueOn")} < {P}Now",
				new { DepartmentId = departmentId, Now = utcNow });
		}

		public Task<int> GetMaxRequestNumberSequenceAsync(int departmentId, string numberPrefix)
		{
			// The allocated prefix ends in '-', so a row that is only the prefix, or that carries a non-numeric
			// suffix, has no sequence. PostgreSQL's pattern skips it; SQL Server needs the CASE plus TRY_CAST or
			// it raises a conversion error rather than skipping the row.
			return ScalarAsync<int>(
				IsPostgres
					? $"SELECT COALESCE(MAX(CAST(SUBSTRING({Col("RequestNumber")} FROM '[0-9]+$') AS INTEGER)), 0) FROM {Tbl("RmsDisclosureRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RequestNumber")} LIKE {P}Prefix"
					: $"SELECT ISNULL(MAX(CASE WHEN CHARINDEX('-', REVERSE({Col("RequestNumber")})) > 1 THEN TRY_CAST(RIGHT({Col("RequestNumber")}, CHARINDEX('-', REVERSE({Col("RequestNumber")})) - 1) AS INT) END), 0) FROM {Tbl("RmsDisclosureRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RequestNumber")} LIKE {P}Prefix",
				new { DepartmentId = departmentId, Prefix = numberPrefix + "%" });
		}
	}

	/// <summary>Immutable produced sets — registry M0171, RMS-3.</summary>
	public class RmsDisclosureProductionsRepository : RmsRepositoryBase<RmsDisclosureProduction>, IRmsDisclosureProductionsRepository
	{
		public async Task<bool> TryReleaseAsync(int departmentId, string productionId, long expectedVersion, string userId, DateTime releasedOn, string deliveryMethod, string deliveryReference, CancellationToken cancellationToken = default) =>
			await ExecuteAsync($"UPDATE {Tbl("RmsDisclosureProductions")} SET {Col("ReleasedByUserId")} = {P}UserId, {Col("ReleasedOn")} = {P}Now, {Col("DeliveryMethod")} = {P}Method, {Col("DeliveryReference")} = {P}Reference, {Col("ModifiedOn")} = {P}Now, {Col("RowVersion")} = {Col("RowVersion")} + 1 WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsDisclosureProductionId")} = {P}Id AND {Col("RowVersion")} = {P}Version AND {Col("ReleasedOn")} IS NULL", new { DepartmentId = departmentId, Id = productionId, Version = expectedVersion, UserId = userId, Now = releasedOn, Method = deliveryMethod, Reference = deliveryReference }, cancellationToken) == 1;

		public override async Task<RmsDisclosureProduction> InsertAsync(RmsDisclosureProduction entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			var owns = UnitOfWork.Transaction == null;
			UnitOfWork.CreateOrGetConnection();
			try
			{
				await LockRecordsDepartmentAsync(entity.DepartmentId, cancellationToken);
				var manifest = Newtonsoft.Json.Linq.JArray.Parse(entity.ProducedSetJson);
				foreach (var id in manifest.Select(t => (string)t["record_id"]).Distinct().OrderBy(id => id, StringComparer.Ordinal))
					await LockLiveContentParentAsync(entity.DepartmentId, id, cancellationToken);
				entity.ProductionNumber = await GetMaxProductionNumberAsync(entity.DepartmentId, entity.DisclosureRequestId) + 1;
				var result = await base.InsertAsync(entity, cancellationToken, true);
				if (owns) UnitOfWork.CommitChanges();
				return result;
			}
			catch { if (owns) UnitOfWork.DiscardChanges(); throw; }
		}
		public RmsDisclosureProductionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<RmsDisclosureProduction> GetByIdForDepartmentAsync(int departmentId, string productionId)
		{
			return QueryFirstOrDefaultAsync<RmsDisclosureProduction>(
				$"SELECT * FROM {Tbl("RmsDisclosureProductions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsDisclosureProductionId")} = {P}ProductionId",
				new { DepartmentId = departmentId, ProductionId = productionId });
		}

		public Task<IEnumerable<RmsDisclosureProduction>> GetForRequestAsync(int departmentId, string requestId)
		{
			return QueryAsync<RmsDisclosureProduction>(
				$"SELECT * FROM {Tbl("RmsDisclosureProductions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DisclosureRequestId")} = {P}RequestId ORDER BY {Col("ProductionNumber")}",
				new { DepartmentId = departmentId, RequestId = requestId });
		}

		public Task<int> GetMaxProductionNumberAsync(int departmentId, string requestId)
		{
			return ScalarAsync<int>(
				$"SELECT COALESCE(MAX({Col("ProductionNumber")}), 0) FROM {Tbl("RmsDisclosureProductions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DisclosureRequestId")} = {P}RequestId",
				new { DepartmentId = departmentId, RequestId = requestId });
		}
	}

	/// <summary>Legal holds that suspend retention — registry M0170, RMS-3.</summary>
	public class RmsRecordLegalHoldsRepository : RmsRepositoryBase<RmsRecordLegalHold>, IRmsRecordLegalHoldsRepository
	{
		public async Task<bool> TryReleaseAsync(int departmentId, string holdId, long expectedVersion, string userId, string reason, DateTime releasedOn, CancellationToken cancellationToken = default)
		{
			await LockRecordsDepartmentAsync(departmentId, cancellationToken);
			return await ExecuteAsync($"UPDATE {Tbl("RmsRecordLegalHolds")} SET {Col("ReleasedByUserId")} = {P}UserId, {Col("ReleasedOn")} = {P}Now, {Col("ReleaseNotes")} = {P}Reason, {Col("ModifiedOn")} = {P}Now, {Col("RowVersion")} = {Col("RowVersion")} + 1 WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsRecordLegalHoldId")} = {P}Id AND {Col("RowVersion")} = {P}Version AND {Col("ReleasedOn")} IS NULL", new { DepartmentId = departmentId, Id = holdId, Version = expectedVersion, UserId = userId, Reason = reason, Now = releasedOn }, cancellationToken) == 1;
		}
		public override Task<RmsRecordLegalHold> InsertAsync(RmsRecordLegalHold entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> WriteHoldAsync(entity, true, cancellationToken);
		public override Task<RmsRecordLegalHold> UpdateAsync(RmsRecordLegalHold entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> WriteHoldAsync(entity, false, cancellationToken);
		private async Task<RmsRecordLegalHold> WriteHoldAsync(RmsRecordLegalHold entity, bool insert, CancellationToken cancellationToken)
		{
			var owns = UnitOfWork.Transaction == null;
			UnitOfWork.CreateOrGetConnection();
			try
			{
				await LockRecordsDepartmentAsync(entity.DepartmentId, cancellationToken);
				if (insert && !string.IsNullOrEmpty(entity.RecordId)) await LockLiveContentParentAsync(entity.DepartmentId, entity.RecordId, cancellationToken);
				var result = insert ? await base.InsertAsync(entity, cancellationToken, true) : await base.UpdateAsync(entity, cancellationToken, true);
				if (insert)
				{
					await PreserveCurrentHoldMembershipAsync(entity.DepartmentId, null, true, cancellationToken);
					await PreserveCurrentHoldMembershipAsync(entity.DepartmentId, null, false, cancellationToken);
				}
				if (owns) UnitOfWork.CommitChanges();
				return result;
			}
			catch { if (owns) UnitOfWork.DiscardChanges(); throw; }
		}
		public RmsRecordLegalHoldsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<RmsRecordLegalHold> GetByIdForDepartmentAsync(int departmentId, string holdId)
		{
			return QueryFirstOrDefaultAsync<RmsRecordLegalHold>(
				$"SELECT * FROM {Tbl("RmsRecordLegalHolds")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RmsRecordLegalHoldId")} = {P}HoldId",
				new { DepartmentId = departmentId, HoldId = holdId });
		}

		public Task<IEnumerable<RmsRecordLegalHold>> GetActiveForDepartmentAsync(int departmentId)
		{
			return QueryAsync<RmsRecordLegalHold>(
				$"SELECT * FROM {Tbl("RmsRecordLegalHolds")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ReleasedOn")} IS NULL ORDER BY {Col("PlacedOn")} DESC",
				new { DepartmentId = departmentId });
		}

		public Task<IEnumerable<RmsRecordLegalHold>> GetForRecordAsync(int departmentId, string recordId)
		{
			return QueryAsync<RmsRecordLegalHold>(
				$"SELECT * FROM {Tbl("RmsRecordLegalHolds")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecordId")} = {P}RecordId ORDER BY {Col("PlacedOn")} DESC",
				new { DepartmentId = departmentId, RecordId = recordId });
		}

		public Task<IEnumerable<RmsRecordLegalHold>> GetAllForDepartmentAsync(int departmentId)
		{
			return QueryAsync<RmsRecordLegalHold>(
				$"SELECT * FROM {Tbl("RmsRecordLegalHolds")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("PlacedOn")} DESC",
				new { DepartmentId = departmentId });
		}
	}
}
