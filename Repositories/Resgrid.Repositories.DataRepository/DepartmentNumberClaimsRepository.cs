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
	public sealed class DepartmentNumberClaimsRepository : RmsRepositoryBase<DocumentNumberSequence>, IDepartmentNumberClaimsRepository
	{
		private static readonly IReadOnlyDictionary<string, (string Table, string Column, string NumericFallback)[]> Sources =
			new Dictionary<string, (string, string, string)[]>(StringComparer.Ordinal)
			{
				["call"] = new[] { ("Calls", "Number", (string)null), ("CallNumberHistory", "PreviousNumber", (string)null),
					("CallNumberHistory", "Number", (string)null) },
				["rms-record"] = new[] { ("RmsOperationalRecords", "RecordNumber", (string)null), ("RmsIncidentReports", "RecordNumber", (string)null) },
				[DocumentNumberKinds.WorkOrder] = new[] { ("WorkOrders", "DisplayNumber", "NumberSequence") },
				[DocumentNumberKinds.Invoice] = new[] { ("Invoices", "DisplayNumber", "InvoiceNumber") },
				[DocumentNumberKinds.Bid] = new[] { ("Bids", "DisplayNumber", "BidNumber") },
				[DocumentNumberKinds.TimeReport] = new[] { ("DeploymentTimeReports", "DisplayNumber", "ReportNumber") },
				[DocumentNumberKinds.RecordsRequest] = new[] { ("RmsDisclosureRequests", "RequestNumber", (string)null) },
				[DocumentNumberKinds.Occupancy] = new[] { ("RmsOccupancies", "OccupancyNumber", (string)null) },
				[DocumentNumberKinds.Inspection] = new[] { ("RmsInspections", "InspectionNumber", (string)null) },
				[DocumentNumberKinds.Permit] = new[] { ("RmsPermits", "PermitNumber", (string)null) },
				[DocumentNumberKinds.Investigation] = new[] { ("RmsInvestigationCases", "CaseNumber", (string)null) },
				[DocumentNumberKinds.Evidence] = new[] { ("RmsInvestigationEvidence", "EvidenceNumber", (string)null) },
				[DocumentNumberKinds.AlarmRequest] = new[] { ("RmsCrrAlarmRequests", "RequestNumber", (string)null) },
				[DocumentNumberKinds.Protocol] = new[] { ("DispatchProtocols", "Number", (string)null) },
			};

		private static readonly IReadOnlyDictionary<string, string> OwnerColumns = new Dictionary<string, string>
		{
			["Calls"] = "CallId",
			["RmsOperationalRecords"] = "RmsOperationalRecordId",
			["RmsIncidentReports"] = "RmsIncidentReportId",
			["WorkOrders"] = "Id",
			["Invoices"] = "InvoiceId",
			["Bids"] = "BidId",
			["DeploymentTimeReports"] = "DeploymentTimeReportId",
			["RmsDisclosureRequests"] = "RmsDisclosureRequestId",
			["RmsCrrAlarmRequests"] = "RmsCrrAlarmRequestId",
			["RmsOccupancies"] = "RmsOccupancyId",
			["RmsInspections"] = "RmsInspectionId",
			["RmsPermits"] = "RmsPermitId",
			["RmsInvestigationCases"] = "RmsInvestigationCaseId",
			["RmsInvestigationEvidence"] = "RmsInvestigationEvidenceId",
			["DispatchProtocols"] = "DispatchProtocolId"
		};

		public DepartmentNumberClaimsRepository(IConnectionProvider connectionProvider, SqlConfiguration configuration,
			IUnitOfWork unitOfWork, IQueryFactory queryFactory) : base(connectionProvider, configuration, unitOfWork, queryFactory)
		{
		}

		private string TransactionId => IsPostgres ? "pg_current_xact_id()::text" : "CONVERT(varchar(32), CURRENT_TRANSACTION_ID())";

		private async Task<bool> IsActiveAsync(int departmentId, string family, CancellationToken cancellationToken)
			=> await ScalarAsync<int>($"SELECT COUNT(*) FROM {Tbl("DepartmentNumberingActivations")} " +
				$"WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = @Family",
				new { DepartmentId = departmentId, Family = family }, cancellationToken) != 0;

		public async Task<IReadOnlyList<string>> ReadOccupiedNumbersAsync(int departmentId, string family, CancellationToken cancellationToken)
		{
			if (!Sources.TryGetValue(family, out var sources))
				throw new ArgumentException("Choose a supported numbering family.", nameof(family));

			var selects = new List<string>
			{
				$"SELECT {Col("CanonicalNumber")} FROM {Tbl("DepartmentNumberClaims")} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = @Family"
			};
			if (!await IsActiveAsync(departmentId, family, cancellationToken))
			{
				foreach (var (source, column, fallback) in sources)
				{
					var number = NumberColumn(family, column, fallback);
					selects.Add($"SELECT {number} FROM {Tbl(source)} WHERE {Col("DepartmentId")} = @DepartmentId AND {number} IS NOT NULL");
				}
			}
			return (await QueryAsync<string>(string.Join(" UNION ALL ", selects), new { DepartmentId = departmentId, Family = family }, cancellationToken)).ToList();
		}

		public async Task<bool> TryReserveAsync(int departmentId, string family, string number, CancellationToken cancellationToken = default)
		{
			if (!Sources.TryGetValue(family, out var sources) || string.IsNullOrWhiteSpace(number))
				throw new ArgumentException("A supported numbering family and number are required.");

			var canonical = Canonical(number);
			var key = Key(canonical);
			var table = Tbl("DepartmentNumberClaims");
			var values = new { DepartmentId = departmentId, Family = family, Number = canonical, Text = number, Key = key, Now = DatabaseTimestamp(DateTime.UtcNow) };
			var identity = $"{Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = @Family AND {Col("NumberKey")} = @Key";
			var free = new List<string>(sources.Length);
			if (await IsActiveAsync(departmentId, family, cancellationToken))
			{
				if (UnitOfWork.Transaction == null)
					throw new InvalidOperationException("Active department numbering must be reserved inside the owning write transaction.");
				free.Add("1 = 1");
			}
			else
			{
				var legacy = new List<string>(sources.Length);
				foreach (var (source, column, fallback) in sources)
				{
					var value = NumberColumn(family, column, fallback);
					var comparable = IsPostgres ? $"""({value})::text COLLATE "C" """ : $"CONVERT(nvarchar(max), {value}) COLLATE Latin1_General_100_BIN2";
					var nonAscii = IsPostgres ? $"{comparable} ~ '[^ -~]'" : $"{comparable} LIKE '%[^ -~]%'";
					var scope = $"FROM {Tbl(source)} WHERE {Col("DepartmentId")} = @DepartmentId";
					free.Add($"NOT EXISTS (SELECT 1 {scope} AND UPPER(LTRIM(RTRIM({comparable}))) = @Number)");
					legacy.Add($"SELECT {comparable} {scope} AND {nonAscii}");
				}
				// SQL Server cannot normalize Unicode. Apply the application comparison for legacy non-ASCII spellings.
				var legacyText = await QueryAsync<string>(string.Join(" UNION ALL ", legacy), values, cancellationToken);
				if (legacyText.Any(text => Canonical(text) == canonical))
					return false;
			}

			var conditions = string.Join(" AND ", free);
			var columns = Cols("DepartmentId", "Family", "NumberKey", "CanonicalNumber", "ReservedOn", "WriterTransaction", "IssuedText");
			var sql = IsPostgres
				? $"INSERT INTO {table} ({columns}) SELECT @DepartmentId, @Family, @Key, @Number, @Now, {TransactionId}, @Text WHERE {conditions} ON CONFLICT DO NOTHING"
				: $"INSERT INTO {table} ({columns}) SELECT @DepartmentId, @Family, @Key, @Number, @Now, {TransactionId}, @Text WHERE NOT EXISTS (SELECT 1 FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE {identity}) AND {conditions}";

			if (await ExecuteAsync(sql, values, cancellationToken) == 1)
				return true;

			var existing = await ScalarAsync<string>($"SELECT {Col("CanonicalNumber")} FROM {table} WHERE {identity}", values, cancellationToken);
			if (existing != null && !string.Equals(existing, canonical, StringComparison.Ordinal))
				throw new InvalidOperationException("Department number comparison key collision.");

			return false;
		}
		public async Task<bool> TryAuthorizeProtocolNumberCasingAsync(int departmentId, int protocolId, string number, CancellationToken cancellationToken)
		{
			const string family = DocumentNumberKinds.Protocol;
			if (UnitOfWork.Transaction == null)
				throw new InvalidOperationException("Protocol number edits require a transaction.");

			var protocols = Tbl("DispatchProtocols");
			var lockedProtocols = IsPostgres ? protocols : protocols + " WITH (UPDLOCK, HOLDLOCK)";
			var current = await ScalarAsync<string>(
				$"SELECT {Col("Number")} FROM {lockedProtocols} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("DispatchProtocolId")} = @ProtocolId" +
				(IsPostgres ? " FOR UPDATE" : ""), new { DepartmentId = departmentId, ProtocolId = protocolId }, cancellationToken);
			var canonical = Canonical(number);
			if (string.IsNullOrWhiteSpace(current) || !string.Equals(current, number, StringComparison.OrdinalIgnoreCase) ||
				Canonical(current) != canonical)
				return false;

			if (!await IsActiveAsync(departmentId, family, cancellationToken))
				return true;

			// Authorize the exact text for the existing owner in this transaction. The number guard
			// still checks the written text and owner, and no new claim or owner row is created.
			var owners = Tbl("DepartmentNumberOwners");
			var identity = $"{Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = @Family AND {Col("NumberKey")} = @Key";
			var owner = $"{Col("SourceTable")} = @SourceTable AND {Col("OwnerId")} = @OwnerId";
			var canonicalMatch = IsPostgres
				? $"""{Col("CanonicalNumber")} COLLATE "C" = @Canonical"""
				: $"{Col("CanonicalNumber")} COLLATE Latin1_General_100_BIN2 = @Canonical AND DATALENGTH({Col("CanonicalNumber")}) = DATALENGTH(@Canonical)";
			var sql = $"""
				UPDATE {Tbl("DepartmentNumberClaims")}
				SET {Col("IssuedText")} = @Number, {Col("WriterTransaction")} = {TransactionId}
				WHERE {identity} AND {canonicalMatch}
					AND EXISTS (SELECT 1 FROM {owners} WHERE {identity} AND {owner})
					AND NOT EXISTS (SELECT 1 FROM {owners} WHERE {identity} AND NOT ({owner}))
				""";
			return await ExecuteAsync(sql, new
			{
				DepartmentId = departmentId, Family = family, Key = Key(canonical), Number = number, Canonical = canonical,
				SourceTable = IsPostgres ? "dispatchprotocols" : "DispatchProtocols",
				OwnerId = protocolId.ToString(System.Globalization.CultureInfo.InvariantCulture)
			}, cancellationToken) == 1;
		}

		public Task<int> ReserveCallChangesAsync(int departmentId, IReadOnlyList<CallNumberChange> changes, CancellationToken cancellationToken)
		{
			if (UnitOfWork.Transaction == null)
				throw new InvalidOperationException("Call number changes require a transaction.");

			var candidates = new List<object>(changes.Count);
			foreach (var change in changes)
			{
				var number = Canonical(change.Number);
				candidates.Add(new { Number = number, Key = Key(number), Text = change.Number });
			}

			var table = Tbl("DepartmentNumberClaims");
			var columns = Cols("DepartmentId", "Family", "NumberKey", "CanonicalNumber", "ReservedOn", "WriterTransaction", "IssuedText");
			var sql = IsPostgres
				? $"""
					INSERT INTO {table} ({columns})
					SELECT @DepartmentId, 'call', j."Key", j."Number", @Now, {TransactionId}, j."Text"
					FROM jsonb_to_recordset(CAST(@Candidates AS jsonb)) AS j("Key" varchar(64), "Number" text, "Text" text)
					ON CONFLICT DO NOTHING
					"""
				: $"""
					INSERT INTO {table} ({columns})
					SELECT @DepartmentId, 'call', j.NumberKey, j.Number, @Now, {TransactionId}, j.IssuedText
					FROM OPENJSON(@Candidates) WITH (NumberKey varchar(64) '$.Key', Number nvarchar(64), IssuedText nvarchar(64) '$.Text') j
					WHERE NOT EXISTS (SELECT 1 FROM {table} WITH (UPDLOCK, HOLDLOCK)
						WHERE DepartmentId = @DepartmentId AND Family = 'call' AND NumberKey = j.NumberKey)
					""";
			return ExecuteAsync(sql, new
			{
				DepartmentId = departmentId, Now = DatabaseTimestamp(DateTime.UtcNow),
				Candidates = System.Text.Json.JsonSerializer.Serialize(candidates)
			}, cancellationToken);
		}

		public async Task<DepartmentNumberReconciliation> ReconcileAsync(int departmentId, string family, bool apply, CancellationToken cancellationToken)
		{
			if (departmentId <= 0 || !Sources.TryGetValue(family, out var allSources))
				throw new ArgumentException("Select a department and a supported numbering family.");

			const int pageSize = 500;
			var observed = new HashSet<string>(StringComparer.Ordinal);
			var rows = 0;
			var unassigned = 0;
			var duplicates = 0;
			var reserved = 0;
			foreach (var (source, column, fallback) in allSources)
			{
				// Retired call numbers are read from history during ordinary issuance.
				if (!OwnerColumns.TryGetValue(source, out var owner))
					continue;

				var cursor = "";
				var select = IsPostgres ? "SELECT" : $"SELECT TOP ({pageSize})";
				var limit = IsPostgres ? $" LIMIT {pageSize}" : "";
				var ownerText = $"CAST({Col(owner)} AS varchar(128))";
				var value = NumberColumn(family, column, fallback);
				var sql = $"{select} {ownerText} AS OwnerId, {value} AS Number FROM {Tbl(source)} " +
					$"WHERE {Col("DepartmentId")} = @DepartmentId AND {ownerText} > @Cursor ORDER BY {ownerText}{limit}";
				while (true)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var page = await QueryAsync<ExistingNumber>(sql, new { DepartmentId = departmentId, Cursor = cursor }, cancellationToken);
					var batch = new List<BaselineNumber>(pageSize);
					var count = 0;
					foreach (var item in page)
					{
						cursor = item.OwnerId;
						rows++;
						count++;
						if (string.IsNullOrWhiteSpace(item.Number))
						{
							unassigned++;
							continue;
						}
						var canonical = Canonical(item.Number);
						var key = Key(canonical);
						if (!observed.Add(key))
							duplicates++;
						if (apply)
							batch.Add(new BaselineNumber(item.OwnerId, key, canonical));
					}
					if (batch.Count != 0)
						reserved += await RecordBaselineBatchAsync(departmentId, family, source, batch, cancellationToken);
					if (count < pageSize)
						break;
				}
			}
			if (apply && family == "call")
				reserved += await ReconcileCallHistoryAsync(departmentId, cancellationToken);
			return new DepartmentNumberReconciliation(rows, unassigned, duplicates, reserved);
		}

		public async Task<IReadOnlyList<DepartmentNumberDispute>> ListDisputesAsync(int departmentId, string family, CancellationToken cancellationToken)
		{
			if (!Sources.ContainsKey(family))
				throw new ArgumentException("Choose a supported numbering family.", nameof(family));
			var table = Tbl("DepartmentNumberOwners");
			var group = $"{Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = @Family";
			var key = Col("NumberKey");
			var sql = $"SELECT {Cols("NumberKey", "SourceTable", "OwnerId")} FROM {table} WHERE {group} AND {key} IN " +
				$"(SELECT {key} FROM {table} WHERE {group} GROUP BY {key} HAVING COUNT(*) > 1) ORDER BY {Cols("NumberKey", "SourceTable", "OwnerId")}";
			return new List<DepartmentNumberDispute>(await QueryAsync<DepartmentNumberDispute>(sql, new { DepartmentId = departmentId, Family = family }, cancellationToken));
		}

		public async Task<DepartmentNumberReconciliation> ActivateAsync(int departmentId, string family, CancellationToken cancellationToken)
		{
			if (UnitOfWork.Transaction != null)
				throw new InvalidOperationException("Numbering activation must own its transaction.");
			if (!Sources.TryGetValue(family, out var sources))
				throw new ArgumentException("Choose a supported numbering family.", nameof(family));

			await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await LockRecordsDepartmentAsync(departmentId, cancellationToken);
				if (await IsActiveAsync(departmentId, family, cancellationToken))
					throw new InvalidOperationException("This numbering family is already active.");

				// These tables are a fixed allowlist. Lock all family writers during its final inventory and cutover.
				foreach (var table in sources.Select(source => source.Table).Distinct(StringComparer.Ordinal))
				{
					if (OwnerColumns.ContainsKey(table) && !await HasWriteGuardAsync(table, cancellationToken))
						throw new InvalidOperationException($"The number ownership guard is unavailable for {table}.");
					if (IsPostgres)
						await ExecuteAsync($"LOCK TABLE {Tbl(table)} IN SHARE ROW EXCLUSIVE MODE", null, cancellationToken);
					else
						await ScalarAsync<int>($"SELECT TOP (1) 1 FROM {Tbl(table)} WITH (TABLOCKX, HOLDLOCK)", null, cancellationToken);
				}

				var result = await ReconcileAsync(departmentId, family, true, cancellationToken);
				await ExecuteAsync($"INSERT INTO {Tbl("DepartmentNumberingActivations")} ({Cols("DepartmentId", "Family", "ActivatedOn")}) VALUES (@DepartmentId, @Family, @Now)",
					new { DepartmentId = departmentId, Family = family, Now = DatabaseTimestamp(DateTime.UtcNow) }, cancellationToken);
				UnitOfWork.CommitChanges();
				return result;
			}
			finally
			{
				if (UnitOfWork.Transaction != null)
					UnitOfWork.DiscardChanges();
			}
		}

		private async Task<int> ReconcileCallHistoryAsync(int departmentId, CancellationToken cancellationToken)
		{
			const int pageSize = 500;
			var select = IsPostgres ? "SELECT" : $"SELECT TOP ({pageSize})";
			var limit = IsPostgres ? $" LIMIT {pageSize}" : "";
			var history = Tbl("CallNumberHistory");
			var sql = $"{select} {Cols("HistoryId", "CallId", "PreviousNumber", "Number")} FROM {history} " +
				$"WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("HistoryId")} > @After ORDER BY {Col("HistoryId")}{limit}";
			long after = 0;
			var count = 0;
			while (true)
			{
				var page = (await QueryAsync<HistoricalNumber>(sql, new { DepartmentId = departmentId, After = after }, cancellationToken)).ToList();
				var batch = new List<BaselineNumber>(page.Count * 2);
				foreach (var row in page)
				{
					after = row.HistoryId;
					var owner = row.CallId.ToString(System.Globalization.CultureInfo.InvariantCulture);
					foreach (var number in new[] { row.PreviousNumber, row.Number })
					{
						if (string.IsNullOrWhiteSpace(number))
							continue;
						var canonical = Canonical(number);
						batch.Add(new BaselineNumber(owner, Key(canonical), canonical));
					}
				}
				if (batch.Count > 0)
					count += await RecordBaselineBatchAsync(departmentId, "call", "Calls", batch, cancellationToken);
				if (page.Count < pageSize)
					return count;
			}
		}

		private sealed record HistoricalNumber(long HistoryId, int CallId, string PreviousNumber, string Number);

		private async Task<bool> HasWriteGuardAsync(string table, CancellationToken cancellationToken)
		{
			var sql = IsPostgres
				? "SELECT COUNT(*) FROM pg_trigger WHERE tgrelid = to_regclass(@Table) AND tgname = 'rg_number_guard' AND tgenabled IN ('O', 'A')"
				: "SELECT COUNT(*) FROM sys.triggers WHERE parent_id = OBJECT_ID(@Table) AND name = @Trigger AND is_disabled = 0";
			return await ScalarAsync<int>(sql, new { Table = Tbl(table), Trigger = "RG_NumberGuard_" + table }, cancellationToken) == 1;
		}

		public async Task<bool> AuthorizeCallRecoveryAsync(int departmentId, IReadOnlyList<CallNumberChange> changes, CancellationToken cancellationToken)
		{
			if (!await IsActiveAsync(departmentId, "call", cancellationToken))
				return true;
			foreach (var change in changes)
			{
				var canonical = Canonical(change.Number);
				var key = Key(canonical);
				await ReserveExistingAsync(departmentId, "call", canonical, key, cancellationToken);
				var owner = change.CallId.ToString(System.Globalization.CultureInfo.InvariantCulture);
				var source = IsPostgres ? "calls" : "Calls";
				var assignment = $"{Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = 'call' AND {Col("NumberKey")} = @Key";
				if (await ExecuteAsync($"UPDATE {Tbl("DepartmentNumberClaims")} SET {Col("WriterTransaction")} = {TransactionId}, {Col("IssuedText")} = @Number " +
					$"WHERE {assignment} AND NOT EXISTS (SELECT 1 FROM {Tbl("DepartmentNumberOwners")} WHERE {assignment} " +
					$"AND ({Col("SourceTable")} <> @Source OR {Col("OwnerId")} <> @Owner))",
					new { DepartmentId = departmentId, Key = key, change.Number, Source = source, Owner = owner }, cancellationToken) != 1)
					return false;
			}
			return true;
		}

		private sealed record BaselineNumber(string OwnerId, string NumberKey, string CanonicalNumber);

		private async Task<int> RecordBaselineBatchAsync(int departmentId, string family, string source,
			List<BaselineNumber> entries, CancellationToken cancellationToken)
		{
			var claims = Tbl("DepartmentNumberClaims");
			var owners = Tbl("DepartmentNumberOwners");
			var claimColumns = Cols("DepartmentId", "Family", "NumberKey", "CanonicalNumber", "ReservedOn");
			var ownerColumns = Cols("DepartmentId", "Family", "NumberKey", "SourceTable", "OwnerId");
			var rows = IsPostgres
				? """jsonb_to_recordset(CAST(@Rows AS jsonb)) AS j("OwnerId" varchar(128), "NumberKey" varchar(64), "CanonicalNumber" text)"""
				: """OPENJSON(@Rows) WITH (OwnerId nvarchar(128), NumberKey varchar(64), CanonicalNumber nvarchar(max)) j""";
			var key = IsPostgres ? """ j."NumberKey" """ : "j.NumberKey";
			var value = IsPostgres ? """ j."CanonicalNumber" """ : "j.CanonicalNumber";
			var owner = IsPostgres ? """ j."OwnerId" """ : "j.OwnerId";
			var existingClaim = IsPostgres ? "" :
				$" WHERE NOT EXISTS (SELECT 1 FROM {claims} WITH (UPDLOCK, HOLDLOCK) WHERE DepartmentId = @DepartmentId AND Family = @Family AND NumberKey = {key})";
			var existingOwner = IsPostgres ? "" :
				$" WHERE NOT EXISTS (SELECT 1 FROM {owners} WITH (UPDLOCK, HOLDLOCK) WHERE DepartmentId = @DepartmentId AND Family = @Family AND NumberKey = {key} AND SourceTable = @Source AND OwnerId = {owner})";
			var conflict = IsPostgres ? " ON CONFLICT DO NOTHING" : "";
			var parameters = new { DepartmentId = departmentId, Family = family, Source = IsPostgres ? source.ToLowerInvariant() : source,
				Now = DatabaseTimestamp(DateTime.UtcNow), Rows = System.Text.Json.JsonSerializer.Serialize(entries) };

			var owns = UnitOfWork.Transaction == null;
			if (owns)
				await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				var count = await ExecuteAsync($"INSERT INTO {claims} ({claimColumns}) SELECT DISTINCT @DepartmentId, @Family, {key}, {value}, @Now FROM {rows}{existingClaim}{conflict}",
					parameters, cancellationToken);
				await ExecuteAsync($"INSERT INTO {owners} ({ownerColumns}) SELECT DISTINCT @DepartmentId, @Family, {key}, @Source, {owner} FROM {rows}{existingOwner}{conflict}",
					parameters, cancellationToken);
				if (owns)
					UnitOfWork.CommitChanges();
				return count;
			}
			finally
			{
				if (owns && UnitOfWork.Transaction != null)
					UnitOfWork.DiscardChanges();
			}
		}

		private Task<int> ReserveExistingAsync(int departmentId, string family, string canonical, string key, CancellationToken cancellationToken)
		{
			var table = Tbl("DepartmentNumberClaims");
			var columns = Cols("DepartmentId", "Family", "NumberKey", "CanonicalNumber", "ReservedOn");
			var select = $"INSERT INTO {table} ({columns}) SELECT @DepartmentId, @Family, @Key, @Canonical, @Now";
			var sql = IsPostgres ? select + " ON CONFLICT DO NOTHING"
				: select + $" WHERE NOT EXISTS (SELECT 1 FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE DepartmentId = @DepartmentId AND Family = @Family AND NumberKey = @Key)";
			return ExecuteAsync(sql, new { DepartmentId = departmentId, Family = family, Canonical = canonical, Key = key, Now = DatabaseTimestamp(DateTime.UtcNow) }, cancellationToken);
		}

		private string NumberColumn(string family, string column, string fallback)
		{
			var value = Col(column);
			if (fallback != null)
			{
				var digits = $"CAST({Col(fallback)} AS varchar(32))";
				if (family == DocumentNumberKinds.WorkOrder)
				{
					var padded = IsPostgres ? $"LPAD({digits}, 6, '0')" : $"RIGHT(CONCAT('000000', {digits}), 6)";
					digits = $"CONCAT('WO-', {Col("NumberYear")}, '-', CASE WHEN {Col(fallback)} < 1000000 THEN {padded} ELSE {digits} END)";
				}
				value = $"COALESCE(NULLIF({value}, ''), {digits})";
			}

			return value;
		}

		private sealed class ExistingNumber
		{
			public string OwnerId { get; set; }
			public string Number { get; set; }
		}

		private static string Canonical(string text) => DepartmentNumberKey.Normalize(text);
		private static string Key(string canonical) => DepartmentNumberKey.FromCanonical(canonical);
	internal static string KeyForNumber(string text) => Key(Canonical(text));

	}
}
