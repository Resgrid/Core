using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.ReleaseNotes;

public sealed record GoldenArtifact(string Component, string Registry, string Digest, string Version, string Architecture,
	Guid BuildId, string ReceiptHash);
public sealed record ReleaseNomination(Guid Id, Guid ReleaseId, string Product, string Version, long ReleaseGeneration,
	GoldenArtifact[] Artifacts, string ArtifactSetHash, string Actor, string Reason, DateTimeOffset NominatedOn,
	DateTimeOffset? RevokedOn, string RevokedBy, string RevokedReason, string ReleaseHash = null);

public interface IReleasePromotionRepository
{
	Task<ReleaseNomination> NominateAsync(ReleaseNomination entry, CancellationToken cancellationToken);
	Task<ReleaseNomination[]> ListNominationsAsync(CancellationToken cancellationToken);
	Task RevokeAsync(Guid id, string actor, string reason, CancellationToken cancellationToken);
}
