using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IHostedDispatchVoiceProfileService
{
	Task<HostedVoiceProfileEditor> ReadAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken cancellationToken);
	Task<bool> SaveAsync(HostedDispatchLanguageApprovalActor actor, int revision, HostedVoiceProfile[] profiles, CancellationToken cancellationToken);
	Task<bool> RestoreAsync(HostedDispatchLanguageApprovalActor actor, int revision, CancellationToken cancellationToken);
	Task<bool> PublishAsync(HostedDispatchLanguageApprovalActor actor, int revision, CancellationToken cancellationToken);
	Task<HostedVoiceProfile[]> ReadPublishedAsync(int departmentId, string numberId, CancellationToken cancellationToken);
}
