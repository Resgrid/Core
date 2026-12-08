using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Model.ShiftWorkspace;

namespace Resgrid.Model.Repositories
{
	/// <summary>Saved day rosters and shift definitions (ShiftTemplates, M0455, shifts plan SM2 VS10). Department-scoped; soft-deleted.</summary>
	public interface IShiftTemplatesRepository : IRepository<ShiftTemplate>
	{
		/// <summary>The department's templates, newest change first; deleted ones only when asked. <paramref name="kind"/> null = every kind.</summary>
		Task<List<ShiftTemplate>> GetForDepartmentAsync(int departmentId, int? kind, bool includeDeleted = false);

		/// <summary>The template in the department (deleted included; the caller checks), or null.</summary>
		Task<ShiftTemplate> GetByIdForDepartmentAsync(int departmentId, int shiftTemplateId);
	}
}
