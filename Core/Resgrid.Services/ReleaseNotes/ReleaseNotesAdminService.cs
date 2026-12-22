using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model.Academy;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Services.ReleaseNotes;

public sealed class ReleaseNotesAdminService(IReleaseNotesRepository repository, IReleaseBuildRepository builds) : IReleaseNotesAdminService
{
	internal static bool Author => string.Equals(ReleaseNotesConfig.Mode, "Author", StringComparison.OrdinalIgnoreCase);
	internal static readonly string[] Variants = ["responder", "unit", "ic", "dispatch", "bigboard"];
	internal static readonly string[] Platforms = ["ios", "android", "web", "electron", "windows", "linux", "macos", "docker"];

	public Task<ReleaseNoteEdition> GetAsync(CancellationToken cancellationToken) =>
		repository.ReadAsync(Author, cancellationToken);

	public Task<IReadOnlyList<ReleaseNoteAudit>> PendingAuditAsync(CancellationToken cancellationToken)
	{
		RequireAuthor();
		return repository.PendingAuditAsync(cancellationToken);
	}

	public Task AcknowledgeAuditAsync(Guid operationId, CancellationToken cancellationToken)
	{
		RequireAuthor();
		return repository.AcknowledgeAuditAsync(operationId, cancellationToken);
	}

	public async Task<ReleaseNote> SaveAsync(ReleaseNote note, ReleaseNoteWrite write, CancellationToken cancellationToken)
	{
		RequireAuthor();
		ArgumentNullException.ThrowIfNull(note);
		ArgumentNullException.ThrowIfNull(write);
		if (write.OperationId == Guid.Empty || string.IsNullOrWhiteSpace(write.ActorId) || write.ActorId.Length > 200)
			throw new ArgumentException("An operation id and actor are required.");
		if (!ReleaseVersion.TryParse(note.Version, out var version) || !Enum.IsDefined(note.Product) ||
			!Enum.IsDefined(note.Status) || !Enum.IsDefined(note.Kind) || !ValidLine(note.Product, note.Variant))
			throw new ArgumentException("Select a valid release line, version and status.");

		var catalog = await repository.ReadAsync(true, cancellationToken);
		var saved = catalog.Releases.FirstOrDefault(x => x.Id == note.Id);
		if ((saved?.EditGeneration ?? 0) != note.EditGeneration)
			throw new ReleaseNoteConflictException("This release was edited elsewhere.");
		if (saved != null && (saved.Archived || saved.Product != note.Product || saved.Variant != note.Variant ||
			((saved.LockedOn.HasValue || saved.FirstLiveOn.HasValue) && saved.Version != version.ToString())))
			throw new ArgumentException("The release identity is locked.");
		if (!CanMove(saved?.Status, note.Status))
			throw new ArgumentException("This status transition is unavailable.");

		var now = DateTimeOffset.UtcNow;
		if (saved?.Status == ReleaseNoteStatus.Live || note.Status == ReleaseNoteStatus.Live)
		{
			if (write.StepUpOn is not { } stepUp || stepUp > now || now - stepUp > TimeSpan.FromMinutes(10) ||
				string.IsNullOrWhiteSpace(write.Reason) || write.Reason.Length > 500)
				throw new UnauthorizedAccessException("Publishing and withdrawal require recent step-up and a reason.");
		}

		if (note.Archived && (note.Status != ReleaseNoteStatus.Draft || note.LockedOn.HasValue || saved?.LockedOn != null || saved?.FirstLiveOn != null))
			throw new ArgumentException("Only an unlocked draft can be archived.");

		note = note with
		{
			Id = note.Id == Guid.Empty ? Guid.NewGuid() : note.Id,
			Version = version.ToString(),
			FirstLiveOn = saved?.FirstLiveOn ?? (note.Status == ReleaseNoteStatus.Live ? now : null),
			LockedOn = saved?.LockedOn ?? (note.LockedOn.HasValue || note.Status == ReleaseNoteStatus.Live ? now : null),
			PublishedOn = note.Status == ReleaseNoteStatus.Live ? (note.PublishedOn ?? saved?.PublishedOn ?? now).ToUniversalTime() : saved?.PublishedOn
		};

		ValidateContent(note, now, write);
		if (note.Status == ReleaseNoteStatus.Live && note.Product == ReleaseProduct.Core)
			ValidateBuildFloor(note, version, catalog);
		await ValidateBuildsAsync(note, now, cancellationToken);
		note = note with { Deliveries = saved?.Deliveries ?? [] };
		if (note.Status == ReleaseNoteStatus.Live && note.Product == ReleaseProduct.Omni)
			note = await AddDeliveryRecordsAsync(note, catalog, cancellationToken);
		// The server, not the editor, sets the published SBOMs: on every live save, from the newest shipped builds. A
		// withdrawn release keeps the list it last published; its documents are no longer served.
		note = note with
		{
			Sboms = note.Status == ReleaseNoteStatus.Live
				? [.. (await ReleaseSbomSelection.ResolveAsync(note, builds, cancellationToken)).Attached]
				: saved?.Sboms ?? []
		};
		return await repository.SaveAsync(note, write, cancellationToken);
	}

