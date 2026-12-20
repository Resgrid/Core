using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Driving directions for a call printed at a station. The browser export page draws them with script; a printout is
	/// rendered with no scripts and no network, so they are worked out on the server through the department's routing provider.
	/// </summary>
	public interface ICallPrintDirectionsService
	{
		/// <summary>
		/// Directions from the station to the call, or null when there are none to print: either end has no position, the call's
		/// position is still encrypted, only a straight-line estimate is available, or routing failed or took too long.
		/// Never throws for a routing problem: the printout goes out without directions instead.
		/// </summary>
		Task<PrintedDirections> GetStationDirectionsAsync(Call call, DepartmentGroup station, Department department, CancellationToken cancellationToken = default);
	}
}
