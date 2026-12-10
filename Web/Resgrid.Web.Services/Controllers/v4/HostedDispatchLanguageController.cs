using System.Collections.Generic;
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
public sealed class HostedDispatchLanguageController(IHostedDispatchLanguageApprovalService approvals) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("Get")]
	public async Task<ActionResult<HostedDispatchLanguageApprovalState>> Get([FromQuery] string locale, CancellationToken cancellationToken) =>
		Result(await approvals.GetAsync(Actor, locale, cancellationToken));

	[HttpPost("Preview")]
	public async Task<ActionResult<HostedDispatchLanguageApprovalPreview>> Preview([FromBody] PreviewRequest input, CancellationToken cancellationToken) =>
		Result(await approvals.PreviewAsync(Actor, input?.Purposes ?? HostedDispatchLanguagePurposes.None, input?.Locale, cancellationToken));

	[HttpPost("Approve")]
	public async Task<ActionResult<HostedDispatchLanguageReceipt>> Approve([FromBody] ApproveRequest input, CancellationToken cancellationToken) =>
		Result(await approvals.ApproveAsync(Actor, input?.Challenge, input?.AcknowledgedKeys, cancellationToken));

	[HttpPost("Withdraw")]
	public async Task<ActionResult<HostedDispatchLanguageReceipt>> Withdraw([FromBody] WithdrawRequest input, CancellationToken cancellationToken) =>
		Result(await approvals.WithdrawAsync(Actor, input?.ExpectedRevision ?? -1, cancellationToken));

	[HttpGet("History")]
	public async Task<ActionResult<IReadOnlyList<HostedDispatchLanguageReceipt>>> History([FromQuery] int? beforeRevision,
		CancellationToken cancellationToken) => Result(await approvals.HistoryAsync(Actor, beforeRevision, cancellationToken));

	private ActionResult<T> Result<T>(HostedDispatchLanguageApprovalResult<T> result) => result.Error switch
	{
		HostedDispatchLanguageApprovalError.None => Ok(result.Value),
		HostedDispatchLanguageApprovalError.Forbidden => Forbid(),
		HostedDispatchLanguageApprovalError.Conflict => Conflict(new { Code = result.Error.ToString() }),
		HostedDispatchLanguageApprovalError.Unavailable => StatusCode(503, new { Code = result.Error.ToString() }),
		_ => BadRequest(new { Code = result.Error.ToString() })
	};

	public sealed record PreviewRequest(HostedDispatchLanguagePurposes Purposes, string Locale);
	public sealed record ApproveRequest(string Challenge, IReadOnlyList<string> AcknowledgedKeys);
	public sealed record WithdrawRequest(int? ExpectedRevision);
}
