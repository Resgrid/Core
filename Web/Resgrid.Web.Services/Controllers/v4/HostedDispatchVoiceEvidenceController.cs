using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;

namespace Resgrid.Web.Services.Controllers.v4;

[Route("api/v{VersionId:apiVersion}/[controller]")]
[ApiVersion("4.0")]
[ApiExplorerSettings(GroupName = "v4")]
[Authorize(Policy = ResgridResources.Call_View)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HostedDispatchVoiceEvidenceController(IHostedDispatchVoiceIntakeService voice) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("History")]
	public async Task<IActionResult> History(int callId, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var history = await voice.ReviewCallAsync(Actor, callId, token);
		if (history == null)
			return NotFound();

		return Ok(history.Select(row => new
		{
			VoiceId = row.Leg.CallSid, row.Revision, row.ApprovalRevision, row.Step, row.Choice, row.Turn, row.Profile.Language,
			row.RecordedOnUtc, row.ProfileDigest, row.Profile.ProcessingNotice, row.Profile.RecordingNotice,
			row.Question, row.Original, row.Answers, HasAudio = row.Audio is { Length: > 0 }
		}).ToArray());
	}

	[HttpGet("OriginalAudio")]
	public async Task<IActionResult> OriginalAudio(int callId, string voiceId, int revision, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var history = await voice.ReviewCallAsync(Actor, callId, token);
		var row = history?.SingleOrDefault(item => item.Leg.CallSid == voiceId && item.Revision == revision);
		if (row?.Audio is not { Length: > 0 and <= 128000 } raw)
			return NotFound();
		return File(Resgrid.Framework.G711Audio.ToWave(raw), "audio/wav", $"voice-answer-{revision}.wav");
	}

}
