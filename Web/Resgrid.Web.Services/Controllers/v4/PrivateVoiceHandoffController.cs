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
public sealed class PrivateVoiceHandoffController(IPrivateVoiceConferenceService conferences, IHostedCarrierRecordingService recordings) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	/// <summary>Returns the handoff state of a private voice desk item, including its carrier recording status.</summary>
	[HttpGet("Status")]
	public async Task<ActionResult<PrivateVoiceHandoffStatus>> Status(string itemId, CancellationToken token)
	{
		var actor = Actor;
		if (actor == null)
			return Forbid();
		var status = await conferences.StatusAsync(actor, itemId, token);
		return Ok(status with { RecordingStatus = await recordings.DeskStatusAsync(actor, itemId, token) });
	}

	/// <summary>Stops the carrier recording of a private voice desk item from the dispatcher desk.</summary>
	[HttpPost("StopRecording")]
	public async Task<IActionResult> StopRecording(HandoffInput input, CancellationToken token) =>
		Actor == null ? Forbid() : Outcome(await recordings.StopFromDeskAsync(Actor, input?.ItemId, token));

	/// <summary>Invites an available, matching dispatcher to take over the item's private voice call.</summary>
	[HttpPost("Invite")]
	public async Task<IActionResult> Invite(HandoffInput input, CancellationToken token) =>
		Actor == null ? Forbid() : Outcome(await conferences.InviteAsync(Actor, input?.ItemId, token));

	/// <summary>Completes the handoff after the replacement dispatcher has joined the call; the current dispatcher must confirm audio (AudioConfirmed).</summary>
	[HttpPost("Confirm")]
	public async Task<IActionResult> Confirm(HandoffInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		return input?.AudioConfirmed == true ? Outcome(await conferences.ConfirmAsync(Actor, input.ItemId, token)) : BadRequest();
	}

	/// <summary>Cancels a pending handoff of the item's private voice call.</summary>
	[HttpPost("Cancel")]
	public async Task<IActionResult> Cancel(HandoffInput input, CancellationToken token) =>
		Actor == null ? Forbid() : Outcome(await conferences.CancelAsync(Actor, input?.ItemId, token));

	private IActionResult Outcome(bool success) => success ? NoContent() : Conflict();

	public sealed record HandoffInput(string ItemId, bool AudioConfirmed);
}
