using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Services.ReleaseNotes;

public sealed class ReleaseNoteSyncService(IReleaseFeedRepository repository)
{
	public const int MaxBytes = 16 * 1024 * 1024;
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 24 };

	private static readonly HttpClient Client = new(new SocketsHttpHandler
	{
		AllowAutoRedirect = false,
		AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
		UseCookies = false,
		PooledConnectionLifetime = TimeSpan.FromMinutes(10)
	}) { Timeout = TimeSpan.FromSeconds(30) };

	public async Task SyncAsync(CancellationToken ct)
	{
		if (!ReleaseNotesService.IsMode("Mirror") || !ReleaseNotesConfig.UseCatalog)
			return;
		if (!Uri.TryCreate(ReleaseNotesConfig.FeedUrl, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https" ||
			!string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) ||
			!string.IsNullOrEmpty(endpoint.Fragment) || string.IsNullOrWhiteSpace(ReleaseNotesConfig.FeedSource))
			throw new InvalidOperationException("Configure the trusted HTTPS release notes endpoint and source.");

		var now = DateTimeOffset.UtcNow;
		var checkpoint = await repository.GetCheckpointAsync(ct);
		var same = checkpoint.Source == ReleaseNotesConfig.FeedSource && checkpoint.Scope == ReleaseNotesConfig.FeedScope;
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
		deadline.CancelAfter(TimeSpan.FromSeconds(30));
		var token = deadline.Token;
		try
		{
			var fetch = await FetchAsync(endpoint, same ? checkpoint.Revision : null, token);
			if (fetch.NotModified)
			{
				await repository.RecordSyncStatusAsync(now, null, token);
				return;
			}
			var feed = fetch.Feed;
			if (feed == null)
			{
				var fullFetch = await FetchAsync(endpoint, null, token);
				feed = fullFetch.Feed ?? throw new InvalidDataException("Could not reconcile the release notes feed.");
			}
			Validate(feed, checkpoint);
			if (feed.Full || feed.Through != checkpoint.Revision)
				await repository.ApplyAsync(feed, checkpoint, token);
			else
				await repository.RecordSyncStatusAsync(now, null, token);
		}
		// The 30-second deadline and HttpClient timeout are failures to record; only the caller's cancellation is not.
		catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
		{
			try { await repository.RecordSyncStatusAsync(now, ex.Message, ct); } catch { /* Best-effort telemetry. */ }
			throw;
		}
	}

	public async Task ImportEmbeddedAsync(CancellationToken ct)
	{
		if (!ReleaseNotesConfig.UseCatalog || (!ReleaseNotesService.IsMode("Mirror") && !ReleaseNotesService.IsMode("Snapshot")) ||
			ReleaseNotesConfig.FeedScope != "public")
			return;
		await using var source = typeof(ReleaseFeed).Assembly.GetManifestResourceStream("Resgrid.ReleaseNotes.Snapshot.json");
		if (source == null)
			return;
		var feed = await ParseAsync(source, ct);
		if (feed.Schema == 0 || !feed.Full || feed.Scope != "public" || feed.Source != ReleaseNotesConfig.FeedSource)
			return;
		var checkpoint = await repository.GetCheckpointAsync(ct);
		if (checkpoint.Scope == "restricted" || checkpoint.Source == feed.Source && checkpoint.Revision >= feed.Through)
			return;
		Validate(feed, checkpoint);
		await repository.ApplyAsync(feed, checkpoint, ct);
	}

	public async Task<ReleaseFeed> ImportAsync(Stream source, bool apply, CancellationToken ct)
	{
		if (!ReleaseNotesService.IsMode("Mirror") && !ReleaseNotesService.IsMode("Snapshot"))
			throw new InvalidOperationException("Import requires Mirror or Snapshot mode.");
		var checkpoint = await repository.GetCheckpointAsync(ct);
		var feed = await ParseAsync(source, ct);
		Validate(feed, checkpoint);
		if (!feed.Full)
			throw new InvalidDataException("Offline import requires a full snapshot.");
		if (apply)
			await repository.ApplyAsync(feed, checkpoint, ct);
		return feed;
	}

	private static async Task<(ReleaseFeed Feed, bool NotModified)> FetchAsync(Uri endpoint, long? since, CancellationToken ct)
	{
		var url = new UriBuilder(endpoint);
		if (since.HasValue)
			url.Query = FormattableString.Invariant($"since={since}&source={Uri.EscapeDataString(ReleaseNotesConfig.FeedSource)}");
		using var request = new HttpRequestMessage(HttpMethod.Get, url.Uri);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
		if (ReleaseNotesConfig.FeedScope == "restricted")
		{
			if (string.IsNullOrWhiteSpace(ReleaseNotesConfig.FeedToken))
				throw new InvalidOperationException("The restricted feed requires a replication credential.");
			request.Headers.Add("X-Resgrid-Release-Replication", ReleaseNotesConfig.FeedToken);
		}
		using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
		if (response.StatusCode == HttpStatusCode.NotModified)
			return (null, true);
		if (response.StatusCode == HttpStatusCode.Conflict)
			return (null, false);
		response.EnsureSuccessStatusCode();
		if (response.Content.Headers.ContentLength is > MaxBytes)
			throw new InvalidDataException("Release feed exceeds its size limit.");
		await using var body = await response.Content.ReadAsStreamAsync(ct);
		return (await ParseAsync(body, ct), false);
	}

	private static async Task<ReleaseFeed> ParseAsync(Stream body, CancellationToken ct)
	{
		using var bounded = new MemoryStream();
		var buffer = new byte[8192];
		int read;
		while ((read = await body.ReadAsync(buffer, ct)) > 0)
		{
			if (bounded.Length + read > MaxBytes)
				throw new InvalidDataException("Release feed exceeds its size limit.");
			await bounded.WriteAsync(buffer.AsMemory(0, read), ct);
		}

		bounded.Position = 0;
		return await JsonSerializer.DeserializeAsync<ReleaseFeed>(bounded, Json, ct) ??
			throw new InvalidDataException("No release feed was supplied.");
	}

	internal static void Validate(ReleaseFeed feed, ReleaseFeedCheckpoint checkpoint)
	{
		if (feed.Schema != 1 || feed.Source != ReleaseNotesConfig.FeedSource || string.IsNullOrWhiteSpace(feed.Source) ||
			feed.Scope != ReleaseNotesConfig.FeedScope || feed.Scope is not ("restricted" or "public") || feed.Through < 0 ||
			feed.Entries is not { Length: <= 10000 })
			throw new InvalidDataException("The release feed scope, source or schema is invalid.");
		var same = checkpoint.Source == feed.Source && checkpoint.Scope == feed.Scope;
		if ((!feed.Full && !same) || (same && feed.Through < checkpoint.Revision))
			throw new InvalidDataException("The release feed is older than the local checkpoint.");

		var seen = new HashSet<(ReleaseProduct, string, string)>();
		var last = feed.Full ? 0 : checkpoint.Revision;
		foreach (var entry in feed.Entries)
		{
			if (entry == null || (feed.Full ? entry.Revision <= 0 : entry.Revision <= checkpoint.Revision) ||
				entry.Revision < last || entry.Revision > feed.Through || !Enum.IsDefined(entry.Product) ||
				!ReleaseNotesAdminService.ValidLine(entry.Product, entry.VariantKey) ||
				!ReleaseVersion.TryParse(entry.Version, out var version) || version.ToString() != entry.Version ||
				!seen.Add((entry.Product, entry.VariantKey, entry.Version)))
				throw new InvalidDataException("Invalid or duplicate release-feed entry.");
			last = entry.Revision;

			if (entry.Op == "delete" && !feed.Full && entry.Release == null)
				continue;
			if (entry.Op != "upsert" || entry.Release is not { Status: ReleaseNoteStatus.Live } release ||
				entry.Product != release.Product || entry.VariantKey != release.Variant || entry.Version != release.Version ||
				release.InternalNotes != null || release.SourceNotes != null || release.BuildIds?.Length != 0 || release.Shipments?.Length != 0 || release.Deliveries?.Length != 0 ||
				release.ChangeAliases?.Length != 0 || release.Dispositions?.Length != 0 || !release.PublishedOn.HasValue ||
				!Enum.IsDefined(release.Kind) || release.FeaturedDays is < 0 or > 365 || release.Items is not { Length: > 0 and <= 200 } ||
				release.Title == null || !release.Title.TryGetValue("en", out var title) || string.IsNullOrWhiteSpace(title) ||
				release.Summary == null || release.Targets is not { Length: <= 8 } ||
				(release.Sboms != null && (release.Sboms.Length > 100 || release.Sboms.Any(s => s == null || s.BuildId != Guid.Empty ||
					!ReleaseSbomFormat.IsSha256(s.Sha256) || s.Format is not (ReleaseSbomFormat.CycloneDx or ReleaseSbomFormat.Spdx) ||
					s.Subject?.Length > 120 || s.Variant?.Length > 20 || s.Platform?.Length > 20 || s.Architecture?.Length > 20 ||
					s.Build?.Length > 100 || s.SpecVersion?.Length > 20 || s.ArtifactDigest?.Length > 71 || s.Bytes < 0 || s.Components < 0))) ||
				release.Targets.Any(t => t == null || !ReleaseNotesAdminService.Platforms.Contains(t.Platform) ||
					(!string.IsNullOrWhiteSpace(t.Destination) && !ReleaseNoteRendering.IsAllowedDestination(release.Product, t.Destination))) ||
				release.Items.Any(i => i == null || i.InternalReference != null || i.SourceBuildIds?.Length != 0 ||
					i.SuggestionFingerprint != null || !Enum.IsDefined(i.Category) || !Enum.IsDefined(i.Audience) ||
					(!string.IsNullOrWhiteSpace(i.DocsUrl) && !ReleaseNoteRendering.IsAllowed(i.DocsUrl)) ||
					(!string.IsNullOrWhiteSpace(i.MediaUrl) && !ReleaseNoteRendering.IsAllowed(i.MediaUrl)) ||
					i.Title == null || i.Body == null || i.AltText == null || i.Visibility == null || i.Visibility.Any(v => v == null) ||
					string.IsNullOrWhiteSpace(i.Key) || (feed.Scope == "public" && (!i.Public || i.Audience != ReleaseAudience.Everyone ||
						i.Category == ReleaseCategory.ActionRequired || i.PagePath != null || i.AppRoute != null || i.LessonId != null))))
				throw new InvalidDataException("Invalid release-feed content.");
		}
	}
}
