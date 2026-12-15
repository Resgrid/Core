using System;
using System.Security.Cryptography;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Services.ReleaseNotes;

namespace Resgrid.Web.Services.Controllers.v4;

/// <summary>Release catalog exports for connected or offline installations.</summary>
[ApiController]
[AllowAnonymous]
[Route("api/v{VersionId:apiVersion}/ReleaseNotes")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
public sealed class ReleaseNotesFeedController(IReleaseFeedRepository repository) : ControllerBase
{
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	/// <summary>Exports only the public catalog.</summary>
	[HttpGet("PublicSnapshot")]
	[HttpHead("PublicSnapshot")]
	[EnableCors("ReleaseNotesPublic")]
	public Task<IActionResult> PublicSnapshot(long? since, string source, CancellationToken ct) => Export("public", since, source, ct);

	/// <summary>Exports the authenticated member catalog to authorized replicas.</summary>
	[HttpGet("Feed")]
	public Task<IActionResult> Feed(long? since, string source, CancellationToken ct) => Export("restricted", since, source, ct);

	private async Task<IActionResult> Export(string scope, long? since, string source, CancellationToken ct)
	{
		if (!ReleaseNotesService.IsMode("Author") || string.IsNullOrWhiteSpace(ReleaseNotesConfig.FeedSource))
			return NotFound();
		string readerName = null;
		if (scope == "restricted")
		{
			readerName = AuthenticateReader(Request.Headers["X-Resgrid-Release-Replication"].ToString());
			if (readerName == null)
			{
				Logging.LogWarning("Rejected unauthorized release-notes restricted feed request.");
				return Unauthorized();
			}
		}
		if (since < 0)
			return BadRequest();
		if (since.HasValue && source != ReleaseNotesConfig.FeedSource)
			return Conflict();

		try
		{
			var export = await repository.ExportAsync(scope, ReleaseNotesConfig.FeedSource, since, ct);
			var bytes = JsonSerializer.SerializeToUtf8Bytes(export, Json);
			if (bytes.Length > 16 * 1024 * 1024)
				return StatusCode(503);
			var etag = "\"" + Convert.ToHexString(SHA256.HashData(bytes)) + "\"";
			Response.Headers.CacheControl = scope == "restricted" ? "private, no-store" : "public, max-age=30, must-revalidate";
			Response.Headers.ETag = etag;
			if (readerName != null)
				Logging.LogInfo($"ReleaseNotesFeed served scope={scope} reader={readerName} since={since?.ToString() ?? "full"} through={export.Through} entries={export.Entries.Length}");
			if (Request.GetTypedHeaders().IfNoneMatch?.Any(candidate => candidate.Tag == etag || candidate.Tag == "*") == true)
				return StatusCode(304);
			return File(bytes, "application/json");
		}
		catch (ReleaseNoteConflictException)
		{
			return Conflict();
		}
	}

	private sealed record Reader(string Name, string TokenSha256);

	private static string AuthenticateReader(string value)
	{
		if (value.Length is < 32 or > 256 || string.IsNullOrWhiteSpace(ReleaseNotesConfig.ReplicationReaders))
			return null;
		Reader[] readers;
		try
		{
			readers = JsonSerializer.Deserialize<Reader[]>(ReleaseNotesConfig.ReplicationReaders, Json);
		}
		catch (JsonException)
		{
			return null;
		}
		var hash = Encoding.ASCII.GetBytes(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))));
		return readers?.FirstOrDefault(reader => reader?.TokenSha256 is { Length: 64 } expected &&
			!string.IsNullOrWhiteSpace(reader.Name) &&
			CryptographicOperations.FixedTimeEquals(hash, Encoding.ASCII.GetBytes(expected.ToUpperInvariant())))?.Name;
	}
}
