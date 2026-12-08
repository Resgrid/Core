using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// ShiftTemplates (M0455): saved day rosters and shift definitions, ids-only JSON payloads. No foreign keys; rows go with the department
	/// (UnlinkedDepartmentCleanup). Soft delete: the service sets IsDeleted, nothing here deletes a row.
	/// </summary>
	public class ShiftTemplatesRepository : RmsRepositoryBase<ShiftTemplate>, IShiftTemplatesRepository
	{
		public ShiftTemplatesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftTemplate>> GetForDepartmentAsync(int departmentId, int? kind, bool includeDeleted = false)
		{
			var sql = $"SELECT * FROM {Tbl("ShiftTemplates")} WHERE {Col("DepartmentId")} = {P}DepartmentId";
			if (kind.HasValue)
				sql += $" AND {Col("Kind")} = {P}Kind";
			if (!includeDeleted)
				sql += $" AND {Col("IsDeleted")} = {P}IsDeleted";
			sql += $" ORDER BY {Col("UpdatedOnUtc")} DESC, {Col("ShiftTemplateId")} DESC";

			return (await QueryAsync<ShiftTemplate>(sql, new { DepartmentId = departmentId, Kind = kind ?? 0, IsDeleted = false })).ToList();
		}

		public Task<ShiftTemplate> GetByIdForDepartmentAsync(int departmentId, int shiftTemplateId) =>
			QueryFirstOrDefaultAsync<ShiftTemplate>(
				$"SELECT * FROM {Tbl("ShiftTemplates")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ShiftTemplateId")} = {P}Id",
				new { DepartmentId = departmentId, Id = shiftTemplateId });
	}
}
