using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Model.Services;
using Resgrid.Services;
using Twilio.AspNet.Core;

namespace Resgrid.Web.Services.Controllers;

[Route("api/Twilio")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class ReviewedSmsDeliveryController(IReviewedSmsDeliveryService delivery, IHostedDispatchUsage usage = null) : ControllerBase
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
		var from = form["From"].ToString();
		var to = form["To"].ToString();
		var message = form.TryGetValue("MessageSid", out var messageSid) ? messageSid.ToString() : form["SmsSid"].ToString();
		var status = form.TryGetValue("MessageStatus", out var messageStatus) ? messageStatus.ToString() : form["SmsStatus"].ToString();
		await delivery.ObserveAsync(department, id, account, from, to, message, status, HttpContext.RequestAborted);
		if (IntakeConfig.PrivateDispatchUsageEnabled && usage != null && int.TryParse(form["NumSegments"], out var units) && units > 0 &&
			await delivery.IsBoundCarrierMessageAsync(department, id, account, from, to, message, HttpContext.RequestAborted))
			await usage.RecordAsync(department, HostedDispatchUsageKind.OutboundSms, account + "/" + message, units);
		return NoContent();
	}
}
