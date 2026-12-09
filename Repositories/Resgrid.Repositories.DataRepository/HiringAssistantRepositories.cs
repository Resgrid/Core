using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	// Workforce Pro SM6 ranking lists (shifts plan §4.11). No foreign keys; rows go with the department (UnlinkedDepartmentCleanup). The charge
	// ledger is append-only and hash-chained per department (the SM5 offer log's rules); snapshots are sealed once and never changed.

	public class CallbackListsRepository : RmsRepositoryBase<CallbackList>, ICallbackListsRepository
	{
		public CallbackListsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<CallbackList> GetByIdForDepartmentAsync(int departmentId, int callbackListId) =>
			QueryFirstOrDefaultAsync<CallbackList>(
				$"SELECT * FROM {Tbl("CallbackLists")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id",
				new { DepartmentId = departmentId, Id = callbackListId });

		public async Task<List<CallbackList>> GetForDepartmentAsync(int departmentId, bool includeArchived) =>
			(await QueryAsync<CallbackList>(
				$"SELECT * FROM {Tbl("CallbackLists")} WHERE {Col("DepartmentId")} = {P}DepartmentId" +
				(includeArchived ? string.Empty : $" AND {Col("IsActive")} = {P}Active") +
				$" ORDER BY {Col("Priority")}, {Col("Name")}, {Col("CallbackListId")}",
				new { DepartmentId = departmentId, Active = true })).ToList();

		public async Task<bool> TryUpdateAsync(CallbackList list, int expectedVersion, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(list);
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", list.DepartmentId);
			parameters.Add("Id", list.CallbackListId);
			parameters.Add("Expected", expectedVersion);
			parameters.Add("Version", expectedVersion + 1);
			parameters.Add("Name", list.Name);
			parameters.Add("Style", list.Style);
			parameters.Add("SeedSource", list.SeedSource);
			parameters.Add("FillKinds", list.FillKinds);
			parameters.Add("Priority", list.Priority);
			parameters.Add("ShiftId", list.ShiftId);
			parameters.Add("IsActive", list.IsActive);
			parameters.Add("Policy", list.Policy);
			Sm5Sql.Ts(parameters, "NextReset", list.NextResetOnUtc);
			Sm5Sql.Ts(parameters, "UpdatedOn", list.UpdatedOn ?? DateTime.UtcNow);
			parameters.Add("UpdatedBy", list.UpdatedByUserId);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("CallbackLists")} SET {Col("Version")} = {P}Version, {Col("Name")} = {P}Name, {Col("Style")} = {P}Style, " +
				$"{Col("SeedSource")} = {P}SeedSource, {Col("FillKinds")} = {P}FillKinds, {Col("Priority")} = {P}Priority, {Col("ShiftId")} = {P}ShiftId, " +
				$"{Col("IsActive")} = {P}IsActive, {Col("Policy")} = {P}Policy, {Col("NextResetOnUtc")} = {P}NextReset, {Col("UpdatedOn")} = {P}UpdatedOn, " +
				$"{Col("UpdatedByUserId")} = {P}UpdatedBy " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id AND {Col("Version")} = {P}Expected",
				parameters, cancellationToken);
			if (rows != 1)
				return false;
			list.Version = expectedVersion + 1;
			return true;
		}

		public async Task<List<CallbackList>> GetResetDueAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Active", true);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			return (await QueryAsync<CallbackList>(
				$"SELECT * FROM {Tbl("CallbackLists")} WHERE {Col("IsActive")} = {P}Active AND {Col("NextResetOnUtc")} IS NOT NULL " +
				$"AND {Col("NextResetOnUtc")} <= {P}Now ORDER BY {Col("DepartmentId")}, {Col("CallbackListId")}",
				parameters, cancellationToken)).ToList();
		}

		public async Task<bool> TryClaimResetAsync(int departmentId, int callbackListId, DateTime? expectedNextUtc, DateTime? nextUtc, DateTime? resetOnUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", callbackListId);
			Sm5Sql.Ts(parameters, "Expected", expectedNextUtc);
			Sm5Sql.Ts(parameters, "Next", nextUtc);
			if (resetOnUtc.HasValue)
				Sm5Sql.Ts(parameters, "ResetOn", resetOnUtc);
			var expected = expectedNextUtc.HasValue ? $"{Col("NextResetOnUtc")} = {P}Expected" : $"{Col("NextResetOnUtc")} IS NULL";
			// The version moves with the schedule: an edit that read the list before the claim fails its version check instead of writing the
			// old next reset back (which would make the list due again).
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("CallbackLists")} SET {Col("NextResetOnUtc")} = {P}Next, {Col("Version")} = {Col("Version")} + 1" +
				(resetOnUtc.HasValue ? $", {Col("LastResetOn")} = {P}ResetOn" : string.Empty) +
				$" WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id AND {expected}",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task SetLastResetAsync(int departmentId, int callbackListId, DateTime resetOnUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", callbackListId);
			Sm5Sql.Ts(parameters, "ResetOn", resetOnUtc);
			await ExecuteAsync(
				$"UPDATE {Tbl("CallbackLists")} SET {Col("LastResetOn")} = {P}ResetOn WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id " +
				$"AND ({Col("LastResetOn")} IS NULL OR {Col("LastResetOn")} < {P}ResetOn)",
				parameters, cancellationToken);
		}

		public async Task<List<int>> GetDepartmentIdsWithActiveListsAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<int>($"SELECT DISTINCT {Col("DepartmentId")} FROM {Tbl("CallbackLists")} WHERE {Col("IsActive")} = {P}Active",
				new { Active = true }, cancellationToken)).OrderBy(x => x).ToList();
	}

	public class CallbackListMembersRepository : RmsRepositoryBase<CallbackListMember>, ICallbackListMembersRepository
	{
		public CallbackListMembersRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<CallbackListMember>> GetForListAsync(int departmentId, int callbackListId) =>
			(await QueryAsync<CallbackListMember>(
				$"SELECT * FROM {Tbl("CallbackListMembers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id",
				new { DepartmentId = departmentId, Id = callbackListId })).ToList();

		public async Task<List<CallbackListMember>> GetForUserAsync(int departmentId, string userId) =>
			(await QueryAsync<CallbackListMember>(
				$"SELECT * FROM {Tbl("CallbackListMembers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")}",
				new { DepartmentId = departmentId, UserId = userId })).ToList();

		public Task<CallbackListMember> GetForListAndUserAsync(int departmentId, int callbackListId, string userId) =>
			QueryFirstOrDefaultAsync<CallbackListMember>(
				$"SELECT * FROM {Tbl("CallbackListMembers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id " +
				$"AND {Col("UserId")} = {CaseInsensitive("UserId")}",
				new { DepartmentId = departmentId, Id = callbackListId, UserId = userId });
	}

	public class CallbackListChargesRepository : RmsRepositoryBase<CallbackListCharge>, ICallbackListChargesRepository
	{
		private readonly IConnectionProvider _connections;

		public CallbackListChargesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connections = connectionProvider;
		}

		public override Task<CallbackListCharge> UpdateAsync(CallbackListCharge entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("The callback list ledger is append-only; a correction is a compensating row.");

		public override Task<bool> DeleteAsync(CallbackListCharge entity, CancellationToken cancellationToken)
			=> throw new InvalidOperationException("The callback list ledger is append-only; rows go only with the department.");

		public override Task<CallbackListCharge> SaveOrUpdateAsync(CallbackListCharge entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("The callback list ledger is append-only; use AppendAsync.");

		public override Task<CallbackListCharge> InsertAsync(CallbackListCharge entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("The callback list ledger is hash-chained; use AppendAsync.");

		private string TailSql => IsPostgres
			? $"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("Sequence")} DESC LIMIT 1"
			: $"SELECT TOP 1 * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("Sequence")} DESC";

		public Task<CallbackListCharge> AppendAsync(CallbackListCharge row, CancellationToken cancellationToken = default) =>
			AppendCoreAsync(row, null, cancellationToken);

		public Task<CallbackListCharge> AppendAfterAsync(CallbackListCharge row, long expectedListTailSequence, CancellationToken cancellationToken = default) =>
			AppendCoreAsync(row, Math.Max(0, expectedListTailSequence), cancellationToken);

		private async Task<CallbackListCharge> AppendCoreAsync(CallbackListCharge row, long? expectedListTail, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(row);
			if (row.DepartmentId <= 0 || row.CallbackListId <= 0)
				throw new ArgumentException("A ledger row needs a department and a list.");
			if (row.OccurredUtc == default)
				row.OccurredUtc = DateTime.UtcNow;
			if (string.IsNullOrWhiteSpace(row.EventId))
				row.EventId = Guid.NewGuid().ToString("N");

			using var connection = _connections.Create();
			await connection.OpenAsync(cancellationToken);
			for (var attempt = 0; ; attempt++)
			{
				var tail = await connection.QuerySingleOrDefaultAsync<CallbackListCharge>(new Dapper.CommandDefinition(TailSql,
					new { row.DepartmentId }, cancellationToken: cancellationToken));
				if (expectedListTail.HasValue)
				{
					// Read after the department's tail: every row this misses comes later and takes the sequence this insert takes, so the insert
					// loses on the unique index and the next attempt sees it here.
					var listTail = await connection.ExecuteScalarAsync<long?>(new Dapper.CommandDefinition(
						$"SELECT MAX({Col("Sequence")}) FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id",
						new { row.DepartmentId, Id = row.CallbackListId }, cancellationToken: cancellationToken)) ?? 0L;
					if (listTail != expectedListTail.Value)
						return null;
				}
				CallbackChargeChain.Link(row, tail);
				try
				{
					var parameters = new DynamicParameters();
					parameters.Add("EventId", row.EventId);
					parameters.Add("DepartmentId", row.DepartmentId);
					parameters.Add("Sequence", row.Sequence);
					parameters.Add("CallbackListId", row.CallbackListId);
					parameters.Add("ListVersion", row.ListVersion);
					parameters.Add("UserId", row.UserId);
					parameters.Add("Kind", row.Kind);
					parameters.Add("Moves", row.Moves);
					parameters.Add("Hours", row.Hours);
					parameters.Add("SortValue", row.SortValue);
					parameters.Add("Flags", row.Flags);
					parameters.Add("StaffingVacancyId", row.StaffingVacancyId);
					parameters.Add("VacancyCampaignId", row.VacancyCampaignId);
					parameters.Add("VacancyOfferId", row.VacancyOfferId);
					parameters.Add("CallbackListSnapshotId", row.CallbackListSnapshotId);
					parameters.Add("CorrectsChargeId", row.CorrectsChargeId);
					parameters.Add("ReasonCode", row.ReasonCode);
					parameters.Add("ActorUserId", row.ActorUserId);
					Sm5Sql.Ts(parameters, "OccurredUtc", row.OccurredUtc);
					parameters.Add("PreviousHash", row.PreviousHash);
					parameters.Add("Hash", row.Hash);
					var columns = new[] { "EventId", "DepartmentId", "Sequence", "CallbackListId", "ListVersion", "UserId", "Kind", "Moves", "Hours", "SortValue",
						"Flags", "StaffingVacancyId", "VacancyCampaignId", "VacancyOfferId", "CallbackListSnapshotId", "CorrectsChargeId", "ReasonCode",
						"ActorUserId", "OccurredUtc", "PreviousHash", "Hash" };
					var returning = IsPostgres ? $" RETURNING {Col("CallbackListChargeId")}" : string.Empty;
					var output = IsPostgres ? string.Empty : $" OUTPUT INSERTED.{Col("CallbackListChargeId")}";
					row.CallbackListChargeId = await connection.ExecuteScalarAsync<int>(new Dapper.CommandDefinition(
						$"INSERT INTO {Tbl("CallbackListCharges")} ({Cols(columns)}){output} VALUES ({string.Join(", ", columns.Select(c => P + c))}){returning}",
						parameters, cancellationToken: cancellationToken));
					return row;
				}
				catch (Exception ex) when (IsUniqueViolation(ex) && attempt < 31)
				{
					// The unique department + sequence index serializes writers across hosts: a lost race re-reads the tail.
					await Task.Delay(Random.Shared.Next(1, 4 << Math.Min(attempt, 5)), cancellationToken);
					row.EventId = Guid.NewGuid().ToString("N");
				}
			}
		}

		public async Task<List<CallbackListCharge>> GetForListAsync(int departmentId, int callbackListId, CancellationToken cancellationToken = default) =>
			(await QueryAsync<CallbackListCharge>(
				$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id " +
				$"ORDER BY {Col("Sequence")}",
				new { DepartmentId = departmentId, Id = callbackListId }, cancellationToken)).ToList();

		public async Task<List<CallbackListCharge>> GetCorrectionsForAsync(int departmentId, IReadOnlyCollection<int> callbackListChargeIds,
			CancellationToken cancellationToken = default)
		{
			const int chunk = 1000;
			var ids = (callbackListChargeIds ?? Array.Empty<int>()).Where(i => i > 0).Distinct().ToList();
			var rows = new List<CallbackListCharge>();
			for (var start = 0; start < ids.Count; start += chunk)
			{
				var parameters = new DynamicParameters();
				parameters.Add("DepartmentId", departmentId);
				parameters.Add("Kind", (int)CallbackChargeKinds.Correction);
				parameters.Add("Ids", InListValue(ids.Skip(start).Take(chunk)));
				rows.AddRange(await QueryAsync<CallbackListCharge>(
					$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Kind")} = {P}Kind " +
					$"AND {InList("CorrectsChargeId", "Ids")} ORDER BY {Col("Sequence")}",
					parameters, cancellationToken));
			}
			return rows;
		}

		public async Task<List<CallbackListCharge>> GetPageForListAsync(int departmentId, int callbackListId, string userId, int skip, int take)
		{
			var user = string.IsNullOrWhiteSpace(userId) ? string.Empty : $" AND {Col("UserId")} = {CaseInsensitive("UserId")}";
			return (await QueryAsync<CallbackListCharge>(
				$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id{user} " +
				$"ORDER BY {Col("Sequence")} DESC {Paging()}",
				new { DepartmentId = departmentId, Id = callbackListId, UserId = userId, Skip = Math.Max(0, skip), Take = Math.Max(1, Math.Min(500, take)) })).ToList();
		}

		public async Task<List<CallbackListCharge>> GetForUserAsync(int departmentId, string userId, int take) =>
			(await QueryAsync<CallbackListCharge>(
				$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"ORDER BY {Col("Sequence")} DESC {Paging()}",
				new { DepartmentId = departmentId, UserId = userId, Skip = 0, Take = Math.Max(1, Math.Min(1000, take)) })).ToList();

		public async Task<List<CallbackListCharge>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			(await QueryAsync<CallbackListCharge>(
				$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id " +
				$"ORDER BY {Col("Sequence")}",
				new { DepartmentId = departmentId, Id = staffingVacancyId })).ToList();

		public async Task<List<CallbackListCharge>> GetForCampaignAsync(int departmentId, int vacancyCampaignId) =>
			(await QueryAsync<CallbackListCharge>(
				$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id " +
				$"ORDER BY {Col("Sequence")}",
				new { DepartmentId = departmentId, Id = vacancyCampaignId })).ToList();

		public async Task<List<CallbackListCharge>> GetOccurredBetweenAsync(int departmentId, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			Sm5Sql.Ts(parameters, "From", fromUtc);
			Sm5Sql.Ts(parameters, "To", toUtc);
			return (await QueryAsync<CallbackListCharge>(
				$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("OccurredUtc")} >= {P}From " +
				$"AND {Col("OccurredUtc")} < {P}To ORDER BY {Col("Sequence")}",
				parameters, cancellationToken)).ToList();
		}

		public Task<CallbackListCharge> GetByIdForDepartmentAsync(int departmentId, int callbackListChargeId) =>
			QueryFirstOrDefaultAsync<CallbackListCharge>(
				$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListChargeId")} = {P}Id",
				new { DepartmentId = departmentId, Id = callbackListChargeId });

		public async Task<List<CallbackListCharge>> ReadAsync(int departmentId, long afterSequence, int take, CancellationToken cancellationToken = default)
		{
			if (afterSequence < 0 || take < 1)
				throw new ArgumentOutOfRangeException(nameof(take), "Ledger pages start at a non-negative sequence and read at least one row.");
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sequence")} > {P}After ORDER BY {Col("Sequence")} LIMIT {P}Take"
				: $"SELECT TOP ({P}Take) * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sequence")} > {P}After ORDER BY {Col("Sequence")}";
			return (await QueryAsync<CallbackListCharge>(sql, new { DepartmentId = departmentId, After = afterSequence, Take = take }, cancellationToken)).ToList();
		}

		public Task<CallbackListCharge> GetTailAsync(int departmentId) =>
			QueryFirstOrDefaultAsync<CallbackListCharge>(TailSql, new { DepartmentId = departmentId });

		public Task<CallbackListCharge> GetAtSequenceAsync(int departmentId, long sequence) =>
			QueryFirstOrDefaultAsync<CallbackListCharge>(
				$"SELECT * FROM {Tbl("CallbackListCharges")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sequence")} = {P}Sequence",
				new { DepartmentId = departmentId, Sequence = sequence });

		public async Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<int>($"SELECT DISTINCT {Col("DepartmentId")} FROM {Tbl("CallbackListCharges")}", new { }, cancellationToken))
				.OrderBy(x => x).ToList();
	}

	public class CallbackChargeChainCheckpointsRepository : RmsRepositoryBase<CallbackChargeChainCheckpoint>, ICallbackChargeChainCheckpointsRepository
	{
		public CallbackChargeChainCheckpointsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork,
			IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<CallbackChargeChainCheckpoint> GetAsync(int departmentId) =>
			QueryFirstOrDefaultAsync<CallbackChargeChainCheckpoint>(
				$"SELECT * FROM {Tbl("CallbackChargeChainCheckpoints")} WHERE {Col("DepartmentId")} = {P}DepartmentId",
				new { DepartmentId = departmentId });

		public async Task UpsertAsync(CallbackChargeChainCheckpoint checkpoint, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(checkpoint);
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", checkpoint.DepartmentId);
			parameters.Add("Sequence", checkpoint.Sequence);
			parameters.Add("Hash", checkpoint.Hash ?? CallbackChargeChain.Genesis);
			parameters.Add("IsBroken", checkpoint.IsBroken);
			Sm5Sql.Ts(parameters, "VerifiedOn", checkpoint.VerifiedOn == default ? DateTime.UtcNow : checkpoint.VerifiedOn);
			var update = $"UPDATE {Tbl("CallbackChargeChainCheckpoints")} SET {Col("Sequence")} = {P}Sequence, {Col("Hash")} = {P}Hash, " +
			             $"{Col("VerifiedOn")} = {P}VerifiedOn, {Col("IsBroken")} = {P}IsBroken WHERE {Col("DepartmentId")} = {P}DepartmentId";
			if (await ExecuteAsync(update, parameters, cancellationToken) > 0)
				return;
			try
			{
				await ExecuteAsync(
					$"INSERT INTO {Tbl("CallbackChargeChainCheckpoints")} ({Cols("DepartmentId", "Sequence", "Hash", "VerifiedOn", "IsBroken")}) " +
					$"VALUES ({P}DepartmentId, {P}Sequence, {P}Hash, {P}VerifiedOn, {P}IsBroken)",
					parameters, cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				await ExecuteAsync(update, parameters, cancellationToken);
			}
		}

		public async Task<bool> TryUpsertAsync(CallbackChargeChainCheckpoint checkpoint, CallbackChargeChainCheckpoint expected,
			CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(checkpoint);
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", checkpoint.DepartmentId);
			parameters.Add("Sequence", checkpoint.Sequence);
			parameters.Add("Hash", checkpoint.Hash ?? CallbackChargeChain.Genesis);
			parameters.Add("IsBroken", checkpoint.IsBroken);
			Sm5Sql.Ts(parameters, "VerifiedOn", checkpoint.VerifiedOn == default ? DateTime.UtcNow : checkpoint.VerifiedOn);
			if (expected == null)
			{
				try
				{
					await ExecuteAsync(
						$"INSERT INTO {Tbl("CallbackChargeChainCheckpoints")} ({Cols("DepartmentId", "Sequence", "Hash", "VerifiedOn", "IsBroken")}) " +
						$"VALUES ({P}DepartmentId, {P}Sequence, {P}Hash, {P}VerifiedOn, {P}IsBroken)",
						parameters, cancellationToken);
					return true;
				}
				catch (Exception ex) when (IsUniqueViolation(ex))
				{
					return false;
				}
			}
			parameters.Add("ExpectedSequence", expected.Sequence);
			parameters.Add("ExpectedHash", expected.Hash ?? CallbackChargeChain.Genesis);
			parameters.Add("ExpectedBroken", expected.IsBroken);
			return await ExecuteAsync(
				$"UPDATE {Tbl("CallbackChargeChainCheckpoints")} SET {Col("Sequence")} = {P}Sequence, {Col("Hash")} = {P}Hash, {Col("VerifiedOn")} = {P}VerifiedOn, " +
				$"{Col("IsBroken")} = {P}IsBroken WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sequence")} = {P}ExpectedSequence " +
				$"AND {Col("Hash")} = {P}ExpectedHash AND {Col("IsBroken")} = {P}ExpectedBroken",
				parameters, cancellationToken) == 1;
		}

		public async Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<int>($"SELECT {Col("DepartmentId")} FROM {Tbl("CallbackChargeChainCheckpoints")}", new { }, cancellationToken))
				.OrderBy(x => x).ToList();
	}

	public class CallbackListSnapshotsRepository : RmsRepositoryBase<CallbackListSnapshot>, ICallbackListSnapshotsRepository
	{
		public CallbackListSnapshotsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public override Task<CallbackListSnapshot> UpdateAsync(CallbackListSnapshot entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("A callback list snapshot is sealed; it is never changed.");

		public override Task<bool> DeleteAsync(CallbackListSnapshot entity, CancellationToken cancellationToken)
			=> throw new InvalidOperationException("A callback list snapshot is sealed; rows go only with the department.");

		public async Task<CallbackListSnapshot> AddAsync(CallbackListSnapshot snapshot, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(snapshot);
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", snapshot.DepartmentId);
			parameters.Add("CallbackListId", snapshot.CallbackListId);
			parameters.Add("ListVersion", snapshot.ListVersion);
			parameters.Add("Purpose", snapshot.Purpose);
			parameters.Add("StaffingVacancyId", snapshot.StaffingVacancyId);
			parameters.Add("VacancyCampaignId", snapshot.VacancyCampaignId);
			parameters.Add("ChargeSequence", snapshot.ChargeSequence);
			parameters.Add("Entries", snapshot.Entries);
			parameters.Add("Policy", snapshot.Policy);
			// DateTime2: the hash covers the millisecond.
			Sm5Sql.Ts(parameters, "TakenOn", snapshot.TakenOn);
			parameters.Add("TakenByUserId", snapshot.TakenByUserId);
			parameters.Add("Hash", snapshot.Hash);
			var columns = new[] { "DepartmentId", "CallbackListId", "ListVersion", "Purpose", "StaffingVacancyId", "VacancyCampaignId", "ChargeSequence",
				"Entries", "Policy", "TakenOn", "TakenByUserId", "Hash" };
			var returning = IsPostgres ? $" RETURNING {Col("CallbackListSnapshotId")}" : string.Empty;
			var output = IsPostgres ? string.Empty : $" OUTPUT INSERTED.{Col("CallbackListSnapshotId")}";
			snapshot.CallbackListSnapshotId = await ScalarAsync<int>(
				$"INSERT INTO {Tbl("CallbackListSnapshots")} ({Cols(columns)}){output} VALUES ({string.Join(", ", columns.Select(c => P + c))}){returning}",
				parameters, cancellationToken);
			return snapshot;
		}

		public Task<CallbackListSnapshot> GetByIdForDepartmentAsync(int departmentId, int callbackListSnapshotId) =>
			QueryFirstOrDefaultAsync<CallbackListSnapshot>(
				$"SELECT * FROM {Tbl("CallbackListSnapshots")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListSnapshotId")} = {P}Id",
				new { DepartmentId = departmentId, Id = callbackListSnapshotId });

		public async Task<List<CallbackListSnapshot>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			(await QueryAsync<CallbackListSnapshot>(
				$"SELECT * FROM {Tbl("CallbackListSnapshots")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id " +
				$"ORDER BY {Col("CallbackListSnapshotId")}",
				new { DepartmentId = departmentId, Id = staffingVacancyId })).ToList();

		public async Task<List<CallbackListSnapshot>> GetForListAsync(int departmentId, int callbackListId, int take) =>
			(await QueryAsync<CallbackListSnapshot>(
				$"SELECT * FROM {Tbl("CallbackListSnapshots")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallbackListId")} = {P}Id " +
				$"ORDER BY {Col("CallbackListSnapshotId")} DESC {Paging()}",
				new { DepartmentId = departmentId, Id = callbackListId, Skip = 0, Take = Math.Max(1, Math.Min(500, take)) })).ToList();
	}

	/// <summary>Ranks and members' ranks (read-only; ranks are managed elsewhere).</summary>
	public class RankWeightsRepository : RmsRepositoryBase<Rank>, IRankWeightsRepository
	{
		public RankWeightsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<RankWeight>> GetRanksAsync(int departmentId) =>
			(await QueryAsync<RankWeight>(
				$"SELECT {Col("RankId")} AS {Col("RankId")}, {Col("Name")} AS {Col("Name")}, {Col("SortWeight")} AS {Col("SortWeight")} FROM {Tbl("Ranks")} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("SortWeight")}, {Col("Name")}",
				new { DepartmentId = departmentId })).ToList();

		public async Task<Dictionary<string, int>> GetMemberRanksAsync(int departmentId)
		{
			// A removed membership keeps its rank and a rejoin can be a new membership: only live memberships say what rank a member holds.
			var rows = await QueryAsync<MemberRankRow>(
				$"SELECT {Col("UserId")} AS {Col("UserId")}, {Col("RankId")} AS {Col("RankId")} FROM {Tbl("DepartmentMembers")} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IsDeleted")} = {P}NotDeleted AND {Col("RankId")} IS NOT NULL " +
				$"ORDER BY {Col("DepartmentMemberId")}",
				new { DepartmentId = departmentId, NotDeleted = false });
			var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var row in rows)
				if (!string.IsNullOrWhiteSpace(row.UserId) && row.RankId.HasValue)
					map[row.UserId] = row.RankId.Value;
			return map;
		}

		private sealed class MemberRankRow
		{
			public string UserId { get; set; }

			public int? RankId { get; set; }
		}
	}
}
