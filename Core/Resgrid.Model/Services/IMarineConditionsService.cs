using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Marine conditions per station group (lifeguard use case G5): water temperature, waves and wind from an NDBC buoy, tides from a CO-OPS
	/// station, rip current risk and surf from the NWS surf zone forecast. Read by the staff page, the public conditions page (when the
	/// board shows marine data) and the daily log prefill. Sources are set by department admins; the data is public NOAA data.
	/// </summary>
	public interface IMarineConditionsService
	{
		/// <summary>Every station group of the department with its sources (blank when none set).</summary>
		Task<List<MarineSourceSetup>> GetSourceSetupAsync(int departmentId);

		/// <summary>The department's sources (rows with at least one source).</summary>
		Task<List<MarineConditionSource>> GetSourcesAsync(int departmentId, bool bypassCache = false);

		/// <summary>
		/// Saves the sources of the listed station groups (a blank row removes the group's sources). Throws
		/// <see cref="MarineConditionsException"/> for an id of the wrong shape or a station group not in the department.
		/// </summary>
		Task SaveSourcesAsync(int departmentId, string userId, IReadOnlyList<MarineSourceInput> inputs, CancellationToken cancellationToken = default);

		/// <summary>Nearest NDBC and CO-OPS stations and the forecast office's surf zone segments for a station group with coordinates.</summary>
		Task<MarineSourceSuggestions> SuggestAsync(int departmentId, int departmentGroupId, CancellationToken cancellationToken = default);

		/// <summary>Conditions for every station group with sources (or only <paramref name="departmentGroupIds"/>), in station name order.</summary>
		Task<List<MarineConditionsLocation>> GetConditionsAsync(int departmentId, IReadOnlyCollection<int> departmentGroupIds = null, CancellationToken cancellationToken = default);

		/// <summary>Values a daily log for the station group can start from; null when the group has no buoy or tide station of the department.</summary>
		Task<MarineConditionsPrefill> GetPrefillAsync(int departmentId, int departmentGroupId, CancellationToken cancellationToken = default);

		/// <summary>Whether the menu shows Marine conditions: the department has sources, or the user is a department admin of a lifeguard department.</summary>
		Task<bool> ShowInMenuAsync(int departmentId, bool departmentAdmin);
	}
}