	public Task<ReleaseSbomPlan> PlanSbomsAsync(ReleaseNote note, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(note);
		return ReleaseSbomSelection.ResolveAsync(note, builds, cancellationToken);
	}

	private static void ValidateBuildFloor(ReleaseNote note, ReleaseVersion version, ReleaseNoteEdition catalog)
	{
		if (!Version.TryParse(note.CoreBuild, out var build) || build.Major != 4 || build.Build != 0 || build.Revision > 0)
			throw new ArgumentException("Use the complete Core build number in the form 4.run.0.");
		foreach (var existing in catalog.Releases.Where(r => r.Id != note.Id && r.Product == ReleaseProduct.Core && r.Status == ReleaseNoteStatus.Live))
		{
			if (!ReleaseVersion.TryParse(existing.Version, out var existingVersion) || !Version.TryParse(existing.CoreBuild, out var existingBuild))
				continue;
			var order = version.CompareTo(existingVersion);
			if ((order < 0 && build.Minor > existingBuild.Minor) || (order > 0 && build.Minor < existingBuild.Minor))
				throw new ArgumentException("Core release build floors must be ordered with the release versions.");
		}
	}

	private async Task ValidateBuildsAsync(ReleaseNote note, DateTimeOffset now, CancellationToken cancellationToken)
	{
		if (note.BuildIds is not { Length: <= 100 } || note.Shipments is not { Length: <= 25 } ||
			note.BuildIds.Any(id => id == Guid.Empty) || note.BuildIds.Distinct().Count() != note.BuildIds.Length ||
			note.Shipments.Any(s => s == null || !note.BuildIds.Contains(s.ArtifactBuildId) || string.IsNullOrWhiteSpace(s.Evidence) ||
				s.ChangeReconciliation?.Length > 2000 ||
				s.Evidence.Length > 2000 || string.IsNullOrWhiteSpace(s.Destination) || s.Destination.Length > 100 ||
				s.ShippedOn == default || s.ShippedOn > now))
			throw new ArgumentException("Check the selected builds and shipment evidence.");

		var line = note.Product.ToString().ToLowerInvariant();
		var selected = new Dictionary<Guid, ReleaseBuildRecord>();
		foreach (var id in note.BuildIds)
		{
			var build = await builds.GetAsync(id, cancellationToken);
			if (build?.Source.Product != line)
				throw new ArgumentException("A selected build is missing or belongs to a different product.");
			selected.Add(id, build);
		}

		if (note.Status != ReleaseNoteStatus.Live || note.HistoricalImport ||
			(note.Id == Guid.Parse("2ba10a65-08e9-4dde-90d5-801812000001") && note.Shipments.Length == 0))
			return;
		if (note.Shipments.Length == 0 || note.Shipments.Any(s => selected[s.ArtifactBuildId].Source.Status != "succeeded"))
			throw new ArgumentException("Confirm the production shipment against a successful build.");
		if (note.Product == ReleaseProduct.Core)
		{
			if (!note.Shipments.Any(s => selected[s.ArtifactBuildId].Source.Build == note.CoreBuild))
				throw new ArgumentException("The confirmed production build must match the Core build floor.");
			return;
		}

		foreach (var target in note.Targets.Where(t => t.Available))
		{
			if (!note.Shipments.Any(s => s.Destination == target.Platform && selected[s.ArtifactBuildId].Source.Artifacts.Any(a =>
				a.Platform == target.Platform && (a.Variant ?? "") == note.Variant && a.Version == note.Version)))
				throw new ArgumentException($"Confirm the exact shipped artifact for {target.Platform}.");
		}
	}

