using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.ReleaseNotes;

public sealed record ReleaseDraftInput(Guid BuildId, string ReviewedText);
public sealed record ReleaseDraftItem(string Title, string Body, string Category, Guid[] Sources,
	string ProposedAudience = null, bool NeedsSecurityReview = false);
public sealed record ReleaseDraftSuggestion(string Title, string Summary, ReleaseDraftItem[] Items, string[] Warnings = null);
public sealed record ReleaseDraftSource(Guid BuildId, string ReviewedTextHash);
public sealed record ReleaseDraftUsage(long InputTokens, long OutputTokens, long ChargedTokens);
public enum ReleaseCompositionStatus { Pending, Running, Complete, Failed, Cancelled }

public sealed record ReleaseCompositionJob(Guid Id, string Actor, Guid ReleaseId, long EditGeneration, ReleaseProduct Product,
	string Variant, ReleaseDraftInput[] Sources, ReleaseCompositionStatus Status, ReleaseDraftSuggestion Suggestion = null,
	string Error = null, string Model = null, string PromptRevision = null, ReleaseDraftSource[] SourceIndex = null,
	ReleaseDraftUsage Usage = null);

public sealed record ReleaseCompositionLease(ReleaseCompositionJob Job, Guid Lease);

public interface IReleaseCompositionRepository
{
	Task EnqueueCompositionAsync(ReleaseCompositionJob job, CancellationToken ct);
	Task<ReleaseCompositionJob> GetCompositionAsync(Guid id, string actor, CancellationToken ct);
	Task<ReleaseCompositionLease> ClaimCompositionAsync(CancellationToken ct);
	Task<Guid?> ReserveInferenceAsync(Guid id, Guid lease, string model, int tokens, int dailyBudget, CancellationToken ct);
	Task RecordInferenceAsync(Guid reservationId, int inputTokens, int outputTokens, CancellationToken ct);
	Task FinishCompositionAsync(Guid id, Guid lease, ReleaseDraftSuggestion suggestion, string error, string model, CancellationToken ct);
	Task CancelCompositionAsync(Guid id, string actor, CancellationToken ct);
}
