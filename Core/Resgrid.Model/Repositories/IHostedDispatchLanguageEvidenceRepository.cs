using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories;

public interface IHostedDispatchLanguageEvidenceRepository
{
	Task<HostedDispatchLanguageEvidenceRow> LatestAsync(int departmentId, string subjectKey, CancellationToken cancellationToken);
	Task<IReadOnlyList<HostedDispatchLanguageEvidenceRow>> ReadAsync(int departmentId, string subjectKey, int limit, CancellationToken cancellationToken);

	/// <summary>Appends exactly one next revision and optionally requires an unchanged department approval.</summary>
	Task<bool> TryAppendAsync(HostedDispatchLanguageEvidenceRow row, int? approvalRevision, CancellationToken cancellationToken);
}
