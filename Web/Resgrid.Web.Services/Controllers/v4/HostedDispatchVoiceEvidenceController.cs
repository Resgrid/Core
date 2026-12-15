using System;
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
	IHostedDispatchCaseArchive caseArchive, IHostedDispatchIntakeHistoryService intakeHistory) : V4AuthenticatedApiControllerbase
{
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Api);

	/// <summary>Pages the call's hosted intake timeline (voice, SMS and captions), optionally filtered by channel, speaker, question or flag.</summary>
	[HttpGet("Timeline")]
	public async Task<IActionResult> Timeline(int callId, string channel, DateTime? afterTime, string afterKey, int afterRevision,
		string speaker, string question, bool flaggedOnly, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (afterTime.HasValue && (string.IsNullOrWhiteSpace(afterKey) || afterRevision <= 0))
			return BadRequest();
		var after = afterTime.HasValue ? new HostedIntakeHistoryCursor(afterTime.Value.ToUniversalTime(), afterKey, afterRevision) : null;
		var result = await intakeHistory.ReadAsync(Actor, callId, channel, after, token, new(speaker, question, flaggedOnly));
		return result == null ? NotFound() : Ok(result);
	}

	/// <summary>Records a reviewer's change (such as a flag) on a timeline entry; 409 when the entry changed since it was read.</summary>
	[HttpPost("ReviewTimeline")]
	public async Task<IActionResult> ReviewTimeline(int callId, HostedIntakeReviewChange input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		return await intakeHistory.ReviewAsync(Actor, callId, input, token) ? NoContent() : Conflict();
	}

	/// <summary>Department administrators: downloads the call's intake timeline as redacted JSON.</summary>
	[HttpGet("RedactedArchive")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<IActionResult> RedactedArchive(int callId, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var result = await intakeHistory.ExportRedactedAsync(Actor, callId, token);
		return result == null ? NotFound() : File(result, "application/json", $"dispatch-evidence-redacted-{callId}.json");
	}

	/// <summary>Returns the call's current site handoff brief.</summary>
	[HttpGet("SiteHandoff")]
	public async Task<IActionResult> SiteHandoff(int callId, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var brief = await intakeHistory.ReadHandoffAsync(Actor, callId, token);
		return brief == null ? NotFound() : Ok(brief);
	}

	/// <summary>Writes the call's site handoff brief at the expected revision; 409 when it changed since it was read.</summary>
	[HttpPost("SiteHandoff")]
	[Authorize(Policy = ResgridResources.Call_Update)]
	public async Task<IActionResult> WriteSiteHandoff(int callId, SiteHandoffInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		return input != null && await intakeHistory.WriteHandoffAsync(Actor, callId, input.Revision, input.Summary, input.Recipient,
			input.Outstanding, input.AcknowledgedBy, token) ? NoContent() : Conflict();
	}

	public sealed record SiteHandoffInput(int Revision, string Summary, string Recipient, string Outstanding, string AcknowledgedBy);

	/// <summary>Department administrators: downloads the call's full evidence archive as a zip; 413 when it is too large to export.</summary>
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

	/// <summary>Returns the hosted intake report for a dispatcher desk item; pass acknowledgedNotice once the reviewer has seen the notice.</summary>
	[HttpGet("DeskReport")]
	public async Task<IActionResult> DeskReport(string itemId, bool acknowledgedNotice, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var report = acknowledgedNotice
			? await voice.ReadDeskReportAsync(Actor, itemId, acknowledgedNotice: true, token)
			: await voice.ReadDeskReportAsync(Actor, itemId, token);
		return report == null ? NotFound() : Ok(report);
	}

	/// <summary>Lists which recorded media is retained for each voice leg of the call.</summary>
	[HttpGet("MediaCoverage")]
	public async Task<IActionResult> MediaCoverage(int callId, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var coverage = await caseArchive.ReviewMediaCoverageAsync(Actor, callId, token);
		return coverage == null ? NotFound() : Ok(coverage);
	}

	/// <summary>Lists the call's guided voice intake revisions: questions, answers, notices played and whether audio is retained.</summary>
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

	/// <summary>Streams one guided answer's original caller audio (or its readback with readback=true) as WAV.</summary>
	[HttpGet("OriginalAudio")]
	public async Task<IActionResult> OriginalAudio(int callId, string voiceId, int revision, CancellationToken token, bool readback = false)
	{
		if (Actor == null)
			return Forbid();
		var history = await voice.ReviewCallAsync(Actor, callId, token);
		var row = history?.SingleOrDefault(item => item.Leg.CallSid == voiceId && item.Revision == revision);
		if (readback)
			return row?.ReadbackAudio is { Length: > 0 and <= 240000 } clip
				? File(Resgrid.Framework.G711Audio.ToWave(clip), "audio/wav", $"voice-readback-{revision}.wav", enableRangeProcessing: true) : NotFound();
		if (row?.Audio is not { Length: > 0 and <= 128000 } raw)
			return NotFound();
		return File(Resgrid.Framework.G711Audio.ToWave(raw), "audio/wav", $"voice-answer-{revision}.wav", enableRangeProcessing: true);
	}

	/// <summary>Pages the live captions of a call's caption session.</summary>
	[HttpGet("Captions")]
	public async Task<IActionResult> Captions(int callId, string session, int? beforeIndex, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var result = await captions.ReviewAsync(Actor, callId, session, beforeIndex, token);
		return result == null ? NotFound() : Ok(result);
	}

	/// <summary>Streams a caption session's original reporter audio as WAV, optionally from an offset in seconds.</summary>
	[HttpGet("CaptionAudio")]
	public async Task<IActionResult> CaptionAudio(int callId, string session, CancellationToken token, double? startSeconds = null)
	{
		if (Actor == null)
			return Forbid();
		var audio = await captions.OriginalAudioAsync(Actor, callId, session, token);
		if (startSeconds.HasValue)
			audio = Resgrid.Framework.G711Audio.FromWaveOffset(audio, startSeconds.Value);
		return audio == null ? NotFound() : File(audio, "audio/wav", "reporter-caption-audio.wav", enableRangeProcessing: true);
	}

	/// <summary>Pages the correction history of one caption line.</summary>
	[HttpGet("CaptionCorrections")]
	public async Task<IActionResult> CaptionCorrections(int callId, string session, int index, int? beforeRevision, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		var page = await captions.ReadCorrectionsAsync(Actor, callId, session, index, beforeRevision, token);
		return page == null ? NotFound() : Ok(page);
	}

	/// <summary>Department administrators: corrects a caption line at the expected revision, with a reason.</summary>
	[HttpPost("CaptionCorrections")]
	[Authorize(Policy = ResgridResources.Department_Update)]
	public async Task<IActionResult> CorrectCaption(CaptionCorrectionInput input, CancellationToken token)
	{
		if (Actor == null)
			return Forbid();
		if (input == null)
			return BadRequest();
		return await captions.CorrectAsync(Actor, input.CallId, input.Session, input.Index, input.Revision, input.Text, input.Reason, token, input.ChangesDispatchedFact)
			? NoContent() : Conflict();
	}

	public sealed record CaptionCorrectionInput(int CallId, string Session, int Index, int Revision, string Text, string Reason, bool ChangesDispatchedFact = false);
}
