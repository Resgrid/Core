using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IHostedDispatchVoiceProfileService
{
	Task<HostedVoicePublicationPreview> PreviewPublicationAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token);
	Task<bool> ApproveDraftLanguageAsync(HostedDispatchLanguageApprovalActor actor, string language, string digest, CancellationToken token);
	Task<HostedVoiceGlossary> ReadGlossaryAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token);
	Task<bool> SaveGlossaryAsync(HostedDispatchLanguageApprovalActor actor, int revision, HostedVoiceGlossaryTerm[] terms, CancellationToken token);
	Task<string[]> EffectiveRecognitionTermsAsync(int departmentId, HostedVoiceProfile profile, PrivateDispatchSiteRoute site,
		string question, DateTimeOffset now, CancellationToken token);
	/// <summary>
	/// Every phrase (canonical and aliases) of the department's approved glossary terms in effect at <paramref name="now"/>, across
	/// languages, sites and questions. Used where no voice profile applies, such as checking that a reviewed SMS translation keeps
	/// department terms verbatim.
	/// </summary>
	Task<string[]> ApprovedGlossaryPhrasesAsync(int departmentId, DateTimeOffset now, CancellationToken token);
	Task<HostedVoiceProfileEditor> ReadAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken cancellationToken);
	Task<bool> SaveAsync(HostedDispatchLanguageApprovalActor actor, int revision, HostedVoiceProfile[] profiles, CancellationToken cancellationToken);
	Task<bool> RestoreAsync(HostedDispatchLanguageApprovalActor actor, int revision, CancellationToken cancellationToken);
	Task<bool> PublishAsync(HostedDispatchLanguageApprovalActor actor, int revision, CancellationToken cancellationToken);
	Task<HostedVoiceProfile[]> ReadPublishedAsync(int departmentId, string numberId, CancellationToken cancellationToken);
}
