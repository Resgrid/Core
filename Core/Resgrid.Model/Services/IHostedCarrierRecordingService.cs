using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IHostedCarrierRecordingService
{
	Task StartAsync(HostedVoiceIntakeReceipt receipt, CancellationToken token);
	Task WithdrawAsync(HostedVoiceLeg reporter, string actor, CancellationToken token);
	Task<string> DeskStatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token);
	Task<bool> StopFromDeskAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token);
	Task ProcessAsync(string accountSid, DateTime now, CancellationToken token);
}
