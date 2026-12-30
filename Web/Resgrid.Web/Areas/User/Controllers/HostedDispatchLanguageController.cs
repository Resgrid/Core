using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Web.Helpers;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;

namespace Resgrid.Web.Areas.User.Controllers;

[Area("User")]
[Authorize(Policy = ResgridResources.Department_Update)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[DepartmentLocalTime]
public sealed class HostedDispatchLanguageController(IHostedDispatchLanguageApprovalService approvals, IHostedDispatchVoiceProfileService profiles,
	IHostedDispatchVoiceIntakeService voice, IHostedDispatchCaptionArchive captions, IHostedDispatchSmsConsentService sms, IReporterSiteDirectoryService siteDirectory,
	IHostedDispatchEvidenceRetentionService retention, IHostedDispatchCaseArchive caseArchive, Resgrid.Model.Repositories.IHostedCarrierRecordingRepository recordings,
	Resgrid.Model.Repositories.IHostedEvidenceLifecycleRepository lifecycle, IHostedDispatchIntakeHistoryService intakeHistory, IHostedDispatchUsage usage) : SecureBaseController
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
	[RequestFormLimits(ValueCountLimit = 6000)]
	public async Task<IActionResult> SaveSiteDirectory(int revision, SiteInput[] input, CancellationToken token)
	{
		var rows = (input ?? []).Where(row => row != null && !row.Remove && (row.Code != null || row.Label != null ||
			row.StartsOnUtc.HasValue || row.EndsOnUtc.HasValue || row.Incident?.IsFilled == true || row.Entrance?.IsFilled == true || row.MeetingPoint?.IsFilled == true)).ToArray();
		var saved = ModelState.IsValid && rows.All(row => row.Incident?.Point != null && row.Entrance?.IsPartial != true && row.MeetingPoint?.IsPartial != true && row.AlternateEntrance?.IsPartial != true &&
			(!row.HasAccessChange || row.AccessStartsOnUtc.HasValue && row.AccessEndsOnUtc.HasValue)) &&
			await siteDirectory.SaveAsync(Actor, revision, rows.Select(row => new ReporterSiteEntry(row.Code?.Trim(), row.Label?.Trim(),
				UtcDate(row.StartsOnUtc), UtcDate(row.EndsOnUtc), row.Incident.Point, row.Entrance?.Point, row.MeetingPoint?.Point)
			{
				LocationId = row.LocationId,
				Aliases = row.Aliases?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
				AccessChange = row.HasAccessChange ? new(UtcDate(row.AccessStartsOnUtc).Value, UtcDate(row.AccessEndsOnUtc).Value,
					row.EntranceClosed, row.AlternateEntrance?.Point, row.EscortContact?.Trim(), row.Instructions?.Trim()) : null
			}).ToArray(), token);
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
		SitePointInput Entrance, SitePointInput MeetingPoint, bool Remove, string LocationId, string Aliases,
		DateTime? AccessStartsOnUtc, DateTime? AccessEndsOnUtc, bool EntranceClosed, SitePointInput AlternateEntrance,
		string EscortContact, string Instructions)
	{
		public bool HasAccessChange => AccessStartsOnUtc.HasValue || AccessEndsOnUtc.HasValue || EntranceClosed ||
			AlternateEntrance?.IsFilled == true || EscortContact != null || Instructions != null;
	}

	public sealed record SitePointInput(string Label, decimal? Latitude, decimal? Longitude)
	{
		public bool IsFilled => Label != null || Latitude.HasValue || Longitude.HasValue;
		public bool IsPartial => IsFilled && Point == null;
		public ReporterSitePoint Point => !string.IsNullOrWhiteSpace(Label) && Latitude.HasValue && Longitude.HasValue
			? new(Label.Trim(), Latitude.Value, Longitude.Value) : null;
	}

	[HttpGet]
	public async Task<IActionResult> VoiceProfile(CancellationToken cancellationToken, string profileId = null)
	{
		var editor = await profiles.ReadAsync(Actor, cancellationToken);
		if (editor == null)
			return Forbid();
		ViewBag.Feedback = TempData[FeedbackKey];
		ViewBag.ProfileId = profileId ?? editor.Profiles.Select(HostedVoiceProfiles.EditorId).FirstOrDefault();
		return View(editor);
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> SaveVoiceProfile(int revision, string profileId, ProfileInput input, CancellationToken cancellationToken)
	{
		var editor = await profiles.ReadAsync(Actor, cancellationToken);
		if (editor == null)
			return Forbid();

		var existing = editor.Profiles.SingleOrDefault(profile => HostedVoiceProfiles.EditorId(profile) == profileId);
		var saved = false;
		if (editor.Revision == revision && (profileId == null || existing != null) && ModelState.IsValid && input != null)
		{
			var updated = CreateHostedVoiceProfile(input, existing, editor.Sites);
			if (updated != null)
			{
				var draft = editor.Profiles.Where(profile => profile != existing).Append(updated).ToArray();
				saved = await profiles.SaveAsync(Actor, revision, draft, cancellationToken);
				if (saved)
					profileId = HostedVoiceProfiles.EditorId(updated);
			}
		}
		TempData[FeedbackKey] = saved ? "Saved" : "Rejected";
		return RedirectToAction(nameof(VoiceProfile), new { profileId = profileId ?? "new" });
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> RemoveVoiceProfile(int revision, string profileId, CancellationToken token)
	{
		var editor = await profiles.ReadAsync(Actor, token);
		if (editor == null)
			return Forbid();

		var remaining = editor.Profiles.Where(profile => HostedVoiceProfiles.EditorId(profile) != profileId).ToArray();
		var removed = editor.Revision == revision && remaining.Length < editor.Profiles.Length &&
			await profiles.SaveAsync(Actor, revision, remaining, token);
		TempData[FeedbackKey] = removed ? "Saved" : "Rejected";
		return RedirectToAction(nameof(VoiceProfile));
	}

	private static HostedVoiceProfile CreateHostedVoiceProfile(ProfileInput profile, HostedVoiceProfile existing, PrivateDispatchSiteRoute[] sites)
	{
		HostedVoiceSiteScope ResolveSite(int? digit)
		{
			var site = sites.SingleOrDefault(site => site.Digit == digit);
			return site == null ? null : HostedVoiceSiteScope.FromRoute(site);
		}

		var site = ResolveSite(profile.SiteDigit);
		var sets = (profile.ScopedKeyterms ?? []).Where(set => set != null && !set.Remove &&
			(set.SiteDigit.HasValue || set.QuestionKey != null || set.Terms != null)).ToArray();
		if (profile.SiteDigit.HasValue && site == null || sets.Any(set => set.SiteDigit.HasValue && ResolveSite(set.SiteDigit) == null))
			return null;

		var scope = profile.Schedule;
		var schedule = scope == null || !scope.IsSet ? null : new HostedVoiceSchedule(scope.TimeZoneId?.Trim(), scope.Days, scope.Start,
			scope.End, scope.From, scope.Through);
		var routing = new HostedVoiceProfileRouting(site, schedule, profile.Mode, profile.Priority);
		return new HostedVoiceProfile(0, null,
			profile.Language, profile.Language == "en" ? "es" : "en",
			profile.Standalone ? null : new(null, profile.ProcessingAudioUrl),
			profile.Standalone ? null : new(null, profile.RecordingAudioUrl),
			profile.Standalone ? [] : (profile.Questions ?? []).Select(NormalizeQuestion).Where(question => question != null).ToArray(),
			Terms(profile.Keyterms),
			string.IsNullOrWhiteSpace(profile.ReplyAudioUrl) ? null : new(null, profile.ReplyAudioUrl),
			string.IsNullOrWhiteSpace(profile.CaptionAudioUrl) ? null : new(null, profile.CaptionAudioUrl))
		{
			Id = existing == null || existing.Id == null && existing.Language != profile.Language ? Guid.NewGuid().ToString("N") : existing.Id,
			Routing = routing == new HostedVoiceProfileRouting(null, null, HostedVoiceRoutingMode.GuidedFirst, 0) ? null : routing,
			ScopedKeyterms = sets.Length == 0 ? null : sets.Select(set =>
				new HostedVoiceKeytermSet(ResolveSite(set.SiteDigit), set.QuestionKey?.Trim(), Terms(set.Terms))).ToArray()
		};
	}

	private static string[] Terms(string text) =>
		(text ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> ApproveVoiceProfileLanguage(string language, string digest, CancellationToken token)
	{
		TempData[FeedbackKey] = await profiles.ApproveDraftLanguageAsync(Actor, language, digest, token) ? "Saved" : "Rejected";
		return RedirectToAction(nameof(PreviewVoiceProfile));
	}

	[HttpGet]
	public async Task<IActionResult> RecognitionGlossary(CancellationToken token)
	{
		var glossary = await profiles.ReadGlossaryAsync(Actor, token);
		if (glossary == null)
			return Forbid();
		ViewBag.Feedback = TempData[FeedbackKey];
		ViewBag.Sites = (await profiles.ReadAsync(Actor, token))?.Sites ?? [];
		return View(glossary);
	}

	[HttpPost, ValidateAntiForgeryToken]
	[RequestFormLimits(ValueCountLimit = 3000)]
	public async Task<IActionResult> SaveRecognitionGlossary(int revision, GlossaryInput[] entries, string bulk, string language, CancellationToken token)
	{
		var sites = (await profiles.ReadAsync(Actor, token))?.Sites ?? [];
		if ((entries ?? []).Any(term => term is { Remove: false, SiteDigit: not null } && !sites.Any(site => site.Digit == term.SiteDigit)))
			return BadRequest();
		var draft = (entries ?? []).Where(term => term != null && !term.Remove && !string.IsNullOrWhiteSpace(term.Canonical))
			.Select(term => new HostedVoiceGlossaryTerm(term.Id, term.Language, term.Canonical.Trim(),
				term.Aliases?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
				term.Priority, UtcDate(term.BeginsOnUtc), UtcDate(term.ExpiresOnUtc), term.Approved)
			{
				Required = term.Required, QuestionKey = term.QuestionKey?.Trim(),
				Site = term.SiteDigit.HasValue ? HostedVoiceSiteScope.FromRoute(sites.Single(site => site.Digit == term.SiteDigit.Value)) : null
			}).ToList();
		draft.AddRange((bulk ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(term => new HostedVoiceGlossaryTerm(null, language, term, [], 0, null, null, false)));
		var saved = ModelState.IsValid && await profiles.SaveGlossaryAsync(Actor, revision, draft.ToArray(), token);
		TempData[FeedbackKey] = saved ? "Saved" : "Rejected";
		return RedirectToAction(nameof(RecognitionGlossary));
	}

	public sealed record GlossaryInput(string Id, string Language, string Canonical, string Aliases, int Priority,
		DateTime? BeginsOnUtc, DateTime? ExpiresOnUtc, bool Approved, bool Remove, bool Required, int? SiteDigit, string QuestionKey);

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
	public async Task<IActionResult> PreviewVoiceProfile(CancellationToken token, int? siteDigit = null, DateTimeOffset? at = null)
	{
		var editor = await profiles.ReadAsync(Actor, token);
		ViewBag.SiteDigit = siteDigit;
		ViewBag.At = at;
		ViewBag.InvalidPreview = !ModelState.IsValid || siteDigit.HasValue && editor?.Sites.Any(site => site.Digit == siteDigit) != true;
		if (editor?.ReviewDigest == null)
			return NotFound();
		ViewBag.Publication = await profiles.PreviewPublicationAsync(Actor, token);
		ViewBag.Feedback = TempData[FeedbackKey];
		return View(editor);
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

	public sealed record ProfileInput(string Language, string ProcessingAudioUrl, string RecordingAudioUrl,
		HostedVoiceQuestion[] Questions, string Keyterms, string ReplyAudioUrl, string CaptionAudioUrl, bool Standalone,
		int? SiteDigit, HostedVoiceRoutingMode Mode, int Priority, ScheduleInput Schedule, KeytermInput[] ScopedKeyterms);

	public sealed record ScheduleInput(string TimeZoneId, DayOfWeek[] Days, TimeOnly? Start, TimeOnly? End, DateOnly? From, DateOnly? Through)
	{
		public bool IsSet => TimeZoneId != null || Days is { Length: > 0 } || Start.HasValue || End.HasValue || From.HasValue || Through.HasValue;
	}

	public sealed record KeytermInput(int? SiteDigit, string QuestionKey, string Terms, bool Remove);

	[HttpGet]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public async Task<IActionResult> CarrierRecordingRecovery(CancellationToken token)
	{
		var actor = Actor;
		if (actor == null || (await approvals.HistoryAsync(actor, null, token)).Error != HostedDispatchLanguageApprovalError.None)
			return Forbid();
		var pending = await recordings.ListHostedRecoveryAsync(actor.DepartmentId, 100, token);
		return View(pending);
	}

	[HttpGet]
	public async Task<IActionResult> ExportCaseArchive(int callId, CancellationToken token)
	{
		var result = await caseArchive.ExportAsync(Actor, callId, token);
		if (result == null)
			return NotFound();
		return result.TooLarge ? StatusCode(413) : File(result.Zip, "application/zip", $"dispatch-evidence-{callId}.zip");
	}

	[HttpGet]
	public async Task<IActionResult> IntakeHistory(int callId, string channel, DateTime? afterTime, string afterKey, int afterRevision,
		string speaker, string question, bool flaggedOnly, CancellationToken token)
	{
		var after = afterTime.HasValue ? new HostedIntakeHistoryCursor(afterTime.Value.ToUniversalTime(), afterKey, afterRevision) : null;
		var filter = new HostedIntakeHistoryFilter(speaker, question, flaggedOnly);
		var result = await intakeHistory.ReadAsync(Actor, callId, channel, after, token, filter);
		var handoff = await intakeHistory.ReadHandoffAsync(Actor, callId, token);
		if (result == null && handoff == null)
			return NotFound();
		ViewBag.CallId = callId;
		ViewBag.Channel = channel;
		ViewBag.Filter = filter;
		ViewBag.Brief = handoff;
		ViewBag.CanReadTimeline = result != null;
		ViewBag.Feedback = TempData[FeedbackKey];
		return View(result ?? new HostedIntakeHistoryPage([], null));
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> ReviewTimeline(int callId, string subjectKey, int sourceRevision, DateTime recordedOnUtc,
		int? originCallId, int expectedRevision, HostedIntakeReviewAction action, string reviewerId, string detail, bool changesDispatchedFact, CancellationToken token)
	{
		var input = new HostedIntakeReviewChange(new(recordedOnUtc.ToUniversalTime(), subjectKey, sourceRevision, originCallId), expectedRevision,
			action, reviewerId, detail, changesDispatchedFact);
		TempData[FeedbackKey] = await intakeHistory.ReviewAsync(Actor, callId, input, token) ? "Saved" : "Rejected";
		return RedirectToAction(nameof(IntakeHistory), new { callId });
	}

	[HttpGet]
	public async Task<IActionResult> RedactedIntakeHistory(int callId, CancellationToken token)
	{
		var file = await intakeHistory.ExportRedactedAsync(Actor, callId, token);
		return file == null ? NotFound() : File(file, "application/json", $"dispatch-evidence-redacted-{callId}.json");
	}

	[HttpGet]
	public async Task<IActionResult> Usage(string month, CancellationToken token)
	{
		if (Actor is not { } actor || (await approvals.HistoryAsync(actor, null, token)).Error != HostedDispatchLanguageApprovalError.None)
			return Forbid();
		var when = DateTime.UtcNow;
		if (month != null && (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out when) ||
			when.Year is < 2000 or > 9998))
			return BadRequest();
		ViewBag.Month = when.ToString("yyyy-MM", CultureInfo.InvariantCulture);
		ViewBag.Summary = await usage.ReadOperationsAsync(actor.DepartmentId, when, token);
		return View(await usage.ReadRatedMonthAsync(actor.DepartmentId, when, token));
	}

	[HttpGet]
	public async Task<IActionResult> VoiceEvidence(int callId, CancellationToken cancellationToken)
	{
		var history = await voice.ReviewCallAsync(Actor, callId, cancellationToken);
		var originals = await caseArchive.ReviewCarrierRecordingsAsync(Actor, callId, cancellationToken);
		var coverage = await caseArchive.ReviewMediaCoverageAsync(Actor, callId, cancellationToken);
		if (history == null && originals is not { Count: > 0 } && coverage is not { Count: > 0 })
			return NotFound();
		ViewBag.CallId = callId;
		return View(new HostedDispatchVoiceEvidenceReview(history ?? [], originals ?? [], coverage ?? []));
	}

	[HttpGet]
	public async Task<IActionResult> RecordingProvenance(int callId, CancellationToken token)
	{
		if (await retention.ReadAsync(Actor, callId, token) is not { State: not HostedDispatchEvidenceCaseState.Expired })
			return NotFound();
		ViewBag.CallId = callId;
		ViewBag.Feedback = TempData[FeedbackKey];
		return View(await lifecycle.GetQuarantinedRecordingsAsync(Actor.DepartmentId, callId, token));
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> VerifyRecordingProvenance(int callId, int attachmentId, CancellationToken token)
	{
		if (await retention.ReadAsync(Actor, callId, token) is not { State: not HostedDispatchEvidenceCaseState.Expired })
			return NotFound();
		var verified = await lifecycle.VerifyHistoricalRecordingAsync(Actor.DepartmentId, callId, attachmentId, token);
		if (verified)
			Resgrid.Framework.Logging.LogInfo($"Private recording provenance verified for call {callId}, attachment {attachmentId}, by {Actor.UserId}.");
		TempData[FeedbackKey] = verified ? "Saved" : "Rejected";
		return RedirectToAction(nameof(RecordingProvenance), new { callId });
	}

	[HttpPost, ValidateAntiForgeryToken]
	public async Task<IActionResult> MergeRecordingCases(int sourceCallId, int targetCallId, CancellationToken token)
	{
		var actor = Actor;
		if (actor == null || await retention.ReadAsync(actor, sourceCallId, token) == null ||
			await retention.ReadAsync(actor, targetCallId, token) == null)
			return Forbid();
		var merged = await lifecycle.MergeRecordingCasesAsync(new(actor.DepartmentId, sourceCallId, targetCallId, DateTime.UtcNow), token);
		return merged ? RedirectToAction(nameof(VoiceEvidence), new { callId = targetCallId }) : Conflict();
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
	public async Task<IActionResult> CorrectCaption(int callId, string session, int index, int revision, string text, string reason, CancellationToken token, bool changesDispatchedFact = false)
	{
		if (!await captions.CorrectAsync(Actor, callId, session, index, revision, text, reason, token, changesDispatchedFact))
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
	public async Task<IActionResult> CaptionAudio(int callId, string session, CancellationToken token, double? startSeconds = null)
	{
		var audio = await captions.OriginalAudioAsync(Actor, callId, session, token);
		if (startSeconds.HasValue)
			audio = Resgrid.Framework.G711Audio.FromWaveOffset(audio, startSeconds.Value);
		return audio == null ? NotFound() : File(audio, "audio/wav", "reporter-caption-audio.wav", enableRangeProcessing: true);
	}

	[HttpGet]
	public async Task<IActionResult> VoiceAudio(int callId, string voiceId, int revision, CancellationToken cancellationToken, bool readback = false)
	{
		var history = await voice.ReviewCallAsync(Actor, callId, cancellationToken);
		var row = history?.SingleOrDefault(item => item.Leg.CallSid == voiceId && item.Revision == revision);
		if (readback)
			return row?.ReadbackAudio is { Length: > 0 and <= 240000 } clip
				? File(Resgrid.Framework.G711Audio.ToWave(clip), "audio/wav", $"voice-readback-{revision}.wav", enableRangeProcessing: true) : NotFound();
		return row?.Audio is { Length: > 0 and <= 128000 } raw
			? File(Resgrid.Framework.G711Audio.ToWave(raw), "audio/wav", $"voice-answer-{revision}.wav", enableRangeProcessing: true) : NotFound();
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
