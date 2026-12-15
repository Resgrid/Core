using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;

namespace Resgrid.Web.Areas.User.Controllers;

[Area("User")]
[Authorize(Policy = ResgridResources.SystemAdmin)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PrivateDispatchRecoveryController(IHostedDispatchAmbiguousSmsService recovery) : SecureBaseController
{
	private string Reviewer => HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Web)?.UserId;

	[HttpGet]
	public IActionResult Index() => recovery.CanReviewRegionalRecovery(Reviewer) ? View() : NotFound();

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> Index(string sender, CancellationToken token)
	{
		if (!recovery.CanReviewRegionalRecovery(Reviewer))
			return NotFound();
		var references = await recovery.FindRecoveryCodesAsync(Reviewer, sender, token);
		if (references == null)
			Response.StatusCode = 400;
		return View(references);
	}
}
