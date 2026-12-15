using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public sealed record HostedIntakeHistoryCursor(DateTime RecordedOnUtc, string SubjectKey, int Revision, int? OriginCallId = null);
public sealed record HostedIntakeHistoryEntry(HostedIntakeHistoryCursor Source, string Channel, string Outcome,
	string Original, string Translation, string ActorId, bool HasAudio)
{
	public int ReviewRevision { get; init; }
	public string AudioSource { get; init; }
	public double? AudioOffsetSeconds { get; init; }
	public string Question { get; init; }
	public string Speaker { get; init; }
}
public sealed record HostedIntakeHistoryFilter(string Speaker, string Question, bool FlaggedOnly);
public sealed record HostedIntakeHistoryPage(IReadOnlyList<HostedIntakeHistoryEntry> Entries, HostedIntakeHistoryCursor Next);

public enum HostedIntakeReviewAction { Flagged = 1, Assigned, Corrected, Acknowledged }
public sealed record HostedIntakeReviewChange(HostedIntakeHistoryCursor Source, int ExpectedRevision, HostedIntakeReviewAction Action,
	string ReviewerId, string Detail, bool ChangesDispatchedFact);

public sealed record HostedSiteHandoffBrief(int Revision, string Summary, string Recipient, string OutstandingQuestions,
	DateTimeOffset RecordedOnUtc, string AuthorUserId, string AcknowledgedBy = null, DateTimeOffset? AcknowledgedOnUtc = null,
	string AcknowledgedByUserId = null);

public interface IHostedDispatchIntakeHistoryService
{
	Task<HostedIntakeHistoryPage> ReadAsync(HostedDispatchLanguageApprovalActor actor, int callId, string channel,
		HostedIntakeHistoryCursor after, CancellationToken token, HostedIntakeHistoryFilter filter = null);
	Task<byte[]> ExportRedactedAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token);
	Task<bool> ReviewAsync(HostedDispatchLanguageApprovalActor actor, int callId, HostedIntakeReviewChange change, CancellationToken token);
	Task<HostedSiteHandoffBrief> ReadHandoffAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token);
	Task<bool> WriteHandoffAsync(HostedDispatchLanguageApprovalActor actor, int callId, int revision, string summary, string recipient,
		string outstanding, string acknowledgedBy, CancellationToken token);
}
