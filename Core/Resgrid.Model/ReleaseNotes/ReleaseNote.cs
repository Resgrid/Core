using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Academy;

namespace Resgrid.Model.ReleaseNotes;

public enum ReleaseProduct { Core, Omni, Relay }
public enum ReleaseNoteStatus { Draft, Preview, Live, Withdrawn }
public enum ReleaseKind { Feature, Maintenance, Hotfix, Security }
public enum ReleaseCategory { New, Improved, Fixed, Security, ActionRequired, Deprecated, KnownIssue }
public enum ReleaseAudience { Everyone, DepartmentAdmins }

public sealed record ReleaseTarget(string Platform, bool Available, DateTimeOffset? AvailableFrom, string Destination,
	string Delivery = "native", string NativeVersion = null, string Channel = null, string RuntimeVersion = null);

public sealed record ReleaseNoteItem
{
	public required string Key { get; init; }
	public ReleaseCategory Category { get; init; }
	public ReleaseAudience Audience { get; init; }
	public bool Public { get; init; }
	public Dictionary<string, string> Title { get; init; } = [];
	public Dictionary<string, string> Body { get; init; } = [];
	public string[] Visibility { get; init; } = [];
	public string PagePath { get; init; }
	public string AppRoute { get; init; }
	public string LessonId { get; init; }
	public string DocsUrl { get; init; }
	public string MediaUrl { get; init; }
	public Dictionary<string, string> AltText { get; init; } = [];
	public DateOnly? DueDate { get; init; }
	public string ResolvedIn { get; init; }
	public string InternalReference { get; init; }
	public Guid[] SourceBuildIds { get; init; } = [];
	public string SuggestionFingerprint { get; init; }

	public bool IsPublicFor(string variant, IReadOnlyList<ReleaseTarget> targets)
	{
		if (!Public || Audience != ReleaseAudience.Everyone || Category == ReleaseCategory.ActionRequired ||
			Visibility == null || Visibility.Any(key => key == null || !key.StartsWith("variant:", StringComparison.OrdinalIgnoreCase) &&
				!key.StartsWith("platform:", StringComparison.OrdinalIgnoreCase)))
			return false;

		var variants = Visibility.Where(key => key.StartsWith("variant:", StringComparison.OrdinalIgnoreCase));
		var platforms = Visibility.Where(key => key.StartsWith("platform:", StringComparison.OrdinalIgnoreCase));
		return (!variants.Any() || variants.Contains($"variant:{variant}", StringComparer.OrdinalIgnoreCase)) &&
			(!platforms.Any() || targets.Any(target => platforms.Contains($"platform:{target.Platform}", StringComparer.OrdinalIgnoreCase)));
	}
}

public sealed record ReleaseShipment(Guid ArtifactBuildId, string Destination, DateTimeOffset ShippedOn, string Evidence,
	string ChangeReconciliation = null);
public sealed record ReleaseChangeAlias(string AliasKey, string CanonicalKey);
/// <summary>
/// An SBOM published with a release: the newest build's SBOM for each shipped artifact (or the whole build), set by the
/// server when the release goes live. Sha256 addresses the stored document.
/// </summary>
public sealed record ReleaseSbom(string Subject, string Variant, string Platform, string Architecture, string ArtifactDigest,
	Guid BuildId, string Build, string Format, string SpecVersion, string Sha256, long Bytes, int Components);
/// <summary>The SBOMs a release would publish, and the shipped artifacts that have none.</summary>
public sealed record ReleaseSbomPlan(IReadOnlyList<ReleaseSbom> Attached, IReadOnlyList<string> Missing);
public sealed record ReleaseChangeDisposition(string ChangeKey, string Variant, string Platform, string Track, string Disposition, string Reason);

public sealed record ReleaseNote
{
	public Guid Id { get; init; }
	public ReleaseProduct Product { get; init; }
	public string Variant { get; init; } = "";
	public required string Version { get; init; }
	public ReleaseNoteStatus Status { get; init; }
	public ReleaseKind Kind { get; init; }
	public DateTimeOffset? PublishedOn { get; init; }
	public DateTimeOffset? FirstLiveOn { get; init; }
	public DateTimeOffset? LockedOn { get; init; }
	public bool Archived { get; init; }
	public long EditGeneration { get; init; }
	public Dictionary<string, string> Title { get; init; } = [];
	public Dictionary<string, string> Summary { get; init; } = [];
	public Dictionary<string, string> PublicTitle { get; init; } = [];
	public Dictionary<string, string> PublicSummary { get; init; } = [];
	public string CoreBuild { get; init; }
	public ReleaseTarget[] Targets { get; init; } = [];
	public ReleaseNoteItem[] Items { get; init; } = [];
	public int FeaturedDays { get; init; }
	public bool Security { get; init; }
	public string InternalNotes { get; init; }
	public string SourceNotes { get; init; }
	public Guid[] BuildIds { get; init; } = [];
	public ReleaseShipment[] Shipments { get; init; } = [];
	public ReleaseDelivery[] Deliveries { get; init; } = [];
	public ReleaseChangeAlias[] ChangeAliases { get; init; } = [];
	public ReleaseChangeDisposition[] Dispositions { get; init; } = [];
	public ReleaseSbom[] Sboms { get; init; } = [];
	public bool HistoricalImport { get; init; }
	public double? Minutes { get; init; }
}

