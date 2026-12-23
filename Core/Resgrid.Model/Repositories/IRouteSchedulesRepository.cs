using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	public interface IRouteSchedulesRepository : IRepository<RouteSchedule>
	{
		Task<IEnumerable<RouteSchedule>> GetSchedulesByRoutePlanIdAsync(string routePlanId);

		/// <summary>The schedules of every plan of the department that is not deleted.</summary>
		Task<IEnumerable<RouteSchedule>> GetSchedulesByDepartmentIdAsync(int departmentId);
		Task<IEnumerable<RouteSchedule>> GetActiveSchedulesDueAsync(DateTime asOfDate);
	}
}
