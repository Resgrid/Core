using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Web.Helpers;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;

namespace Resgrid.Web.Areas.User.Controllers;

[Area("User")]
[Authorize(Policy = ResgridResources.Call_View)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[DepartmentLocalTime]
public sealed class PrivateDispatchSiteHandoffController(IHostedDispatchIntakeHistoryService intake) : SecureBaseController
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Web);

	[HttpGet]
	public async Task<IActionResult> Index(int callId, CancellationToken token)
	{
		var brief = await intake.ReadHandoffAsync(Actor, callId, token);
		if (brief == null)
			return NotFound();
		ViewBag.CallId = callId;
		return View(brief);
	}

	[HttpPost, ValidateAntiForgeryToken, Authorize(Policy = ResgridResources.Call_Update)]
	public async Task<IActionResult> Save(int callId, int revision, string summary, string recipient,
		string outstanding, string acknowledgedBy, CancellationToken token)
	{
		TempData["SiteHandoffFeedback"] = await intake.WriteHandoffAsync(Actor, callId, revision, summary, recipient,
			outstanding, acknowledgedBy, token) ? "Saved" : "Rejected";
		return RedirectToAction(nameof(Index), new { callId });
	}
}
