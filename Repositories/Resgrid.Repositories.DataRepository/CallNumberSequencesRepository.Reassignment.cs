using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;

namespace Resgrid.Repositories.DataRepository
{
	public partial class CallNumberSequencesRepository
	{
		public async Task<bool> IsReassignmentAvailableAsync(int departmentId, CancellationToken cancellationToken)
			=> await ScalarAsync<int>($"SELECT COUNT(*) FROM {Tbl("DepartmentNumberingActivations")} WHERE {Col("DepartmentId")} = @DepartmentId AND {Col("Family")} = 'call'",
				new { DepartmentId = departmentId }, cancellationToken) == 1;

		public async Task<List<CallNumberChange>> ReadReassignmentChangesAsync(int departmentId, DateTime fromUtc, DateTime beforeUtc,
			Guid? reverseJobId, CancellationToken cancellationToken)
		{
			var calls = Tbl("Calls");
			var transfers = Tbl("CallNumberTransfers");
			var owners = Tbl("DepartmentNumberOwners");
			var claims = Tbl("DepartmentNumberClaims");
			var history = Tbl("CallNumberHistory");
			var ownerId = $"CAST(c.{Col("CallId")} AS varchar(128))";
			var source = IsPostgres ? "calls" : "Calls";
			var eligible = HistoricalCall("c");
			var binaryCollation = IsPostgres ? "\"C\"" : "Latin1_General_100_BIN2";
			var canonicalNumber = $"UPPER(LTRIM(RTRIM({NumberText($"c.{Col("Number")}")})) COLLATE {binaryCollation})";
			var sql = reverseJobId.HasValue
				? $"""
					SELECT c.{Col("CallId")}, c.{Col("LoggedOn")}, inbound.{Col("Number")} AS {Col("PreviousNumber")},
						outbound.{Col("Number")}, outbound.{Col("ToCallId")} AS {Col("FromCallId")}
					FROM {transfers} inbound
					JOIN {transfers} outbound ON outbound.{Col("DepartmentId")} = inbound.{Col("DepartmentId")}
						AND outbound.{Col("OperationId")} = inbound.{Col("OperationId")} AND outbound.{Col("FromCallId")} = inbound.{Col("ToCallId")}
					JOIN {calls} c ON c.{Col("DepartmentId")} = inbound.{Col("DepartmentId")} AND c.{Col("CallId")} = inbound.{Col("ToCallId")}
					JOIN {history} h ON h.{Col("DepartmentId")} = inbound.{Col("DepartmentId")} AND h.{Col("OperationId")} = inbound.{Col("OperationId")}
						AND h.{Col("CallId")} = c.{Col("CallId")}
					WHERE inbound.{Col("DepartmentId")} = @DepartmentId AND inbound.{Col("OperationId")} = @ReverseJobId
						AND c.{Col("LoggedOn")} = inbound.{Col("ToLoggedOn")} AND {ExactNumber($"c.{Col("Number")}", $"inbound.{Col("Number")}")} AND {eligible}
						AND NOT EXISTS (SELECT 1 FROM {owners} other WHERE other.{Col("DepartmentId")} = @DepartmentId
							AND other.{Col("Family")} = 'call' AND other.{Col("NumberKey")} = outbound.{Col("NumberKey")}
							AND (other.{Col("SourceTable")} <> '{source}' OR other.{Col("OwnerId")} NOT IN
								(CAST(outbound.{Col("FromCallId")} AS varchar(128)), CAST(outbound.{Col("ToCallId")} AS varchar(128)))))
						AND NOT EXISTS (SELECT 1 FROM {history} later WHERE later.{Col("DepartmentId")} = @DepartmentId
							AND later.{Col("CallId")} = c.{Col("CallId")} AND later.{Col("HistoryId")} > h.{Col("HistoryId")})
					ORDER BY c.{Col("CallId")}
					"""
				: $"""
					SELECT c.{Col("CallId")}, c.{Col("LoggedOn")}, c.{Col("Number")} AS {Col("PreviousNumber")}
					FROM {calls} c
					JOIN {owners} o ON o.{Col("DepartmentId")} = c.{Col("DepartmentId")} AND o.{Col("Family")} = 'call'
						AND o.{Col("SourceTable")} = '{source}' AND o.{Col("OwnerId")} = {ownerId}
					JOIN {claims} n ON n.{Col("DepartmentId")} = o.{Col("DepartmentId")} AND n.{Col("Family")} = 'call'
						AND n.{Col("NumberKey")} = o.{Col("NumberKey")}
						AND {ExactNumber($"n.{Col("CanonicalNumber")}", canonicalNumber)}
					WHERE c.{Col("DepartmentId")} = @DepartmentId AND c.{Col("LoggedOn")} >= @FromUtc AND c.{Col("LoggedOn")} < @BeforeUtc
						AND {eligible}
						AND NOT EXISTS (SELECT 1 FROM {owners} other WHERE other.{Col("DepartmentId")} = @DepartmentId
							AND other.{Col("Family")} = 'call' AND other.{Col("NumberKey")} = o.{Col("NumberKey")}
							AND (other.{Col("SourceTable")} <> '{source}' OR other.{Col("OwnerId")} <> o.{Col("OwnerId")}))
					ORDER BY c.{Col("LoggedOn")}, c.{Col("CallId")}
					""";
			return (await QueryAsync<CallNumberChange>(sql, new
			{
				DepartmentId = departmentId, ReverseJobId = reverseJobId, FromUtc = DatabaseTimestamp(fromUtc),
				BeforeUtc = DatabaseTimestamp(beforeUtc), Deleted = false
			}, cancellationToken)).ToList();
		}

