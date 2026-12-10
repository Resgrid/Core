using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Model.Services;
using Resgrid.Services;
using Twilio.AspNet.Core;

namespace Resgrid.Web.Services.Controllers;

[Route("api/Twilio")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class ReviewedSmsDeliveryController(IReviewedSmsDeliveryService delivery) : ControllerBase
{
	[HttpPost(ReviewedSmsDeliveryService.CallbackRoute), ValidateRequest]
	public async Task<IActionResult> Observe(int department, string id)
	{
		if (!Request.HasFormContentType)
			return BadRequest();
		var form = await Request.ReadFormAsync(HttpContext.RequestAborted);
		var account = form["AccountSid"].ToString();
		if (string.IsNullOrEmpty(account) || account != NumberProviderConfig.TwilioAccountSid)
			return NotFound();
		await delivery.ObserveAsync(department, id, account, form["From"], form["To"], form["MessageSid"], form["MessageStatus"], HttpContext.RequestAborted);
		return NoContent();
	}
}