public sealed record ReleaseNoteEdition(long Generation, IReadOnlyList<ReleaseNote> Releases);
public sealed record ReleaseNoteWrite(Guid OperationId, string ActorId, string Reason, DateTimeOffset? StepUpOn,
	bool ConfirmPublic, bool ConfirmShipment);
public sealed record ReleaseNoteAudit(Guid OperationId, Guid ReleaseId, string ActorId, string Reason,
	long Generation, DateTimeOffset RecordedOn, ReleaseNoteStatus Status, string Action = null);

public interface IReleaseNotesRepository
{
	Task<long> GetGenerationAsync(CancellationToken cancellationToken);
	Task<ReleaseNoteEdition> ReadAsync(bool includeDrafts, CancellationToken cancellationToken);
	Task<ReleaseNote> SaveAsync(ReleaseNote note, ReleaseNoteWrite write, CancellationToken cancellationToken);
	Task<IReadOnlyList<ReleaseNoteAudit>> PendingAuditAsync(CancellationToken cancellationToken);
	Task AcknowledgeAuditAsync(Guid operationId, CancellationToken cancellationToken);
	Task SaveReceiptsAsync(int departmentId, string userId, IReadOnlyCollection<string> keys, long generation, CancellationToken cancellationToken);
}

public sealed record ReleaseNoteQuery(ReleaseProduct Product, string Variant = null, string Platform = null,
	string InstalledVersion = null, string NativeVersion = null, string Channel = null, string RuntimeVersion = null);
public sealed record ReleaseItemView(string Key, ReleaseCategory Category, string Title, string BodyHtml, string BodyText,
	string PageUrl, string AppRoute, string LessonUrl, string DocsUrl, string MediaUrl, string AltText,
	DateOnly? DueDate, string ResolvedIn, bool AdminOnly, string[] Visibility = null);
/// <summary>An SBOM of a release as readers see it. Path is the download path on the Author API.</summary>
public sealed record ReleaseSbomView(string Subject, string Variant, string Platform, string Architecture, string Format,
	string SpecVersion, string Sha256, long Bytes, int Components, string Path);
public sealed record ReleaseView(ReleaseProduct Product, string Variant, string Version, ReleaseKind Kind,
	DateTimeOffset PublishedOn, string Title, string SummaryHtml, string SummaryText, bool Unread,
	bool Security, string CoreBuild, bool Installed, bool Preview, int FeaturedDays, double? Minutes,
	IReadOnlyList<ReleaseTarget> Targets, IReadOnlyList<ReleaseItemView> Items, IReadOnlyList<ReleaseSbomView> Sboms = null);
public sealed record ReleaseHistory(long Generation, IReadOnlyList<ReleaseView> Releases);
public sealed record ReleaseUpdate(string Version, string Destination, string Delivery, bool Security);

public interface IReleaseNotesService
{
	Task<ReleaseHistory> GetHistoryAsync(AcademyGuidanceActor actor, ReleaseNoteQuery query, bool includePreview,
		CancellationToken cancellationToken);
	Task<string> GetCurrentCoreReleaseAsync(CancellationToken cancellationToken);
	Task<ReleaseUpdate> GetCoreUpdateAsync(CancellationToken cancellationToken);
	Task<ReleaseHistory> GetPublicHistoryAsync(string locale, CancellationToken cancellationToken);
	Task<ReleaseUpdate> GetUpdateAsync(ReleaseNoteQuery query, CancellationToken cancellationToken);
	Task<bool> MarkReadAsync(AcademyGuidanceActor actor, ReleaseNoteQuery query, string version, long generation,
		CancellationToken cancellationToken, bool all = false);
	/// <summary>The SBOM with this SHA-256 when a live release publishes it, otherwise null.</summary>
	Task<ReleaseSbom> FindPublishedSbomAsync(string sha256, CancellationToken cancellationToken);
}

public interface IReleaseNotesAdminService
{
	Task<ReleaseNoteEdition> GetAsync(CancellationToken cancellationToken);
	Task<ReleaseNote> SaveAsync(ReleaseNote note, ReleaseNoteWrite write, CancellationToken cancellationToken);
	Task<IReadOnlyList<ReleaseNoteAudit>> PendingAuditAsync(CancellationToken cancellationToken);
	Task AcknowledgeAuditAsync(Guid operationId, CancellationToken cancellationToken);
	/// <summary>The SBOMs publishing this release would attach now, and the shipped artifacts without one.</summary>
	Task<ReleaseSbomPlan> PlanSbomsAsync(ReleaseNote note, CancellationToken cancellationToken);
}

public sealed class ReleaseNoteConflictException(string message) : Exception(message);
