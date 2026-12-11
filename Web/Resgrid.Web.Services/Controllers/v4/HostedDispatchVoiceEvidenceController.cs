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
public sealed class HostedDispatchVoiceEvidenceController(IHostedDispatchVoiceIntakeService voice, IHostedDispatchCaptionArchive captions,
	IHostedDispatchCaseArchive caseArchive) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	[HttpGet("CaseArchive")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<IActionResult> CaseArchive(int callId, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var result = await caseArchive.ExportAsync(Actor, callId, token);
		if (result == null)
			return NotFound();
		return result.TooLarge ? StatusCode(413) : File(result.Zip, "application/zip", $"dispatch-evidence-{callId}.zip");
	}

	[HttpGet("DeskReport")]
	public async Task<IActionResult> DeskReport(string itemId, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var report = await voice.ReadDeskReportAsync(Actor, itemId, token);
		return report == null ? NotFound() : Ok(report);
	}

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
			row.Question, row.Original, row.Answers, row.Candidate, row.ReadbackFetched, row.QuestionRetriesUsed,
			HasAudio = row.Audio is { Length: > 0 }, HasReadbackAudio = row.ReadbackAudio is { Length: > 0 }
		}).ToArray());
	}

	[HttpGet("OriginalAudio")]
	public async Task<IActionResult> OriginalAudio(int callId, string voiceId, int revision, CancellationToken token, bool readback = false)
	{
		if (Actor == null)
			return Forbid();
		var history = await voice.ReviewCallAsync(Actor, callId, token);
		var row = history?.SingleOrDefault(item => item.Leg.CallSid == voiceId && item.Revision == revision);
		if (readback)
			return row?.ReadbackAudio is { Length: > 0 and <= 240000 } clip
				? File(Resgrid.Framework.G711Audio.ToWave(clip), "audio/wav", $"voice-readback-{revision}.wav") : NotFound();
		if (row?.Audio is not { Length: > 0 and <= 128000 } raw)
			return NotFound();
		return File(Resgrid.Framework.G711Audio.ToWave(raw), "audio/wav", $"voice-answer-{revision}.wav");
	}

	[HttpGet("Captions")]
	public async Task<IActionResult> Captions(int callId, string session, int? beforeIndex, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var result = await captions.ReviewAsync(Actor, callId, session, beforeIndex, token);
		return result == null ? NotFound() : Ok(result);
	}

	[HttpGet("CaptionAudio")]
	public async Task<IActionResult> CaptionAudio(int callId, string session, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var audio = await captions.OriginalAudioAsync(Actor, callId, session, token);
		return audio == null ? NotFound() : File(audio, "audio/wav", "reporter-caption-audio.wav");
	}

	[HttpGet("CaptionCorrections")]
	public async Task<IActionResult> CaptionCorrections(int callId, string session, int index, int? beforeRevision, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var page = await captions.ReadCorrectionsAsync(Actor, callId, session, index, beforeRevision, token);
		return page == null ? NotFound() : Ok(page);
	}

	[HttpPost("CaptionCorrections")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<IActionResult> CorrectCaption(CaptionCorrectionInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (input == null)
			return BadRequest();
		return await captions.CorrectAsync(Actor, input.CallId, input.Session, input.Index, input.Revision, input.Text, input.Reason, token)
			? NoContent() : Conflict();
	}

	public sealed record CaptionCorrectionInput(int CallId, string Session, int Index, int Revision, string Text, string Reason);
}
