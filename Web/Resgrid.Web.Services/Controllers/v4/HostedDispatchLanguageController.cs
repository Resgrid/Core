using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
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
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
// Authorization is per action: department-scoped actions need Department_Update and the operations actions need SystemAdmin.
// ASP.NET Core ANDs controller and action policies, and no principal carries both (ClaimsPrincipalFactory builds them on
// separate branches), so a controller-level Department_Update would make the SystemAdmin actions unreachable.
public sealed class HostedDispatchLanguageController(IHostedDispatchLanguageApprovalService approvals, IHostedDispatchUsage usage = null,
	IDepartmentPhoneNumbersService numbers = null) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	/// <summary>Returns the department's current hosted dispatch language approval state, with the notice in the requested locale.</summary>
	[HttpGet("Get")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<HostedDispatchLanguageApprovalState>> Get([FromQuery] string locale, CancellationToken cancellationToken) =>
		Result(await approvals.GetAsync(Actor, locale, cancellationToken));

	/// <summary>Builds the approval notice and a single-use challenge for the requested purposes.</summary>
	[HttpPost("Preview")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<HostedDispatchLanguageApprovalPreview>> Preview([FromBody] PreviewRequest input, CancellationToken cancellationToken) =>
		Result(await approvals.PreviewAsync(Actor, input?.Purposes ?? HostedDispatchLanguagePurposes.None, input?.Locale, cancellationToken));

	/// <summary>Records the department's approval against a previewed challenge and the acknowledged notice keys.</summary>
	[HttpPost("Approve")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<HostedDispatchLanguageReceipt>> Approve([FromBody] ApproveRequest input, CancellationToken cancellationToken) =>
		Result(await approvals.ApproveAsync(Actor, input?.Challenge, input?.AcknowledgedKeys, cancellationToken));

	/// <summary>Withdraws the department's current approval when the expected revision is still current.</summary>
	[HttpPost("Withdraw")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<HostedDispatchLanguageReceipt>> Withdraw([FromBody] WithdrawRequest input, CancellationToken cancellationToken) =>
		Result(await approvals.WithdrawAsync(Actor, input?.ExpectedRevision ?? -1, cancellationToken));

	/// <summary>Lists approval and withdrawal receipts, newest first, before an optional revision.</summary>
	[HttpGet("History")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<IReadOnlyList<HostedDispatchLanguageReceipt>>> History([FromQuery] int? beforeRevision,
		CancellationToken cancellationToken) => Result(await approvals.HistoryAsync(Actor, beforeRevision, cancellationToken));

	/// <summary>Lists the department members who can be delegated approval authority.</summary>
	[HttpGet("Delegates")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<IReadOnlyList<HostedDispatchLanguageDelegateOption>>> Delegates(CancellationToken token) =>
		Result(await approvals.DelegatesAsync(Actor, token));

	/// <summary>Grants or revokes a member's delegated approval authority at the expected revision.</summary>
	[HttpPost("ChangeDelegate")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<HostedDispatchLanguageDelegateOption>> ChangeDelegate([FromBody] DelegateRequest input, CancellationToken token)
	{
		if (input is not { Revision: int revision, Active: bool active } || string.IsNullOrWhiteSpace(input.UserId))
			return BadRequest();
		return Result(await approvals.ChangeDelegateAsync(Actor, input.UserId, revision, active, token));
	}

	/// <summary>Returns the department's hosted language usage totals for a month (yyyy-MM).</summary>
	[HttpGet("Usage")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<IReadOnlyList<HostedDispatchUsageTotal>>> Usage([FromQuery] string month, CancellationToken token)
	{
		if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date.Year is < 2000 or > 9998)
			return BadRequest();
		if (Actor is not { } actor)
			return Forbid();
		var access = await approvals.AuthorizeOwnerAsync(actor, token);
		if (access == HostedDispatchLanguageApprovalError.Unavailable)
			return StatusCode(503);
		if (access != HostedDispatchLanguageApprovalError.None)
			return Forbid();
		return usage == null ? StatusCode(503) : Ok(await usage.ReadMonthAsync(actor.DepartmentId, date, token));
	}

	/// <summary>Returns the department's monthly usage evaluated against the pilot thresholds.</summary>
	[HttpGet("UsageSummary")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<ActionResult<HostedDispatchUsageSummary>> UsageSummary([FromQuery] string month, CancellationToken token)
	{
		if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date.Year is < 2000 or > 9998)
			return BadRequest();
		if (Actor is not { } actor)
			return Forbid();
		var access = await approvals.AuthorizeOwnerAsync(actor, token);
		if (access == HostedDispatchLanguageApprovalError.Unavailable)
			return StatusCode(503);
		if (access != HostedDispatchLanguageApprovalError.None)
			return Forbid();
		if (usage == null)
			return StatusCode(503);

		var totals = await usage.ReadMonthAsync(actor.DepartmentId, date, token);
		var summary = HostedDispatchUsageThresholds.Evaluate(date, DateTime.UtcNow, totals,
			Config.HostedDispatchLanguageConfig.PilotGuidedRecognitionMinutesThreshold,
			Config.HostedDispatchLanguageConfig.PilotLiveRecognitionMinutesThreshold,
			Config.HostedDispatchLanguageConfig.PilotTranslationCharactersThreshold,
			Config.HostedDispatchLanguageConfig.PilotSynthesisCharactersThreshold);
		return Ok(summary);
	}

	/// <summary>Returns the department's rated usage, provider operations and threshold summary for a month.</summary>
	[HttpGet("Operations")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<IActionResult> Operations([FromQuery] string month, CancellationToken token)
	{
		if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date.Year is < 2000 or > 9998)
			return BadRequest();
		if (Actor is not { } actor)
			return Forbid();
		var access = await approvals.AuthorizeOwnerAsync(actor, token);
		if (access == HostedDispatchLanguageApprovalError.Unavailable)
			return StatusCode(503);
		if (access != HostedDispatchLanguageApprovalError.None)
			return Forbid();
		if (usage == null)
			return StatusCode(503);
		var totals = await usage.ReadMonthAsync(actor.DepartmentId, date, token);
		var summary = HostedDispatchUsageThresholds.Evaluate(date, DateTime.UtcNow, totals,
			Config.HostedDispatchLanguageConfig.PilotGuidedRecognitionMinutesThreshold,
			Config.HostedDispatchLanguageConfig.PilotLiveRecognitionMinutesThreshold,
			Config.HostedDispatchLanguageConfig.PilotTranslationCharactersThreshold,
			Config.HostedDispatchLanguageConfig.PilotSynthesisCharactersThreshold);
		return Ok(new
		{
			Usage = await usage.ReadRatedMonthAsync(actor.DepartmentId, date, token),
			Operations = await usage.ReadOperationsAsync(actor.DepartmentId, date, token),
			Summary = summary
		});
	}

	/// <summary>System administrators: returns rated usage for a month that could not be attributed to a department.</summary>
	[HttpGet("UnattributedUsage")]
	[Authorize(Policy = ResgridResources.SystemAdmin)]
	public async Task<IActionResult> UnattributedUsage([FromQuery] string month, CancellationToken token)
	{
		if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date.Year is < 2000 or > 9998)
			return BadRequest();
		if (usage == null)
			return StatusCode(503);
		return Ok(await usage.ReadRatedMonthAsync(0, date, token));
	}

	/// <summary>System administrators: checks the carrier-side voice fallback on a department's active dedicated number.</summary>
	[HttpGet("CarrierFallback")]
	[Authorize(Policy = ResgridResources.SystemAdmin)]
	public Task<IActionResult> CarrierFallback([FromQuery] int departmentId, CancellationToken token) =>
		CarrierFallbackAsync(departmentId, repair: false, token);

	/// <summary>System administrators: restores the carrier-side voice fallback on a department's active dedicated number.</summary>
	[HttpPost("RepairCarrierFallback")]
	[Authorize(Policy = ResgridResources.SystemAdmin)]
	public Task<IActionResult> RepairCarrierFallback([FromQuery] int departmentId, CancellationToken token) =>
		CarrierFallbackAsync(departmentId, repair: true, token);

	// A system administrator has no department of their own (no PrimaryGroupSid claim), so the department is named explicitly.
	private async Task<IActionResult> CarrierFallbackAsync(int departmentId, bool repair, CancellationToken token)
	{
		if (departmentId <= 0)
			return BadRequest();
		if (numbers == null)
			return StatusCode(503);
		var status = await numbers.VerifyPrivateVoiceFallbackAsync(departmentId, repair, token);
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
	public sealed record DelegateRequest([Required] string UserId, [Required] int? Revision, [Required] bool? Active);
}
