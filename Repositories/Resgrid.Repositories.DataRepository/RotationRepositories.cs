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
	// Shifts SM3 rotations, relief and positions (shifts plan SM3). No foreign keys; rows go with the department (UnlinkedDepartmentCleanup).

	public class RotationPatternsRepository : RmsRepositoryBase<RotationPattern>, IRotationPatternsRepository
	{
		public RotationPatternsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<RotationPattern>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<RotationPattern>(
				$"SELECT * FROM {Tbl("RotationPatterns")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IsDeleted")} = {P}No ORDER BY {Col("Name")}, {Col("RotationPatternId")}",
				new { DepartmentId = departmentId, No = false })).ToList();

		public Task<RotationPattern> GetByIdForDepartmentAsync(int departmentId, int rotationPatternId) =>
			QueryFirstOrDefaultAsync<RotationPattern>(
				$"SELECT * FROM {Tbl("RotationPatterns")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RotationPatternId")} = {P}Id",
				new { DepartmentId = departmentId, Id = rotationPatternId });
	}

	public class ShiftRotationsRepository : RmsRepositoryBase<ShiftRotation>, IShiftRotationsRepository
	{
		public ShiftRotationsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftRotation>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<ShiftRotation>(
				$"SELECT * FROM {Tbl("ShiftRotations")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("ShiftRotationId")}",
				new { DepartmentId = departmentId })).ToList();

		public Task<ShiftRotation> GetForShiftAsync(int departmentId, int shiftId) =>
			QueryFirstOrDefaultAsync<ShiftRotation>(
				$"SELECT * FROM {Tbl("ShiftRotations")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftId")} = {P}ShiftId",
				new { DepartmentId = departmentId, ShiftId = shiftId });

		public async Task<List<ShiftRotation>> GetForPatternAsync(int departmentId, int rotationPatternId) =>
			(await QueryAsync<ShiftRotation>(
				$"SELECT * FROM {Tbl("ShiftRotations")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RotationPatternId")} = {P}PatternId ORDER BY {Col("ShiftRotationId")}",
				new { DepartmentId = departmentId, PatternId = rotationPatternId })).ToList();

		public async Task<List<ShiftRotation>> GetActiveAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<ShiftRotation>(
				$"SELECT * FROM {Tbl("ShiftRotations")} WHERE {Col("IsActive")} = {P}Yes ORDER BY {Col("DepartmentId")}, {Col("ShiftRotationId")}",
				new { Yes = true }, cancellationToken)).ToList();

		public async Task<bool> UpdateGenerationProgressAsync(ShiftRotation binding, DateTime generatedThrough, int patternVersion, CancellationToken cancellationToken = default)
		{
			if (binding == null || binding.ShiftRotationId <= 0)
				return false;

			// Progress only, and only onto the binding that was applied: the whole-row update would put back a stale IsActive, crew or anchor
			// over a manager's edit made while the run was working (CR043). A null code compares as '' (no untyped null parameter on PG).
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", binding.DepartmentId);
			parameters.Add("Id", binding.ShiftRotationId);
			parameters.Add("Through", DatabaseTimestamp(generatedThrough.Date), System.Data.DbType.DateTime2);
			parameters.Add("Version", patternVersion);
			parameters.Add("Yes", true);
			parameters.Add("PatternId", binding.RotationPatternId);
			parameters.Add("Crew", binding.Crew ?? string.Empty);
			parameters.Add("Code", binding.ShiftCode ?? string.Empty);
			parameters.Add("Anchor", DatabaseTimestamp(binding.AnchorDate), System.Data.DbType.DateTime2);
			parameters.Add("DaysAhead", binding.GenerateDaysAhead);
			return await ExecuteAsync(
				$"UPDATE {Tbl("ShiftRotations")} SET {Col("GeneratedThrough")} = {P}Through, {Col("PatternVersion")} = {P}Version " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftRotationId")} = {P}Id AND {Col("IsActive")} = {P}Yes " +
				$"AND {Col("RotationPatternId")} = {P}PatternId AND {Col("Crew")} = {P}Crew AND COALESCE({Col("ShiftCode")}, '') = {P}Code " +
				$"AND {Col("AnchorDate")} = {P}Anchor AND {Col("GenerateDaysAhead")} = {P}DaysAhead",
				parameters, cancellationToken) > 0;
		}
	}

	public class ShiftDayExceptionsRepository : RmsRepositoryBase<ShiftDayException>, IShiftDayExceptionsRepository
	{
		public ShiftDayExceptionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftDayException>> GetForShiftAsync(int departmentId, int shiftId, DateTime fromLocal, DateTime toLocal)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("ShiftId", shiftId);
			parameters.Add("From", DatabaseTimestamp(fromLocal.Date), System.Data.DbType.DateTime2);
			parameters.Add("To", DatabaseTimestamp(toLocal.Date), System.Data.DbType.DateTime2);
			return (await QueryAsync<ShiftDayException>(
				$"SELECT * FROM {Tbl("ShiftDayExceptions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftId")} = {P}ShiftId " +
				$"AND (({Col("Day")} >= {P}From AND {Col("Day")} <= {P}To) OR ({Col("MovedToDay")} >= {P}From AND {Col("MovedToDay")} <= {P}To)) " +
				$"ORDER BY {Col("Day")}, {Col("ShiftDayExceptionId")}",
				parameters)).ToList();
		}

		public Task<ShiftDayException> GetByIdForDepartmentAsync(int departmentId, int shiftDayExceptionId) =>
			QueryFirstOrDefaultAsync<ShiftDayException>(
				$"SELECT * FROM {Tbl("ShiftDayExceptions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftDayExceptionId")} = {P}Id",
				new { DepartmentId = departmentId, Id = shiftDayExceptionId });
	}

	public class ReliefRulesRepository : RmsRepositoryBase<ReliefRule>, IReliefRulesRepository
	{
		public ReliefRulesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ReliefRule>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<ReliefRule>(
				$"SELECT * FROM {Tbl("ReliefRules")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("ReliefRuleId")}",
				new { DepartmentId = departmentId })).ToList();

		public async Task<List<ReliefRule>> GetForShiftAsync(int departmentId, int shiftId) =>
			(await QueryAsync<ReliefRule>(
				$"SELECT * FROM {Tbl("ReliefRules")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftId")} = {P}ShiftId ORDER BY {Col("ReliefRuleId")}",
				new { DepartmentId = departmentId, ShiftId = shiftId })).ToList();

		public Task<ReliefRule> GetByIdForDepartmentAsync(int departmentId, int reliefRuleId) =>
			QueryFirstOrDefaultAsync<ReliefRule>(
				$"SELECT * FROM {Tbl("ReliefRules")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ReliefRuleId")} = {P}Id",
				new { DepartmentId = departmentId, Id = reliefRuleId });

		public async Task<List<ReliefRule>> GetActiveAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<ReliefRule>(
				$"SELECT * FROM {Tbl("ReliefRules")} WHERE {Col("IsActive")} = {P}Yes ORDER BY {Col("DepartmentId")}, {Col("ReliefRuleId")}",
				new { Yes = true }, cancellationToken)).ToList();

		public async Task<bool> UpdateAppliedThroughAsync(int departmentId, int reliefRuleId, DateTime appliedThroughLocal, CancellationToken cancellationToken = default)
		{
			// AppliedThrough only, and only while the rule is on: the whole-row update would turn a rule back on that a manager turned off
			// while the run was working (CR045).
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", reliefRuleId);
			parameters.Add("Through", DatabaseTimestamp(appliedThroughLocal.Date), System.Data.DbType.DateTime2);
			parameters.Add("Yes", true);
			return await ExecuteAsync(
				$"UPDATE {Tbl("ReliefRules")} SET {Col("AppliedThrough")} = {P}Through " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ReliefRuleId")} = {P}Id AND {Col("IsActive")} = {P}Yes",
				parameters, cancellationToken) > 0;
		}
	}

	public class ReliefRuleMembersRepository : RmsRepositoryBase<ReliefRuleMember>, IReliefRuleMembersRepository
	{
		public ReliefRuleMembersRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ReliefRuleMember>> GetForRuleAsync(int departmentId, int reliefRuleId) =>
			(await QueryAsync<ReliefRuleMember>(
				$"SELECT * FROM {Tbl("ReliefRuleMembers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ReliefRuleId")} = {P}RuleId ORDER BY {Col("ReliefGroup")}, {Col("ReliefRuleMemberId")}",
				new { DepartmentId = departmentId, RuleId = reliefRuleId })).ToList();

		public Task<int> DeleteForRuleAsync(int departmentId, int reliefRuleId, CancellationToken cancellationToken = default) =>
			RunAsync(c => c.ExecuteAsync(new Dapper.CommandDefinition(
				$"DELETE FROM {Tbl("ReliefRuleMembers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ReliefRuleId")} = {P}RuleId",
				new { DepartmentId = departmentId, RuleId = reliefRuleId }, UnitOfWork.Transaction, cancellationToken: cancellationToken)), cancellationToken);
	}

	public class ShiftReliefDaysRepository : RmsRepositoryBase<ShiftReliefDay>, IShiftReliefDaysRepository
	{
		public ShiftReliefDaysRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftReliefDay>> GetForRuleAsync(int departmentId, int reliefRuleId, DateTime fromLocal, DateTime toLocal)
		{
			var parameters = Range(departmentId, fromLocal, toLocal);
			parameters.Add("RuleId", reliefRuleId);
			return (await QueryAsync<ShiftReliefDay>(
				$"SELECT * FROM {Tbl("ShiftReliefDays")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ReliefRuleId")} = {P}RuleId " +
				$"AND {Col("Day")} >= {P}From AND {Col("Day")} <= {P}To ORDER BY {Col("Day")}, {Col("ShiftReliefDayId")}",
				parameters)).ToList();
		}

		public async Task<List<ShiftReliefDay>> GetForDepartmentAsync(int departmentId, DateTime fromLocal, DateTime toLocal) =>
			(await QueryAsync<ShiftReliefDay>(
				$"SELECT * FROM {Tbl("ShiftReliefDays")} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("Day")} >= {P}From AND {Col("Day")} <= {P}To ORDER BY {Col("Day")}, {Col("ShiftReliefDayId")}",
				Range(departmentId, fromLocal, toLocal))).ToList();

		public Task<ShiftReliefDay> GetByIdForDepartmentAsync(int departmentId, int shiftReliefDayId) =>
			QueryFirstOrDefaultAsync<ShiftReliefDay>(
				$"SELECT * FROM {Tbl("ShiftReliefDays")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftReliefDayId")} = {P}Id",
				new { DepartmentId = departmentId, Id = shiftReliefDayId });

		private static DynamicParameters Range(int departmentId, DateTime fromLocal, DateTime toLocal)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("From", DatabaseTimestamp(fromLocal.Date), System.Data.DbType.DateTime2);
			parameters.Add("To", DatabaseTimestamp(toLocal.Date), System.Data.DbType.DateTime2);
			return parameters;
		}
	}

	public class ShiftSeatOverridesRepository : RmsRepositoryBase<ShiftSeatOverride>, IShiftSeatOverridesRepository
	{
		public ShiftSeatOverridesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftSeatOverride>> GetForDaysAsync(int departmentId, IReadOnlyCollection<int> ids)
		{
			var rows = new List<ShiftSeatOverride>();
			foreach (var chunk in ids.Distinct().Chunk(1000))
				rows.AddRange(await QueryAsync<ShiftSeatOverride>(
					$"SELECT * FROM {Tbl("ShiftSeatOverrides")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("ShiftDayId", "Ids")} " +
					$"ORDER BY {Col("ShiftPositionId")}, {Col("ShiftSeatOverrideId")}",
					new { DepartmentId = departmentId, Ids = chunk }));
			return rows;
		}

		public async Task<List<ShiftSeatOverride>> GetForDayAsync(int departmentId, int shiftDayId) =>
			(await QueryAsync<ShiftSeatOverride>(
				$"SELECT * FROM {Tbl("ShiftSeatOverrides")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftDayId")} = {P}DayId " +
				$"ORDER BY {Col("ShiftPositionId")}, {Col("ShiftSeatOverrideId")}",
				new { DepartmentId = departmentId, DayId = shiftDayId })).ToList();

		public Task<ShiftSeatOverride> GetByIdForDepartmentAsync(int departmentId, int shiftSeatOverrideId) =>
			QueryFirstOrDefaultAsync<ShiftSeatOverride>(
				$"SELECT * FROM {Tbl("ShiftSeatOverrides")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftSeatOverrideId")} = {P}Id",
				new { DepartmentId = departmentId, Id = shiftSeatOverrideId });
	}

	public class ShiftPositionsRepository : RmsRepositoryBase<ShiftPosition>, IShiftPositionsRepository
	{
		public ShiftPositionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftPosition>> GetForShiftsAsync(int departmentId, IReadOnlyCollection<int> ids)
		{
			var rows = new List<ShiftPosition>();
			foreach (var chunk in ids.Distinct().Chunk(1000))
				rows.AddRange(await QueryAsync<ShiftPosition>(
					$"SELECT * FROM {Tbl("ShiftPositions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("ShiftId", "Ids")} AND {Col("IsDeleted")} = {P}No " +
					$"ORDER BY {Col("SortOrder")}, {Col("ShiftPositionId")}",
					new { DepartmentId = departmentId, Ids = chunk, No = false }));
			return rows;
		}

		public async Task<List<ShiftPosition>> GetForShiftAsync(int departmentId, int shiftId) =>
			(await QueryAsync<ShiftPosition>(
				$"SELECT * FROM {Tbl("ShiftPositions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftId")} = {P}ShiftId AND {Col("IsDeleted")} = {P}No " +
				$"ORDER BY {Col("SortOrder")}, {Col("ShiftPositionId")}",
				new { DepartmentId = departmentId, ShiftId = shiftId, No = false })).ToList();

		public async Task<List<ShiftPosition>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<ShiftPosition>(
				$"SELECT * FROM {Tbl("ShiftPositions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IsDeleted")} = {P}No " +
				$"ORDER BY {Col("ShiftId")}, {Col("SortOrder")}, {Col("ShiftPositionId")}",
				new { DepartmentId = departmentId, No = false })).ToList();

		public Task<ShiftPosition> GetByIdForDepartmentAsync(int departmentId, int shiftPositionId) =>
			QueryFirstOrDefaultAsync<ShiftPosition>(
				$"SELECT * FROM {Tbl("ShiftPositions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftPositionId")} = {P}Id",
				new { DepartmentId = departmentId, Id = shiftPositionId });
	}

	public class PersonnelRoleCoveragesRepository : RmsRepositoryBase<PersonnelRoleCoverage>, IPersonnelRoleCoveragesRepository
	{
		public PersonnelRoleCoveragesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<PersonnelRoleCoverage>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<PersonnelRoleCoverage>(
				$"SELECT * FROM {Tbl("PersonnelRoleCoverages")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("RoleId")}, {Col("CoversRoleId")}",
				new { DepartmentId = departmentId })).ToList();

		public Task<PersonnelRoleCoverage> GetByIdForDepartmentAsync(int departmentId, int personnelRoleCoverageId) =>
			QueryFirstOrDefaultAsync<PersonnelRoleCoverage>(
				$"SELECT * FROM {Tbl("PersonnelRoleCoverages")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("PersonnelRoleCoverageId")} = {P}Id",
				new { DepartmentId = departmentId, Id = personnelRoleCoverageId });
	}
}
