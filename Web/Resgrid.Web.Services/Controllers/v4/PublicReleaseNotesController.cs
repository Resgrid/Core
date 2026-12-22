using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Resgrid.Config;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Services.ReleaseNotes;

namespace Resgrid.Web.Services.Controllers.v4;

/// <summary>Anonymous public changelog. Results contain only the approved public edition.</summary>
[ApiController]
[AllowAnonymous]
[EnableCors("ReleaseNotesPublic")]
[Route("api/v{VersionId:apiVersion}/ReleaseNotes")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
public sealed class PublicReleaseNotesController(IReleaseNotesService notes, IMemoryCache cache = null,
	IReleaseBuildRepository builds = null) : ControllerBase
{
	private static bool Enabled => ReleaseNotesService.Enabled && ReleaseNotesService.IsMode("Author");

	/// <summary>Lists public releases with cursor pagination.</summary>
	[HttpGet("Public")]
	[HttpHead("Public")]
	public async Task<IActionResult> Public(string product, string variant, string platform, string locale, string cursor,
		CancellationToken ct, int take = 20)
	{
		if (!Enabled)
			return NotFound();
		var line = ReleaseProduct.Omni;
		if (take is < 1 or > 50 || !ReleaseNotesRequest.ValidLocale(locale) ||
			(product != null && !ReleaseNotesRequest.TryProduct(product, out line)) ||
			!ReleaseNotesRequest.ValidTarget(line, variant, platform))
			return BadRequest();

		var filter = JsonSerializer.Serialize(new { product, variant, platform, locale });
		Cursor anchor = null;
		if (cursor != null && !TryDecode(cursor, filter, out anchor))
			return BadRequest();

		var history = await notes.GetPublicHistoryAsync(locale ?? "en", ct);
		// Only first pages are memoized: the cursor is caller-chosen, so keying on it would let anonymous callers fill the shared,
		// unbounded IMemoryCache. Later pages are a cheap filter over the already-cached history.
		var cacheKey = cursor == null ? $"PublicReleaseNotes:list:{history.Generation}:{filter}:{take}" : null;
		if (cacheKey != null && cache != null && cache.TryGetValue(cacheKey, out CachedPayload cached))
			return Respond(cached);

		var rows = history.Releases.Where(r => (product == null || r.Product == line) &&
			(variant == null || r.Variant == variant) && (platform == null || r.Targets.Any(t => t.Platform == platform)) &&
			(anchor == null || After(r, anchor))).Take(take + 1).ToArray();
		var next = rows.Length > take ? Encode(rows[take - 1], filter) : null;
		var payload = BuildPayload(new { items = rows.Take(take).Select(Summary).ToArray(), nextCursor = next });
		if (cacheKey != null)
			cache?.Set(cacheKey, payload, TimeSpan.FromSeconds(60));
		return Respond(payload);
	}

	/// <summary>Returns the public edition of a shipped release.</summary>
	[HttpGet("PublicRelease")]
	[HttpHead("PublicRelease")]
	public async Task<IActionResult> PublicRelease(string product, string variant, string version, string locale, CancellationToken ct)
	{
		if (!Enabled)
			return NotFound();
		if (!ReleaseNotesRequest.TryProduct(product, out var line) || !ReleaseVersion.TryParse(version, out var key) ||
			!ReleaseNotesRequest.ValidLocale(locale) || !ReleaseNotesRequest.ValidTarget(line, variant, null) ||
			(line == ReleaseProduct.Omni && string.IsNullOrEmpty(variant)))
			return BadRequest();

		var history = await notes.GetPublicHistoryAsync(locale ?? "en", ct);
		var cacheKey = $"PublicReleaseNotes:detail:{history.Generation}:{line}:{variant}:{key}:{locale ?? "en"}";
		if (cache != null && cache.TryGetValue(cacheKey, out CachedPayload cached))
			return Respond(cached);

		var entry = history.Releases.FirstOrDefault(r => r.Product == line && r.Variant == (variant ?? "") && r.Version == key.ToString());
		if (entry == null)
			return NotFound();
		// The payload is cached for every reader, so its links come from configuration and never from the caller's Host header.
		var apiBase = (SystemBehaviorConfig.ResgridApiBaseUrl ?? "").TrimEnd('/');
		var payload = BuildPayload(new
		{
			release = Summary(entry),
			items = entry.Items.Select(i => new
			{
				category = i.Category.ToString(), title = i.Title, bodyHtml = i.BodyHtml, bodyText = i.BodyText,
				docsUrl = i.DocsUrl, mediaUrl = i.MediaUrl, altText = i.AltText
			}).ToArray(),
			sboms = (entry.Sboms ?? []).Select(s => new
			{
				subject = s.Subject, variant = s.Variant, platform = s.Platform, architecture = s.Architecture, format = s.Format,
				specVersion = s.SpecVersion, sha256 = s.Sha256, bytes = s.Bytes, components = s.Components,
				url = apiBase + s.Path
			}).ToArray()
		});
		cache?.Set(cacheKey, payload, TimeSpan.FromSeconds(60));
		return Respond(payload);
	}

	/// <summary>
	/// Downloads an SBOM that a live release publishes, exactly as its producer uploaded it. A Mirror sends the reader on
	/// to the Author it replicates; other installations hold only the SBOM list.
	/// </summary>
	[HttpGet("Sboms/{sha256}")]
	[HttpHead("Sboms/{sha256}")]
	public async Task<IActionResult> Sbom(string sha256, CancellationToken ct)
	{
		if (!ReleaseNotesService.Enabled)
			return NotFound();
		if (!ReleaseSbomFormat.IsSha256(sha256))
			return BadRequest();
		var published = await notes.FindPublishedSbomAsync(sha256, ct);
		if (published == null)
			return NotFound();
		if (ReleaseNotesService.IsMode("Mirror"))
		{
			return Uri.TryCreate(ReleaseNotesConfig.FeedUrl, UriKind.Absolute, out var feed) && feed.Scheme == Uri.UriSchemeHttps
				? Redirect(feed.GetLeftPart(UriPartial.Authority) + ReleaseNotesService.SbomPath(published.Sha256))
				: NotFound();
		}
		if (!ReleaseNotesService.IsMode("Author") || builds == null)
			return NotFound();
		var document = await builds.GetSbomDocumentAsync(sha256, ct);
		if (document == null)
			return NotFound();

		var etag = "\"" + sha256 + "\"";
		Response.Headers.ETag = etag;
		Response.Headers.CacheControl = "public, max-age=3600";
		Response.Headers.Vary = "Accept-Encoding";
		if (Request.GetTypedHeaders().IfNoneMatch?.Any(candidate => candidate.Tag == etag || candidate.Tag == "*") == true)
			return StatusCode(304);
		var name = SafeName(string.IsNullOrEmpty(published.Subject) ? "build" : published.Subject) + "-" + SafeName(published.Build) +
			ReleaseSbomFormat.Extension(document.Format);
		var type = ReleaseSbomFormat.ContentType(document.Format);
		if (Request.GetTypedHeaders().AcceptEncoding?.Any(e => e.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) &&
			(e.Quality ?? 1) > 0) == true)
		{
			Response.Headers.ContentEncoding = "gzip";
			return File(document.Compressed, type, name);
		}
		var content = ReleaseSbomFormat.Decompress(document.Compressed, ReleaseSbomFormat.MaxBytes);
		return content == null ? StatusCode(500) : File(content, type, name);
	}

	private static string SafeName(string value)
	{
		var safe = new string((value ?? "").Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-').ToArray()).Trim('-', '.');
		return safe.Length == 0 ? "sbom" : safe.Length > 80 ? safe[..80] : safe;
	}

	private sealed record CachedPayload(object Response, string ETag);

	private static CachedPayload BuildPayload(object response) =>
		new(response, "\"" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(response))) + "\"");

	private IActionResult Respond(CachedPayload payload)
	{
		Response.Headers.ETag = payload.ETag;
		Response.Headers.CacheControl = "public, max-age=60, must-revalidate";
		if (Request.GetTypedHeaders().IfNoneMatch?.Any(candidate => candidate.Tag == payload.ETag || candidate.Tag == "*") == true)
			return StatusCode(304);
		return Ok(payload.Response);
	}

	private static object Summary(ReleaseView r) => new
	{
		product = r.Product.ToString().ToLowerInvariant(), variant = r.Variant, version = r.Version, publishedOn = r.PublishedOn,
		kind = (r.Kind == ReleaseKind.Security && !r.Items.Any(i => i.Category == ReleaseCategory.Security) ? ReleaseKind.Maintenance : r.Kind).ToString(), title = r.Title, summaryHtml = r.SummaryHtml, summaryText = r.SummaryText,
		security = r.Items.Any(i => i.Category == ReleaseCategory.Security), platforms = r.Targets.Select(t => t.Platform).ToArray()
	};

	private sealed record Cursor(string Filter, long Ticks, ReleaseProduct Product, string Variant, int Key);

	private static int Key(ReleaseView row) => ReleaseVersion.TryParse(row.Version, out var v) ? v.Key : 0;

	private static string Encode(ReleaseView r, string filter) => WebEncoders.Base64UrlEncode(
		JsonSerializer.SerializeToUtf8Bytes(new Cursor(filter, r.PublishedOn.UtcTicks, r.Product, r.Variant, Key(r))));

	private static bool TryDecode(string value, string filter, out Cursor cursor)
	{
		cursor = null;
		if (value.Length > 512)
			return false;
		try
		{
			cursor = JsonSerializer.Deserialize<Cursor>(WebEncoders.Base64UrlDecode(value));
			return cursor?.Filter == filter && Enum.IsDefined(cursor.Product) && cursor.Variant != null;
		}
		catch (Exception ex) when (ex is JsonException or FormatException)
		{
			return false;
		}
	}

	private static bool After(ReleaseView row, Cursor cursor)
	{
		var date = row.PublishedOn.UtcTicks.CompareTo(cursor.Ticks);
		if (date != 0)
			return date < 0;
		var line = row.Product.CompareTo(cursor.Product);
		if (line != 0)
			return line > 0;
		var variant = string.CompareOrdinal(row.Variant, cursor.Variant);
		return variant != 0 ? variant > 0 : Key(row) < cursor.Key;
	}
}
