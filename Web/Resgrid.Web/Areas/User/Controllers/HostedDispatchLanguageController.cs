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
	IHostedDispatchVoiceIntakeService voice, IHostedDispatchCaptionArchive captions, IHostedDispatchSmsConsentService sms, IReporterSiteDirectoryService siteDirectory,
	IHostedDispatchEvidenceRetentionService retention, IHostedDispatchCaseArchive caseArchive) : SecureBaseController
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
	public async Task<IActionResult> SiteDirectory(CancellationToken token)
	{
		var directory = await siteDirectory.ReadAsync(Actor, token);
		if (directory == null)
			return Forbid();
		ViewBag.Feedback = TempData[FeedbackKey];
		return View(directory);
	}

	[HttpPost, ValidateAntiForgeryToken]
	[RequestFormLimits(ValueCountLimit = 3000)]
	public async Task<IActionResult> SaveSiteDirectory(int revision, SiteInput[] input, CancellationToken token)
	{
		var rows = (input ?? []).Where(row => row != null && !row.Remove && (row.Code != null || row.Label != null ||
			row.StartsOnUtc.HasValue || row.EndsOnUtc.HasValue || row.Incident?.IsFilled == true || row.Entrance?.IsFilled == true || row.MeetingPoint?.IsFilled == true)).ToArray();
		var saved = ModelState.IsValid && rows.All(row => row.Incident?.Point != null && row.Entrance?.IsPartial != true && row.MeetingPoint?.IsPartial != true) &&
			await siteDirectory.SaveAsync(Actor, revision, rows.Select(row => new ReporterSiteEntry(row.Code?.Trim(), row.Label?.Trim(),
				UtcDate(row.StartsOnUtc), UtcDate(row.EndsOnUtc), row.Incident.Point, row.Entrance?.Point, row.MeetingPoint?.Point)).ToArray(), token);
		TempData[FeedbackKey] = saved ? "Saved" : "Rejected";
		return RedirectToAction(nameof(SiteDirectory));
	}

	[HttpGet]
	public async Task<IActionResult> EvidenceHold(int callId, CancellationToken token)
	{
		var state = await retention.ReadAsync(Actor, callId, token);
		if (state == null)
			return NotFound();
		ViewBag.CallId = callId;
		ViewBag.Feedback = TempData[FeedbackKey];
		return View(state);
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> SetEvidenceHold(int callId, int revision, bool hold, string reason, CancellationToken token)
	{
		var saved = await retention.SetHoldAsync(Actor, callId, revision, hold, reason, token);
		TempData[FeedbackKey] = saved ? "Saved" : "Rejected";
		return RedirectToAction(nameof(EvidenceHold), new { callId });
	}

	private static DateTimeOffset? UtcDate(DateTime? value) => value.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)) : null;

	public sealed record SiteInput(string Code, string Label, DateTime? StartsOnUtc, DateTime? EndsOnUtc, SitePointInput Incident,
		SitePointInput Entrance, SitePointInput MeetingPoint, bool Remove);

	public sealed record SitePointInput(string Label, decimal? Latitude, decimal? Longitude)
	{
		public bool IsFilled => Label != null || Latitude.HasValue || Longitude.HasValue;
		public bool IsPartial => IsFilled && Point == null;
		public ReporterSitePoint Point => !string.IsNullOrWhiteSpace(Label) && Latitude.HasValue && Longitude.HasValue
			? new(Label.Trim(), Latitude.Value, Longitude.Value) : null;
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
		var enabledProfiles = (input ?? []).Where(profile => profile?.Enabled == true);
		var draft = enabledProfiles.Select(CreateHostedVoiceProfile).ToArray();
		var saved = ModelState.IsValid && await profiles.SaveAsync(Actor, revision, draft, cancellationToken);
		TempData[FeedbackKey] = saved ? "Saved" : "Rejected";
		return RedirectToAction(nameof(VoiceProfile));
	}

	private static HostedVoiceProfile CreateHostedVoiceProfile(ProfileInput profile) => new(0, null,
			profile.Language, profile.Language == "en" ? "es" : "en",
			profile.Standalone ? null : new(null, profile.ProcessingAudioUrl),
			profile.Standalone ? null : new(null, profile.RecordingAudioUrl),
			profile.Standalone ? [] : (profile.Questions ?? []).Select(NormalizeQuestion).Where(question => question != null).ToArray(),
			(profile.Keyterms ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
			string.IsNullOrWhiteSpace(profile.ReplyAudioUrl) ? null : new(null, profile.ReplyAudioUrl),
			string.IsNullOrWhiteSpace(profile.CaptionAudioUrl) ? null : new(null, profile.CaptionAudioUrl));

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> PublishVoiceProfile(int revision, CancellationToken cancellationToken)
	{
		var published = await profiles.PublishAsync(Actor, revision, cancellationToken);
		TempData[FeedbackKey] = published ? "Published" : "Rejected";
		return RedirectToAction(nameof(VoiceProfile));
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> RestoreVoiceProfile(int revision, CancellationToken cancellationToken)
	{
		var restored = await profiles.RestoreAsync(Actor, revision, cancellationToken);
		TempData[FeedbackKey] = restored ? "Restored" : "Rejected";
		return RedirectToAction(nameof(VoiceProfile));
	}

	[HttpGet]
	public async Task<IActionResult> PreviewVoiceProfile(CancellationToken token)
	{
		var editor = await profiles.ReadAsync(Actor, token);
		return editor?.ReviewDigest == null ? NotFound() : View(editor);
	}

	private static HostedVoiceQuestion NormalizeQuestion(HostedVoiceQuestion question, int index)
	{
		if (question == null)
			return null;
		var choices = (question.Choices ?? []).Where(choice => choice != null &&
			(choice.Digit != null || choice.Label != null || choice.Destination != null || choice.Value != null)).ToArray();
		var settings = question.Settings;
		if (settings != null)
		{
			var branches = (settings.Branches ?? []).Where(rule => rule != null && (rule.Outcome != null || rule.Value != null || rule.Destination != null)).ToArray();
			settings = settings with { Field = settings.Field?.Trim(), Branches = branches.Length == 0 ? null : branches };
			if (settings is { Field: null, AnswerKind: HostedVoiceAnswerKind.Text, TimeoutSeconds: null, Retries: null,
				AllowUnknown: false, AllowSkip: false, ConfirmAnswer: false, Branches: null } && choices.All(choice => choice.Value == null))
				settings = null;
			else if (settings.Retries == null && question.KeypadRetries is > 0)
				settings = settings with { Retries = question.KeypadRetries };
		}
		if (question.Key == null && question.Label == null && question.AudioUrl == null && question.Destination == null && choices.Length == 0 &&
			question.KeypadRetries.GetValueOrDefault() == 0 && settings == null)
			return null;
		return question with { Key = question.Key ?? $"question{index + 1}", Choices = choices.Length == 0 ? null : choices,
			KeypadRetries = settings != null || question.KeypadRetries == 0 ? null : question.KeypadRetries, Settings = settings };
	}

	public sealed record ProfileInput(bool Enabled, string Language, string ProcessingAudioUrl, string RecordingAudioUrl,
		HostedVoiceQuestion[] Questions, string Keyterms, string ReplyAudioUrl, string CaptionAudioUrl, bool Standalone);

	[HttpGet]
	public async Task<IActionResult> ExportCaseArchive(int callId, CancellationToken token)
	{
		var result = await caseArchive.ExportAsync(Actor, callId, token);
		if (result == null)
			return NotFound();
		return result.TooLarge ? StatusCode(413) : File(result.Zip, "application/zip", $"dispatch-evidence-{callId}.zip");
	}

	[HttpGet]
	public async Task<IActionResult> VoiceEvidence(int callId, CancellationToken cancellationToken)
	{
		var history = await voice.ReviewCallAsync(Actor, callId, cancellationToken);
		var originals = await caseArchive.ReviewCarrierRecordingsAsync(Actor, callId, cancellationToken);
		if (history == null && originals is not { Count: > 0 })
			return NotFound();
		ViewBag.CallId = callId;
		return View(new HostedDispatchVoiceEvidenceReview(history ?? [], originals ?? []));
	}

	[HttpGet]
	public async Task<IActionResult> CarrierRecordingAudio(int callId, string recordingSid, CancellationToken token)
	{
		var audio = await caseArchive.ReadCarrierRecordingAsync(Actor, callId, recordingSid, token);
		return audio == null ? NotFound() : File(audio, "audio/mpeg", enableRangeProcessing: true);
	}

	[HttpGet]
	public async Task<IActionResult> SmsEvidence(int callId, string threadId, string afterKey, int afterRevision, CancellationToken token)
	{
		var page = await sms.ReviewCallAsync(Actor, callId, threadId, afterKey, afterRevision, export: false, token);
		ViewBag.Feedback = TempData[FeedbackKey];
		return page == null ? NotFound() : View(page);
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> LinkSmsOriginal(int callId, int targetCallId, string threadId, string sourceKey,
		string reason, bool reporterConfirmed, CancellationToken token)
	{
		TempData[FeedbackKey] = await sms.LinkOriginalToCaseAsync(Actor, callId, targetCallId, threadId, sourceKey, reason, reporterConfirmed, token)
			? "LinkSaved" : "LinkRefused";
		return RedirectToAction(nameof(SmsEvidence), new { callId, threadId });
	}

	[HttpGet]
	public async Task<IActionResult> ExportSmsEvidence(int callId, string threadId, string afterKey, int afterRevision, CancellationToken token)
	{
		var page = await sms.ReviewCallAsync(Actor, callId, threadId, afterKey, afterRevision, export: true, token);
		return page == null ? NotFound() : File(JsonSerializer.SerializeToUtf8Bytes(page), "application/json", $"sms-evidence-{callId}.json");
	}

	[HttpGet]
	public async Task<IActionResult> CaptionArchive(int callId, string session, int? beforeIndex, CancellationToken token)
	{
		var archive = await captions.ReviewAsync(Actor, callId, session, beforeIndex, token);
		if (archive == null)
			return NotFound();
		ViewBag.CallId = callId;
		return View(archive);
	}

	[HttpGet]
	public async Task<IActionResult> CaptionCorrections(int callId, string session, int index, int? beforeRevision, CancellationToken token)
	{
		var page = await captions.ReadCorrectionsAsync(Actor, callId, session, index, beforeRevision, token);
		return page == null ? NotFound() : View(page);
	}

	[HttpPost]
	[ValidateAntiForgeryToken]
	public async Task<IActionResult> CorrectCaption(int callId, string session, int index, int revision, string text, string reason, CancellationToken token)
	{
		if (!await captions.CorrectAsync(Actor, callId, session, index, revision, text, reason, token))
		{
			var page = await captions.ReadCorrectionsAsync(Actor, callId, session, index, null, token);
			if (page == null)
				return NotFound();
			ViewBag.CorrectionFailed = true;
			Response.StatusCode = 409;
			return View(nameof(CaptionCorrections), page);
		}
		return RedirectToAction(nameof(CaptionCorrections), new { callId, session, index });
	}

	[HttpGet]
	public async Task<IActionResult> CaptionAudio(int callId, string session, CancellationToken token)
	{
		var audio = await captions.OriginalAudioAsync(Actor, callId, session, token);
		return audio == null ? NotFound() : File(audio, "audio/wav", "reporter-caption-audio.wav");
	}

	[HttpGet]
	public async Task<IActionResult> VoiceAudio(int callId, string voiceId, int revision, CancellationToken cancellationToken, bool readback = false)
	{
		var history = await voice.ReviewCallAsync(Actor, callId, cancellationToken);
		var row = history?.SingleOrDefault(item => item.Leg.CallSid == voiceId && item.Revision == revision);
		if (readback)
			return row?.ReadbackAudio is { Length: > 0 and <= 240000 } clip
				? File(Resgrid.Framework.G711Audio.ToWave(clip), "audio/wav", $"voice-readback-{revision}.wav") : NotFound();
		return row?.Audio is { Length: > 0 and <= 128000 } raw
			? File(Resgrid.Framework.G711Audio.ToWave(raw), "audio/wav", $"voice-answer-{revision}.wav") : NotFound();
	}

	[HttpGet]
	public async Task<IActionResult> Delegates(CancellationToken token)
	{
		var result = await approvals.DelegatesAsync(Actor, token);
		ViewBag.Feedback = TempData[FeedbackKey];
		return result.Error == HostedDispatchLanguageApprovalError.None ? View(result.Value) : Feedback(result.Error);
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> ChangeDelegate(string userId, int revision, bool active, CancellationToken token)
	{
		var result = await approvals.ChangeDelegateAsync(Actor, userId, revision, active, token);
		if (result.Error == HostedDispatchLanguageApprovalError.Forbidden)
			return Forbid();
		TempData[FeedbackKey] = result.Error == HostedDispatchLanguageApprovalError.None ? "DelegationSaved" : result.Error.ToString();
		return RedirectToAction(nameof(Delegates));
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
