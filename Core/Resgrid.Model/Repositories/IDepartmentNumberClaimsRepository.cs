using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	public sealed record DepartmentNumberDispute(string NumberKey, string SourceTable, string OwnerId);

	public sealed record DepartmentNumberReconciliation(int Rows, int Unassigned, int DuplicateAssignments, int Reserved);

	public interface IDepartmentNumberClaimsRepository
	{
		Task<IReadOnlyList<DepartmentNumberDispute>> ListDisputesAsync(int departmentId, string family, CancellationToken cancellationToken);

		Task<DepartmentNumberReconciliation> ActivateAsync(int departmentId, string family, CancellationToken cancellationToken);

		Task<bool> AuthorizeCallRecoveryAsync(int departmentId, IReadOnlyList<CallNumberChange> changes, CancellationToken cancellationToken);

		Task<DepartmentNumberReconciliation> ReconcileAsync(int departmentId, string family, bool apply, CancellationToken cancellationToken);

		Task<int> ReserveCallChangesAsync(int departmentId, IReadOnlyList<CallNumberChange> changes, CancellationToken cancellationToken);

		Task<IReadOnlyList<string>> ReadOccupiedNumbersAsync(int departmentId, string family, CancellationToken cancellationToken);

		Task<bool> TryAuthorizeProtocolNumberCasingAsync(int departmentId, int protocolId, string number, CancellationToken cancellationToken);

		Task<bool> TryReserveAsync(int departmentId, string family, string number, CancellationToken cancellationToken = default);
	}
}