		public async Task PrepareReassignmentAsync(CallRenumberJob job, IReadOnlyList<CallNumberChange> changes, CancellationToken cancellationToken)
		{
			if (UnitOfWork.Transaction == null || !job.IsReassignment)
				throw new InvalidOperationException("Call number transfers require an approved job transaction.");

			var byId = changes.ToDictionary(change => change.CallId);
			var numbers = new HashSet<string>(StringComparer.Ordinal);
			var payload = changes.Select(change =>
			{
				if (!change.FromCallId.HasValue || change.FromCallId == change.CallId || !byId.TryGetValue(change.FromCallId.Value, out var donor)
					|| string.IsNullOrWhiteSpace(change.Number) || change.Number.Length > 64 || change.Number != donor.PreviousNumber)
					throw new InvalidOperationException("Each reassigned number must come from another call in the reviewed batch.");

				var numberKey = DepartmentNumberClaimsRepository.KeyForNumber(change.Number);
				if (!numbers.Add(numberKey))
					throw new InvalidOperationException("Reassignment requires distinct numbers.");
				return new { ToCallId = change.CallId, change.FromCallId, change.Number, NumberKey = numberKey, ToLoggedOn = change.LoggedOn };
			}).ToList();

			if (payload.Count == 0)
				return;

			var calls = Tbl("Calls");
			var transfers = Tbl("CallNumberTransfers");
			var claims = Tbl("DepartmentNumberClaims");
			var owners = Tbl("DepartmentNumberOwners");
			var jobs = Tbl("CallRenumberJobs");
			var source = IsPostgres ? "calls" : "Calls";
			var tx = IsPostgres ? "pg_current_xact_id()::text" : "CONVERT(varchar(32), CURRENT_TRANSACTION_ID())";
			var rows = IsPostgres
				? """jsonb_to_recordset(CAST(@Changes AS jsonb)) AS r("ToCallId" int, "FromCallId" int, "Number" text, "NumberKey" varchar(64), "ToLoggedOn" timestamp)"""
				: """OPENJSON(@Changes) WITH (ToCallId int, FromCallId int, Number nvarchar(64), NumberKey varchar(64), ToLoggedOn datetime2) r""";
			string Input(string name) => IsPostgres ? $"r.\"{name}\"" : $"r.[{name}]";
			var to = Input("ToCallId");
			var from = Input("FromCallId");
			var key = Input("NumberKey");
			var number = Input("Number");
			var date = Input("ToLoggedOn");
			var exactDate = IsPostgres ? $"t.loggedon = {date}" : $"CONVERT(datetime2(3), t.LoggedOn) = CONVERT(datetime2(3), {date})";
			var sql = $"""
				INSERT INTO {transfers} ({Cols("OperationId", "DepartmentId", "NumberKey", "Number", "FromCallId", "ToCallId", "ToLoggedOn", "WriterTransaction", "UserId", "Reason", "ChangedOn")})
				SELECT j.{Col("JobId")}, j.{Col("DepartmentId")}, {key}, {number}, {from}, {to}, t.{Col("LoggedOn")}, {tx}, j.{Col("UserId")}, j.{Col("Reason")}, @Now
				FROM {rows}
				JOIN {jobs} j ON j.{Col("DepartmentId")} = @DepartmentId AND j.{Col("JobId")} = @JobId AND j.{Col("IsReassignment")} = @Approved
					AND j.{Col("State")} = 0 AND j.{Col("UserId")} = @UserId AND j.{Col("Fingerprint")} = @Fingerprint AND j.{Col("ExpiresOn")} >= @Now
					AND j.{Col("ApprovedOn")} IS NOT NULL
					AND EXISTS (SELECT 1 FROM {Tbl("CallRenumberAudit")} a WHERE a.{Col("DepartmentId")} = @DepartmentId
						AND a.{Col("JobId")} = @JobId AND a.{Col("UserId")} = @UserId AND a.{Col("Action")} = 'Approved')
				JOIN {Tbl("DepartmentNumberingActivations")} a ON a.{Col("DepartmentId")} = @DepartmentId AND a.{Col("Family")} = 'call'
				JOIN {calls} d ON d.{Col("DepartmentId")} = @DepartmentId AND d.{Col("CallId")} = {from} AND {HistoricalCall("d")}
				JOIN {calls} t ON t.{Col("DepartmentId")} = @DepartmentId AND t.{Col("CallId")} = {to} AND {exactDate} AND {HistoricalCall("t")}
				JOIN {owners} o ON o.{Col("DepartmentId")} = @DepartmentId AND o.{Col("Family")} = 'call' AND o.{Col("NumberKey")} = {key}
					AND o.{Col("SourceTable")} = '{source}' AND o.{Col("OwnerId")} = CAST({from} AS varchar(128))
				WHERE {ExactNumber($"d.{Col("Number")}", number)}
					AND (j.{Col("ReverseJobId")} IS NULL OR EXISTS (SELECT 1 FROM {transfers} original
						WHERE original.{Col("DepartmentId")} = @DepartmentId AND original.{Col("OperationId")} = j.{Col("ReverseJobId")}
							AND original.{Col("NumberKey")} = {key} AND original.{Col("FromCallId")} = {to} AND original.{Col("ToCallId")} = {from}))
					AND NOT EXISTS (SELECT 1 FROM {owners} other WHERE other.{Col("DepartmentId")} = @DepartmentId
						AND other.{Col("Family")} = 'call' AND other.{Col("NumberKey")} = {key}
						AND (other.{Col("SourceTable")} <> '{source}'
							OR (other.{Col("OwnerId")} <> o.{Col("OwnerId")}
								AND (j.{Col("ReverseJobId")} IS NULL OR other.{Col("OwnerId")} <> CAST({to} AS varchar(128)))))
					)
				""";
			var parameters = new
			{
				job.JobId, job.DepartmentId, job.UserId, job.Fingerprint, Changes = JsonSerializer.Serialize(payload),
				Approved = true, Deleted = false, Now = DatabaseTimestamp(DateTime.UtcNow)
			};
			if (await ExecuteAsync(sql, parameters, cancellationToken) != changes.Count)
				throw new InvalidOperationException("The approved ownership exchange is no longer available.");

			var match = $"a.{Col("DepartmentId")} = @DepartmentId AND a.{Col("OperationId")} = @JobId AND a.{Col("WriterTransaction")} = {tx} " +
				$"AND c.{Col("DepartmentId")} = a.{Col("DepartmentId")} AND c.{Col("Family")} = 'call' AND c.{Col("NumberKey")} = a.{Col("NumberKey")}";
			var update = IsPostgres
				? $"UPDATE {claims} c SET writertransaction = {tx}, issuedtext = a.number FROM {transfers} a WHERE {match}"
				: $"UPDATE c SET [WriterTransaction] = {tx}, [IssuedText] = a.[Number] FROM {claims} c JOIN {transfers} a ON {match}";
			if (await ExecuteAsync(update, parameters, cancellationToken) != changes.Count)
				throw new InvalidOperationException("A reassigned number is missing its issued claim.");
		}

