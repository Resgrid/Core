using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	public interface IRouteStopsRepository : IRepository<RouteStop>
	{
		Task<IEnumerable<RouteStop>> GetStopsByRoutePlanIdAsync(string routePlanId);
		Task<IEnumerable<RouteStop>> GetStopsByCallIdAsync(int callId);

		/// <summary>The number of stops of each of the department's plans, deleted plans and stops left out.</summary>
		Task<IEnumerable<(string RoutePlanId, int Stops)>> GetStopCountsByDepartmentIdAsync(int departmentId);
		Task<IEnumerable<RouteStop>> GetStopsByContactIdAsync(string contactId);
	}
}