	private async Task<ReleaseNote> AddDeliveryRecordsAsync(ReleaseNote note, ReleaseNoteEdition catalog, CancellationToken ct)
	{
		var existing = catalog.Releases.SelectMany(r => r.Deliveries).ToArray();
		var aliases = catalog.Releases.SelectMany(r => r.ChangeAliases ?? []).Concat(note.ChangeAliases ?? []).ToArray();
		var dispositions = catalog.Releases.SelectMany(r => r.Dispositions ?? []).Concat(note.Dispositions ?? []).ToArray();
		var delivered = new List<ReleaseDelivery>(note.Deliveries);
		var sources = note.BuildIds.ToHashSet();
		foreach (var target in note.Targets.Where(t => t.Available && t.AvailableFrom.GetValueOrDefault() <= DateTimeOffset.UtcNow))
		{
			var shipment = note.Shipments.LastOrDefault(s => s.Destination == target.Platform);
			if (shipment == null)
				continue;
			var final = await builds.GetAsync(shipment.ArtifactBuildId, ct);
			var track = target.Delivery == "ota" ? $"ota:{target.Channel}:{target.RuntimeVersion}" : "native";
			var inventory = await ReleaseCarryForward.OutstandingAsync(final, builds, existing, note.Variant, target.Platform, track, ct, aliases, dispositions);
			if (inventory.UnresolvedCommit != null && string.IsNullOrWhiteSpace(shipment.ChangeReconciliation))
				throw new ArgumentException($"Document the missing or ambiguous Omni change history for {target.Platform} at {inventory.UnresolvedCommit}.");
			foreach (var change in inventory.Changes)
			{
				// Record coverage when the editor attached the originating build or recorded an explicit disposition.
				var explicitDisposition = (note.Dispositions ?? []).FirstOrDefault(d => d != null &&
					d.ChangeKey == change.Key && d.Variant == note.Variant && d.Platform == target.Platform && d.Track == track &&
					!string.IsNullOrWhiteSpace(d.Reason));
				if (explicitDisposition == null && !sources.Contains(change.SourceBuildId))
					throw new ArgumentException($"Include build {change.SourceBuildId} or record an exclusion disposition for outstanding {target.Platform} changes.");
				if (!string.Equals(explicitDisposition?.Disposition, "deferred", StringComparison.OrdinalIgnoreCase))
					delivered.Add(new(change.Key, change.SourceBuildId, note.Variant, target.Platform, track));
			}
		}
		return note with { Deliveries = delivered.Distinct().ToArray() };
	}

	internal static bool ValidLine(ReleaseProduct product, string variant) =>
		product == ReleaseProduct.Omni ? Variants.Contains(variant) : variant == "";

	private static bool CanMove(ReleaseNoteStatus? from, ReleaseNoteStatus to) => from switch
	{
		null => to == ReleaseNoteStatus.Draft,
		ReleaseNoteStatus.Draft or ReleaseNoteStatus.Preview => to != ReleaseNoteStatus.Withdrawn,
		ReleaseNoteStatus.Live => to is ReleaseNoteStatus.Live or ReleaseNoteStatus.Withdrawn,
		ReleaseNoteStatus.Withdrawn => to is ReleaseNoteStatus.Withdrawn or ReleaseNoteStatus.Draft,
		_ => false
	};

