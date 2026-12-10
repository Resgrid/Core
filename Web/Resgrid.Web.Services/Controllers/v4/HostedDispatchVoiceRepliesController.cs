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
public sealed class HostedDispatchVoiceRepliesController(HostedDispatchVoiceReplies replies) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("Notice")]
	public async Task<IActionResult> Notice(string itemId, string locale, CancellationToken token) =>
		Actor == null ? Forbid() : Ok(new { Text = await replies.NoticeAsync(Actor, itemId, locale, token) });

	[HttpPost("Preview")]
	public async Task<IActionResult> Preview(ReplyInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (input?.AcknowledgedNotice != true || !input.ConfirmedNoImmediateThreat)
			return BadRequest();
		var result = await replies.PreviewAsync(Actor, input.ItemId, input.Text, input.Locale, token);
		return result == null ? Conflict() : Ok(result);
	}

	[HttpPost("Speak")]
	public async Task<IActionResult> Speak(ReplyInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		return input?.ConfirmedNoImmediateThreat == true && await replies.SpeakAsync(Actor, input.ItemId, input.Id, token)
			? NoContent() : Conflict();
	}

	[HttpGet("Playback")]
	public async Task<IActionResult> Playback(string itemId, string id, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var status = await replies.PlaybackAsync(Actor, itemId, id, token);
		return status == null ? NotFound() : Ok(status);
	}

	[HttpPost("Cancel")]
	public async Task<IActionResult> Cancel(ReplyInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var status = await replies.CancelAsync(Actor, input?.ItemId, input?.Id, token);
		return status == null ? NotFound() : Ok(status);
	}

	[HttpPost("OriginalOnly")]
	public async Task<IActionResult> OriginalOnly(ReplyInput input, CancellationToken token) =>
		Actor == null ? Forbid() : await replies.OriginalOnlyAsync(Actor, input?.ItemId, token) ? NoContent() : Conflict();

	public sealed record ReplyInput(string ItemId, string Id, string Text, string Locale, bool AcknowledgedNotice, bool ConfirmedNoImmediateThreat);
}
