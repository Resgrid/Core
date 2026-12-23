using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Academy;
using Resgrid.Model.Providers;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.ReleaseNotes;

public sealed class ReleaseNotesService(IReleaseNotesRepository repository, IAcademyGuidanceStatesRepository states,
	IAcademyEntitlementService entitlements, ICacheProvider cache) : IReleaseNotesService
{
	public static bool IsMode(string mode) => string.Equals(ReleaseNotesConfig.Mode, mode, StringComparison.OrdinalIgnoreCase);
	public static bool Enabled => ReleaseNotesConfig.UseCatalog &&
		(IsMode("Author") || IsMode("Mirror") || IsMode("Snapshot"));
	// Blank Hosting: Resgrid-run deployments (hosted regions, QA at qaapp.resgrid.dev, dev tunnels) are SaaS;
	// anything else is a self-hosted install. IsHostedLocation alone would call QA self-hosted.
	internal static bool SelfHosted => (ReleaseNotesConfig.Hosting ?? "").ToLowerInvariant() switch
	{
		"saas" => false,
		"selfhosted" => true,
		_ => !InfoConfig.IsResgridOperated()
	};

	public static string GetRunningCoreBuild()
	{
		if (Version.TryParse(ReleaseNotesConfig.RunningBuild, out var configured))
			return configured.ToString();
		return Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "";
	}

	public async Task<ReleaseHistory> GetHistoryAsync(AcademyGuidanceActor actor, ReleaseNoteQuery query, bool includePreview,
		CancellationToken cancellationToken)
	{
		if (!Enabled || actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId))
			return new(0, []);

		var edition = await ReadCatalogAsync(cancellationToken);
		var now = DateTimeOffset.UtcNow;
		var ceiling = ReleaseVersion.TryParse(query.InstalledVersion, out var installed) ? installed.Key : int.MaxValue;
		var candidates = edition.Releases.Where(r => MatchesLine(r, query) && Key(r.Version) <= ceiling &&
			(IsLive(r, now) || (includePreview && r.Status == ReleaseNoteStatus.Preview && IsPreviewDepartment(actor.DepartmentId)))).ToArray();
		var keys = candidates.SelectMany(r => r.Items).SelectMany(i => i.Visibility.Concat(
			AcademyManifests.FindLesson(i.LessonId)?.Visibility ?? []))
			.Where(k => k.StartsWith("module:", StringComparison.OrdinalIgnoreCase) ||
				k.StartsWith("flag:", StringComparison.OrdinalIgnoreCase) || k.StartsWith("addon:", StringComparison.OrdinalIgnoreCase))
			.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		var holds = await GetEntitlementsAsync(actor.DepartmentId, keys);
		var receipts = await ReadReceiptsAsync(actor, cancellationToken);
		var result = new List<ReleaseView>();
		foreach (var note in candidates)
		{
			var preview = note.Status == ReleaseNoteStatus.Preview;
			var isInstalled = note.Product != ReleaseProduct.Core || BuildAllows(note.CoreBuild);
			if (!preview && !isInstalled && !(SelfHosted && actor.IsDepartmentAdmin))
				continue;

			var targets = AudienceTargets(note, query, now, preview)
				.Where(target => note.Items.Any(item => Allows(item, note, [target], actor.IsDepartmentAdmin, holds))).ToArray();
			if (note.Product != ReleaseProduct.Core && targets.Length == 0)
				continue;
			var items = note.Items.Where(i => Allows(i, note, targets, actor.IsDepartmentAdmin, holds))
				.Select(i => RenderItem(i, actor.Locale, holds, false)).ToArray();
			if (items.Length == 0)
				continue;
			var unread = isInstalled && !preview && ReceiptKeys(note.Product, note.Variant, note.Version, targets).Any(k => !receipts.Contains(k));
			result.Add(Render(note, actor.Locale, items, targets, isInstalled, unread, false));
		}

		return new(edition.Generation, result.OrderByDescending(r => Key(r.Version)).ThenBy(r => r.Variant, StringComparer.Ordinal).ToArray());
	}

	public async Task<string> GetCurrentCoreReleaseAsync(CancellationToken cancellationToken)
	{
		if (!Enabled)
			return null;
		var notes = await ReadCatalogAsync(cancellationToken);
		var now = DateTimeOffset.UtcNow;
		return notes.Releases.Where(r => r.Product == ReleaseProduct.Core && IsLive(r, now) && BuildAllows(r.CoreBuild))
			.OrderByDescending(r => Key(r.Version)).FirstOrDefault()?.Version;
	}

	public async Task<ReleaseUpdate> GetCoreUpdateAsync(CancellationToken cancellationToken)
	{
		if (!Enabled || !SelfHosted)
			return null;
		var notes = await ReadCatalogAsync(cancellationToken);
		var now = DateTimeOffset.UtcNow;
		var newer = notes.Releases.Where(r => r.Product == ReleaseProduct.Core && IsLive(r, now) && !BuildAllows(r.CoreBuild))
			.OrderByDescending(r => Key(r.Version)).ToArray();
		if (newer.Length == 0)
			return null;
		return new(newer[0].Version, null, "core", newer.Any(r => r.Security));
	}

	public async Task<ReleaseHistory> GetPublicHistoryAsync(string locale, CancellationToken cancellationToken)
	{
		if (!Enabled)
			return new(0, []);

		var notes = await ReadCatalogAsync(cancellationToken);
		var now = DateTimeOffset.UtcNow;
		var list = new List<ReleaseView>();
		foreach (var note in notes.Releases.Where(r => IsLive(r, now)))
		{
			var targets = AudienceTargets(note, new(note.Product), now, false);
			if (note.Product != ReleaseProduct.Core && targets.Length == 0)
				continue;
			var items = note.Items.Where(i => i.IsPublicFor(note.Variant, targets))
				.Select(i => RenderItem(i, locale, new AcademyEntitlements(), true)).ToArray();
			if (items.Length == 0 || string.IsNullOrWhiteSpace(Localize(note.PublicTitle, "en")) ||
				string.IsNullOrWhiteSpace(Localize(note.PublicSummary, "en")))
				continue;

			var safeTargets = targets.Where(t => note.Items.Any(i => i.IsPublicFor(note.Variant, [t])))
				.Select(t => new ReleaseTarget(t.Platform, true, null, null)).ToArray();
			var hasPublicSecurity = items.Any(i => i.Category == ReleaseCategory.Security);
			var publicNote = note with
			{
				Security = hasPublicSecurity,
				Kind = note.Kind == ReleaseKind.Security && !hasPublicSecurity ? ReleaseKind.Maintenance : note.Kind
			};
			list.Add(Render(publicNote, locale, items, safeTargets, true, false, true));
		}

		return new(notes.Generation, list.OrderByDescending(r => r.PublishedOn).ThenBy(r => r.Product)
			.ThenBy(r => r.Variant, StringComparer.Ordinal).ThenByDescending(r => Key(r.Version)).ToArray());
	}

	public async Task<ReleaseUpdate> GetUpdateAsync(ReleaseNoteQuery query, CancellationToken cancellationToken)
	{
		if (!Enabled || query.Product == ReleaseProduct.Core || !ReleaseVersion.TryParse(query.InstalledVersion, out var installed) ||
			!ReleaseNotesAdminService.Platforms.Contains(query.Platform) ||
			!ReleaseNotesAdminService.ValidLine(query.Product, query.Variant ?? ""))
			return null;

		var now = DateTimeOffset.UtcNow;
		var notes = await ReadCatalogAsync(cancellationToken);
		var applicable = notes.Releases.Where(n => IsLive(n, now) && MatchesLine(n, query) && Key(n.Version) > installed.Key)
			.SelectMany(n => AudienceTargets(n, query, now, false)
				.Where(t => Compatible(t, query)).Select(t => (Note: n, Target: t)))
			.OrderByDescending(p => Key(p.Note.Version)).ToArray();
		if (applicable.Length == 0)
			return null;
		var latest = applicable[0];
		var url = ReleaseNoteRendering.IsAllowedDestination(query.Product, latest.Target.Destination) ? latest.Target.Destination : null;
		return new(latest.Note.Version, url, latest.Target.Delivery, applicable.Any(p => p.Note.Security));
	}

	public async Task<bool> MarkReadAsync(AcademyGuidanceActor actor, ReleaseNoteQuery query, string version,
		long generation, CancellationToken cancellationToken, bool all = false)
	{
		var ceilingKey = int.MaxValue;
		if (!string.IsNullOrWhiteSpace(version))
		{
			if (!ReleaseVersion.TryParse(version, out var parsed))
				return false;
			ceilingKey = parsed.Key;
		}
		else if (!all)
		{
			return false;
		}

		var history = await GetHistoryAsync(actor, query, false, cancellationToken);
		if (generation != history.Generation)
			throw new ReleaseNoteConflictException("The release history changed. Refresh and try again.");
		var matching = history.Releases.Where(r => r.Installed && !r.Preview &&
			(string.IsNullOrEmpty(query.Variant) ? query.Product != ReleaseProduct.Omni || all : r.Variant == query.Variant) &&
			Key(r.Version) <= ceilingKey).ToArray();
		if (!all && !matching.Any(r => Key(r.Version) == ceilingKey && r.Variant == (query.Variant ?? "")))
			return false;

		var receipts = await ReadReceiptsAsync(actor, cancellationToken);
		var keys = matching.SelectMany(r => ReceiptKeys(r.Product, r.Variant, r.Version, r.Targets))
			.Distinct().ToHashSet(StringComparer.Ordinal);
		if (keys.Contains("releases:core:20261201"))
			keys.Add("whatsnew:2026.12");
		var unreadKeys = keys.Where(k => !receipts.Contains(k) || k == "whatsnew:2026.12").Order(StringComparer.Ordinal).ToArray();
		if (unreadKeys.Length > 0)
			await repository.SaveReceiptsAsync(actor.DepartmentId, actor.UserId, unreadKeys, generation, cancellationToken);
		return true;
	}

	// The page's footer and menu both read the catalog; the parsed copy is held for this request's instance, by its cache key.
	private (string Key, ReleaseNoteEdition Edition) _held;

	private async Task<ReleaseNoteEdition> ReadCatalogAsync(CancellationToken cancellationToken)
	{
		if (!SystemBehaviorConfig.CacheEnabled)
			return await repository.ReadAsync(false, cancellationToken);
		var generation = await repository.GetGenerationAsync(cancellationToken);
		try
		{
			// Cache serialized reader records. The generation comes from the database and changes in the same transaction.
			var source = ReleaseNotesConfig.FeedSource ?? "";
			var scope = ReleaseNotesConfig.FeedScope ?? "public";
			var key = $"ReleaseNotes_All:{source}:{scope}:{ReleaseNotesConfig.Mode}:{generation}";
			var held = _held;
			if (held.Key == key)
				return held.Edition;
			var json = await cache.RetrieveAsync(key,
				async () => JsonSerializer.Serialize(await repository.ReadAsync(false, cancellationToken)), TimeSpan.FromHours(1));
			var edition = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ReleaseNoteEdition>(json);
			if (edition?.Releases != null && edition.Generation == generation)
			{
				_held = (key, edition);
				return edition;
			}
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Logging.LogException(ex, "Release note cache unavailable.");
		}

		return await repository.ReadAsync(false, cancellationToken);
	}

	private async Task<AcademyEntitlements> GetEntitlementsAsync(int department, IReadOnlyCollection<string> keys)
	{
		if (keys.Count == 0)
			return new();
		try
		{
			return await entitlements.GetEntitlementsAsync(department, keys) ?? new();
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Logging.LogException(ex, "Release note entitlements unavailable.");
			return new();
		}
	}

	private async Task<HashSet<string>> ReadReceiptsAsync(AcademyGuidanceActor actor, CancellationToken ct)
	{
		var rows = await states.GetForUserAsync(actor.DepartmentId, actor.UserId, ct);
		var keys = (rows ?? []).Where(s => s.DepartmentId == actor.DepartmentId &&
			string.Equals(s.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase) && s.State != (int)AcademyGuidanceStatuses.Active)
			.Select(s => s.GuidanceKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (keys.Contains("whatsnew:2026.12"))
			keys.Add("releases:core:20261201");
		return keys;
	}

	private static IEnumerable<string> ReceiptKeys(ReleaseProduct product, string variant, string version, IReadOnlyList<ReleaseTarget> targets)
	{
		var key = Key(version).ToString(CultureInfo.InvariantCulture);
		return product switch
		{
			ReleaseProduct.Core => [$"releases:core:{key}"],
			ReleaseProduct.Omni => targets.Select(t => $"releases:omni:{variant}:{t.Platform}:{key}"),
			_ => targets.Select(t => $"releases:relay:{t.Platform}:{key}")
		};
	}

	private static bool IsPreviewDepartment(int id) => ReleaseNotesAdminService.Author &&
		(ReleaseNotesConfig.PreviewDepartmentIds ?? "").Split(',').Any(x => int.TryParse(x, out var parsed) && parsed == id);
	private static bool IsLive(ReleaseNote r, DateTimeOffset now) =>
		r.Status == ReleaseNoteStatus.Live && !r.Archived && r.PublishedOn <= now;
	private static bool MatchesLine(ReleaseNote r, ReleaseNoteQuery q) => r.Product == q.Product &&
		(q.Product != ReleaseProduct.Omni || string.IsNullOrEmpty(q.Variant) || r.Variant == q.Variant);
	private static int Key(string version) => ReleaseVersion.TryParse(version, out var key) ? key.Key : 0;

	private static ReleaseTarget[] AudienceTargets(ReleaseNote note, ReleaseNoteQuery query, DateTimeOffset now, bool preview) =>
		note.Targets.Where(t => (query.Platform == null || query.Platform == t.Platform) &&
			(preview || (t.Available && (t.AvailableFrom == null || t.AvailableFrom <= now)))).ToArray();

	private static bool Compatible(ReleaseTarget target, ReleaseNoteQuery query) => target.Delivery != "ota" ||
		(ReleaseVersion.TryParse(query.NativeVersion, out var client) && ReleaseVersion.TryParse(target.NativeVersion, out var needed) &&
		 client == needed && !string.IsNullOrEmpty(query.Channel) && !string.IsNullOrEmpty(query.RuntimeVersion) &&
		 target.Channel == query.Channel && target.RuntimeVersion == query.RuntimeVersion);

	internal static bool BuildAllows(string build)
	{
		if (!Version.TryParse(build, out var minimum))
			return false;
		if (!Version.TryParse(ReleaseNotesConfig.RunningBuild, out var running))
			running = Assembly.GetEntryAssembly()?.GetName().Version;
		return running != null && running.Major >= 4
			? NormalizeBuild(running) >= NormalizeBuild(minimum)
			: ReleaseNotesConfig.DevelopmentBuildIsNewest;
	}

	private static Version NormalizeBuild(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

	private static bool Allows(ReleaseNoteItem item, ReleaseNote note, ReleaseTarget[] targets, bool admin, AcademyEntitlements holds)
	{
		if ((item.Audience != ReleaseAudience.Everyone || item.Category == ReleaseCategory.ActionRequired) && !admin)
			return false;
		var variants = item.Visibility.Where(k => k.StartsWith("variant:", StringComparison.OrdinalIgnoreCase)).Select(k => k[8..]).ToArray();
		var platforms = item.Visibility.Where(k => k.StartsWith("platform:", StringComparison.OrdinalIgnoreCase)).Select(k => k[9..]).ToArray();
		var hosting = item.Visibility.Where(k => k.StartsWith("hosting:", StringComparison.OrdinalIgnoreCase)).Select(k => k[8..]).ToArray();
		return (variants.Length == 0 || variants.Contains(note.Variant, StringComparer.OrdinalIgnoreCase)) &&
			(platforms.Length == 0 || targets.Any(t => platforms.Contains(t.Platform, StringComparer.OrdinalIgnoreCase))) &&
			(hosting.Length == 0 || hosting.Contains(SelfHosted ? "selfhosted" : "saas", StringComparer.OrdinalIgnoreCase)) &&
			holds.Allows(string.Join(",", item.Visibility.Where(k => !k.StartsWith("variant:", StringComparison.OrdinalIgnoreCase) &&
				!k.StartsWith("platform:", StringComparison.OrdinalIgnoreCase) && !k.StartsWith("hosting:", StringComparison.OrdinalIgnoreCase))));
	}

	private static ReleaseView Render(ReleaseNote note, string locale, IReadOnlyList<ReleaseItemView> items,
		IReadOnlyList<ReleaseTarget> targets, bool installed, bool unread, bool isPublic)
	{
		var summary = ReleaseNoteRendering.Render(Localize(isPublic ? note.PublicSummary : note.Summary, locale), !isPublic);
		return new(note.Product, note.Variant, note.Version, note.Kind, note.PublishedOn ?? DateTimeOffset.MinValue,
			Localize(isPublic ? note.PublicTitle : note.Title, locale), summary.Html, summary.Text, unread, note.Security,
			isPublic ? null : note.CoreBuild, installed, note.Status == ReleaseNoteStatus.Preview,
			note.FeaturedDays, note.Minutes, targets, items, SbomViews(note, targets));
	}

	/// <summary>
	/// The release's SBOMs; an Omni release lists those of platforms the reader can see and its whole-build SBOMs. A
	/// self-hosted (Snapshot) installation holds no SBOM documents, so its list has no download paths.
	/// </summary>
	internal static ReleaseSbomView[] SbomViews(ReleaseNote note, IReadOnlyList<ReleaseTarget> targets)
	{
		var downloads = !IsMode("Snapshot");
		return (note.Sboms ?? []).Where(s => s != null && (note.Product != ReleaseProduct.Omni || string.IsNullOrEmpty(s.Platform) ||
				targets.Any(t => t.Platform == s.Platform)))
			.Select(s => new ReleaseSbomView(s.Subject, s.Variant, s.Platform, s.Architecture, s.Format, s.SpecVersion, s.Sha256,
				s.Bytes, s.Components, downloads ? SbomPath(s.Sha256) : null)).ToArray();
	}

	public static string SbomPath(string sha256) => "/api/v4/ReleaseNotes/Sboms/" + sha256;

	public async Task<ReleaseSbom> FindPublishedSbomAsync(string sha256, CancellationToken cancellationToken)
	{
		if (!Enabled || !ReleaseSbomFormat.IsSha256(sha256))
			return null;
		var notes = await ReadCatalogAsync(cancellationToken);
		var now = DateTimeOffset.UtcNow;
		return notes.Releases.Where(r => IsLive(r, now)).SelectMany(r => r.Sboms ?? [])
			.FirstOrDefault(s => s != null && s.Sha256 == sha256);
	}

	private static ReleaseItemView RenderItem(ReleaseNoteItem item, string locale, AcademyEntitlements holds, bool isPublic)
	{
		var body = ReleaseNoteRendering.Render(Localize(item.Body, locale), !isPublic);
		var lesson = isPublic ? null : AcademyCatalog.Find(item.LessonId);
		var lessonUrl = lesson != null && holds.Allows(AcademyManifests.FindLesson(item.LessonId)?.VisibilityKeys) ? AcademyCatalog.LessonUrl(SystemBehaviorConfig.AcademyUrl, lesson) : null;
		return new(item.Key, item.Category, Localize(item.Title, locale), body.Html, body.Text,
			!isPublic && ReleaseNoteRendering.IsPagePath(item.PagePath) ? item.PagePath : null,
			!isPublic && ReleaseNoteRendering.IsAppRoute(item.AppRoute) ? item.AppRoute : null, lessonUrl,
			ReleaseNoteRendering.IsAllowed(item.DocsUrl) ? item.DocsUrl : null,
			ReleaseNoteRendering.IsAllowed(item.MediaUrl) ? item.MediaUrl : null,
			Localize(item.AltText, locale), item.DueDate, item.ResolvedIn, item.Audience == ReleaseAudience.DepartmentAdmins,
			isPublic ? item.Visibility.Where(v => v.StartsWith("platform:", StringComparison.OrdinalIgnoreCase) || v.StartsWith("variant:", StringComparison.OrdinalIgnoreCase)).ToArray() : item.Visibility);
	}

	private static string Localize(IReadOnlyDictionary<string, string> map, string locale) =>
		map == null ? "" : AcademyManifests.Text(map, locale) ?? "";
}
