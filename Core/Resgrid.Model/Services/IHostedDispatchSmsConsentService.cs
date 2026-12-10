using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IHostedDispatchSmsConsentService
{
	Task<HostedSmsLanguageState> GetAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken);
	Task<HostedDispatchLanguageApprovalPreview> ReviewAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale, CancellationToken cancellationToken);
	Task<bool> AcknowledgeAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string challenge, IReadOnlyList<string> keys, CancellationToken cancellationToken);
	Task<bool> RequestReporterAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken);
	Task<bool> OriginalOnlyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken);

	/// <summary>Receives the verified carrier original after the ordinary intake note and its message link have been saved.</summary>
	Task RecordInboundAsync(IntakeConversation thread, IntakeConversationMessage message, string original, CancellationToken cancellationToken);

	Task<HostedSmsTranslation> TranslateAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string messageId, string target,
		Func<HostedSmsTranslationRequest, CancellationToken, Task<string>> translate, CancellationToken cancellationToken);
}

/// <summary>Sends a reviewed notice through the same ownership, opt-out and delivery path as the existing intake thread.</summary>
public interface IHostedDispatchSmsTransport
{
	Task<string> SendLanguageNoticeAsync(IntakeConversation thread, string operatorId, string text);
}
