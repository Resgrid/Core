using System;
using System.Collections.Generic;
using System.Globalization;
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
public sealed class HostedDispatchLanguageController(IHostedDispatchLanguageApprovalService approvals, IHostedDispatchUsage usage = null,
	IDepartmentPhoneNumbersService numbers = null) : V4AuthenticatedApiControllerbase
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

	[HttpGet("Delegates")]
	public async Task<ActionResult<IReadOnlyList<HostedDispatchLanguageDelegateOption>>> Delegates(CancellationToken token) =>
		Result(await approvals.DelegatesAsync(Actor, token));

	[HttpPost("ChangeDelegate")]
	public async Task<ActionResult<HostedDispatchLanguageDelegateOption>> ChangeDelegate([FromBody] DelegateRequest input, CancellationToken token) =>
		Result(await approvals.ChangeDelegateAsync(Actor, input?.UserId, input?.Revision ?? -1, input?.Active ?? false, token));

	[HttpGet("Usage")]
	public async Task<ActionResult<IReadOnlyList<HostedDispatchUsageTotal>>> Usage([FromQuery] string month, CancellationToken token)
	{
		if (Actor is not { } actor || (await approvals.HistoryAsync(actor, null, token)).Error != HostedDispatchLanguageApprovalError.None)
			return Forbid();
		if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date.Year is < 2000 or > 9998)
			return BadRequest();
		return usage == null ? StatusCode(503) : Ok(await usage.ReadMonthAsync(actor.DepartmentId, date, token));
	}

	[HttpGet("CarrierFallback")]
	[Authorize(Policy = ResgridResources.SystemAdmin)]
	public Task<IActionResult> CarrierFallback(CancellationToken token) => CarrierFallbackAsync(repair: false, token);

	[HttpPost("RepairCarrierFallback")]
	[Authorize(Policy = ResgridResources.SystemAdmin)]
	public Task<IActionResult> RepairCarrierFallback(CancellationToken token) => CarrierFallbackAsync(repair: true, token);

	private async Task<IActionResult> CarrierFallbackAsync(bool repair, CancellationToken token)
	{
		if (Actor is not { DepartmentId: > 0 } actor || numbers == null)
			return Forbid();
		var status = await numbers.VerifyPrivateVoiceFallbackAsync(actor.DepartmentId, repair, token);
		return Ok(new { Status = status.ToString() });
	}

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
	public sealed record DelegateRequest(string UserId, int Revision, bool Active);
}
