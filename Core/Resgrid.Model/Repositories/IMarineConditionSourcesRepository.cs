using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>Marine data sources per station group (lifeguard use case G5, M0436).</summary>
	public interface IMarineConditionSourcesRepository : IRepository<MarineConditionSource>
	{
		Task<List<MarineConditionSource>> GetForDepartmentAsync(int departmentId);
	}
}
