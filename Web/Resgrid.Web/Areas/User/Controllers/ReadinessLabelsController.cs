using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Model.Readiness;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.FireProtection;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// The scan-label resolver (Industrial ERT G5 M3 / RDY2, core): a printed QR code holds <c>{base}/r/{code}</c>. A signed-in member of
	/// the label's department goes to the target's page; anyone else is sent to sign in first (Authorize), and another department's code
	/// reads as not found. Omni resolves the same code through the v4 Labels API and opens its own screen.
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public sealed class ReadinessLabelsController : SecureBaseController
	{
		private readonly IReadinessLabelService _labels;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection> _strings;

		public ReadinessLabelsController(IReadinessLabelService labels, IStringLocalizer<Resgrid.Localization.Areas.User.FireProtection.FireProtection> strings)
		{
			_labels = labels; _strings = strings;
		}

		[HttpGet("/r/{code}")]
		public async Task<IActionResult> Resolve(string code)
		{
			ReadinessLabelResolution resolution;
			try { resolution = await _labels.ResolveAsync(DepartmentId, UserId, code); }
			catch (ReadinessLabelException ex)
			{
				Response.StatusCode = ex.StatusCode;
				return View("Label", new ReadinessLabelPageView { Message = _strings[ex.StatusCode == 404 ? "LabelNotFound" : "LabelNoAccess"].Value });
			}
			if (resolution.Retired) return View("Label", new ReadinessLabelPageView { Resolution = resolution, Message = _strings["LabelRetired"].Value });
			if (!string.IsNullOrEmpty(resolution.Path)) return LocalRedirect("~" + resolution.Path);
			return View("Label", new ReadinessLabelPageView { Resolution = resolution, Message = _strings["LabelNoPage"].Value });
		}
	}
}
