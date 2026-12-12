using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public sealed record HostedLiveCaption(int Index, double StartSeconds, string Original, string Translation, double Confidence, double? EndSeconds = null);
public sealed record HostedCaptionArchiveSession(string Id, string CallerLeg, string From, string To, DateTimeOffset StartedOnUtc, string OperatorNotice, bool HasAudio = false);
public sealed record HostedCaptionArchivePage(IReadOnlyList<HostedCaptionArchiveSession> Sessions, string SelectedSession,
	IReadOnlyList<HostedLiveCaption> Captions, int? BeforeIndex);
public sealed record HostedCaptionCorrection(int Revision, string Text, string Reason, string ActorId, DateTimeOffset RecordedOnUtc);
public sealed record HostedCaptionCorrectionPage(int CallId, string Session, string From, string To, HostedLiveCaption Caption,
	IReadOnlyList<HostedCaptionCorrection> Corrections, int Revision, int? BeforeRevision);

public interface IHostedDispatchCaptionArchive
{
	Task<bool> RegisterAsync(int departmentId, int approvalRevision, HostedCaptionArchiveSession session, CancellationToken token);
	Task<HostedCaptionArchivePage> ReviewAsync(HostedDispatchLanguageApprovalActor actor, int callId, string session, int? beforeIndex, CancellationToken token);
	Task<byte[]> OriginalAudioAsync(HostedDispatchLanguageApprovalActor actor, int callId, string session, CancellationToken token);
	Task<HostedCaptionCorrectionPage> ReadCorrectionsAsync(HostedDispatchLanguageApprovalActor actor, int callId, string session,
		int index, int? beforeRevision, CancellationToken token);
	Task<bool> CorrectAsync(HostedDispatchLanguageApprovalActor actor, int callId, string session, int index, int expectedRevision,
		string text, string reason, CancellationToken token, bool changesDispatchedFact = false);
}
