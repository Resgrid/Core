using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IPrivateVoiceConferenceService
{
	Task<PrivateVoiceConference> StartAsync(DispatcherQueueItem item, string dispatcherId, string dispatcherLeg, CancellationToken token);
	Task<bool> CanJoinCallerAsync(string itemId, string callSid, string challenge, CancellationToken token);
	Task ObserveAsync(string itemId, string challenge, string conferenceSid, string leg, string kind, CancellationToken token);
	Task<bool> CanJoinReplacementAsync(string itemId, string invitation, string leg, bool accepted, CancellationToken token);
	Task CancelLegAsync(string itemId, string invitation, string leg, CancellationToken token);
	Task<PrivateVoiceHandoffStatus> StatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token);
	Task<bool> InviteAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token);
	Task<bool> ConfirmAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token);
	Task<bool> CancelAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token);
	Task<bool> TryBeginReporterFallbackAsync(string itemId, string bridge, string callSid, CancellationToken token);

	Task<int> ReconcileAsync(CancellationToken token);
}
