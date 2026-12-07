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

	public class ShiftPositionsRepository : RmsRepositoryBase<ShiftPosition>, IShiftPositionsRepository
	{
		public ShiftPositionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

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
