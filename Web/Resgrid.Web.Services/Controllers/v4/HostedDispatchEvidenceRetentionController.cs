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
[Authorize(Policy = ResgridResources.Department_Update)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HostedDispatchEvidenceRetentionController(IHostedDispatchEvidenceRetentionService retention) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("Status")]
	public async Task<IActionResult> Status(int callId, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (callId <= 0)
			return BadRequest();
		var state = await retention.ReadAsync(Actor, callId, token);
		return state == null ? NotFound() : Ok(state);
	}

	[HttpPost("SetHold")]
	public async Task<IActionResult> SetHold(HoldInput form, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (!ModelState.IsValid)
			return BadRequest(ModelState);
		if (form == null || form.CallId <= 0 || form.Revision < 0)
			return BadRequest();
		return await retention.SetHoldAsync(Actor, form.CallId, form.Revision, form.Hold, form.Reason, token)
			? NoContent() : Conflict();
	}

	public sealed record HoldInput(int CallId, int Revision, bool Hold, string Reason);
}
