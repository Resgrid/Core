using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Web.Services.Controllers.v4;

[Route("api/v{VersionId:apiVersion}/[controller]")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
[Authorize(Policy = ResgridResources.Call_View)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HostedVoiceCaptionsController(HostedDispatchVoiceCaptions captions) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("Status")]
	public async Task<IActionResult> Status(string itemId, string locale, string sessionId, int? afterRevision, CancellationToken token) =>
		Actor == null ? Forbid() : Ok(await captions.StatusAsync(Actor, itemId, locale, sessionId, afterRevision, token));

	[HttpPost("Start")]
	public async Task<IActionResult> Start(CaptionInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (input?.AcknowledgedNotice != true || !input.ConfirmedNoImmediateThreat)
			return BadRequest();

		return await captions.StartAsync(Actor, input.ItemId, input.Locale, token) ? NoContent() : Conflict();
	}

	[HttpPost("Stop")]
	public async Task<IActionResult> Stop(CaptionInput input, CancellationToken token) =>
		Actor == null ? Forbid() : await captions.StopAsync(Actor, input?.ItemId, token) ? NoContent() : Conflict();

	[HttpPost("Rendered")]
	public async Task<IActionResult> Rendered(CaptionRenderInput input, CancellationToken token) =>
		Actor == null ? Forbid() : await captions.AcknowledgeRenderAsync(Actor, input?.ItemId, input?.Receipt, token) ? NoContent() : Conflict();

	public sealed record CaptionInput(string ItemId, string Locale, bool AcknowledgedNotice, bool ConfirmedNoImmediateThreat);
	public sealed record CaptionRenderInput(string ItemId, string Receipt);
}
