using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Services.ReleaseNotes;

namespace Resgrid.Web.Services.Controllers.v4;

/// <summary>Private build evidence intake for registered CI producers.</summary>
[ApiController]
[AllowAnonymous] // A producer credential is mandatory and validated independently of member authentication.
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/v{VersionId:apiVersion}/ReleaseNotes/Builds")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
public sealed partial class ReleaseBuildsController(IReleaseBuildRepository builds) : ControllerBase
{
	/// <summary>Verifies a scoped CI or Software Factory producer credential without reading or mutating catalog state.</summary>
	[HttpGet("Verify")]
	public IActionResult Verify()
	{
		if (!ReleaseNotesService.IsMode("Author"))
			return NotFound();
		var token = Request.Headers["X-Resgrid-Release-Producer"].ToString();
		if (token.Length is < 32 or > 256)
			return Unauthorized();
		var producer = Authenticate(token);
		if (producer == null)
			return Unauthorized();
		return Ok(new
		{
			name = producer.Name,
			provider = producer.Provider,
			project = producer.Project,
			product = producer.Product,
			pipelines = producer.Pipelines,
			refs = producer.Refs
		});
	}

	/// <summary>Records an idempotent build receipt.</summary>
	[HttpPost]
	[RequestSizeLimit(1_048_576)]
	public async Task<IActionResult> Submit(ReleaseBuildSubmission submission, CancellationToken ct)
	{
		if (!ReleaseNotesService.IsMode("Author"))
			return NotFound();
		var token = Request.Headers["X-Resgrid-Release-Producer"].ToString();
		if (token.Length is < 32 or > 256)
			return Unauthorized();
		var producer = Authenticate(token);
		if (producer == null)
			return Unauthorized();
		if (!Valid(submission))
			return BadRequest(new { error = "Invalid build receipt." });
		if (producer.Provider != submission.Provider || producer.Project != submission.Project || producer.Product != submission.Product ||
			!producer.Pipelines.Contains(submission.Pipeline, StringComparer.Ordinal) ||
			!producer.Refs.Any(pattern => RefMatches(pattern, submission.Ref)))
			return StatusCode(403);

		try
		{
			var receipt = await builds.SubmitAsync(producer.Name, submission, ct);
			return StatusCode(receipt.Duplicate ? 200 : 201, new { buildId = receipt.BuildId });
		}
		catch (ReleaseNoteConflictException)
		{
			return Conflict(new { error = "The submission key already exists with different content." });
		}
		catch (ArgumentException)
		{
			return BadRequest(new { error = "Invalid correction reference." });
		}
	}

	/// <summary>
	/// Attaches a CycloneDX (1.2+) or SPDX (2.2+) JSON SBOM to one of the producer's build receipts. The body is the
	/// document, optionally gzip-compressed (<c>Content-Encoding: gzip</c>), up to 50 MiB expanded. <paramref name="subject"/>
	/// names the receipt artifact it describes (narrowed by platform, architecture or variant when names repeat); leave it
	/// out, along with those three, for an SBOM of the whole build. A build has one SBOM per subject: the same document
	/// again returns 200, a different one 409.
	/// </summary>
	[HttpPost("{buildId:guid}/Sboms")]
	[RequestSizeLimit(ReleaseSbomFormat.MaxBytes)]
	public async Task<IActionResult> AttachSbom(Guid buildId, [FromQuery] string subject, [FromQuery] string platform,
		[FromQuery] string architecture, [FromQuery] string variant, CancellationToken ct)
	{
		if (!ReleaseNotesService.IsMode("Author"))
			return NotFound();
		var token = Request.Headers["X-Resgrid-Release-Producer"].ToString();
		if (token.Length is < 32 or > 256)
			return Unauthorized();
		var producer = Authenticate(token);
		if (producer == null)
			return Unauthorized();
		// Without a subject these would be ignored and the document would stand for the whole build.
		if (string.IsNullOrWhiteSpace(subject) && !(string.IsNullOrEmpty(platform) && string.IsNullOrEmpty(architecture) && string.IsNullOrEmpty(variant)))
			return BadRequest(new { error = "Name the subject that platform, architecture or variant narrows." });
		var build = await builds.GetAsync(buildId, ct);
		if (build == null || !string.Equals(build.Producer, producer.Name, StringComparison.Ordinal))
			return NotFound();

		var encoding = Request.Headers.ContentEncoding.ToString().Trim();
		var compressed = encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase);
		if (!compressed && encoding.Length > 0 && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
			return StatusCode(415, new { error = "Send the SBOM as JSON, optionally with Content-Encoding: gzip." });
		using var received = new System.IO.MemoryStream();
		var chunk = new byte[81920];
		int read;
		while ((read = await Request.Body.ReadAsync(chunk, ct)) > 0)
		{
			if (received.Length + read > ReleaseSbomFormat.MaxBytes)
				return StatusCode(413, new { error = "The SBOM is larger than 50 MiB." });
			received.Write(chunk, 0, read);
		}
		received.Position = 0;
		var content = compressed ? ReleaseSbomFormat.Decompress(received, ReleaseSbomFormat.MaxBytes) : received.ToArray();
		if (content == null)
			return compressed ? BadRequest(new { error = "The gzip body is malformed or expands past 50 MiB." })
				: StatusCode(413, new { error = "The SBOM is larger than 50 MiB." });
		var reading = ReleaseSbomFormat.Read(content, out var problem);
		if (reading == null)
			return BadRequest(new { error = problem });
		if (ContainsSecret(Encoding.UTF8.GetString(content)))
			return BadRequest(new { error = "The SBOM contains what looks like a credential." });

		ReleaseBuildArtifact artifact = null;
		if (!string.IsNullOrWhiteSpace(subject))
		{
			var matches = (build.Source.Artifacts ?? []).Where(a => a != null && a.Name == subject &&
				(platform == null || a.Platform == platform) && (architecture == null || a.Architecture == architecture) &&
				(variant == null || a.Variant == variant)).ToArray();
			if (matches.Length != 1)
				return BadRequest(new { error = matches.Length == 0
					? "No artifact of this build matches the subject."
					: "Several artifacts of this build match; add platform, architecture or variant." });
			artifact = matches[0];
		}

		var sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
		var sbom = new ReleaseBuildSbom(Guid.NewGuid(), build.Id, artifact?.Name ?? "", artifact?.Variant ?? "", artifact?.Platform ?? "",
			artifact?.Architecture ?? "", artifact?.Digest, reading.Format, reading.SpecVersion, sha256, content.LongLength,
			reading.Components, DateTimeOffset.UtcNow);
		try
		{
			var receipt = await builds.AttachSbomAsync(sbom, ReleaseSbomFormat.Compress(content), ct);
			return StatusCode(receipt.Duplicate ? 200 : 201, new
			{
				sbomId = receipt.SbomId, sha256, format = reading.Format, specVersion = reading.SpecVersion, components = reading.Components
			});
		}
		catch (ReleaseNoteConflictException)
		{
			return Conflict(new { error = "This build already has a different SBOM for that subject." });
		}
	}