	private static void ValidateContent(ReleaseNote note, DateTimeOffset now, ReleaseNoteWrite write)
	{
		var visible = note.Status is ReleaseNoteStatus.Live or ReleaseNoteStatus.Preview;
		if (note.Items == null || note.Items.Length > 200 || note.Targets == null || note.Targets.Length > Platforms.Length ||
			note.FeaturedDays is < 0 or > 365 || note.InternalNotes?.Length > 16000 || note.SourceNotes?.Length > 64000)
			throw new ArgumentException("Release content exceeds its limits.");
		CheckMap(note.Title, 250, visible);
		CheckMap(note.Summary, 8000, visible, markdown: true);
		var keys = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in note.Items)
		{
			if (item == null || string.IsNullOrWhiteSpace(item.Key) || item.Key.Length > 100 || !keys.Add(item.Key) ||
				!Enum.IsDefined(item.Category) || !Enum.IsDefined(item.Audience) || item.Visibility == null ||
				item.SourceBuildIds is not { Length: <= 100 } || item.SourceBuildIds.Any(id => !(note.BuildIds ?? []).Contains(id)) ||
				item.SuggestionFingerprint?.Length > 64 || item.InternalReference?.Length > 2000 ||
				item.Visibility.Length > 20 || item.Visibility.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 100 || k.Contains(',')))
				throw new ArgumentException("Invalid release item or duplicate key.");
			CheckMap(item.Title, 250, visible);
			CheckMap(item.Body, 12000, visible, markdown: true);
			CheckMap(item.AltText, 250, item.MediaUrl != null);
			if ((item.PagePath != null && !ReleaseNoteRendering.IsPagePath(item.PagePath)) ||
				(item.AppRoute != null && !ReleaseNoteRendering.IsAppRoute(item.AppRoute)) ||
				(item.LessonId != null && AcademyCatalog.Find(item.LessonId) == null) ||
				(item.DocsUrl != null && !ReleaseNoteRendering.IsAllowed(item.DocsUrl)) ||
				(item.MediaUrl != null && !ReleaseNoteRendering.IsAllowed(item.MediaUrl)) ||
				(item.ResolvedIn != null && !ReleaseVersion.TryParse(item.ResolvedIn, out _)))
				throw new ArgumentException("An item has an invalid link or resolution version.");
			if (item.Category == ReleaseCategory.ActionRequired && (item.Audience != ReleaseAudience.DepartmentAdmins ||
				(item.PagePath == null && item.AppRoute == null && item.DocsUrl == null && item.LessonId == null)))
				throw new ArgumentException("An action requires an administrator audience and a destination.");
			if (item.Audience == ReleaseAudience.DepartmentAdmins && (item.MediaUrl != null || item.Body.Values.Any(v => ReleaseNoteRendering.HasEmbeddedImage(v))))
				throw new ArgumentException("Administrator images require an authenticated media source.");
			if (item.Public && (item.Audience != ReleaseAudience.Everyone || item.Category == ReleaseCategory.ActionRequired))
				throw new ArgumentException("Administrator content cannot be public.");
		}

		if (note.Targets.Any(t => t == null || !Platforms.Contains(t.Platform) ||
			(t.Destination != null && !ReleaseNoteRendering.IsAllowedDestination(note.Product, t.Destination)) ||
			(t.Delivery != "native" && (t.Delivery != "ota" || !ReleaseVersion.TryParse(t.NativeVersion, out _) ||
				string.IsNullOrWhiteSpace(t.Channel) || string.IsNullOrWhiteSpace(t.RuntimeVersion)))) ||
			note.Targets.Select(t => t.Platform).Distinct().Count() != note.Targets.Length)
			throw new ArgumentException("Invalid or duplicate release target.");

		if (visible && !note.Security && (note.Kind == ReleaseKind.Security || note.Items.Any(i => i.Category == ReleaseCategory.Security)))
			throw new ArgumentException("Mark security releases and fixes so applicable installations receive the security notice.");
		var publicItems = note.Items.Any(i => i.Public);
		CheckMap(note.PublicTitle, 250, visible && publicItems);
		CheckMap(note.PublicSummary, 8000, visible && publicItems, markdown: true);
		if (publicItems && (note.PublicSummary.Values.Any(v => !ReleaseNoteRendering.HasAllowedLinks(v, false)) ||
			note.Items.Where(i => i.Public).Any(i => i.Body.Values.Any(v => !ReleaseNoteRendering.HasAllowedLinks(v, false)))))
			throw new ArgumentException("The public edition may only link to approved public URLs.");
		if (!visible)
			return;
		if (note.Items.Length == 0 || (note.Product == ReleaseProduct.Core && !Version.TryParse(note.CoreBuild, out _)))
			throw new ArgumentException("Add release items and set the Core build for a Core release.");
		if (note.Status == ReleaseNoteStatus.Live && (!write.ConfirmShipment || note.PublishedOn > now || note.Targets.Any(t => t.Available && t.AvailableFrom > now) ||
			(publicItems && !write.ConfirmPublic) || (note.Product != ReleaseProduct.Core &&
			!note.Targets.Any(t => t.Available && (!t.AvailableFrom.HasValue || t.AvailableFrom <= now)))))
			throw new ArgumentException("Confirm shipment, preview the public edition and verify availability before publishing.");
	}

	private static void CheckMap(Dictionary<string, string> map, int size, bool requireEnglish, bool markdown = false)
	{
		if (map == null || (requireEnglish && (!map.TryGetValue("en", out var en) || string.IsNullOrWhiteSpace(en))) ||
			map.Any(pair => !AcademyManifests.Locales.Contains(pair.Key) || pair.Value == null || pair.Value.Length > size ||
				(markdown && !ReleaseNoteRendering.HasAllowedLinks(pair.Value))))
			throw new ArgumentException("Check English content, locale codes, field length and links.");
	}

	private static void RequireAuthor()
	{
		if (!Author)
			throw new UnauthorizedAccessException("Only the authoring instance can change releases.");
	}
}
