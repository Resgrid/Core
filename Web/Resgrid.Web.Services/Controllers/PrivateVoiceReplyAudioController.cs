using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Web.Services.Twilio;
using Twilio.AspNet.Core;

namespace Resgrid.Web.Services.Controllers;

[Route("api/Twilio")]
[ApiExplorerSettings(IgnoreApi = true)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PrivateVoiceReplyAudioController(HostedDispatchVoiceReplies replies) : ControllerBase
{
	[HttpPost(HostedDispatchVoiceReplies.AudioRoute), ValidateRequest]
	public async Task<IActionResult> Audio(int department, string itemId, string id, int? part)
	{
		if (!Request.HasFormContentType)
			return BadRequest();
		var form = await Request.ReadFormAsync(HttpContext.RequestAborted);
		if (string.IsNullOrWhiteSpace(NumberProviderConfig.TwilioAccountSid) || form["AccountSid"].ToString() != NumberProviderConfig.TwilioAccountSid)
			return NotFound();
		var audio = await replies.FetchAudioAsync(department, itemId, id, form["CallSid"], HttpContext.RequestAborted, part);
		return audio == null ? NotFound() : File(G711Audio.ToWave(audio), "audio/wav");
	}
}