	private sealed record Producer(string Name, string Provider, string Project, string Product, string TokenSha256, string[] Pipelines, string[] Refs);

	private static Producer Authenticate(string token)
	{
		if (string.IsNullOrWhiteSpace(ReleaseNotesConfig.BuildProducers))
			return null;
		Producer[] grants;
		try
		{
			grants = JsonSerializer.Deserialize<Producer[]>(ReleaseNotesConfig.BuildProducers,
				new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
		}
		catch (JsonException)
		{
			return null;
		}
		var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
		return grants?.FirstOrDefault(g => g != null && Fits(g.Name, 100) && g.TokenSha256 is { Length: 64 } &&
			g.Pipelines is { Length: > 0 } && g.Refs is { Length: > 0 } &&
			CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(digest), Encoding.ASCII.GetBytes(g.TokenSha256.ToUpperInvariant())));
	}

	internal static bool RefMatches(string pattern, string gitRef)
	{
		if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(gitRef))
			return false;
		if (pattern.EndsWith('*') && pattern.Length > 1 && !pattern[..^1].Contains('*'))
			return gitRef.StartsWith(pattern[..^1], StringComparison.Ordinal);
		return string.Equals(pattern, gitRef, StringComparison.Ordinal);
	}

	internal static bool ContainsSecret(string text) => !string.IsNullOrEmpty(text) && SecretPattern().IsMatch(text);

	[GeneratedRegex(@"(?:-----BEGIN (?:[A-Z ]+ )?PRIVATE KEY-----|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|chr_[A-Za-z0-9_-]{16,})", RegexOptions.CultureInvariant)]
	private static partial Regex SecretPattern();

	private static bool Fits(string value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max;
	private static bool Valid(ReleaseBuildSubmission s) => s != null && s.Schema == 1 &&
		Fits(s.Provider, 40) && Fits(s.Project, 100) && Fits(s.Pipeline, 150) && Fits(s.Run, 100) && s.Attempt is > 0 and <= 1000 &&
		Fits(s.Job, 150) && s.Status is "succeeded" or "failed" or "cancelled" &&
		s.Product is "core" or "omni" or "relay" && Fits(s.Build, 100) && Fits(s.Ref, 200) &&
		Fits(s.Commit, 128) && s.BaseCommit?.Length is null or <= 128 &&
		(s.RunUrl == null || ReleaseNoteRendering.IsAllowedRunUrl(s.RunUrl)) &&
		s.CompletedUtc != default && s.CompletedUtc <= DateTimeOffset.UtcNow.AddMinutes(10) &&
		s.Notes is { Length: <= 100000 } && !ContainsSecret(s.Notes) &&
		s.Artifacts is { Length: <= 100 } && s.Changes is { Length: <= 250 } &&
		s.Artifacts.All(a => a != null && Fits(a.Name, 120) && a.Variant?.Length is null or <= 20 &&
			a.Platform?.Length is null or <= 20 && a.Architecture?.Length is null or <= 20 &&
			a.Version?.Length is null or <= 100 && a.Registry?.Length is null or <= 300 &&
			(a.Digest == null || a.Digest.Length == 71 && a.Digest.StartsWith("sha256:", StringComparison.Ordinal) && a.Digest[7..].All(Uri.IsHexDigit))) &&
		s.Changes.All(c => c != null && Fits(c.Key, 200) && Fits(c.Text, 12000) && !ContainsSecret(c.Text) && c.Reverts?.Length is null or <= 200 &&
			(c.Variants == null || c.Variants.Length <= 5 && c.Variants.All(v => Fits(v, 20))) &&
			(c.Platforms == null || c.Platforms.Length <= 8 && c.Platforms.All(v => Fits(v, 20))));
}
