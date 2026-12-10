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

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>Department call-number sequences (M0264): one atomic upsert per write and dialect, so concurrent calls never share a number.</summary>
	public partial class CallNumberSequencesRepository : RmsRepositoryBase<CallNumberSequence>, ICallNumberSequencesRepository
	{
		public CallNumberSequencesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<CallNumberSequence> GetSequenceAsync(int departmentId, string scopeKey)
		{
			return QueryFirstOrDefaultAsync<CallNumberSequence>(
				$"SELECT * FROM {Tbl("CallNumberSequences")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ScopeKey")} = {P}ScopeKey",
				new { DepartmentId = departmentId, ScopeKey = scopeKey });
		}

		public Task<int> TakeNextAsync(int departmentId, string scopeKey, int seed, CancellationToken cancellationToken = default)
		{
			// The row stores the LAST sequence issued. Both statements insert it on first use (issuing seed + 1) and otherwise
			// advance it, returning the sequence issued, in a single atomic statement.
			var table = Tbl("CallNumberSequences");
			string sql;
			if (IsPostgres)
			{
				sql = $@"INSERT INTO {table} AS t (departmentid, scopekey, lastsequence, floorsequence, modifiedon)
					VALUES ({P}DepartmentId, {P}ScopeKey, {P}Seed + 1, 0, {P}Now)
					ON CONFLICT (departmentid, scopekey) DO UPDATE SET lastsequence = t.lastsequence + 1, modifiedon = EXCLUDED.modifiedon
					RETURNING lastsequence";
			}
			else
			{
				sql = $@"MERGE {table} WITH (HOLDLOCK) AS t
					USING (SELECT {P}DepartmentId AS DepartmentId, {P}ScopeKey AS ScopeKey) AS s ON t.[DepartmentId] = s.DepartmentId AND t.[ScopeKey] = s.ScopeKey
					WHEN MATCHED THEN UPDATE SET [LastSequence] = t.[LastSequence] + 1, [ModifiedOn] = {P}Now
					WHEN NOT MATCHED THEN INSERT ([DepartmentId], [ScopeKey], [LastSequence], [FloorSequence], [ModifiedOn]) VALUES (s.DepartmentId, s.ScopeKey, {P}Seed + 1, 0, {P}Now)
					OUTPUT inserted.[LastSequence];";
			}

			return ScalarAsync<int>(sql, new { DepartmentId = departmentId, ScopeKey = scopeKey, Seed = Math.Max(0, seed), Now = DatabaseTimestamp(DateTime.UtcNow) }, cancellationToken);
		}

		public Task RaiseFloorAsync(int departmentId, string scopeKey, int nextSequence, string userId, DateTime now, CancellationToken cancellationToken = default)
		{
			var table = Tbl("CallNumberSequences");
			string sql;
			if (IsPostgres)
			{
				sql = $@"INSERT INTO {table} AS t (departmentid, scopekey, lastsequence, floorsequence, floorseton, floorsetbyuserid, modifiedon)
					VALUES ({P}DepartmentId, {P}ScopeKey, {P}Next - 1, {P}Next, {P}Now, {P}UserId, {P}Now)
					ON CONFLICT (departmentid, scopekey) DO UPDATE SET lastsequence = GREATEST(t.lastsequence, EXCLUDED.lastsequence),
						floorsequence = GREATEST(t.floorsequence, EXCLUDED.floorsequence), floorseton = EXCLUDED.floorseton,
						floorsetbyuserid = EXCLUDED.floorsetbyuserid, modifiedon = EXCLUDED.modifiedon";
			}
			else
			{
				sql = $@"MERGE {table} WITH (HOLDLOCK) AS t
					USING (SELECT {P}DepartmentId AS DepartmentId, {P}ScopeKey AS ScopeKey) AS s ON t.[DepartmentId] = s.DepartmentId AND t.[ScopeKey] = s.ScopeKey
					WHEN MATCHED THEN UPDATE SET
						[LastSequence] = CASE WHEN t.[LastSequence] > {P}Next - 1 THEN t.[LastSequence] ELSE {P}Next - 1 END,
						[FloorSequence] = CASE WHEN t.[FloorSequence] > {P}Next THEN t.[FloorSequence] ELSE {P}Next END,
						[FloorSetOn] = {P}Now, [FloorSetByUserId] = {P}UserId, [ModifiedOn] = {P}Now
					WHEN NOT MATCHED THEN INSERT ([DepartmentId], [ScopeKey], [LastSequence], [FloorSequence], [FloorSetOn], [FloorSetByUserId], [ModifiedOn])
						VALUES (s.DepartmentId, s.ScopeKey, {P}Next - 1, {P}Next, {P}Now, {P}UserId, {P}Now);";
			}

			return ExecuteAsync(sql, new { DepartmentId = departmentId, ScopeKey = scopeKey, Next = Math.Max(1, nextSequence), UserId = userId, Now = DatabaseTimestamp(now) }, cancellationToken);
		}

		public Task<int> RaiseLastSequenceAsync(int departmentId, string scopeKey, int lastSequence, CancellationToken cancellationToken = default)
		{
			var table = Tbl("CallNumberSequences");
			string sql;
			if (IsPostgres)
			{
				sql = $@"INSERT INTO {table} AS t (departmentid, scopekey, lastsequence, floorsequence, modifiedon)
					VALUES ({P}DepartmentId, {P}ScopeKey, {P}Last, 0, {P}Now)
					ON CONFLICT (departmentid, scopekey) DO UPDATE SET lastsequence = GREATEST(t.lastsequence, EXCLUDED.lastsequence), modifiedon = EXCLUDED.modifiedon
					RETURNING lastsequence";
			}
			else
			{
				sql = $@"MERGE {table} WITH (HOLDLOCK) AS t
					USING (SELECT {P}DepartmentId AS DepartmentId, {P}ScopeKey AS ScopeKey) AS s ON t.[DepartmentId] = s.DepartmentId AND t.[ScopeKey] = s.ScopeKey
					WHEN MATCHED THEN UPDATE SET [LastSequence] = CASE WHEN t.[LastSequence] > {P}Last THEN t.[LastSequence] ELSE {P}Last END, [ModifiedOn] = {P}Now
					WHEN NOT MATCHED THEN INSERT ([DepartmentId], [ScopeKey], [LastSequence], [FloorSequence], [ModifiedOn]) VALUES (s.DepartmentId, s.ScopeKey, {P}Last, 0, {P}Now)
					OUTPUT inserted.[LastSequence];";
			}

			return ScalarAsync<int>(sql, new { DepartmentId = departmentId, ScopeKey = scopeKey, Last = Math.Max(0, lastSequence), Now = DatabaseTimestamp(DateTime.UtcNow) }, cancellationToken);
		}

		public async Task<List<string>> GetDeletedCallNumbersAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var sql = $"SELECT c.{Col("Number")} FROM {Tbl("Calls")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId AND c.{Col("IsDeleted")} = {P}Deleted " +
				$"AND c.{Col("Number")} IS NOT NULL AND c.{Col("LoggedOn")} >= {P}FromUtc AND c.{Col("LoggedOn")} < {P}ToUtc";

			return (await QueryAsync<string>(sql, new { DepartmentId = departmentId, Deleted = true, FromUtc = DatabaseTimestamp(fromUtc), ToUtc = DatabaseTimestamp(toUtc) })).ToList();
		}

		public async Task<List<string>> GetCallNumbersAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var sql = $"SELECT c.{Col("Number")} FROM {Tbl("Calls")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId " +
				$"AND c.{Col("Number")} IS NOT NULL AND c.{Col("LoggedOn")} >= {P}FromUtc AND c.{Col("LoggedOn")} < {P}ToUtc";

			return (await QueryAsync<string>(sql, new { DepartmentId = departmentId, FromUtc = DatabaseTimestamp(fromUtc), ToUtc = DatabaseTimestamp(toUtc) })).ToList();
		}

		public async Task<int> GetHighestIssuedAsync(int departmentId, string numberPrefix, string numberSuffix, DateTime? fromUtc, DateTime? toUtc)
		{
			numberPrefix ??= string.Empty;
			numberSuffix ??= string.Empty;
			// Bounded by the call's logged time where the pattern has a period, so the IX_Calls_DepartmentId_LoggedOn range does the work.
			var range = fromUtc.HasValue && toUtc.HasValue ? $" AND c.{Col("LoggedOn")} >= {P}FromUtc AND c.{Col("LoggedOn")} < {P}ToUtc" : string.Empty;
			var numbers = $"SELECT c.{Col("Number")} AS n FROM {Tbl("Calls")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId AND c.{Col("Number")} LIKE {P}Pattern ESCAPE '!'{range}";
			// The CASE keeps SUBSTRING from seeing a negative length when the prefix and suffix overlap in a short number.
			var sql = IsPostgres
				? $"SELECT MAX(CAST(x.mid AS BIGINT)) FROM (SELECT CASE WHEN CHAR_LENGTH(r.n) > {P}PrefixLength + {P}SuffixLength THEN SUBSTRING(r.n FROM {P}PrefixLength + 1 FOR CHAR_LENGTH(r.n) - {P}PrefixLength - {P}SuffixLength) END AS mid FROM ({numbers}) r) x WHERE x.mid ~ '^[0-9]{{1,18}}$'"
				: $"SELECT MAX(TRY_CAST(x.mid AS BIGINT)) FROM (SELECT CASE WHEN LEN(r.n) > {P}PrefixLength + {P}SuffixLength THEN SUBSTRING(r.n, {P}PrefixLength + 1, LEN(r.n) - {P}PrefixLength - {P}SuffixLength) END AS mid FROM ({numbers}) r) x WHERE LEN(x.mid) BETWEEN 1 AND 18 AND x.mid NOT LIKE '%[^0-9]%'";
			var max = await ScalarAsync<long?>(sql, new
			{
				DepartmentId = departmentId,
				// '?' (never a pattern literal) stands for one character: a time-of-day digit (CallNumberScope.SearchPrefix).
				Pattern = Like(numberPrefix) + "%" + Like(numberSuffix),
				PrefixLength = numberPrefix.Length,
				SuffixLength = numberSuffix.Length,
				FromUtc = fromUtc.HasValue ? DatabaseTimestamp(fromUtc.Value) : (DateTime?)null,
				ToUtc = toUtc.HasValue ? DatabaseTimestamp(toUtc.Value) : (DateTime?)null
			});

			return (int)Math.Min(Math.Max(max ?? 0, 0), int.MaxValue - 1);
		}

		public Task<string> GetHighestIssuedTextAsync(int departmentId, string numberPrefix, string numberSuffix, DateTime fromUtc, DateTime toUtc)
		{
			var number = Col("Number");
			var length = IsPostgres ? $"CHAR_LENGTH({number})" : $"LEN({number})";
			var middleLength = $"{length} - @PrefixLength - @SuffixLength";
			var middle = $"SUBSTRING({number}, @PrefixLength + 1, CASE WHEN {middleLength} > 0 THEN {middleLength} ELSE 0 END)";
			var valid = IsPostgres ? $"{middle} ~ '^[0-9]{{1,18}}$'" : $"LEN({middle}) BETWEEN 1 AND 18 AND {middle} NOT LIKE '%[^0-9]%'";
			var sequence = IsPostgres ? $"CASE WHEN {valid} THEN CAST({middle} AS bigint) END" : $"TRY_CAST({middle} AS bigint)";
			var select = IsPostgres ? "SELECT" : "SELECT TOP (1)";
			var limit = IsPostgres ? " LIMIT 1" : "";
			return ScalarAsync<string>($"{select} {number} FROM {Tbl("Calls")} WHERE {Col("DepartmentId")} = @DepartmentId " +
				$"AND {Col("LoggedOn")} >= @FromUtc AND {Col("LoggedOn")} < @ToUtc AND {number} LIKE @Pattern ESCAPE '!' AND {valid} AND {sequence} > 0 " +
				$"ORDER BY {sequence} DESC, {Col("CallId")}{limit}", new
				{
					DepartmentId = departmentId, PrefixLength = numberPrefix.Length, SuffixLength = numberSuffix.Length,
					Pattern = Like(numberPrefix) + "%" + Like(numberSuffix),
					FromUtc = DatabaseTimestamp(fromUtc), ToUtc = DatabaseTimestamp(toUtc)
				});
		}

		public async Task<List<CallNumberChange>> ReadCallsForRenumberAsync(int departmentId, DateTime fromUtc, DateTime beforeUtc, CancellationToken cancellationToken)
			=> (await QueryAsync<CallNumberChange>($"""
				SELECT c.{Col("CallId")}, c.{Col("LoggedOn")}, c.{Col("Number")} AS {Col("PreviousNumber")},
					CASE WHEN {UnprotectedCall("c")} THEN @Deleted ELSE @Protected END AS {Col("IsNumberProtected")}
				FROM {Tbl("Calls")} c
				WHERE c.{Col("DepartmentId")} = @DepartmentId AND c.{Col("IsDeleted")} = @Deleted
					AND c.{Col("LoggedOn")} >= @FromUtc AND c.{Col("LoggedOn")} < @BeforeUtc
				ORDER BY c.{Col("LoggedOn")}, c.{Col("CallId")}
				""", new { DepartmentId = departmentId, Deleted = false, Protected = true,
					FromUtc = DatabaseTimestamp(fromUtc), BeforeUtc = DatabaseTimestamp(beforeUtc) }, cancellationToken)).ToList();

		public async Task<List<CallNumberChange>> ReadRecoveryChangesAsync(int departmentId, Guid operationId, CancellationToken cancellationToken)
		{
			var history = Tbl("CallNumberHistory");
			var calls = Tbl("Calls");
			var current = ExactNumber($"c.{Col("Number")}", $"h.{Col("Number")}");
			var sql = $"""
				SELECT c.{Col("CallId")}, c.{Col("LoggedOn")}, h.{Col("Number")} AS {Col("PreviousNumber")}, h.{Col("PreviousNumber")} AS {Col("Number")}
				FROM {history} h JOIN {calls} c ON c.{Col("DepartmentId")} = h.{Col("DepartmentId")} AND c.{Col("CallId")} = h.{Col("CallId")}
				WHERE h.{Col("DepartmentId")} = @DepartmentId AND h.{Col("OperationId")} = @OperationId
					AND c.{Col("IsDeleted")} = @Deleted AND {current} AND {UnprotectedCall("c")}
					AND (h.{Col("LoggedOn")} IS NULL OR c.{Col("LoggedOn")} = h.{Col("LoggedOn")})
					AND h.{Col("PreviousNumber")} IS NOT NULL AND LTRIM(RTRIM(h.{Col("PreviousNumber")})) <> ''
					AND NOT EXISTS (SELECT 1 FROM {Tbl("DepartmentNumberOwners")} o WHERE o.{Col("DepartmentId")} = @DepartmentId
						AND o.{Col("Family")} = 'call' AND o.{Col("NumberKey")} = h.{Col("PreviousNumberKey")}
						AND o.{Col("OwnerId")} <> CAST(c.{Col("CallId")} AS varchar(128)))
					AND NOT EXISTS (SELECT 1 FROM {history} later WHERE later.{Col("DepartmentId")} = @DepartmentId
						AND later.{Col("CallId")} = c.{Col("CallId")} AND later.{Col("HistoryId")} > h.{Col("HistoryId")})
				ORDER BY c.{Col("CallId")}
				""";
			var changes = (await QueryAsync<CallNumberChange>(sql, new { DepartmentId = departmentId, OperationId = operationId, Deleted = false },
				cancellationToken)).ToList();
			if (changes.Count == 0)
				return changes;

			// Include deleted rows and compare legacy text with the same rules as the claim registry.
			var requested = changes.Select(c => DepartmentNumberKey.Normalize(c.Number)).ToHashSet(StringComparer.Ordinal);
			var occupied = (await QueryAsync<string>($"SELECT {Col("Number")} FROM {calls} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("Number")} IS NOT NULL",
				new { DepartmentId = departmentId }, cancellationToken)).Select(DepartmentNumberKey.Normalize).Where(requested.Contains).ToHashSet(StringComparer.Ordinal);
			var keys = System.Text.Json.JsonSerializer.Serialize(requested.Select(DepartmentNumberKey.FromCanonical));
			var keyRows = IsPostgres ? "SELECT jsonb_array_elements_text(CAST(@Keys AS jsonb))" : "SELECT value FROM OPENJSON(@Keys)";
			var prior = await QueryAsync<CallNumberHistoryEntry>($"""
				SELECT {Cols("CallId", "PreviousNumber", "Number")} FROM {history} WHERE {Col("DepartmentId")} = @DepartmentId
					AND ({Col("LoggedOn")} IS NULL OR {Col("NumberKey")} IN ({keyRows}) OR {Col("PreviousNumberKey")} IN ({keyRows}))
				""", new { DepartmentId = departmentId, Keys = keys }, cancellationToken);
			var knownOwners = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
			foreach (var entry in prior)
				foreach (var value in new[] { entry.PreviousNumber, entry.Number })
				{
					var canonical = DepartmentNumberKey.Normalize(value);
					if (!requested.Contains(canonical))
						continue;
					if (!knownOwners.TryGetValue(canonical, out var owners))
						knownOwners.Add(canonical, owners = new HashSet<int>());
					owners.Add(entry.CallId);
				}
			return changes.Where(change =>
			{
				var canonical = DepartmentNumberKey.Normalize(change.Number);
				return !occupied.Contains(canonical)
					&& (!knownOwners.TryGetValue(canonical, out var owners) || (owners.Count == 1 && owners.Contains(change.CallId)));
			}).ToList();
		}

		public async Task<List<string>> ReadDuplicateCallNumbersAsync(int departmentId, CancellationToken cancellationToken)
		{
			var numbers = await QueryAsync<string>($"SELECT {Col("Number")} FROM {Tbl("Calls")} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("Number")} IS NOT NULL",
				new { DepartmentId = departmentId }, cancellationToken);
			var observed = new HashSet<string>(StringComparer.Ordinal);
			var duplicates = new HashSet<string>(StringComparer.Ordinal);
			foreach (var number in numbers)
			{
				var canonical = DepartmentNumberKey.Normalize(number);
				if (!observed.Add(canonical))
					duplicates.Add(canonical);
			}
			return duplicates.ToList();
		}

		public async Task<List<string>> ReadReservedCallNumbersAsync(int departmentId, CancellationToken cancellationToken)
			=> (await QueryAsync<string>($"SELECT {Col("Number")} FROM {Tbl("Calls")} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("Number")} IS NOT NULL " +
				$"UNION ALL SELECT {Col("PreviousNumber")} FROM {Tbl("CallNumberHistory")} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("PreviousNumber")} IS NOT NULL " +
				$"UNION ALL SELECT {Col("Number")} FROM {Tbl("CallNumberHistory")} WHERE {Col("DepartmentId")} = @DepartmentId " +
				$"UNION ALL SELECT {Col("CanonicalNumber")} FROM {Tbl("DepartmentNumberClaims")} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = 'call'",
				new { DepartmentId = departmentId }, cancellationToken)).ToList();

		public Task LockDepartmentAsync(int departmentId, CancellationToken cancellationToken)
			=> LockRecordsDepartmentAsync(departmentId, cancellationToken);

		public async Task LockDepartmentForRenumberingAsync(int departmentId, CancellationToken cancellationToken)
		{
			if (UnitOfWork.Transaction == null)
				throw new InvalidOperationException("Call number maintenance requires a transaction.");
			var departments = Tbl("Departments");
			var sql = IsPostgres
				? $"SELECT departmentid FROM {departments} WHERE departmentid = @DepartmentId FOR UPDATE NOWAIT"
				: $"SELECT DepartmentId FROM {departments} WITH (UPDLOCK, HOLDLOCK, NOWAIT) WHERE DepartmentId = @DepartmentId";
			if (await ScalarAsync<int>(sql, new { DepartmentId = departmentId }, cancellationToken) != departmentId)
				throw new InvalidOperationException("The department does not exist.");
		}

		public Task<int> CountCallsOutsideFormatAsync(int departmentId, string prefix, string suffix, int width, DateTime fromUtc, DateTime beforeUtc)
		{
			var number = IsPostgres ? $"""c.{Col("Number")}::text COLLATE "C" """ : $"c.{Col("Number")} COLLATE Latin1_General_100_BIN2";
			// LEN ordinarily ignores trailing spaces. A sentinel makes the middle length match the C# format check.
			var length = IsPostgres ? $"CHAR_LENGTH({number})" : $"LEN(CONCAT({number}, '#')) - 1";
			var middleLength = $"{length} - @PrefixLength - @SuffixLength";
			var middle = $"SUBSTRING({number}, @PrefixLength + 1, CASE WHEN {middleLength} > 0 THEN {middleLength} ELSE 0 END)";
			var sequence = IsPostgres
				? $"CASE WHEN {middle} ~ '^[0-9]{{1,10}}$' THEN CAST({middle} AS bigint) ELSE 0 END"
				: $"CASE WHEN CONCAT({middle}, '#') LIKE '%[^0-9]%#' THEN 0 ELSE COALESCE(TRY_CAST({middle} AS bigint), 0) END";
			var matches = $"({number} LIKE @Pattern ESCAPE '!' AND {middleLength} >= @Width AND {sequence} BETWEEN 1 AND 2147483647 " +
				$"AND ({middleLength} = @Width OR LEFT({middle}, 1) <> '0'))";
			return ScalarAsync<int>($"SELECT COUNT(*) FROM {Tbl("Calls")} c WHERE c.{Col("DepartmentId")} = @DepartmentId AND c.{Col("IsDeleted")} = @Deleted " +
				$"AND c.{Col("LoggedOn")} >= @FromUtc AND c.{Col("LoggedOn")} < @BeforeUtc AND {UnprotectedCall("c")} AND ({number} IS NULL OR NOT {matches})",
				new { DepartmentId = departmentId, Deleted = false, Pattern = Like(prefix) + "%" + Like(suffix), PrefixLength = prefix.Length,
					SuffixLength = suffix.Length, Width = width, FromUtc = DatabaseTimestamp(fromUtc), BeforeUtc = DatabaseTimestamp(beforeUtc) });
		}

		public async Task ApplyChangesAsync(int departmentId, string userId, string reason, IReadOnlyList<CallNumberChange> changes, CancellationToken cancellationToken, Guid? operationId = null)
		{
			if (UnitOfWork.Transaction == null)
				throw new InvalidOperationException("Call number changes require a transaction.");

			const string postgresRows = """jsonb_to_recordset(CAST(@Changes AS jsonb)) AS j("CallId" int, "LoggedOn" timestamp, "PreviousNumber" text, "Number" text, "PreviousNumberKey" varchar(64), "NumberKey" varchar(64))""";
			const string sqlServerRows = """OPENJSON(@Changes) WITH (CallId int, LoggedOn datetime2, PreviousNumber nvarchar(max), Number nvarchar(64), PreviousNumberKey varchar(64), NumberKey varchar(64)) j""";
			var calls = Tbl("Calls");
			var history = Tbl("CallNumberHistory");
			var columns = Cols("OperationId", "DepartmentId", "CallId", "PreviousNumber", "Number", "UserId", "Reason", "ChangedOn", "LoggedOn", "PreviousNumberKey", "NumberKey");
			var eligibility = changes.Any(change => change.FromCallId.HasValue) ? HistoricalCall("c") : UnprotectedCall("c");
			var sql = IsPostgres
				? $"""
					WITH changed AS (
						UPDATE {calls} c SET number = j."Number"
						FROM {postgresRows}
						WHERE c.departmentid = @DepartmentId AND c.callid = j."CallId"
							AND NOT c.isdeleted AND c.loggedon = j."LoggedOn"
							AND {eligibility}
							AND c.number::text COLLATE "C" IS NOT DISTINCT FROM j."PreviousNumber"
						RETURNING c.callid, c.loggedon, j."PreviousNumber", j."Number", j."PreviousNumberKey", j."NumberKey")
					INSERT INTO {history} ({columns})
					SELECT @OperationId, @DepartmentId, callid, "PreviousNumber", "Number", @UserId, @Reason, @Now, loggedon, "PreviousNumberKey", "NumberKey" FROM changed
					"""
				: $"""
					UPDATE c SET Number = j.Number
						OUTPUT @OperationId, @DepartmentId, inserted.CallId, deleted.Number, inserted.Number, @UserId, @Reason, @Now,
							inserted.LoggedOn, j.PreviousNumberKey, j.NumberKey INTO {history} ({columns})
					FROM {calls} c JOIN {sqlServerRows} ON c.CallId = j.CallId
					WHERE c.DepartmentId = @DepartmentId AND c.IsDeleted = 0 AND (c.LoggedOn = j.LoggedOn
							OR (SQL_VARIANT_PROPERTY(c.LoggedOn, 'BaseType') = 'datetime' AND c.LoggedOn = CONVERT(datetime, j.LoggedOn)))
						AND {eligibility}
						AND ((c.Number IS NULL AND j.PreviousNumber IS NULL)
							OR (DATALENGTH(c.Number) = DATALENGTH(j.PreviousNumber) AND c.Number COLLATE Latin1_General_100_BIN2 = j.PreviousNumber))
					""";
			var parameters = new
			{
				DepartmentId = departmentId, OperationId = operationId ?? Guid.NewGuid(), UserId = userId, Reason = reason,
				Now = DatabaseTimestamp(DateTime.UtcNow), Changes = System.Text.Json.JsonSerializer.Serialize(changes.Select(c => new
				{
					c.CallId, c.LoggedOn, c.PreviousNumber, c.Number,
					PreviousNumberKey = DepartmentNumberKey.Compute(c.PreviousNumber), NumberKey = DepartmentNumberKey.Compute(c.Number)
				})), Deleted = false
			};
			if (await ExecuteAsync(sql, parameters, cancellationToken) != changes.Count)
				throw new InvalidOperationException("Calls changed after the renumbering preview. Generate a new preview.");
		}

		public async Task<IReadOnlyList<CallNumberHistoryEntry>> FindCallNumberHistoryAsync(int departmentId, string number, CancellationToken cancellationToken)
		{
			var canonical = DepartmentNumberKey.Normalize(number);
			var key = DepartmentNumberKey.FromCanonical(canonical);
			var filter = new { DepartmentId = departmentId, Key = key, Deleted = false, Current = true, Source = IsPostgres ? "calls" : "Calls" };
			var history = Tbl("CallNumberHistory");
			var calls = Tbl("Calls");
			// PostgreSQL provides a statement snapshot. On SQL Server hold the read locks for this
			// statement so a reassignment cannot move a number between the two sides of the union.
			var hold = IsPostgres ? "" : " WITH (HOLDLOCK)";
			var activations = Tbl("DepartmentNumberingActivations");
			var owners = Tbl("DepartmentNumberOwners");
			var entries = await QueryAsync<CallNumberHistoryEntry>($"""
				SELECT h.{Col("CallId")}, h.{Col("PreviousNumber")}, h.{Col("Number")}, h.{Col("ChangedOn")},
					h.{Col("OperationId")}, h.{Col("UserId")}, h.{Col("Reason")}, @Deleted AS {Col("IsCurrent")}, h.{Col("HistoryId")}
				FROM {history} h{hold} JOIN {calls} c{hold} ON c.{Col("DepartmentId")} = h.{Col("DepartmentId")} AND c.{Col("CallId")} = h.{Col("CallId")}
				WHERE h.{Col("DepartmentId")} = @DepartmentId AND c.{Col("IsDeleted")} = @Deleted AND {UnprotectedCall("c")}
					AND (h.{Col("PreviousNumberKey")} = @Key OR h.{Col("NumberKey")} = @Key
						OR (h.{Col("PreviousNumberKey")} IS NULL AND h.{Col("LoggedOn")} IS NULL) OR h.{Col("NumberKey")} IS NULL)
				UNION ALL
				SELECT c.{Col("CallId")}, NULL, c.{Col("Number")}, NULL, NULL, NULL, NULL, @Current, NULL
				FROM {calls} c{hold}
				WHERE c.{Col("DepartmentId")} = @DepartmentId AND c.{Col("IsDeleted")} = @Deleted AND c.{Col("Number")} IS NOT NULL
					AND {UnprotectedCall("c")}
					AND (NOT EXISTS (SELECT 1 FROM {activations}{hold} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = 'call')
						OR EXISTS (SELECT 1 FROM {owners} o{hold} WHERE o.{Col("DepartmentId")} = @DepartmentId
							AND o.{Col("Family")} = 'call' AND o.{Col("NumberKey")} = @Key
							AND o.{Col("OwnerId")} = CAST(c.{Col("CallId")} AS varchar(128)) AND o.{Col("SourceTable")} = @Source))
				ORDER BY {Col("IsCurrent")}, {Col("ChangedOn")} DESC, {Col("HistoryId")} DESC
				""", filter, cancellationToken);
			return entries.Where(entry => DepartmentNumberKey.Normalize(entry.Number) == canonical ||
				(!entry.IsCurrent && DepartmentNumberKey.Normalize(entry.PreviousNumber) == canonical)).ToList();
		}

		private static string Like(string text) => Queries.Calls.SearchCallsQuery.EscapeLike(text).Replace("?", "_");
	}
}
