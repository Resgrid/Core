using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public sealed record HostedDispatchSmsCaseLink(int SourceCallId, int TargetCallId, string SourceThreadId, string ProviderMessageId,
	string Original, DateTimeOffset RecordedOnUtc, string ConfirmedBy, string Reason, DateTimeOffset LinkedOnUtc, int Revision);

public interface IHostedDispatchSmsConsentService
{
	Task<HostedSmsEvidencePage> ReviewCallAsync(HostedDispatchLanguageApprovalActor actor, int callId, string threadId,
		string afterKey, int afterRevision, bool export, CancellationToken token);
	Task<bool> LinkOriginalToCaseAsync(HostedDispatchLanguageApprovalActor actor, int sourceCallId, int targetCallId,
		string threadId, string sourceKey, string reason, bool reporterConfirmed, CancellationToken token);
	Task<HostedSmsLanguageState> GetAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken);
	Task<HostedDispatchLanguageApprovalPreview> ReviewAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale, CancellationToken cancellationToken);
	Task<bool> AcknowledgeAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string challenge, IReadOnlyList<string> keys, CancellationToken cancellationToken);
	Task<bool> RequestReporterAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken);
	Task<bool> OriginalOnlyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken);

	/// <summary>Receives the verified carrier original after the ordinary intake note and its message link have been saved.</summary>
	Task<bool> RecordCarrierOptOutAsync(IntakeConversation thread, CancellationToken token);
	Task RecordInboundAsync(IntakeConversation thread, IntakeConversationMessage message, string original, CancellationToken cancellationToken);

	Task<HostedSmsTranslation> TranslateAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string messageId, string target,
		Func<HostedSmsTranslationRequest, CancellationToken, Task<string>> translate, CancellationToken cancellationToken);
	Task<HostedSmsReplyPreview> PreviewReplyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string text,
		Func<HostedSmsTranslationRequest, CancellationToken, Task<string>> translate, CancellationToken cancellationToken);
	Task<HostedSmsReplyResult> ReplyStatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string id, CancellationToken cancellationToken);
	Task<HostedSmsReplyResult> SendReplyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string id, CancellationToken cancellationToken);
	Task<bool> RequiresReviewedSendAsync(int departmentId, string conversationId, CancellationToken cancellationToken = default);
}

/// <summary>Sends a reviewed notice through the same ownership, opt-out and delivery path as the existing intake thread.</summary>
public interface IHostedDispatchSmsTransport
{
	Task<IntakeConversationMessage> SendLanguageNoticeAsync(IntakeConversation thread, string operatorId, string text);
	Task<IntakeConversationMessage> SendReviewedReplyAsync(IntakeConversation thread, string operatorId, string text, Uri statusCallback, Func<Task<bool>> permitted);
}
