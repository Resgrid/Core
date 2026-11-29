using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>What the Workforce Pro gate last saw of each department's add-on (M0423): one row per department, for the dunning grace.</summary>
	public interface IWorkforceProAddonStatesRepository : IRepository<WorkforceProAddonState>
	{
		Task<WorkforceProAddonState> GetForDepartmentAsync(int departmentId);

		/// <summary>Inserts or replaces the department's row (one per department; a concurrent insert falls back to an update).</summary>
		Task SaveForDepartmentAsync(WorkforceProAddonState state, CancellationToken cancellationToken = default);

		/// <summary>Departments that have a state row, after <paramref name="afterDepartmentId"/> in id order (the sweep's F15 list).</summary>
		Task<System.Collections.Generic.List<int>> DepartmentIdsAsync(int afterDepartmentId, int take = 500);

		/// <summary>Sets LastNotifiedState only when it still equals <paramref name="expected"/> (null matches null). False when another
		/// sweep got there first, so the transition is announced once.</summary>
		Task<bool> TrySetLastNotifiedStateAsync(int departmentId, int? expected, int state);
	}
}