		private static string NumberText(string value) => IsPostgres ? $"CAST({value} AS text)" : $"CONVERT(nvarchar(max), {value})";

		private static string ExactNumber(string left, string right) => IsPostgres
			? $"""{NumberText(left)} COLLATE "C" = {NumberText(right)} COLLATE "C" """
			: $"DATALENGTH({NumberText(left)}) = DATALENGTH({NumberText(right)}) AND {NumberText(left)} COLLATE Latin1_General_100_BIN2 = {NumberText(right)} COLLATE Latin1_General_100_BIN2";

		private string HistoricalCall(string alias)
			=> $"{alias}.{Col("IsDeleted")} = @Deleted AND {alias}.{Col("State")} BETWEEN {(int)CallStates.Closed} AND {(int)CallStates.FalseAlarm} " +
				$"AND {UnprotectedCall(alias)}";

		private string UnprotectedCall(string alias)
			=> $"COALESCE({alias}.{Col("Part2ConsentOnFile")}, @Deleted) = @Deleted AND {WithoutLegalHold(alias)}";

		private string WithoutLegalHold(string alias)
		{
			string Linked(string table, string id) =>
				$"EXISTS (SELECT 1 FROM {Tbl(table)} r WHERE r.{Col("DepartmentId")} = m.{Col("DepartmentId")} " +
				$"AND r.{Col(id)} = m.{Col("RecordId")} AND r.{Col("CallId")} = {alias}.{Col("CallId")})";
			return $"""
				NOT EXISTS (SELECT 1 FROM {Tbl("RmsRecordLegalHoldMembers")} m
					JOIN {Tbl("RmsRecordLegalHolds")} h ON h.{Col("DepartmentId")} = m.{Col("DepartmentId")} AND h.{Col("RmsRecordLegalHoldId")} = m.{Col("HoldId")}
					WHERE m.{Col("DepartmentId")} = {alias}.{Col("DepartmentId")} AND h.{Col("ReleasedOn")} IS NULL
						AND ({Linked("RmsOperationalRecords", "RmsOperationalRecordId")} OR {Linked("RmsIncidentReports", "RmsIncidentReportId")}))
				""";
		}
	}
}
