using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Web.Services.Controllers;

[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("api/dispatch/external-voice/{departmentId:int}/{feedId}")]
public sealed class ExternalVoiceOccupancyController(IExternalVoiceOccupancyService occupancy) : ControllerBase
{
	[HttpPost]
	[AllowAnonymous]
	[RequestSizeLimit(ExternalVoiceOccupancyService.MaxBodyBytes)]
	public async Task<IActionResult> Receive(int departmentId, string feedId)
	{
		if (!Request.HasJsonContentType())
			return StatusCode(StatusCodes.Status415UnsupportedMediaType);
		if (Request.ContentLength > ExternalVoiceOccupancyService.MaxBodyBytes)
			return StatusCode(StatusCodes.Status413PayloadTooLarge);

		var timestamp = Request.Headers["X-Resgrid-Timestamp"];
		var signature = Request.Headers["X-Resgrid-Signature"];
		if (timestamp.Count != 1 || signature.Count != 1)
			return Unauthorized();

		var buffer = new byte[ExternalVoiceOccupancyService.MaxBodyBytes + 1];
		var length = await Request.Body.ReadAtLeastAsync(buffer.AsMemory(), buffer.Length, false, HttpContext.RequestAborted);
		if (length > ExternalVoiceOccupancyService.MaxBodyBytes)
			return StatusCode(StatusCodes.Status413PayloadTooLarge);

		try
		{
			using var deadline = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
			deadline.CancelAfter(TimeSpan.FromSeconds(3));
			var result = await occupancy.ReceiveAsync(departmentId, feedId, timestamp[0], signature[0], buffer[..length], deadline.Token);
			return result switch
			{
				ExternalVoiceWebhookResult.Accepted => NoContent(),
				ExternalVoiceWebhookResult.Disabled => NotFound(),
				ExternalVoiceWebhookResult.Unauthorized => Unauthorized(),
				ExternalVoiceWebhookResult.Unavailable => StatusCode(StatusCodes.Status503ServiceUnavailable),
				_ => BadRequest()
			};
		}
		catch (Exception error) when (!HttpContext.RequestAborted.IsCancellationRequested)
		{
			Logging.LogException(error, "An external voice occupancy event could not be recorded.");
			return StatusCode(StatusCodes.Status503ServiceUnavailable);
		}
	}
}
