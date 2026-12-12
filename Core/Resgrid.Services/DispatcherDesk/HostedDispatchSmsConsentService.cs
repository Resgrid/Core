using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class HostedDispatchSmsConsentService(IHostedDispatchLanguageApprovalService approvals, IDepartmentsService departments,
	IDispatchAccessService dispatchAccess, IDepartmentPhoneNumbersService numbers, IDispatcherQueueItemsRepository items, Lazy<ICallsService> calls,
	IDispatcherPresenceService presence, IIntakeConversationsRepository threads, IIntakeBlockedSendersRepository blocked,
	Lazy<IHostedDispatchSmsTransport> transport, IHostedDispatchLanguageEvidenceRepository evidence, IEncryptionService encryption, TimeProvider clock,
	IReviewedSmsDeliveryService delivery, IIntakeMessagesRepository intakeMessages = null, IHostedDispatchVoiceProfileService profiles = null)
	: IHostedDispatchSmsConsentService
{
	private const string OperatorPurpose = "SmsOperator";
	private const string EnvelopePrefix = "resgrid-hosted-language-evidence-v1|";
	private const int MaximumText = 4096;
	private const HostedDispatchLanguagePurposes Written = HostedDispatchLanguagePurposes.WrittenTranslation;
	private static bool Enabled => HostedDispatchLanguageConfig.Enabled && HostedDispatchLanguageConfig.WrittenAssistanceEnabled;

	public Task<HostedSmsLanguageState> GetAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken) =>
		Safe(async () =>
		{
			if (!Enabled)
				return new HostedSmsLanguageState(HostedSmsLanguageStatus.Unavailable, null);

			var access = await AccessAsync(actor, itemId, cancellationToken);
			if (access == null)
				return new HostedSmsLanguageState(HostedSmsLanguageStatus.Unavailable, null);

			var reporter = await LatestAsync(access.Thread.DepartmentId, access.ReporterKey, cancellationToken);
			if (reporter?.Kind == EntryKind.OriginalOnly)
				return new(HostedSmsLanguageStatus.OriginalOnly, reporter.Language);
			if (access.Grant == null)
				return new(HostedSmsLanguageStatus.Unavailable, null);

			var acknowledged = await OperatorAsync(access, cancellationToken);
			var match = await HasWrittenMatchAsync(access, CurrentReporter(access, reporter) ? reporter.Language : access.RequestedLanguage);
			if (match == null)
				return new(HostedSmsLanguageStatus.Unavailable, null);
			if (match.Value)
				return new(HostedSmsLanguageStatus.OriginalOnly, null);
			if (acknowledged == null)
				return new(HostedSmsLanguageStatus.OperatorReview, null);

			if (CurrentReporter(access, reporter))
				return new(HostedSmsLanguageStatus.Consented, reporter.Language);
			if (reporter?.ApprovalRevision != access.Grant.Revision || reporter.Kind == EntryKind.NoticeRefused)
				return new(HostedSmsLanguageStatus.ReporterNoticeRequired, null);
			return new(reporter.Kind == EntryKind.NoticePresented && reporter.ExpiresOnUtc > clock.GetUtcNow()
				? HostedSmsLanguageStatus.AwaitingReporter : HostedSmsLanguageStatus.OriginalOnly, null);
		}, new(HostedSmsLanguageStatus.Unavailable, null), cancellationToken);

	public Task<HostedDispatchLanguageApprovalPreview> ReviewAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string locale,
		CancellationToken cancellationToken) => Safe(async () =>
	{
		var access = await AccessAsync(actor, itemId, cancellationToken);
		if (access?.Grant == null)
			return null;

		var notice = Notice(HostedDispatchLanguageDisclosure.Locale(locale));
		var expires = clock.GetUtcNow().AddMinutes(10);
		var challenge = new HostedDispatchLanguageApprovalChallenge(actor, access.Grant.Revision, Guid.NewGuid().ToString("N"), Written,
			access.Grant.NumberId, notice.Locale, HostedDispatchLanguageApprovalChallenge.Digest(notice), access.Grant.QualificationDigest,
			expires, access.OperatorKey);
		return new HostedDispatchLanguageApprovalPreview(Written, notice, challenge.Sign(OperatorPurpose), expires, access.Grant.Revision, false);
	}, null, cancellationToken);

	public Task<bool> AcknowledgeAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string challenge, IReadOnlyList<string> keys,
		CancellationToken cancellationToken) => Safe(async () =>
	{
		var proof = HostedDispatchLanguageApprovalChallenge.Verify(challenge, OperatorPurpose);
		if (proof == null || proof.Actor != actor || proof.ExpiresOnUtc <= clock.GetUtcNow())
			return false;

		var access = await AccessAsync(actor, itemId, cancellationToken);
		if (access?.Grant == null || proof.Revision != access.Grant.Revision || proof.NumberId != access.Grant.NumberId ||
			proof.QualificationDigest != access.Grant.QualificationDigest || proof.SubjectKey != access.OperatorKey)
			return false;

		var notice = Notice(proof.Locale);
		var expected = notice.Acknowledgments.Select(ack => ack.Key).ToArray();
		if (proof.NoticeDigest != HostedDispatchLanguageApprovalChallenge.Digest(notice) || keys?.Count != expected.Length ||
			!expected.All(key => keys.Contains(key, StringComparer.Ordinal)) || proof.ExpiresOnUtc <= clock.GetUtcNow())
			return false;

		var prior = await LatestAsync(actor.DepartmentId, access.OperatorKey, cancellationToken);
		if (prior?.ApprovalRevision == access.Grant.Revision && prior.ActorId == actor.UserId && prior.Kind == EntryKind.Operator)
			return true;

		var receipt = New(actor.DepartmentId, access.OperatorKey, prior, EntryKind.Operator, access.Grant.Revision) with
		{
			Id = proof.DecisionId, ActorId = actor.UserId, Notice = JsonSerializer.Serialize(notice), AcceptedText = string.Join(",", expected)
		};
		return await AppendAsync(receipt, access.Grant.Revision, cancellationToken) || await OperatorAsync(access, cancellationToken) != null;
	}, false, cancellationToken);

	public Task<bool> RequestReporterAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken) => Safe(async () =>
	{
		if (HostedDispatchLanguageConfig.Draining)
			return false;
		var access = await AccessAsync(actor, itemId, cancellationToken);
		if (access?.Grant == null || await OperatorAsync(access, cancellationToken) == null ||
			await HasWrittenMatchAsync(access, access.RequestedLanguage) != false || !await ReplyRouteVerifiedAsync(access.Thread, cancellationToken))
			return false;

		var prior = await LatestAsync(actor.DepartmentId, access.ReporterKey, cancellationToken);
		if (prior?.Kind == EntryKind.OriginalOnly)
			return false;
		if (prior?.ApprovalRevision == access.Grant.Revision && prior.Kind != EntryKind.NoticeRefused)
			return prior.Kind == EntryKind.Reporter || prior.Kind == EntryKind.NoticePresented && prior.ExpiresOnUtc > clock.GetUtcNow();

		var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
		var address = access.Thread.ExplicitSmsReply ? IntakeSmsThreadReference.For(access.Thread.IntakeConversationId) + " " : string.Empty;
		var notice = $"Immediate danger: use your site emergency route now. For other reports, Microsoft Azure may translate your texts and can make mistakes or fail. " +
			$"Reply {address}EN {code} for English, {address}ES {code} for Spanish, or {address}ORIGINAL {code} for human help with original text. " +
			$"Peligro inmediato: usa la via de emergencia del sitio. Para otros avisos, Microsoft Azure puede traducir tus mensajes y puede fallar. " +
			$"Responde {address}ES {code} para espanol, {address}EN {code} para ingles u {address}ORIGINAL {code} para ayuda con el texto original.";
		var claim = New(actor.DepartmentId, access.ReporterKey, prior, EntryKind.NoticeClaim, access.Grant.Revision) with
		{
			ActorId = actor.UserId, Code = code, Notice = notice, CallId = access.Thread.CallId,
			ExpiresOnUtc = clock.GetUtcNow().AddMinutes(15)
		};
		if (!await AppendAsync(claim, access.Grant.Revision, cancellationToken))
			return false;

		// The original report is already visible. An uncertain notice never grants permission or sends a duplicate.
		var sent = await transport.Value.SendLanguageNoticeAsync(access.Thread, actor.UserId, notice);
		if (sent?.Status == (int)IntakeConversationMessageStatuses.Failed)
		{
			await AppendAsync(Next(claim, EntryKind.NoticeRefused), access.Grant.Revision, CancellationToken.None);
			return false;
		}
		if (sent?.Status != (int)IntakeConversationMessageStatuses.Sent || string.IsNullOrWhiteSpace(sent.ProviderMessageId))
			return false;
		var presented = Next(claim, EntryKind.NoticePresented) with { ProviderId = sent.ProviderMessageId };
		if (!await AppendAsync(presented, access.Grant.Revision, CancellationToken.None))
			return false;
		await ApplyPendingReplyAsync(presented, CancellationToken.None);
		return true;
	}, false, cancellationToken);

	public Task<bool> OriginalOnlyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken) => Safe(async () =>
	{
		var access = await AccessAsync(actor, itemId, cancellationToken, resolveGrant: false);
		return access != null && await StopAsync(access.Thread, actor.UserId, original: null, messageId: null, cancellationToken);
	}, false, cancellationToken);

	public async Task<bool> RecordCarrierOptOutAsync(IntakeConversation thread, CancellationToken token)
	{
		if (thread?.DepartmentId is not > 0 || !Guid.TryParseExact(thread.IntakeConversationId, "D", out _))
			return false;
		var key = "smsStop/" + thread.IntakeConversationId;
		if (await evidence.ReadParticipantWithdrawalAsync(thread.DepartmentId, key, token) != null)
			return true;
		var sealedReceipt = encryption.Encrypt("resgrid-hosted-carrier-sms-stop-v1|" + key);
		if (sealedReceipt?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Hosted carrier opt-out evidence could not be sealed.");
		var row = new HostedDispatchLanguageEvidenceRow(thread.DepartmentId, key, 1, sealedReceipt)
		{
			RecordedOnUtc = clock.GetUtcNow().UtcDateTime,
			RevokesParticipantAssistance = true
		};
		if (await evidence.TryAppendAsync(row, null, token))
			return true;
		return await evidence.ReadParticipantWithdrawalAsync(thread.DepartmentId, key, token) != null;
	}

	public async Task RecordInboundAsync(IntakeConversation thread, IntakeConversationMessage message, string original, CancellationToken cancellationToken)
	{
		if (thread?.ChannelType != (int)IntakeChannelTypes.Sms ||
			!thread.CallId.HasValue || message?.CallNoteId == null || string.IsNullOrWhiteSpace(message.ProviderMessageId) ||
			!Guid.TryParse(message.IntakeConversationMessageId, out _) || !Guid.TryParse(thread.IntakeConversationId, out _))
			return;

		var referenced = IntakeSmsThreadReference.TryRead(original, out var selected);
		if (referenced && selected != thread.IntakeConversationId)
			return;
		var explicitlyAddressed = thread.ExplicitSmsReply || referenced;
		if (explicitlyAddressed && (message.DepartmentId != thread.DepartmentId || message.IntakeConversationId != thread.IntakeConversationId))
			return;
		var prior = await LatestAsync(thread.DepartmentId, ReporterKey(thread), cancellationToken);
		var content = IntakeSmsThreadReference.Content(original, thread.IntakeConversationId);
		var words = content?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		var boundCode = words is { Length: 2 } && prior?.Code != null && string.Equals(words[1], prior.Code, StringComparison.OrdinalIgnoreCase);
		if (boundCode && string.Equals(words[0], "ORIGINAL", StringComparison.OrdinalIgnoreCase))
		{
			if (!await StopAsync(thread, actorId: null, original, message.ProviderMessageId, cancellationToken))
				throw new InvalidOperationException("The reporter's original-only choice could not be recorded.");
			return;
		}

		if (!thread.IsOpen || thread.OptedOut)
			return;

		var grant = Enabled && prior?.Kind != EntryKind.OriginalOnly ? await GrantAsync(thread, cancellationToken) : null;
		var privateIntake = thread.IsPrivateDispatchIntake || HostedDispatchLanguageConfig.UsesPrivateIntakePolicy(thread.DepartmentId);
		if (grant == null && !explicitlyAddressed && !privateIntake)
			return;

		if (words is { Length: 2 } && words[1].Length == 10 && words[1].All(char.IsAsciiHexDigit) &&
			words[0].ToUpperInvariant() is "EN" or "ES" or "ORIGINAL")
		{
			var language = words[0].ToLowerInvariant();
			if (grant != null && boundCode && HostedDispatchAiLanguages.Allows(language) && prior.Kind is EntryKind.NoticeClaim or EntryKind.NoticePresented &&
				prior.ApprovalRevision == grant.Revision &&
				prior.ExpiresOnUtc > clock.GetUtcNow() && prior.CallId == thread.CallId && await ReplyRouteVerifiedAsync(thread, cancellationToken))
			{
				var pending = New(thread.DepartmentId, PendingKey(prior), null, EntryKind.NoticeReply, grant.Revision) with
				{
					CallId = thread.CallId, Language = language, AcceptedText = original, SourceProviderId = message.ProviderMessageId
				};
				await AppendAsync(pending, grant.Revision, cancellationToken);
				var presented = await LatestAsync(thread.DepartmentId, ReporterKey(thread), cancellationToken);
				if (presented?.Kind == EntryKind.NoticePresented && presented.Id == prior.Id)
					await ApplyPendingReplyAsync(presented, cancellationToken);
			}
			return;
		}

		if (string.IsNullOrEmpty(original) || original.Length > (explicitlyAddressed || privateIntake ? 4096 : MaximumText))
			return;
		var key = MessageKey("source", thread, message.IntakeConversationMessageId);
		if (await LatestAsync(thread.DepartmentId, key, cancellationToken) == null)
			await AppendAsync(New(thread.DepartmentId, key, null, EntryKind.Source, grant?.Revision ?? 0) with
			{
				CallId = thread.CallId, Original = original, SourceProviderId = message.ProviderMessageId
			}, grant?.Revision, cancellationToken);
	}

	private async Task ApplyPendingReplyAsync(Evidence presented, CancellationToken token)
	{
		var reply = await LatestAsync(presented.DepartmentId, PendingKey(presented), token);
		if (reply?.Kind == EntryKind.NoticeReply && reply.ApprovalRevision == presented.ApprovalRevision &&
			reply.CallId == presented.CallId && reply.WhenUtc < presented.ExpiresOnUtc)
			await AppendAsync(Next(presented, EntryKind.Reporter) with
			{
				Language = reply.Language, AcceptedText = reply.AcceptedText, SourceProviderId = reply.SourceProviderId
			}, presented.ApprovalRevision, token);
	}

	public Task<HostedSmsTranslation> TranslateAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string messageId, string target,
		Func<HostedSmsTranslationRequest, CancellationToken, Task<string>> translate, CancellationToken cancellationToken) => Safe(async () =>
	{
		if (!Guid.TryParse(messageId, out _) || !HostedDispatchAiLanguages.Allows(target) || translate == null)
			return null;

		var ready = await TranslationAccessAsync(actor, itemId, target, cancellationToken);
		if (ready == null)
			return null;

		var (access, operatorReceipt, reporter) = ready;
		var source = await LatestAsync(actor.DepartmentId, MessageKey("source", access.Thread, messageId), cancellationToken);
		if (source?.Kind != EntryKind.Source || source.CallId != access.Thread.CallId || source.ApprovalRevision > access.Grant.Revision ||
			(source.ApprovalRevision > 0 && source.ApprovalRevision < access.Grant.Revision &&
				await approvals.HasWithdrawalSinceAsync(actor.DepartmentId, source.ApprovalRevision, access.Grant.Revision, cancellationToken)) ||
			ProtectedOutboundGuard.MightContainEnvelope(source.Original))
			return null;
		var content = IntakeSmsThreadReference.Content(source.Original, access.Thread.IntakeConversationId);
		if (content is not { Length: > 0 and <= MaximumText })
			return null;

		var key = MessageKey("render" + target, access.Thread, messageId);
		var previous = await LatestAsync(actor.DepartmentId, key, cancellationToken);
		if (previous is { Kind: EntryKind.Translated } && previous.ApprovalRevision == access.Grant.Revision && previous.ReporterReceiptId == reporter.Id &&
			await StillPermittedAsync(ready, actor, itemId, target, cancellationToken))
			return new HostedSmsTranslation(messageId, source.Original, previous.Translated, reporter.Language, target);
		if (previous?.Kind == EntryKind.Translating && previous.WhenUtc > clock.GetUtcNow().AddMinutes(-1))
			return null;

		var attempt = New(actor.DepartmentId, key, previous, EntryKind.Translating, access.Grant.Revision) with
		{
			ActorId = actor.UserId, CallId = access.Thread.CallId, OperatorReceiptId = operatorReceipt.Id, ReporterReceiptId = reporter.Id,
			Original = source.Original, Language = reporter.Language, Target = target, SourceProviderId = source.SourceProviderId,
			Region = access.Grant.Qualification.AzureTranslatorRegion
		};
		if (!await StillPermittedAsync(ready, actor, itemId, target, cancellationToken) ||
			!await AppendAsync(attempt, access.Grant.Revision, cancellationToken, reporter))
			return null;

		var completed = false;
		try
		{
			if (!await StillPermittedAsync(ready, actor, itemId, target, cancellationToken))
				return null;
			var translated = await translate(new(content, reporter.Language, target, attempt.Region, attempt.Id, actor.DepartmentId), cancellationToken);
			if (string.IsNullOrWhiteSpace(translated) || translated.Length > MaximumText ||
				!await StillPermittedAsync(ready, actor, itemId, target, cancellationToken))
				return null;
			completed = await AppendAsync(Next(attempt, EntryKind.Translated) with { Translated = translated },
				access.Grant.Revision, cancellationToken, reporter);
			return completed && await StillPermittedAsync(ready, actor, itemId, target, cancellationToken)
				? new HostedSmsTranslation(messageId, source.Original, translated, reporter.Language, target) : null;
		}
		finally
		{
			// The revision guard leaves a newer attempt or a committed translation intact.
			if (!completed)
			{
				using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
				try
				{
					await AppendAsync(Next(attempt, EntryKind.TranslationFailed), null, cleanup.Token);
				}
				catch (Exception error)
				{
					Framework.Logging.LogStructuredError(error, "Could not finalize SMS translation attempt {AttemptId} in department {DepartmentId}.",
						attempt.Id, attempt.DepartmentId);
				}
			}
		}
	}, null, cancellationToken);

	public Task<HostedSmsReplyPreview> PreviewReplyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string text,
		Func<HostedSmsTranslationRequest, CancellationToken, Task<string>> translate, CancellationToken cancellationToken) => Safe(async () =>
	{
		if (HostedDispatchLanguageConfig.Draining)
			return null;
		var limit = Math.Clamp(IntakeConfig.ConversationMaxOutboundLength, 1, 1600);
		if (string.IsNullOrWhiteSpace(text) || text.Length > limit || ProtectedOutboundGuard.MightContainEnvelope(text) || translate == null)
			return null;

		var access = await AccessAsync(actor, itemId, cancellationToken);
		if (access?.Grant == null)
			return null;
		var reporter = await LatestAsync(actor.DepartmentId, access.ReporterKey, cancellationToken);
		if (!CurrentReporter(access, reporter))
			return null;

		var source = reporter.Language == "es" ? "en" : "es";
		var ready = await TranslationAccessAsync(actor, itemId, source, cancellationToken);
		if (ready?.Reporter.Id != reporter.Id)
			return null;

		var id = Guid.NewGuid().ToString("N");
		var draft = New(actor.DepartmentId, MessageKey("reply", ready.Access.Thread, id), null, EntryKind.ReplyDraft, ready.Access.Grant.Revision) with
		{
			Id = id, CallId = ready.Access.Thread.CallId, ActorId = actor.UserId, Original = text, Language = source, Target = reporter.Language,
			OperatorReceiptId = ready.Operator.Id, ReporterReceiptId = reporter.Id, AssignedOn = ready.Access.Thread.AssignedOn,
			Recipient = ready.Access.Thread.ParticipantAddress, Region = ready.Access.Grant.Qualification.AzureTranslatorRegion,
			ExpiresOnUtc = clock.GetUtcNow().AddMinutes(2)
		};
		if (!await StillPermittedAsync(ready, actor, itemId, source, cancellationToken) ||
			!await AppendAsync(draft, draft.ApprovalRevision, cancellationToken, reporter))
			return null;

		var translated = await translate(new(text, source, reporter.Language, draft.Region, id, actor.DepartmentId), cancellationToken);
		var wireText = PrepareReviewedReply(ready.Access.Thread, translated, limit);
		if (wireText == null || !await StillPermittedAsync(ready, actor, itemId, source, cancellationToken))
			return null;

		IReadOnlyList<string> protectedTerms = null;
		if (profiles != null)
		{
			try
			{
				protectedTerms = await profiles.EffectiveRecognitionTermsAsync(actor.DepartmentId, null, null, null, clock.GetUtcNow(), cancellationToken);
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				Logging.LogWarning($"Department glossary terms could not be loaded for SMS preview check ({ex.GetType().Name}).");
			}
		}

		var (segments, encoding) = HostedDispatchTranslationGuard.EstimateSmsSegments(wireText);
		var warnings = HostedDispatchTranslationGuard.Check(text, translated, protectedTerms);
		var preview = Next(draft, EntryKind.ReplyPreview) with { Translated = translated, AcceptedText = wireText };
		return await AppendAsync(preview, preview.ApprovalRevision, cancellationToken)
			? new HostedSmsReplyPreview(id, text, translated, wireText, reporter.Language, preview.ExpiresOnUtc.Value,
				segments, encoding, draft.Recipient, "sms", warnings) : null;
	}, null, cancellationToken);

	public Task<bool> RequiresReviewedSendAsync(int departmentId, string conversationId, CancellationToken cancellationToken = default) => Safe(async () =>
	{
		if (!Enabled || departmentId <= 0 || string.IsNullOrWhiteSpace(conversationId))
			return false;

		var thread = await threads.GetByIdAsync(conversationId);
		if (thread == null || thread.DepartmentId != departmentId || !thread.IsOpen || thread.OptedOut || !thread.CallId.HasValue)
			return false;

		var grant = await GrantAsync(thread, cancellationToken);
		if (grant == null)
			return false;

		var reporter = await LatestAsync(departmentId, ReporterKey(thread), cancellationToken);
		return reporter?.Kind == EntryKind.Reporter && reporter.ApprovalRevision == grant.Revision &&
			reporter.CallId == thread.CallId && HostedDispatchAiLanguages.Allows(reporter.Language);
	}, false, cancellationToken);

	public Task<HostedSmsReplyResult> SendReplyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string id, CancellationToken cancellationToken) => Safe(async () =>
	{
		if (!Guid.TryParseExact(id, "N", out _))
			return null;
		var access = await AccessAsync(actor, itemId, cancellationToken);
		if (access?.Grant == null)
			return null;

		var draft = await LatestAsync(actor.DepartmentId, MessageKey("reply", access.Thread, id), cancellationToken);
		if (draft == null || draft.ActorId != actor.UserId || draft.AssignedOn != access.Thread.AssignedOn ||
			draft.CallId != access.Thread.CallId || draft.Recipient != access.Thread.ParticipantAddress || draft.ApprovalRevision != access.Grant.Revision)
			return null;

		if (draft.Kind is EntryKind.ReplyApproved or EntryKind.ReplyAccepted or EntryKind.ReplyRefused or EntryKind.ReplyUnconfirmed)
			return await ReplyStatusAsync(draft, cancellationToken);

		if (draft.Kind != EntryKind.ReplyPreview || draft.ExpiresOnUtc <= clock.GetUtcNow() ||
			draft.AcceptedText != PrepareReviewedReply(access.Thread, draft.Translated, Math.Clamp(IntakeConfig.ConversationMaxOutboundLength, 1, 1600)))
			return null;

		var ready = await TranslationAccessAsync(actor, itemId, draft.Language, cancellationToken);
		if (ready?.Reporter.Id != draft.ReporterReceiptId || ready.Reporter.Language != draft.Target || ready.Operator.Id != draft.OperatorReceiptId ||
			ready.Access.Thread.AssignedOn != draft.AssignedOn || ready.Access.Thread.IntakeConversationId != access.Thread.IntakeConversationId)
			return null;

		var deliveryId = await delivery.PrepareAsync(actor.DepartmentId, draft.Recipient, draft.CallId, cancellationToken);
		if (deliveryId == null)
			return null;
		var approved = Next(draft, EntryKind.ReplyApproved) with { DeliveryId = deliveryId };
		if (!await AppendAsync(approved, approved.ApprovalRevision, cancellationToken))
			return new HostedSmsReplyResult(HostedSmsReplyStatus.Pending);

		// Once claimed, finish the carrier operation and outcome even if the desk disconnects.
		var kind = EntryKind.ReplyUnconfirmed;
		string carrierId = null;
		try
		{
			var message = await transport.Value.SendReviewedReplyAsync(ready.Access.Thread, actor.UserId, draft.AcceptedText,
				ReviewedSmsDeliveryService.CallbackUrl(actor.DepartmentId, deliveryId), () => StillPermittedAsync(ready, actor, itemId, draft.Language, CancellationToken.None));
			carrierId = message?.ProviderMessageId;
			if (message?.Status == (int)IntakeConversationMessageStatuses.Sent && !string.IsNullOrWhiteSpace(carrierId))
				kind = EntryKind.ReplyAccepted;
			else if (message?.Status == (int)IntakeConversationMessageStatuses.Failed ||
				message?.Error is "ReviewedPermissionChanged" or "AmbiguousLanguageNotice" or "OptedOut" or "Closed" or "NotConnected"
				or "ReviewedTextChanged" or "MasterNumberNotConfigured" or "NotFound" or "Twilio 21610" or "Twilio 21211" or "Twilio 21614")
				kind = EntryKind.ReplyRefused;
		}
		finally
		{
			await AppendAsync(Next(approved, kind) with { ProviderId = carrierId }, null, CancellationToken.None);
		}

		return await ReplyStatusAsync(approved with { Kind = kind, ProviderId = carrierId }, CancellationToken.None);
	}, null, cancellationToken);

	public Task<HostedSmsReplyResult> ReplyStatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string id, CancellationToken cancellationToken) => Safe(async () =>
	{
		if (!Guid.TryParseExact(id, "N", out _))
			return null;
		var access = await AccessAsync(actor, itemId, cancellationToken, resolveGrant: false);
		if (access == null)
			return null;
		var draft = await LatestAsync(actor.DepartmentId, MessageKey("reply", access.Thread, id), cancellationToken);
		return draft?.ActorId == actor.UserId && draft.AssignedOn == access.Thread.AssignedOn && draft.CallId == access.Thread.CallId &&
			draft.Recipient == access.Thread.ParticipantAddress ? await ReplyStatusAsync(draft, cancellationToken) : null;
	}, null, cancellationToken);

	private async Task<HostedSmsReplyResult> ReplyStatusAsync(Evidence draft, CancellationToken token)
	{
		if (draft.Kind is not (EntryKind.ReplyApproved or EntryKind.ReplyAccepted or EntryKind.ReplyRefused or EntryKind.ReplyUnconfirmed))
			return null;
		var state = await delivery.ReadAsync(draft.DepartmentId, draft.DeliveryId, draft.ProviderId, token);
		var status = state switch
		{
			ReviewedSmsDeliveryState.Delivered => HostedSmsReplyStatus.Delivered,
			ReviewedSmsDeliveryState.Failed => HostedSmsReplyStatus.DeliveryFailed,
			ReviewedSmsDeliveryState.CarrierAccepted => HostedSmsReplyStatus.CarrierAccepted,
			ReviewedSmsDeliveryState.Unconfirmed => HostedSmsReplyStatus.Unconfirmed,
			_ => draft.Kind switch
			{
				EntryKind.ReplyAccepted => HostedSmsReplyStatus.CarrierAccepted,
				EntryKind.ReplyRefused => HostedSmsReplyStatus.Refused,
				EntryKind.ReplyApproved when clock.GetUtcNow() - draft.WhenUtc < TimeSpan.FromMinutes(1) => HostedSmsReplyStatus.Pending,
				_ => HostedSmsReplyStatus.Unconfirmed
			}
		};
		return new(status);
	}

	private static string PrepareReviewedReply(IntakeConversation thread, string text, int limit)
	{
		if (string.IsNullOrWhiteSpace(text) || text.Length > limit || ProtectedOutboundGuard.MightContainEnvelope(text))
			return null;
		if (thread.ExplicitSmsReply)
		{
			var instruction = IntakeSmsThreadReference.Instructions(thread.IntakeConversationId);
			text = instruction + text;
			limit = Math.Min(1600, limit + instruction.Length);
		}
		var domains = (SystemBehaviorConfig.SmsAllowedUrlDomains ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
		if (SmsContentHelper.StripDisallowedUrls(text, domains) != text)
			return null;
		var normalized = SmsContentHelper.NormalizeForGsm(text);
		return normalized.Length <= limit ? SmsContentHelper.PrepareForSms(text, limit, domains) : null;
	}

	private async Task<Access> AccessAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken,
		bool resolveGrant = true)
	{
		if (actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId) || string.IsNullOrWhiteSpace(itemId) ||
			!await dispatchAccess.CanUseDispatchAsync(actor.DepartmentId, actor.UserId))
			return null;

		var member = await departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, bypassCache: true);
		if (member?.DepartmentId != actor.DepartmentId || !Same(member.UserId, actor.UserId) ||
			member.DepartmentMemberId <= 0 || member.IsDeleted || member.IsDisabled.GetValueOrDefault())
			return null;

		var item = await items.GetItemAsync(itemId);
		if (item?.DepartmentId != actor.DepartmentId || item.Kind != (int)DispatcherQueueItemKinds.Text ||
			item.State != (int)DispatcherQueueItemStates.Accepted || !Same(item.AssignedUserId, actor.UserId))
			return null;

		var conversationId = DispatcherRoutingPolicy.IntakeConversationIdOf(item);
		if (!Guid.TryParse(conversationId, out _))
			return null;

		var thread = await threads.GetByIdAsync(conversationId);
		if (thread?.DepartmentId != actor.DepartmentId || thread.ChannelType != (int)IntakeChannelTypes.Sms || !thread.IsOpen ||
			thread.Handler != (int)IntakeConversationHandlers.Dispatcher || thread.OptedOut || !thread.CallId.HasValue || !Same(thread.AssignedUserId, actor.UserId) ||
			!Same(thread.DeskItemId, item.DispatcherQueueItemId) || thread.CallId != item.CallId ||
			IntakeChannelAddresses.PhoneNumber(thread.ParticipantAddress) != thread.ParticipantAddress ||
			thread.ReplyFromAddress != NumberProviderConfig.TwilioResgridNumber ||
			await blocked.GetInForceAsync(thread.DepartmentId, thread.ParticipantAddress, clock.GetUtcNow().UtcDateTime) != null)
			return null;

		var call = await calls.Value.GetCallByIdAsync(thread.CallId.Value, bypassCache: true);
		if (call?.DepartmentId != actor.DepartmentId || call.IsDeleted || call.State is not ((int)CallStates.Pending or (int)CallStates.Active))
			return null;

		return new Access(thread, actor.UserId, $"operator/{member.DepartmentMemberId}", item.ReporterLanguage,
			resolveGrant && Enabled ? await GrantAsync(thread, cancellationToken) : null);
	}

	private async Task<HostedDispatchLanguageReceipt> GrantAsync(IntakeConversation thread, CancellationToken cancellationToken)
	{
		var number = await numbers.GetByNumberAsync(thread.InboundAddress);
		if (number?.DepartmentId != thread.DepartmentId || number.Status != (int)DepartmentPhoneNumberStatuses.Active)
			return null;
		var grant = await approvals.GetCurrentGrantAsync(thread.DepartmentId, number.DepartmentPhoneNumberId, cancellationToken);
		return grant?.Purposes.HasFlag(Written) == true ? grant : null;
	}

	private async Task<Evidence> OperatorAsync(Access access, CancellationToken cancellationToken)
	{
		var current = await LatestAsync(access.Thread.DepartmentId, access.OperatorKey, cancellationToken);
		return current?.Kind == EntryKind.Operator && current.ApprovalRevision == access.Grant.Revision && current.ActorId == access.ActorId &&
			current.Notice is { Length: > 0 } && current.Notice == JsonSerializer.Serialize(Notice(JsonSerializer.Deserialize<HostedDispatchLanguageApprovalNotice>(current.Notice)?.Locale))
			? current : null;
	}

	private async Task<TranslationAccess> TranslationAccessAsync(HostedDispatchLanguageApprovalActor actor, string itemId, string target,
		CancellationToken cancellationToken)
	{
		var access = await AccessAsync(actor, itemId, cancellationToken);
		if (access?.Grant == null || !await ReplyRouteVerifiedAsync(access.Thread, cancellationToken))
			return null;
		var operatorReceipt = await OperatorAsync(access, cancellationToken);
		var reporter = await LatestAsync(actor.DepartmentId, access.ReporterKey, cancellationToken);
		if (operatorReceipt == null || !CurrentReporter(access, reporter) || !HostedDispatchAiLanguages.AllowsTranslation(reporter.Language, target))
			return null;

		if (await HasWrittenMatchAsync(access, reporter.Language) != false ||
			(await LatestAsync(actor.DepartmentId, access.ReporterKey, cancellationToken))?.Revision != reporter.Revision)
			return null;

		return new(access, operatorReceipt, reporter);
	}

	private async Task<bool?> HasWrittenMatchAsync(Access access, string language)
	{
		var board = await presence.GetDeskAsync(access.Thread.DepartmentId, clock.GetUtcNow().UtcDateTime);
		var owner = board?.Members.FirstOrDefault(member => string.Equals(member.UserId, access.ActorId, StringComparison.OrdinalIgnoreCase));
		return board?.Enabled == true && owner is { IsOnDuty: true, LanguageCoverageKnown: true }
			? DispatcherLanguageRules.Weight(owner.LanguageProfile, DispatcherQueueItemKinds.Text, language) > 0 : null;
	}

	private async Task<bool> StillPermittedAsync(TranslationAccess original, HostedDispatchLanguageApprovalActor actor, string itemId, string target,
		CancellationToken cancellationToken)
	{
		var latest = await TranslationAccessAsync(actor, itemId, target, cancellationToken);
		return latest != null && latest.Access.Thread.IntakeConversationId == original.Access.Thread.IntakeConversationId &&
			latest.Access.Thread.AssignedOn == original.Access.Thread.AssignedOn && latest.Access.Grant.Revision == original.Access.Grant.Revision &&
			latest.Operator.Id == original.Operator.Id && latest.Reporter.Id == original.Reporter.Id;
	}

	private static bool CurrentReporter(Access access, Evidence reporter) => reporter?.Kind == EntryKind.Reporter &&
		reporter.ApprovalRevision == access.Grant.Revision && reporter.CallId == access.Thread.CallId && HostedDispatchAiLanguages.Allows(reporter.Language);

	private async Task<bool> ReplyRouteVerifiedAsync(IntakeConversation thread, CancellationToken cancellationToken) =>
		thread.ExplicitSmsReply || await threads.HasUniqueSmsReplyRouteAsync(thread,
			clock.GetUtcNow().UtcDateTime.AddHours(-Math.Max(1, IntakeConfig.ConversationReplyWindowHours)), cancellationToken);

	private async Task<bool> StopAsync(IntakeConversation thread, string actorId, string original, string messageId, CancellationToken cancellationToken)
	{
		for (var retry = 0; retry < 3; retry++)
		{
			var current = await LatestAsync(thread.DepartmentId, ReporterKey(thread), cancellationToken);
			if (current?.Kind == EntryKind.OriginalOnly)
				return true;
			if (await AppendAsync(New(thread.DepartmentId, ReporterKey(thread), current, EntryKind.OriginalOnly, current?.ApprovalRevision ?? 0) with
			{
				CallId = thread.CallId, ActorId = actorId, AcceptedText = original, SourceProviderId = messageId, Language = current?.Language
			}, null, cancellationToken))
				return true;
		}
		return false;
	}

	public Task<HostedSmsEvidencePage> ReviewCallAsync(HostedDispatchLanguageApprovalActor actor, int callId, string threadId,
		string afterKey, int afterRevision, bool export, CancellationToken token) => Safe(async () =>
	{
		if (actor?.DepartmentId <= 0 || callId <= 0 || afterRevision < 0 || afterKey?.Length > 96 ||
			(await approvals.HistoryAsync(actor, null, token)).Error != HostedDispatchLanguageApprovalError.None)
			return null;
		var call = await calls.Value.GetCallByIdAsync(callId, bypassCache: true);
		if (call?.DepartmentId != actor.DepartmentId || call.IsDeleted ||
			(await evidence.ReadCaseControlAsync(actor.DepartmentId, callId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return null;

		var thread = threadId == null ? await threads.GetLatestForCallAsync(actor.DepartmentId, callId) :
			Guid.TryParseExact(threadId, "D", out _) ? await threads.GetByIdAsync(threadId) : null;
		if (thread?.DepartmentId != actor.DepartmentId || thread.CallId != callId || thread.ChannelType != (int)IntakeChannelTypes.Sms ||
			!Guid.TryParseExact(thread.IntakeConversationId, "D", out _) ||
			afterKey != null && !afterKey.Split('/').Contains(thread.IntakeConversationId, StringComparer.Ordinal))
			return null;

		const int pageSize = 100;
		var rows = await evidence.ReadSmsThreadAsync(actor.DepartmentId, thread.IntakeConversationId, afterKey, afterRevision, pageSize + 1, token);
		if (rows.Count == 0)
			return new HostedSmsEvidencePage(callId, thread.IntakeConversationId, [], null, 0);

		var key = $"smsRead/{callId}";
		var prior = await LatestAsync(actor.DepartmentId, key, token);
		var access = New(actor.DepartmentId, key, prior, export ? EntryKind.ArchiveExport : EntryKind.ArchiveReview, 0) with
		{
			CallId = callId, ActorId = actor.UserId, SourceProviderId = thread.IntakeConversationId
		};
		if (!await AppendAsync(access, null, token))
			return null;

		var result = new List<HostedSmsEvidenceEntry>();
		foreach (var row in rows.Take(pageSize))
		{
			var entry = Decode(actor.DepartmentId, row.SubjectKey, row);
			if (entry.CallId != callId)
				return null;
			var outcome = await ReplyStatusAsync(entry, token);
			result.Add(new(row.SubjectKey, row.Revision, entry.Kind.ToString(), entry.WhenUtc, entry.Original, entry.Translated,
				entry.Kind is EntryKind.ReplyPreview or EntryKind.ReplyApproved or EntryKind.ReplyAccepted or EntryKind.ReplyRefused or EntryKind.ReplyUnconfirmed
					? entry.AcceptedText : null,
				entry.Language, entry.Target, entry.Kind == EntryKind.Source ? entry.SourceProviderId : entry.ProviderId, outcome?.Status,
				entry.ActorId, entry.ApprovalRevision, entry.OperatorReceiptId, entry.ReporterReceiptId));
		}

		var cursor = rows.Count > pageSize ? rows[pageSize - 1] : null;
		return new HostedSmsEvidencePage(callId, thread.IntakeConversationId, result, cursor?.SubjectKey, cursor?.Revision ?? 0);
	}, null, token);

	public Task<bool> LinkOriginalToCaseAsync(HostedDispatchLanguageApprovalActor actor, int sourceCallId, int targetCallId,
		string threadId, string sourceKey, string reason, bool reporterConfirmed, CancellationToken token) => Safe(async () =>
	{
		if (!reporterConfirmed || intakeMessages == null || actor?.DepartmentId <= 0 || sourceCallId <= 0 || targetCallId <= 0 || sourceCallId == targetCallId ||
			!Guid.TryParseExact(threadId, "D", out _) || string.IsNullOrWhiteSpace(reason) || reason.Length > 300 ||
			ProtectedOutboundGuard.MightContainEnvelope(reason) || sourceKey == null || !sourceKey.StartsWith($"source/{threadId}/", StringComparison.Ordinal) ||
			!Guid.TryParseExact(sourceKey[(threadId.Length + 8)..], "D", out var messageId) ||
			(await approvals.HistoryAsync(actor, null, token)).Error != HostedDispatchLanguageApprovalError.None)
			return false;

		var sourceCall = await calls.Value.GetCallByIdAsync(sourceCallId, bypassCache: true);
		var targetCall = await calls.Value.GetCallByIdAsync(targetCallId, bypassCache: true);
		var thread = await threads.GetByIdAsync(threadId);
		if (sourceCall?.DepartmentId != actor.DepartmentId || sourceCall.IsDeleted || targetCall?.DepartmentId != actor.DepartmentId || targetCall.IsDeleted ||
			thread?.DepartmentId != actor.DepartmentId || thread.CallId != sourceCallId || thread.ChannelType != (int)IntakeChannelTypes.Sms ||
			thread.OptedOut || thread.ParticipantAddress == null || thread.ParticipantAddress != IntakeChannelAddresses.PhoneNumber(targetCall.ContactNumber))
			return false;

		var targetOrigins = await intakeMessages.GetByCallIdsAsync(actor.DepartmentId, [targetCallId]);
		if (!(targetOrigins ?? []).Any(origin => origin.DepartmentId == actor.DepartmentId && origin.CallId == targetCallId &&
			origin.ChannelType == (int)IntakeChannelTypes.Sms && origin.IntakeChannelId == thread.IntakeChannelId && origin.Sender == thread.ParticipantAddress &&
			origin.State == (int)IntakeMessageStates.CallCreated))
			return false;

		var original = await LatestAsync(actor.DepartmentId, sourceKey, token);
		if (original?.Kind != EntryKind.Source || original.CallId != sourceCallId || original.Original == null ||
			(await evidence.ReadCaseControlAsync(actor.DepartmentId, sourceCallId, token))?.State == HostedDispatchEvidenceCaseState.Expired)
			return false;

		var key = $"smsCaseLink/{messageId:N}";
		var prior = await evidence.LatestAsync(actor.DepartmentId, key, token);
		reason = reason.Trim();
		if (prior != null && prior.Evidence != HostedDispatchEvidenceFormats.PurgedSmsCaseLink)
		{
			var priorContext = $"{HostedDispatchEvidenceFormats.SmsCaseLink}{actor.DepartmentId}|{key}|{prior.Revision}|";
			var plaintext = encryption.Decrypt(prior.Evidence);
			if (plaintext?.StartsWith(priorContext, StringComparison.Ordinal) != true)
				return false;
			var previous = JsonSerializer.Deserialize<HostedDispatchSmsCaseLink>(plaintext[priorContext.Length..]);
			if (previous?.SourceCallId != sourceCallId || previous.SourceThreadId != threadId)
				return false;
			if (previous.TargetCallId == targetCallId && previous.Reason == reason && previous.ConfirmedBy == actor.UserId)
				return true;
		}
		var revision = checked((prior?.Revision ?? 0) + 1);
		var now = clock.GetUtcNow();
		var link = new HostedDispatchSmsCaseLink(sourceCallId, targetCallId, threadId, original.SourceProviderId, original.Original,
			original.WhenUtc, actor.UserId, reason, now, revision);
		var sealedLink = encryption.Encrypt($"{HostedDispatchEvidenceFormats.SmsCaseLink}{actor.DepartmentId}|{key}|{revision}|" + JsonSerializer.Serialize(link));
		return sealedLink?.StartsWith("enc2:", StringComparison.Ordinal) == true &&
			await evidence.TryAppendCaseProjectionAsync(new(actor.DepartmentId, key, revision, sealedLink) { CallId = targetCallId, RecordedOnUtc = now.UtcDateTime },
				sourceKey, original.Revision, token);
	}, false, token);

	private async Task<Evidence> LatestAsync(int departmentId, string key, CancellationToken cancellationToken)
	{
		var row = await evidence.LatestAsync(departmentId, key, cancellationToken);
		var entry = row == null ? null : Decode(departmentId, key, row);
		if (key.StartsWith("reporter/", StringComparison.Ordinal) && entry?.Kind != EntryKind.OriginalOnly &&
			await evidence.ReadParticipantWithdrawalAsync(departmentId, key, cancellationToken) is DateTime withdrawn)
			return new(departmentId, key, row?.Revision ?? 0, null, EntryKind.OriginalOnly, 0, new DateTimeOffset(DateTime.SpecifyKind(withdrawn, DateTimeKind.Utc)));
		return entry;
	}

	private Evidence Decode(int departmentId, string key, HostedDispatchLanguageEvidenceRow row)
	{
		if (row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid hosted language evidence envelope.");
		var plain = encryption.Decrypt(row.Evidence);
		if (plain?.StartsWith(EnvelopePrefix, StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid hosted language evidence purpose.");
		var entry = JsonSerializer.Deserialize<Evidence>(plain[EnvelopePrefix.Length..]);
		if (entry?.DepartmentId != departmentId || entry.SubjectKey != key || entry.Revision != row.Revision)
			throw new CryptographicException("Invalid hosted language evidence binding.");
		return entry;
	}

	private Task<bool> AppendAsync(Evidence entry, int? approvalRevision, CancellationToken cancellationToken, Evidence currentReporter = null)
	{
		var sealedEntry = encryption.Encrypt(EnvelopePrefix + JsonSerializer.Serialize(entry));
		if (sealedEntry?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Hosted language evidence could not be sealed.");
		var callId = entry.Kind is EntryKind.ArchiveReview or EntryKind.ArchiveExport ? null : entry.CallId;
		var row = new HostedDispatchLanguageEvidenceRow(entry.DepartmentId, entry.SubjectKey, entry.Revision, sealedEntry)
		{
			CallId = callId, RecordedOnUtc = callId.HasValue ? entry.WhenUtc.UtcDateTime : null,
			RevokesParticipantAssistance = entry.Kind == EntryKind.OriginalOnly
		};
		// Both this admission and an original-only revision are serialized by the ledger's department transaction.
		return currentReporter == null
			? evidence.TryAppendAsync(row, approvalRevision, cancellationToken)
			: evidence.TryAppendIfCurrentAsync(row, approvalRevision.Value, currentReporter.SubjectKey, currentReporter.Revision, cancellationToken);
	}

	private Evidence New(int departmentId, string key, Evidence previous, EntryKind kind, int grantRevision) =>
		new(departmentId, key, (previous?.Revision ?? 0) + 1, Guid.NewGuid().ToString("N"), kind, grantRevision, clock.GetUtcNow());

	private Evidence Next(Evidence entry, EntryKind kind) => entry with { Revision = entry.Revision + 1, Kind = kind, WhenUtc = clock.GetUtcNow() };
	private static string ReporterKey(IntakeConversation thread) => "reporter/" + thread.IntakeConversationId;
	private static string PendingKey(Evidence notice) => "pendingConsent/" + notice.Id;
	private static string MessageKey(string kind, IntakeConversation thread, string messageId) => $"{kind}/{thread.IntakeConversationId}/{messageId}";
	private static bool Same(string left, string right) => !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

	private static HostedDispatchLanguageApprovalNotice Notice(string locale) => HostedDispatchLanguageDisclosure.SmsOperatorNotice(locale);

	private static async Task<T> Safe<T>(Func<Task<T>> action, T unavailable, CancellationToken cancellationToken)
	{
		try { return await action(); }
		catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
		{
			Logging.LogException(ex, "Hosted SMS language assistance could not proceed.");
			return unavailable;
		}
	}

	private sealed record Access(IntakeConversation Thread, string ActorId, string OperatorKey, string RequestedLanguage, HostedDispatchLanguageReceipt Grant)
	{
		public string ReporterKey => HostedDispatchSmsConsentService.ReporterKey(Thread);
	}
	private sealed record TranslationAccess(Access Access, Evidence Operator, Evidence Reporter);
	private enum EntryKind { Operator, NoticeClaim, NoticePresented, Reporter, OriginalOnly, Source, Translating, Translated, TranslationFailed, ReplyDraft, ReplyPreview, ReplyApproved, ReplyAccepted, ReplyRefused, ReplyUnconfirmed, ArchiveReview, ArchiveExport, NoticeRefused, NoticeReply }
	private sealed record Evidence(int DepartmentId, string SubjectKey, int Revision, string Id, EntryKind Kind, int ApprovalRevision, DateTimeOffset WhenUtc)
	{
		public int? CallId { get; init; }
		public string ActorId { get; init; }
		public string Notice { get; init; }
		public string AcceptedText { get; init; }
		public string Code { get; init; }
		public string ProviderId { get; init; }
		public string DeliveryId { get; init; }
		public string SourceProviderId { get; init; }
		public string Language { get; init; }
		public string Target { get; init; }
		public string Original { get; init; }
		public string Translated { get; init; }
		public string OperatorReceiptId { get; init; }
		public string ReporterReceiptId { get; init; }
		public string Region { get; init; }
		public DateTime? AssignedOn { get; init; }
		public string Recipient { get; init; }
		public DateTimeOffset? ExpiresOnUtc { get; init; }
	}
}
