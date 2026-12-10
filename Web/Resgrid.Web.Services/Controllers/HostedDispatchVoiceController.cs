using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Web.Services.Twilio;
using Twilio.AspNet.Core;

namespace Resgrid.Web.Services.Controllers;

[Route("api/Twilio")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class HostedDispatchVoiceController(HostedDispatchVoiceCallFlow flow) : ControllerBase
{
	[HttpPost(HostedDispatchVoiceCallFlow.ConsentRoute), ValidateRequest]
	public Task<IActionResult> Consent([FromQuery] string challenge) => ContinueAsync(challenge, consent: true);

	[HttpPost(HostedDispatchVoiceCallFlow.ContinueRoute), ValidateRequest]
	public Task<IActionResult> Continue([FromQuery] string challenge) => ContinueAsync(challenge, consent: false);

	private async Task<IActionResult> ContinueAsync(string challenge, bool consent)
	{
		if (!Request.HasFormContentType || challenge is not { Length: 32 })
			return BadRequest();
		var form = await Request.ReadFormAsync(HttpContext.RequestAborted);
		try
		{
			var result = await flow.NextAsync(form["To"], form["From"], form["AccountSid"], form["CallSid"], challenge, form["Digits"],
				consent, HttpContext.RequestAborted);
			return Content(result, "application/xml");
		}
		catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
		{
			Resgrid.Framework.Logging.LogException(error, "The private voice assistance callback could not be routed.");
			return Content(PrivateDeskVoiceTwiml.Unavailable().ToString(), "application/xml");
		}
	}
}
