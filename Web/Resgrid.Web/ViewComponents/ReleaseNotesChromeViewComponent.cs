using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model.Academy;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Services.ReleaseNotes;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents;

public sealed class ReleaseNotesChromeViewComponent(IReleaseNotesService notes) : ViewComponent
{
	public async Task<IViewComponentResult> InvokeAsync(string part)
	{
		try
		{
			if (part == "Footer")
			{
				var version = await notes.GetCurrentCoreReleaseAsync(HttpContext.RequestAborted);
				return version == null ? Content(string.Empty) : View("Footer", version);
			}

			if (!ReleaseNotesService.Enabled)
				return View("Menu", 0);
			var actor = new AcademyGuidanceActor
			{
				DepartmentId = ClaimsAuthorizationHelper.GetDepartmentId(),
				UserId = ClaimsAuthorizationHelper.GetUserId(),
				IsDepartmentAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
				Locale = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
			};
			var history = await notes.GetHistoryAsync(actor, new(ReleaseProduct.Core), false, HttpContext.RequestAborted);
			return View("Menu", history.Releases.Count(r => r.Unread));
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			Logging.LogException(ex, "Could not load release notes navigation.");
			return part == "Footer" ? Content(string.Empty) : View("Menu", 0);
		}
	}
}
