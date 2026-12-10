using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	public interface IDispatcherLanguageProfilesRepository
	{
		Task<IReadOnlyDictionary<string, DispatcherLanguageProfile>> GetForDepartmentAsync(int departmentId, CancellationToken cancellationToken = default);
		Task<bool> TryAppendAsync(int departmentId, int membershipId, DispatcherLanguageProfile revision, CancellationToken cancellationToken = default);
		Task<IReadOnlyList<DispatcherShiftLanguageOverride>> GetShiftOverridesAsync(int departmentId, IReadOnlyCollection<int> shiftDays, CancellationToken token);
		Task<bool> TryAppendShiftOverrideAsync(int departmentId, int membershipId, DispatcherShiftLanguageOverride revision, CancellationToken token);
	}
}
