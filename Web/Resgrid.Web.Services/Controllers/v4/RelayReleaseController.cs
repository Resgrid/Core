using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Model.Services;
using Resgrid.Services.ReleaseNotes;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;

namespace Resgrid.Web.Services.Controllers.v4;

/// <summary>Read-only update and public release summaries for authenticated Relay installations.</summary>
[Route("api/v{VersionId:apiVersion}/ReleaseNotes")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class RelayReleaseController(IReleaseNotesService releaseNotes, IDepartmentsService departments) :
	V4AuthenticatedApiControllerbaseSystemAuth
{
	/// <summary>Checks for the newest available Relay update on the requested platform.</summary>
	[HttpGet("GetRelayUpdate")]
	public async Task<ActionResult<RelayUpdateResult>> GetRelayUpdate(string platform, string installedVersion, int? departmentId, CancellationToken ct)
	{
		if (!ReleaseNotesService.Enabled)
			return NotFound();
		if (platform is not ("windows" or "linux" or "macos" or "docker") ||
			!ReleaseVersion.TryParse(installedVersion, out _))
			return BadRequest();
		if (!await ValidDepartmentAsync(departmentId))
			return Forbid();

		var update = await releaseNotes.GetUpdateAsync(new(ReleaseProduct.Relay, Platform: platform, InstalledVersion: installedVersion), ct);
		var result = new RelayUpdateResult { Data = update, Status = ResponseHelper.Success, PageSize = update == null ? 0 : 1 };
		ResponseHelper.PopulateV4ResponseData(result);
		return Ok(result);
	}

	/// <summary>Returns public Relay summaries above an optional baseline plus the newest available update for non-interactive Relay callers.</summary>
	[HttpGet("GetRelayWhatsNew")]
	public async Task<ActionResult<RelayWhatsNewResult>> GetRelayWhatsNew(string platform, string installedVersion, string sinceVersion, int? departmentId, CancellationToken ct)
	{
		if (!ReleaseNotesService.Enabled)
			return NotFound();
		if (platform is not ("windows" or "linux" or "macos" or "docker") ||
			!ReleaseVersion.TryParse(installedVersion, out var installed) ||
			(sinceVersion != null && !ReleaseVersion.TryParse(sinceVersion, out _)))
			return BadRequest();
		if (!await ValidDepartmentAsync(departmentId))
			return Forbid();

		var floor = sinceVersion != null && ReleaseVersion.TryParse(sinceVersion, out var parsedSince) ? parsedSince.Key : 0;
		var update = await releaseNotes.GetUpdateAsync(new(ReleaseProduct.Relay, Platform: platform, InstalledVersion: installedVersion), ct);
		var history = await releaseNotes.GetPublicHistoryAsync("en", ct);
		var releases = history.Releases
			.Where(r => r.Product == ReleaseProduct.Relay &&
				r.Targets.Any(t => t.Platform == platform) &&
				ReleaseVersion.TryParse(r.Version, out var rv) &&
				rv.Key <= installed.Key && rv.Key > floor)
			.Take(20)
			.Select(r => new RelayPublicRelease(r.Version, r.Title, r.SummaryText, r.PublishedOn, r.Kind.ToString(), r.Security,
				r.Items.Select(i => new RelayPublicItem(i.Category.ToString(), i.Title, i.BodyText, i.DocsUrl)).ToArray()))
			.ToArray();

		var result = new RelayWhatsNewResult
		{
			Data = new RelayWhatsNewData(update, releases),
			Status = ResponseHelper.Success,
			PageSize = releases.Length
		};
		ResponseHelper.PopulateV4ResponseData(result);
		return Ok(result);
	}

	private async Task<bool> ValidDepartmentAsync(int? departmentId)
	{
		var effectiveDepartment = HttpContext.User.HasClaim(c => c.Type == Resgrid.Providers.Claims.ResgridClaimTypes.Data.ServiceAccount)
			? DepartmentId : GetEffectiveDepartmentId(departmentId);
		return effectiveDepartment > 0 && (!departmentId.HasValue || departmentId.Value == effectiveDepartment) &&
			await departments.GetDepartmentByIdAsync(effectiveDepartment, bypassCache: false) != null;
	}
}

public sealed class RelayUpdateResult : StandardApiResponseV4Base
{
	public ReleaseUpdate Data { get; set; }
}

public sealed record RelayPublicItem(string Category, string Title, string BodyText, string DocsUrl);
public sealed record RelayPublicRelease(string Version, string Title, string SummaryText, System.DateTimeOffset PublishedOn, string Kind, bool Security, RelayPublicItem[] Items);
public sealed record RelayWhatsNewData(ReleaseUpdate UpdateAvailable, RelayPublicRelease[] Releases);

public sealed class RelayWhatsNewResult : StandardApiResponseV4Base
{
	public RelayWhatsNewData Data { get; set; }
}
