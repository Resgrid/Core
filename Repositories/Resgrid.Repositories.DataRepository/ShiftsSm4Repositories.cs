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
	// Shifts SM4 availability, labor classes, segment adjustments, labor rules and coverage alerts (shifts plan SM4). No foreign keys; rows
	// go with the department (UnlinkedDepartmentCleanup).

	public class MemberAvailabilitiesRepository : RmsRepositoryBase<MemberAvailability>, IMemberAvailabilitiesRepository
	{
		public MemberAvailabilitiesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<MemberAvailability>> GetForUserAsync(int departmentId, string userId) =>
			(await QueryAsync<MemberAvailability>(
				$"SELECT * FROM {Tbl("MemberAvailabilities")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"AND {Col("IsDeleted")} = {P}No ORDER BY {Col("MemberAvailabilityId")}",
				new { DepartmentId = departmentId, UserId = userId, No = false })).ToList();

		public async Task<List<MemberAvailability>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("No", false);
			parameters.Add("Zero", 0);
			parameters.Add("From", DatabaseTimestamp(fromUtc), System.Data.DbType.DateTime2);
			parameters.Add("To", DatabaseTimestamp(toUtc), System.Data.DbType.DateTime2);
			// An instant (from == to) is inside a window that starts at it (AvailabilityExpander.Overlaps); a range keeps the strict overlap.
			var startsBefore = fromUtc >= toUtc ? $"{Col("StartsOnUtc")} <= {P}From" : $"{Col("StartsOnUtc")} < {P}To";
			return (await QueryAsync<MemberAvailability>(
				$"SELECT * FROM {Tbl("MemberAvailabilities")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IsDeleted")} = {P}No " +
				$"AND ({Col("DaysOfWeek")} <> {P}Zero OR ({startsBefore} AND {Col("EndsOnUtc")} > {P}From)) " +
				$"ORDER BY {Col("UserId")}, {Col("MemberAvailabilityId")}",
				parameters)).ToList();
		}

		public Task<MemberAvailability> GetByIdForDepartmentAsync(int departmentId, int memberAvailabilityId) =>
			QueryFirstOrDefaultAsync<MemberAvailability>(
				$"SELECT * FROM {Tbl("MemberAvailabilities")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("MemberAvailabilityId")} = {P}Id",
				new { DepartmentId = departmentId, Id = memberAvailabilityId });

		public async Task<List<MemberAvailability>> GetWithStaffingLevelAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<MemberAvailability>(
				$"SELECT * FROM {Tbl("MemberAvailabilities")} WHERE {Col("StaffingLevel")} IS NOT NULL AND {Col("IsDeleted")} = {P}No " +
				$"ORDER BY {Col("DepartmentId")}, {Col("MemberAvailabilityId")}",
				new { No = false }, cancellationToken)).ToList();
	}

	public class MemberLaborClassesRepository : RmsRepositoryBase<MemberLaborClass>, IMemberLaborClassesRepository
	{
		public MemberLaborClassesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<MemberLaborClass>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<MemberLaborClass>(
				$"SELECT * FROM {Tbl("MemberLaborClasses")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("UserId")}, {Col("MemberLaborClassId")}",
				new { DepartmentId = departmentId })).ToList();

		public async Task<List<MemberLaborClass>> GetForUserAsync(int departmentId, string userId) =>
			(await QueryAsync<MemberLaborClass>(
				$"SELECT * FROM {Tbl("MemberLaborClasses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"ORDER BY {Col("MemberLaborClassId")}",
				new { DepartmentId = departmentId, UserId = userId })).ToList();

		public Task<MemberLaborClass> GetByIdForDepartmentAsync(int departmentId, int memberLaborClassId) =>
			QueryFirstOrDefaultAsync<MemberLaborClass>(
				$"SELECT * FROM {Tbl("MemberLaborClasses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("MemberLaborClassId")} = {P}Id",
				new { DepartmentId = departmentId, Id = memberLaborClassId });
	}

	public class ShiftSegmentAdjustmentsRepository : RmsRepositoryBase<ShiftSegmentAdjustment>, IShiftSegmentAdjustmentsRepository
	{
		public ShiftSegmentAdjustmentsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftSegmentAdjustment>> GetForShiftDaysAsync(int departmentId, IEnumerable<int> shiftDayIds)
		{
			var ids = InListValue(shiftDayIds?.Distinct());
			if (ids.Length == 0)
				return new List<ShiftSegmentAdjustment>();

			// A long roster range can carry thousands of days: SQL Server takes at most 2,100 parameters per statement.
			var result = new List<ShiftSegmentAdjustment>();
			foreach (var chunk in ids.Chunk(1000))
				result.AddRange(await QueryAsync<ShiftSegmentAdjustment>(
					$"SELECT * FROM {Tbl("ShiftSegmentAdjustments")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("ShiftDayId", "Ids")} " +
					$"AND {Col("IsDeleted")} = {P}No",
					new { DepartmentId = departmentId, Ids = chunk, No = false }));
			return result.OrderBy(x => x.ShiftDayId).ThenBy(x => x.ShiftSegmentAdjustmentId).ToList();
		}

		public async Task<List<ShiftSegmentAdjustment>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("No", false);
			parameters.Add("From", DatabaseTimestamp(fromUtc), System.Data.DbType.DateTime2);
			parameters.Add("To", DatabaseTimestamp(toUtc), System.Data.DbType.DateTime2);
			return (await QueryAsync<ShiftSegmentAdjustment>(
				$"SELECT * FROM {Tbl("ShiftSegmentAdjustments")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IsDeleted")} = {P}No " +
				$"AND {Col("StartsOnUtc")} < {P}To AND {Col("EndsOnUtc")} > {P}From ORDER BY {Col("StartsOnUtc")}, {Col("ShiftSegmentAdjustmentId")}",
				parameters)).ToList();
		}

		public Task<ShiftSegmentAdjustment> GetByIdForDepartmentAsync(int departmentId, int shiftSegmentAdjustmentId) =>
			QueryFirstOrDefaultAsync<ShiftSegmentAdjustment>(
				$"SELECT * FROM {Tbl("ShiftSegmentAdjustments")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftSegmentAdjustmentId")} = {P}Id",
				new { DepartmentId = departmentId, Id = shiftSegmentAdjustmentId });
	}

	public class LaborRuleSetsRepository : RmsRepositoryBase<LaborRuleSet>, ILaborRuleSetsRepository
	{
		public LaborRuleSetsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<LaborRuleSet>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<LaborRuleSet>(
				$"SELECT * FROM {Tbl("LaborRuleSets")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IsDeleted")} = {P}No ORDER BY {Col("Name")}, {Col("LaborRuleSetId")}",
				new { DepartmentId = departmentId, No = false })).ToList();

		public Task<LaborRuleSet> GetByIdForDepartmentAsync(int departmentId, int laborRuleSetId) =>
			QueryFirstOrDefaultAsync<LaborRuleSet>(
				$"SELECT * FROM {Tbl("LaborRuleSets")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LaborRuleSetId")} = {P}Id",
				new { DepartmentId = departmentId, Id = laborRuleSetId });

		public async Task<bool> TryActivateAsync(int departmentId, int laborRuleSetId, int expectedVersion, string userId, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", laborRuleSetId);
			parameters.Add("Expected", expectedVersion);
			parameters.Add("UserId", userId);
			parameters.Add("Yes", true);
			parameters.Add("No", false);
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			return await ExecuteAsync(
				$"UPDATE {Tbl("LaborRuleSets")} SET {Col("IsActive")} = {P}Yes, {Col("Version")} = {Col("Version")} + 1, {Col("UpdatedOn")} = {P}Now, " +
				$"{Col("UpdatedByUserId")} = {P}UserId WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LaborRuleSetId")} = {P}Id " +
				$"AND {Col("IsActive")} = {P}No AND {Col("IsDeleted")} = {P}No AND {Col("Version")} = {P}Expected",
				parameters, cancellationToken) == 1;
		}
	}

	public class LaborRulesRepository : RmsRepositoryBase<LaborRule>, ILaborRulesRepository
	{
		public LaborRulesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<LaborRule>> GetForSetAsync(int departmentId, int laborRuleSetId) =>
			(await QueryAsync<LaborRule>(
				$"SELECT * FROM {Tbl("LaborRules")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LaborRuleSetId")} = {P}SetId ORDER BY {Col("SortOrder")}, {Col("LaborRuleId")}",
				new { DepartmentId = departmentId, SetId = laborRuleSetId })).ToList();

		public async Task<List<LaborRule>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<LaborRule>(
				$"SELECT * FROM {Tbl("LaborRules")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("LaborRuleSetId")}, {Col("SortOrder")}, {Col("LaborRuleId")}",
				new { DepartmentId = departmentId })).ToList();

		public Task<LaborRule> GetByIdForDepartmentAsync(int departmentId, int laborRuleId) =>
			QueryFirstOrDefaultAsync<LaborRule>(
				$"SELECT * FROM {Tbl("LaborRules")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LaborRuleId")} = {P}Id",
				new { DepartmentId = departmentId, Id = laborRuleId });
	}

	public class LaborRuleOverridesRepository : RmsRepositoryBase<LaborRuleOverride>, ILaborRuleOverridesRepository
	{
		public LaborRuleOverridesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<LaborRuleOverride>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
			(await QueryAsync<LaborRuleOverride>(
				$"SELECT * FROM {Tbl("LaborRuleOverrides")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("OverriddenOn")} >= {P}From AND {Col("OverriddenOn")} <= {P}To " +
				$"ORDER BY {Col("OverriddenOn")} DESC, {Col("LaborRuleOverrideId")} DESC",
				Window(departmentId, fromUtc, toUtc))).ToList();

		public async Task<List<LaborRuleOverride>> GetForUserAsync(int departmentId, string userId) =>
			(await QueryAsync<LaborRuleOverride>(
				$"SELECT * FROM {Tbl("LaborRuleOverrides")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SubjectUserId")} = {CaseInsensitive("UserId")} " +
				$"ORDER BY {Col("OverriddenOn")} DESC, {Col("LaborRuleOverrideId")} DESC",
				new { DepartmentId = departmentId, UserId = userId })).ToList();

		public Task<int> CountForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
			ScalarAsync<int>(
				$"SELECT COUNT(*) FROM {Tbl("LaborRuleOverrides")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("OverriddenOn")} >= {P}From AND {Col("OverriddenOn")} <= {P}To",
				Window(departmentId, fromUtc, toUtc));

		// Shifts plan §12.3 rule 4: overrides are append-only. The reason is written once after the insert (SetReasonAsync); a correction is a
		// new row; rows go only with the department (UnlinkedDepartmentCleanup).
		public override Task<LaborRuleOverride> UpdateAsync(LaborRuleOverride entity, CancellationToken cancellationToken, bool firstLevelOnly = false) =>
			throw new InvalidOperationException("Labor rule overrides are append-only: record a correction as a new row.");

		public override Task<bool> DeleteAsync(LaborRuleOverride entity, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("Labor rule overrides are append-only: rows go only with the department.");

		public override Task<LaborRuleOverride> SaveOrUpdateAsync(LaborRuleOverride entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			if (entity != null && entity.LaborRuleOverrideId > 0)
				throw new InvalidOperationException("Labor rule overrides are append-only: record a correction as a new row.");
			return InsertAsync(entity, cancellationToken, firstLevelOnly);
		}

		public async Task<bool> SetReasonAsync(int departmentId, int laborRuleOverrideId, string reason, bool isProtected, int protectedCatalogVersion,
			CancellationToken cancellationToken = default) =>
			await ExecuteAsync(
				$"UPDATE {Tbl("LaborRuleOverrides")} SET {Col("Reason")} = {P}Reason, {Col("IsProtected")} = {P}IsProtected, {Col("ProtectedCatalogVersion")} = {P}Version " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LaborRuleOverrideId")} = {P}Id AND {Col("Reason")} IS NULL",
				new { DepartmentId = departmentId, Id = laborRuleOverrideId, Reason = reason, IsProtected = isProtected, Version = protectedCatalogVersion },
				cancellationToken) == 1;

		private static DynamicParameters Window(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("From", DatabaseTimestamp(fromUtc), System.Data.DbType.DateTime2);
			parameters.Add("To", DatabaseTimestamp(toUtc), System.Data.DbType.DateTime2);
			return parameters;
		}
	}

	public class LaborRuleOptOutsRepository : RmsRepositoryBase<LaborRuleOptOut>, ILaborRuleOptOutsRepository
	{
		public LaborRuleOptOutsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<LaborRuleOptOut>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<LaborRuleOptOut>(
				$"SELECT * FROM {Tbl("LaborRuleOptOuts")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("UserId")}, {Col("SignedOn")}, {Col("LaborRuleOptOutId")}",
				new { DepartmentId = departmentId })).ToList();

		public async Task<List<LaborRuleOptOut>> GetForUserAsync(int departmentId, string userId) =>
			(await QueryAsync<LaborRuleOptOut>(
				$"SELECT * FROM {Tbl("LaborRuleOptOuts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"ORDER BY {Col("SignedOn")}, {Col("LaborRuleOptOutId")}",
				new { DepartmentId = departmentId, UserId = userId })).ToList();

		public Task<LaborRuleOptOut> GetByIdForDepartmentAsync(int departmentId, int laborRuleOptOutId) =>
			QueryFirstOrDefaultAsync<LaborRuleOptOut>(
				$"SELECT * FROM {Tbl("LaborRuleOptOuts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("LaborRuleOptOutId")} = {P}Id",
				new { DepartmentId = departmentId, Id = laborRuleOptOutId });
	}

	public class ShiftCoverageAlertsRepository : RmsRepositoryBase<ShiftCoverageAlert>, IShiftCoverageAlertsRepository
	{
		public ShiftCoverageAlertsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftCoverageAlert>> GetForDaysAsync(int departmentId, DateTime fromLocal, DateTime toLocal) =>
			(await QueryAsync<ShiftCoverageAlert>(
				$"SELECT * FROM {Tbl("ShiftCoverageAlerts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Day")} >= {P}From AND {Col("Day")} <= {P}To " +
				$"ORDER BY {Col("StartsOnUtc")}, {Col("ShiftCoverageAlertId")}",
				Days(departmentId, fromLocal, toLocal))).ToList();

		public async Task<List<ShiftCoverageAlert>> GetOpenAsync(int departmentId, DateTime fromLocal, DateTime toLocal) =>
			(await QueryAsync<ShiftCoverageAlert>(
				$"SELECT * FROM {Tbl("ShiftCoverageAlerts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Day")} >= {P}From AND {Col("Day")} <= {P}To " +
				$"AND {Col("ResolvedOn")} IS NULL ORDER BY {Col("StartsOnUtc")}, {Col("ShiftCoverageAlertId")}",
				Days(departmentId, fromLocal, toLocal))).ToList();

		public Task<ShiftCoverageAlert> GetByFingerprintAsync(int departmentId, string fingerprint) =>
			QueryFirstOrDefaultAsync<ShiftCoverageAlert>(
				$"SELECT * FROM {Tbl("ShiftCoverageAlerts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Fingerprint")} = {P}Fingerprint",
				new { DepartmentId = departmentId, Fingerprint = fingerprint });

		public async Task<List<int>> GetDepartmentIdsWithShiftDaysAsync(DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("From", DatabaseTimestamp(DateTime.SpecifyKind(fromDate.Date, DateTimeKind.Unspecified)), System.Data.DbType.DateTime2);
			parameters.Add("To", DatabaseTimestamp(DateTime.SpecifyKind(toDate.Date.AddDays(1), DateTimeKind.Unspecified)), System.Data.DbType.DateTime2);
			return (await QueryAsync<int>(
				$"SELECT DISTINCT s.{Col("DepartmentId")} FROM {Tbl("ShiftDays")} d INNER JOIN {Tbl("Shifts")} s ON s.{Col("ShiftId")} = d.{Col("ShiftId")} " +
				$"WHERE d.{Col("Day")} >= {P}From AND d.{Col("Day")} < {P}To",
				parameters, cancellationToken)).OrderBy(x => x).ToList();
		}

		public async Task<List<int>> GetDepartmentIdsWithOpenAlertsAsync(DateTime fromDate, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("From", DatabaseTimestamp(fromDate.Date), System.Data.DbType.DateTime2);
			return (await QueryAsync<int>(
				$"SELECT DISTINCT {Col("DepartmentId")} FROM {Tbl("ShiftCoverageAlerts")} WHERE {Col("ResolvedOn")} IS NULL AND {Col("Day")} >= {P}From",
				parameters, cancellationToken)).OrderBy(x => x).ToList();
		}

		private static DynamicParameters Days(int departmentId, DateTime fromLocal, DateTime toLocal)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("From", DatabaseTimestamp(fromLocal.Date), System.Data.DbType.DateTime2);
			parameters.Add("To", DatabaseTimestamp(toLocal.Date), System.Data.DbType.DateTime2);
			return parameters;
		}
	}
}
