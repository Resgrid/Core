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
	public Task<IActionResult> Consent([FromQuery] string challenge, [FromQuery] int? site = null, [FromQuery] string siteScope = null) =>
		ContinueAsync(challenge, consent: true, site, siteScope);

	[HttpPost(HostedDispatchVoiceCallFlow.ContinueRoute), ValidateRequest]
	public Task<IActionResult> Continue([FromQuery] string challenge, [FromQuery] int? site = null, [FromQuery] string siteScope = null) =>
		ContinueAsync(challenge, consent: false, site, siteScope);

	[HttpGet(HostedDispatchVoiceCallFlow.ReadbackRoute), ValidateRequest]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public async Task<IActionResult> ReadbackAudio([FromQuery] string ticket)
	{
		var audio = await flow.ReadbackAudioAsync(ticket, HttpContext.RequestAborted);
		return audio == null ? NotFound() : File(Resgrid.Framework.G711Audio.ToWave(audio), "audio/wav");
	}

	private async Task<IActionResult> ContinueAsync(string challenge, bool consent, int? site, string siteScope)
	{
		if (!Request.HasFormContentType || challenge is not { Length: 32 })
			return BadRequest();
		var form = await Request.ReadFormAsync(HttpContext.RequestAborted);
		try
		{
			var result = await flow.NextAsync(form["To"], form["From"], form["AccountSid"], form["CallSid"], challenge, form["Digits"],
				consent, HttpContext.RequestAborted, site, siteScope);
			return Content(result, "application/xml");
		}
		catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
		{
			Resgrid.Framework.Logging.LogException(error, "The private voice assistance callback could not be routed.");
			return Content(PrivateDeskVoiceTwiml.Unavailable().ToString(), "application/xml");
		}
	}
}
