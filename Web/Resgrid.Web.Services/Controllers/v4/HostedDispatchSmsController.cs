using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Web.Services.Controllers.v4;

[Route("api/v{VersionId:apiVersion}/[controller]")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
[Authorize(Policy = ResgridResources.Call_View)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HostedDispatchSmsController(IHostedDispatchSmsConsentService consent, AzureDispatchSmsTranslator translator)
	: V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("Evidence")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<IActionResult> Evidence(int callId, string threadId, string afterKey, int afterRevision, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var page = await consent.ReviewCallAsync(Actor, callId, threadId, afterKey, afterRevision, export: false, token);
		return page == null ? NotFound() : Ok(page);
	}

	[HttpGet("Status")]
	public async Task<ActionResult<HostedSmsLanguageState>> Status(string itemId, CancellationToken cancellationToken) =>
		Actor == null ? Forbid() : Ok(await consent.GetAsync(Actor, itemId, cancellationToken));

	[HttpPost("Review")]
	public async Task<ActionResult<HostedDispatchLanguageApprovalPreview>> Review(ReviewInput input, CancellationToken cancellationToken) =>
		Actor == null ? Forbid() : ValueOrUnavailable(await consent.ReviewAsync(Actor, input?.ItemId, input?.Locale, cancellationToken));

	[HttpPost("Acknowledge")]
	public async Task<IActionResult> Acknowledge(AcknowledgeInput input, CancellationToken cancellationToken) =>
		Actor == null ? Forbid() : Outcome(await consent.AcknowledgeAsync(Actor, input?.ItemId, input?.Challenge, input?.Keys, cancellationToken));

	[HttpPost("RequestReporter")]
	public async Task<IActionResult> RequestReporter(ItemInput input, CancellationToken cancellationToken) =>
		Actor == null ? Forbid() : Outcome(await consent.RequestReporterAsync(Actor, input?.ItemId, cancellationToken));

	[HttpPost("OriginalOnly")]
	public async Task<IActionResult> OriginalOnly(ItemInput input, CancellationToken cancellationToken) =>
		Actor == null ? Forbid() : Outcome(await consent.OriginalOnlyAsync(Actor, input?.ItemId, cancellationToken));

	[HttpPost("Translate")]
	public async Task<ActionResult<HostedSmsTranslation>> Translate(TranslateInput input, CancellationToken cancellationToken)
	{
		if (Actor == null)
			return Forbid();
		if (input?.ConfirmedNoImmediateThreat != true)
			return BadRequest();
		return ValueOrUnavailable(await consent.TranslateAsync(Actor, input.ItemId, input.MessageId, input.Target, translator.TranslateAsync, cancellationToken));
	}

	[HttpPost("PreviewReply")]
	public async Task<ActionResult<HostedSmsReplyPreview>> PreviewReply(ReplyInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (input?.ConfirmedNoImmediateThreat != true)
			return BadRequest();
		return ValueOrUnavailable(await consent.PreviewReplyAsync(Actor, input.ItemId, input.Text, translator.TranslateAsync, token));
	}

	[HttpGet("ReplyStatus")]
	public async Task<ActionResult<HostedSmsReplyResult>> ReplyStatus(string itemId, string id, CancellationToken token) =>
		Actor == null ? Forbid() : ValueOrUnavailable(await consent.ReplyStatusAsync(Actor, itemId, id, token));

	[HttpPost("SendReply")]
	public async Task<ActionResult<HostedSmsReplyResult>> SendReply(ReplyInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (input?.ConfirmedNoImmediateThreat != true)
			return BadRequest();
		return ValueOrUnavailable(await consent.SendReplyAsync(Actor, input.ItemId, input.Id, token));
	}

	private ActionResult<T> ValueOrUnavailable<T>(T result) where T : class => result == null ? Conflict() : Ok(result);
	private IActionResult Outcome(bool success) => success ? NoContent() : Conflict();

	public sealed record ItemInput(string ItemId);
	public sealed record ReviewInput(string ItemId, string Locale);
	public sealed record AcknowledgeInput(string ItemId, string Challenge, IReadOnlyList<string> Keys);
	public sealed record ReplyInput(string ItemId, string Text, string Id, bool ConfirmedNoImmediateThreat);
	public sealed record TranslateInput(string ItemId, string MessageId, string Target, bool ConfirmedNoImmediateThreat);
}
