using System;
using System.Collections.Generic;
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
	/// Shifts SM4 trade ledger (shifts plan §4.9, §12.3 rule 4): append only. <see cref="UpdateAsync"/> and <see cref="DeleteAsync"/> throw;
	/// rows go only with the department (UnlinkedDepartmentCleanup).
	/// </summary>
	public class ShiftTradeLedgerEntriesRepository : RmsRepositoryBase<ShiftTradeLedgerEntry>, IShiftTradeLedgerEntriesRepository
	{
		private static readonly string[] InsertColumns =
		{
			"DepartmentId", "EntryKey", "Kind", "ShiftSignupTradeId", "Leg", "OwedByUserId", "OwedToUserId", "ShiftId", "ShiftSignupId", "WorkshiftDayId",
			"WorkDate", "StartsOnUtc", "EndsOnUtc", "Hours", "RelatedEntryId", "DueOn", "ReasonCode", "ActorUserId", "OccurredOn"
		};

		public ShiftTradeLedgerEntriesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public override Task<ShiftTradeLedgerEntry> UpdateAsync(ShiftTradeLedgerEntry entity, CancellationToken cancellationToken, bool firstLevelOnly = false) =>
			throw new InvalidOperationException("The trade ledger is append-only: record a correction as a new row.");

		public override Task<bool> DeleteAsync(ShiftTradeLedgerEntry entity, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("The trade ledger is append-only: rows go only with the department.");

		public override Task<ShiftTradeLedgerEntry> SaveOrUpdateAsync(ShiftTradeLedgerEntry entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			if (entity != null && entity.ShiftTradeLedgerEntryId > 0)
				throw new InvalidOperationException("The trade ledger is append-only: record a correction as a new row.");
			return InsertAsync(entity, cancellationToken, firstLevelOnly);
		}

		public async Task<List<ShiftTradeLedgerEntry>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<ShiftTradeLedgerEntry>(
				$"SELECT * FROM {Tbl("ShiftTradeLedgerEntries")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("ShiftTradeLedgerEntryId")}",
				new { DepartmentId = departmentId })).ToList();

		public async Task<List<ShiftTradeLedgerEntry>> GetForMemberAsync(int departmentId, string userId) =>
			(await QueryAsync<ShiftTradeLedgerEntry>(
				$"SELECT * FROM {Tbl("ShiftTradeLedgerEntries")} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND ({Col("OwedByUserId")} = {CaseInsensitive("UserId")} OR {Col("OwedToUserId")} = {CaseInsensitive("UserId")}) ORDER BY {Col("ShiftTradeLedgerEntryId")}",
				new { DepartmentId = departmentId, UserId = userId })).ToList();

		public async Task<List<ShiftTradeLedgerEntry>> GetForTradeAsync(int departmentId, int shiftSignupTradeId) =>
			(await QueryAsync<ShiftTradeLedgerEntry>(
				$"SELECT * FROM {Tbl("ShiftTradeLedgerEntries")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftSignupTradeId")} = {P}TradeId " +
				$"ORDER BY {Col("ShiftTradeLedgerEntryId")}",
				new { DepartmentId = departmentId, TradeId = shiftSignupTradeId })).ToList();

		public Task<ShiftTradeLedgerEntry> GetByIdForDepartmentAsync(int departmentId, int shiftTradeLedgerEntryId) =>
			QueryFirstOrDefaultAsync<ShiftTradeLedgerEntry>(
				$"SELECT * FROM {Tbl("ShiftTradeLedgerEntries")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftTradeLedgerEntryId")} = {P}Id",
				new { DepartmentId = departmentId, Id = shiftTradeLedgerEntryId });

		public async Task<(ShiftTradeLedgerEntry Entry, bool Inserted)> AppendAsync(ShiftTradeLedgerEntry entry, CancellationToken cancellationToken = default)
		{
			if (entry == null)
				throw new ArgumentNullException(nameof(entry));
			if (string.IsNullOrWhiteSpace(entry.EntryKey) || entry.EntryKey.Length > ShiftTradeLedgerEntry.MaxEntryKeyLength)
				throw new ArgumentException("A trade ledger row needs an entry key of at most 100 characters.", nameof(entry));

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", entry.DepartmentId);
			parameters.Add("EntryKey", entry.EntryKey);
			parameters.Add("Kind", entry.Kind);
			parameters.Add("ShiftSignupTradeId", entry.ShiftSignupTradeId, System.Data.DbType.Int32);
			parameters.Add("Leg", entry.Leg);
			parameters.Add("OwedByUserId", entry.OwedByUserId);
			parameters.Add("OwedToUserId", entry.OwedToUserId);
			parameters.Add("ShiftId", entry.ShiftId, System.Data.DbType.Int32);
			parameters.Add("ShiftSignupId", entry.ShiftSignupId, System.Data.DbType.Int32);
			parameters.Add("WorkshiftDayId", entry.WorkshiftDayId);
			parameters.Add("WorkDate", entry.WorkDate.HasValue ? DatabaseTimestamp(entry.WorkDate.Value.Date) : (DateTime?)null, System.Data.DbType.DateTime2);
			parameters.Add("StartsOnUtc", entry.StartsOnUtc.HasValue ? DatabaseTimestamp(entry.StartsOnUtc.Value) : (DateTime?)null, System.Data.DbType.DateTime2);
			parameters.Add("EndsOnUtc", entry.EndsOnUtc.HasValue ? DatabaseTimestamp(entry.EndsOnUtc.Value) : (DateTime?)null, System.Data.DbType.DateTime2);
			parameters.Add("Hours", entry.Hours);
			parameters.Add("RelatedEntryId", entry.RelatedEntryId, System.Data.DbType.Int32);
			parameters.Add("DueOn", entry.DueOn.HasValue ? DatabaseTimestamp(entry.DueOn.Value.Date) : (DateTime?)null, System.Data.DbType.DateTime2);
			parameters.Add("ReasonCode", entry.ReasonCode, System.Data.DbType.Int32);
			parameters.Add("ActorUserId", entry.ActorUserId);
			parameters.Add("OccurredOn", DatabaseTimestamp(entry.OccurredOn == default ? DateTime.UtcNow : entry.OccurredOn), System.Data.DbType.DateTime2);

			var columns = Cols(InsertColumns);
			var values = string.Join(", ", InsertColumns.Select(c => P + c));
			int? id = null;
			try
			{
				// ON CONFLICT keeps a PostgreSQL transaction usable; SQL Server checks first and the unique key settles a race.
				id = IsPostgres
					? (await QueryAsync<int>($"INSERT INTO {Tbl("ShiftTradeLedgerEntries")} ({columns}) VALUES ({values}) ON CONFLICT DO NOTHING RETURNING {Col("ShiftTradeLedgerEntryId")}",
						parameters, cancellationToken)).Cast<int?>().FirstOrDefault()
					: (await QueryAsync<int>($"INSERT INTO {Tbl("ShiftTradeLedgerEntries")} ({columns}) OUTPUT INSERTED.{Col("ShiftTradeLedgerEntryId")} " +
						$"SELECT {values} WHERE NOT EXISTS (SELECT 1 FROM {Tbl("ShiftTradeLedgerEntries")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("EntryKey")} = {P}EntryKey)",
						parameters, cancellationToken)).Cast<int?>().FirstOrDefault();
			}
			catch (Exception ex) when (!IsPostgres && IsUniqueViolation(ex))
			{
				// Written by a concurrent call between the check and the insert: read below.
			}

			if (id.HasValue && id.Value > 0)
			{
				entry.ShiftTradeLedgerEntryId = id.Value;
				return (entry, true);
			}

			var existing = await QueryFirstOrDefaultAsync<ShiftTradeLedgerEntry>(
				$"SELECT * FROM {Tbl("ShiftTradeLedgerEntries")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("EntryKey")} = {P}EntryKey",
				new { entry.DepartmentId, entry.EntryKey });
			return (existing, false);
		}

		public Task LockDepartmentAsync(int departmentId, CancellationToken cancellationToken = default) => LockRecordsDepartmentAsync(departmentId, cancellationToken);

		public async Task<List<int>> GetDepartmentsWithDueDebtsAsync(DateTime sinceUtc, DateTime beforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Since", DatabaseTimestamp(sinceUtc.Date), System.Data.DbType.DateTime2);
			parameters.Add("Before", DatabaseTimestamp(beforeUtc.Date), System.Data.DbType.DateTime2);
			parameters.Add("Worked", (int)ShiftTradeLedgerEntryKinds.Worked);
			parameters.Add("Adjusted", (int)ShiftTradeLedgerEntryKinds.Adjusted);
			parameters.Add("Reversed", (int)ShiftTradeLedgerEntryKinds.Reversed);
			parameters.Add("Notified", (int)ShiftTradeLedgerEntryKinds.OverdueNotified);
			var t = Tbl("ShiftTradeLedgerEntries");
			var sql =
				$"SELECT DISTINCT e.{Col("DepartmentId")} FROM {t} e WHERE (e.{Col("Kind")} = {P}Worked OR e.{Col("Kind")} = {P}Adjusted) " +
				$"AND e.{Col("DueOn")} IS NOT NULL AND e.{Col("DueOn")} < {P}Before AND e.{Col("DueOn")} >= {P}Since " +
				$"AND NOT EXISTS (SELECT 1 FROM {t} x WHERE x.{Col("DepartmentId")} = e.{Col("DepartmentId")} AND x.{Col("RelatedEntryId")} = e.{Col("ShiftTradeLedgerEntryId")} " +
				$"AND (x.{Col("Kind")} = {P}Reversed OR x.{Col("Kind")} = {P}Notified))";
			return (await QueryAsync<int>(sql, parameters, cancellationToken)).ToList();
		}

		public async Task<List<int>> GetDepartmentsWithWorkedSinceAsync(DateTime fromDate, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("From", DatabaseTimestamp(fromDate.Date), System.Data.DbType.DateTime2);
			parameters.Add("Worked", (int)ShiftTradeLedgerEntryKinds.Worked);
			return (await QueryAsync<int>(
				$"SELECT DISTINCT {Col("DepartmentId")} FROM {Tbl("ShiftTradeLedgerEntries")} WHERE {Col("Kind")} = {P}Worked AND {Col("WorkDate")} >= {P}From",
				parameters, cancellationToken)).ToList();
		}
	}

	/// <summary>Shifts SM4 trade rules: one row per department.</summary>
	public class ShiftTradePoliciesRepository : RmsRepositoryBase<ShiftTradePolicy>, IShiftTradePoliciesRepository
	{
		public ShiftTradePoliciesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<ShiftTradePolicy> GetForDepartmentAsync(int departmentId) =>
			QueryFirstOrDefaultAsync<ShiftTradePolicy>(
				$"SELECT * FROM {Tbl("ShiftTradePolicies")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("ShiftTradePolicyId")}",
				new { DepartmentId = departmentId });

		public async Task<List<int>> GetDepartmentsWithTradesSinceAsync(DateTime fromDate, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("From", DatabaseTimestamp(fromDate.Date), System.Data.DbType.DateTime2);
			var trades = Tbl("ShiftSignupTrades");
			var signups = Tbl("ShiftSignups");
			var shifts = Tbl("Shifts");
			// A static shift day by its stored day (trades since the open-request change carry DepartmentId and SourceDay). A signup trade by either
			// leg, as SelectShiftSignupTradesByDepartmentIdQuery: a swap whose source day left the window still counts while its swap-back day is in it.
			var sql =
				$"SELECT DISTINCT {Col("DepartmentId")} FROM {trades} WHERE {Col("DepartmentId")} IS NOT NULL AND {Col("SourceDay")} >= {P}From " +
				$"UNION SELECT DISTINCT s.{Col("DepartmentId")} FROM {trades} t INNER JOIN {signups} ss ON ss.{Col("ShiftSignupId")} = t.{Col("SourceShiftSignupId")} " +
				$"INNER JOIN {shifts} s ON s.{Col("ShiftId")} = ss.{Col("ShiftId")} LEFT JOIN {signups} ts ON ts.{Col("ShiftSignupId")} = t.{Col("TargetShiftSignupId")} " +
				$"WHERE ss.{Col("ShiftDay")} >= {P}From OR ts.{Col("ShiftDay")} >= {P}From";
			return (await QueryAsync<int>(sql, parameters, cancellationToken)).ToList();
		}
	}
}
