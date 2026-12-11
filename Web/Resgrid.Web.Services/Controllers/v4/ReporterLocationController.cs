using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;

namespace Resgrid.Web.Services.Controllers.v4;

[Route("api/v{VersionId:apiVersion}/[controller]")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
[Authorize(Policy = ResgridResources.Call_View)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ReporterLocationController(IReporterLocationService locations) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor => HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("Status")]
	public async Task<IActionResult> Status(string itemId, CancellationToken token) =>
		Actor == null ? Forbid() : Result(await locations.StatusAsync(Actor, itemId, token));

	[HttpPost("Request")]
	public async Task<IActionResult> RequestLocation(Input input, CancellationToken token) =>
		Actor == null ? Forbid() : Result(await locations.RequestAsync(Actor, input?.ItemId, input?.Revision ?? -1,
			input?.Permission == true, input?.Language, token));

	[HttpPost("Revoke")]
	public async Task<IActionResult> Revoke(Input input, CancellationToken token) =>
		Actor == null ? Forbid() : Result(await locations.RevokeAsync(Actor, input?.ItemId, input?.Revision ?? -1, token));

	[HttpPost("Review")]
	public async Task<IActionResult> Review(Input input, CancellationToken token) =>
		Actor == null ? Forbid() : Result(await locations.ReviewAsync(Actor, input?.ItemId, input?.Revision ?? -1, input?.Accept == true, input?.Reason, token));

	[HttpPost("ApplyIncidentPoint")]
	[Authorize(Policy = ResgridResources.Call_Update)]
	public async Task<IActionResult> ApplyIncidentPoint(Input input, CancellationToken token) =>
		Actor == null ? Forbid() : Result(await locations.ApplyIncidentPointAsync(Actor, input?.ItemId, input?.Revision ?? -1, token));

	private IActionResult Result(ReporterLocationState result) => result == null ? NotFound() : Ok(result);
	public sealed record Input(string ItemId, int Revision, bool Permission, string Language, bool Accept, string Reason);
}
