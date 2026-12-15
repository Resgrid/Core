using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace Resgrid.Model.Services;

public interface IHostedDispatchVoiceIntakeService
{
	Task<HostedVoiceIntakeReceipt> OfferAsync(HostedVoiceLeg leg, string language, CancellationToken cancellationToken,
		bool guidedMediaAvailable = true, PrivateDispatchSiteRoute site = null);
	Task<HostedVoiceIntakeReceipt> OfferOverflowAsync(HostedVoiceLeg leg, string itemId, CancellationToken cancellationToken,
		bool guidedMediaAvailable = true);
	Task<HostedVoiceIntakeReceipt> ReadAsync(HostedVoiceLeg leg, CancellationToken cancellationToken);
	Task<PrivateDispatchSiteRoute> ReadSiteAsync(int departmentId, string callSid, CancellationToken cancellationToken);
	Task<HostedVoiceIntakeReceipt> ConfirmAsync(HostedVoiceLeg leg, string challenge, string digit, CancellationToken cancellationToken);
	Task<HostedVoiceIntakeReceipt> ChooseAsync(HostedVoiceLeg leg, string challenge, string digit, CancellationToken cancellationToken);
	Task<HostedVoiceIntakeReceipt> RetryKeypadAsync(HostedVoiceLeg leg, string challenge, string digit, CancellationToken cancellationToken);
	Task<HostedVoiceIntakeReceipt> AdvanceAsync(HostedVoiceLeg leg, string challenge, CancellationToken cancellationToken);
	Task<HostedVoiceStreamGrant> ClaimAsync(int departmentId, string accountSid, string callSid, string streamSid, string challenge, CancellationToken cancellationToken);
	Task<bool> MayProcessAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken);
	Task<HostedVoiceIntakeReceipt> CaptureAsync(HostedVoiceIntakeReceipt receipt, string original, byte[] audio, CancellationToken cancellationToken);
	Task<bool> SaveTranslationAsync(HostedVoiceIntakeReceipt capture, string translation, CancellationToken cancellationToken);
	Task<bool> ResolveQuestionAsync(HostedVoiceIntakeReceipt receipt, string outcome, CancellationToken cancellationToken);
	Task<HostedVoiceReadbackPreparation> BeginReadbackAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken);
	Task<HostedVoiceIntakeReceipt> SaveReadbackAsync(HostedVoiceIntakeReceipt receipt, byte[] audio, CancellationToken cancellationToken);
	Task<HostedVoiceIntakeReceipt> ConfirmAnswerAsync(HostedVoiceIntakeReceipt receipt, string digit, CancellationToken cancellationToken);
	Task<byte[]> ReadReadbackAudioAsync(int departmentId, string callSid, string challenge, CancellationToken cancellationToken);
	Task<bool> StopAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken);
	Task<bool> CompleteGuidedAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken);
	Task<int?> EnsureGuidedReportAsync(HostedVoiceIntakeReceipt receipt, CancellationToken cancellationToken);
	Task<DateTime?> ReadCarrierWithdrawalAsync(int departmentId, string callSid, int consentRevision, CancellationToken token);
	Task<int?> RecoverCarrierReportAsync(int departmentId, string accountSid, string callSid, int consentRevision, CancellationToken token);
	Task<int> RecoverGuidedReportsAsync(DateTime nowUtc, CancellationToken cancellationToken);
	Task<HostedGuidedReportRoute> ReadGuidedReportRouteAsync(Call call, CancellationToken cancellationToken);
	Task<bool> RestoreReportLinkAsync(Call call, string sender, string channelAddress, CancellationToken token);
	Task LinkCallAsync(HostedVoiceIntakeReceipt receipt, int callId, CancellationToken cancellationToken);
	Task LinkDeskCallAsync(DispatcherQueueItem item, CancellationToken cancellationToken);
	Task<HostedDeskVoiceReport> ReadDeskReportAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken);
	Task<HostedDeskVoiceReport> ReadDeskReportAsync(HostedDispatchLanguageApprovalActor actor, string itemId, bool acknowledgedNotice, CancellationToken cancellationToken) =>
		ReadDeskReportAsync(actor, itemId, cancellationToken);
	Task<bool> HasCallEvidenceAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken cancellationToken);
	Task<IReadOnlyList<HostedVoiceIntakeReceipt>> ReviewCallAsync(HostedDispatchLanguageApprovalActor actor, int callId,
		CancellationToken cancellationToken);
}
