using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;

namespace Resgrid.Web.Areas.User.Controllers;

[Area("User")]
[Authorize(Policy = ResgridResources.Department_Update)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HostedDispatchLanguageController(IHostedDispatchLanguageApprovalService approvals, IHostedDispatchVoiceProfileService profiles,
	IHostedDispatchVoiceIntakeService voice) : SecureBaseController
{
	private const string FeedbackKey = "HostedDispatchLanguageFeedback";
	private HostedDispatchLanguageApprovalActor Actor =>
		HostedDispatchLanguageApprovalActor.FromPrincipal(User, HostedDispatchLanguageApprovalSurface.Web);

	[HttpGet]
	public async Task<IActionResult> Index(CancellationToken cancellationToken)
	{
		var state = await approvals.GetAsync(Actor, CultureInfo.CurrentUICulture.Name, cancellationToken);
		if (state.Error == HostedDispatchLanguageApprovalError.Forbidden)
			return Forbid();

		ViewBag.Feedback = state.Error == HostedDispatchLanguageApprovalError.None ? TempData[FeedbackKey] : state.Error.ToString();
		if (state.Value == null)
			Response.StatusCode = 503;
		return View(state.Value);
	}

	[HttpPost]
	[ValidateAntiForgeryToken]
	public async Task<IActionResult> Preview(HostedDispatchLanguagePurposes[] purposes, CancellationToken cancellationToken)
	{
		var selected = HostedDispatchLanguagePurposes.None;
		foreach (var purpose in purposes ?? [])
			selected |= purpose;

		var preview = await approvals.PreviewAsync(Actor, selected, CultureInfo.CurrentUICulture.Name, cancellationToken);
		return preview.Error == HostedDispatchLanguageApprovalError.None ? View(preview.Value) : Feedback(preview.Error);
	}

	[HttpPost]
	[ValidateAntiForgeryToken]
	public async Task<IActionResult> Approve(string challenge, string[] acknowledgedKeys, CancellationToken cancellationToken)
	{
		var result = await approvals.ApproveAsync(Actor, challenge, acknowledgedKeys, cancellationToken);
		return Feedback(result.Error, "Approved");
	}

	[HttpPost]
	[ValidateAntiForgeryToken]
	public async Task<IActionResult> Withdraw(int? expectedRevision, CancellationToken cancellationToken)
	{
		var result = await approvals.WithdrawAsync(Actor, expectedRevision ?? -1, cancellationToken);
		return Feedback(result.Error, "Withdrawn");
	}

	[HttpGet]
	public async Task<IActionResult> VoiceProfile(CancellationToken cancellationToken)
	{
		var editor = await profiles.ReadAsync(Actor, cancellationToken);
		if (editor == null)
			return Forbid();
		ViewBag.Feedback = TempData[FeedbackKey];
		return View(editor);
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> SaveVoiceProfile(int revision, ProfileInput[] input, CancellationToken cancellationToken)
	{
		var draft = (input ?? []).Where(profile => profile?.Enabled == true).Select(profile => new HostedVoiceProfile(0, null,
			profile.Language, profile.Language == "en" ? "es" : "en", new(null, profile.ProcessingAudioUrl), new(null, profile.RecordingAudioUrl),
			(profile.Questions ?? []).Where(q => q != null && !(string.IsNullOrWhiteSpace(q.Key) && string.IsNullOrWhiteSpace(q.Label) &&
				string.IsNullOrWhiteSpace(q.AudioUrl))).Select((q, index) => q with { Key = $"question{index + 1}" }).ToArray(),
			(profile.Keyterms ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
			string.IsNullOrWhiteSpace(profile.ReplyAudioUrl) ? null : new(null, profile.ReplyAudioUrl),
			string.IsNullOrWhiteSpace(profile.CaptionAudioUrl) ? null : new(null, profile.CaptionAudioUrl)))
			.ToArray();
		var saved = await profiles.SaveAsync(Actor, revision, draft, cancellationToken);
		TempData[FeedbackKey] = saved ? "Saved" : "Rejected";
		return RedirectToAction(nameof(VoiceProfile));
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> PublishVoiceProfile(int revision, CancellationToken cancellationToken)
	{
		var published = await profiles.PublishAsync(Actor, revision, cancellationToken);
		TempData[FeedbackKey] = published ? "Published" : "Rejected";
		return RedirectToAction(nameof(VoiceProfile));
	}

	public sealed record ProfileInput(bool Enabled, string Language, string ProcessingAudioUrl, string RecordingAudioUrl,
		HostedVoiceQuestion[] Questions, string Keyterms, string ReplyAudioUrl, string CaptionAudioUrl);

	[HttpGet]
	public async Task<IActionResult> VoiceEvidence(int callId, CancellationToken cancellationToken)
	{
		var history = await voice.ReviewCallAsync(Actor, callId, cancellationToken);
		if (history == null)
			return NotFound();
		ViewBag.CallId = callId;
		return View(history);
	}

	[HttpGet]
	public async Task<IActionResult> VoiceAudio(int callId, string voiceId, int revision, CancellationToken cancellationToken)
	{
		var history = await voice.ReviewCallAsync(Actor, callId, cancellationToken);
		var row = history?.SingleOrDefault(item => item.Leg.CallSid == voiceId && item.Revision == revision);
		return row?.Audio is { Length: > 0 and <= 128000 } raw
			? File(Resgrid.Framework.G711Audio.ToWave(raw), "audio/wav", $"voice-answer-{revision}.wav") : NotFound();
	}

	[HttpGet]
	public async Task<IActionResult> History(int? beforeRevision, CancellationToken cancellationToken)
	{
		var result = await approvals.HistoryAsync(Actor, beforeRevision, cancellationToken);
		ViewBag.BeforeRevision = beforeRevision;
		return result.Error == HostedDispatchLanguageApprovalError.None ? View(result.Value) : Feedback(result.Error);
	}

	[HttpGet]
	public async Task<IActionResult> Export(int? beforeRevision, CancellationToken cancellationToken)
	{
		var result = await approvals.HistoryAsync(Actor, beforeRevision, cancellationToken);
		return result.Error == HostedDispatchLanguageApprovalError.None
			? File(JsonSerializer.SerializeToUtf8Bytes(result.Value), "application/json", "language-processing-history.json")
			: Feedback(result.Error);
	}

	private IActionResult Feedback(HostedDispatchLanguageApprovalError error, string success = null)
	{
		if (error == HostedDispatchLanguageApprovalError.Forbidden)
			return Forbid();

		TempData[FeedbackKey] = error == HostedDispatchLanguageApprovalError.None ? success : error.ToString();
		return RedirectToAction(nameof(Index));
	}
}
