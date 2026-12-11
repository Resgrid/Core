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
public sealed class PrivateVoiceHandoffController(IPrivateVoiceConferenceService conferences) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("Status")]
	public async Task<ActionResult<PrivateVoiceHandoffStatus>> Status(string itemId, CancellationToken token) =>
		Actor == null ? Forbid() : Ok(await conferences.StatusAsync(Actor, itemId, token));

	[HttpPost("Invite")]
	public async Task<IActionResult> Invite(HandoffInput input, CancellationToken token) =>
		Actor == null ? Forbid() : Outcome(await conferences.InviteAsync(Actor, input?.ItemId, token));

	[HttpPost("Confirm")]
	public async Task<IActionResult> Confirm(HandoffInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		return input?.AudioConfirmed == true ? Outcome(await conferences.ConfirmAsync(Actor, input.ItemId, token)) : BadRequest();
	}

	[HttpPost("Cancel")]
	public async Task<IActionResult> Cancel(HandoffInput input, CancellationToken token) =>
		Actor == null ? Forbid() : Outcome(await conferences.CancelAsync(Actor, input?.ItemId, token));

	private IActionResult Outcome(bool success) => success ? NoContent() : Conflict();

	public sealed record HandoffInput(string ItemId, bool AudioConfirmed);
}
