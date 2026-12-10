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

	private ActionResult<T> ValueOrUnavailable<T>(T result) where T : class => result == null ? Conflict() : Ok(result);
	private IActionResult Outcome(bool success) => success ? NoContent() : Conflict();

	public sealed record ItemInput(string ItemId);
	public sealed record ReviewInput(string ItemId, string Locale);
	public sealed record AcknowledgeInput(string ItemId, string Challenge, IReadOnlyList<string> Keys);
	public sealed record TranslateInput(string ItemId, string MessageId, string Target, bool ConfirmedNoImmediateThreat);
}
