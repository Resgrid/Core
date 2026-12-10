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
	IDispatcherLanguageProfilesRepository profiles, IIntakeConversationsRepository threads, IIntakeBlockedSendersRepository blocked,
	Lazy<IHostedDispatchSmsTransport> transport, IHostedDispatchLanguageEvidenceRepository evidence, IEncryptionService encryption, TimeProvider clock)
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
			if (await HasWrittenMatchAsync(access, CurrentReporter(access, reporter) ? reporter.Language : access.RequestedLanguage, cancellationToken))
				return new(HostedSmsLanguageStatus.OriginalOnly, null);
			if (acknowledged == null)
				return new(HostedSmsLanguageStatus.OperatorReview, null);

			if (CurrentReporter(access, reporter))
				return new(HostedSmsLanguageStatus.Consented, reporter.Language);
			if (reporter?.ApprovalRevision != access.Grant.Revision)
				return new(HostedSmsLanguageStatus.ReporterNoticeRequired, null);
			return new(reporter.ExpiresOnUtc > clock.GetUtcNow()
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
		var access = await AccessAsync(actor, itemId, cancellationToken);
		if (access?.Grant == null || await OperatorAsync(access, cancellationToken) == null ||
			await HasWrittenMatchAsync(access, access.RequestedLanguage, cancellationToken) || !await UniqueAsync(access.Thread, cancellationToken))
			return false;

		var prior = await LatestAsync(actor.DepartmentId, access.ReporterKey, cancellationToken);
		if (prior?.Kind == EntryKind.OriginalOnly)
			return false;
		if (prior?.ApprovalRevision == access.Grant.Revision)
			return prior.Kind is EntryKind.NoticePresented or EntryKind.Reporter;

		var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
		var notice = $"Immediate danger: use your site emergency route now. For other reports, Microsoft Azure may translate your texts and can make mistakes or fail. " +
			$"Reply EN {code} for English, ES {code} for Spanish, or ORIGINAL {code} for human help with original text. " +
			$"Peligro inmediato: usa la via de emergencia del sitio. Para otros avisos, Microsoft Azure puede traducir tus mensajes y puede fallar. " +
			$"Responde ES {code} para espanol, EN {code} para ingles u ORIGINAL {code} para ayuda con el texto original.";
		var claim = New(actor.DepartmentId, access.ReporterKey, prior, EntryKind.NoticeClaim, access.Grant.Revision) with
		{
			ActorId = actor.UserId, Code = code, Notice = notice, CallId = access.Thread.CallId,
			ExpiresOnUtc = clock.GetUtcNow().AddMinutes(15)
		};
		if (!await AppendAsync(claim, access.Grant.Revision, cancellationToken))
			return false;

		// The original report is already visible. An uncertain notice never grants permission or sends a duplicate.
		var sid = await transport.Value.SendLanguageNoticeAsync(access.Thread, actor.UserId, notice);
		return !string.IsNullOrWhiteSpace(sid) && await AppendAsync(Next(claim, EntryKind.NoticePresented) with { ProviderId = sid },
			access.Grant.Revision, CancellationToken.None);
	}, false, cancellationToken);

	public Task<bool> OriginalOnlyAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken cancellationToken) => Safe(async () =>
	{
		var access = await AccessAsync(actor, itemId, cancellationToken, resolveGrant: false);
		return access != null && await StopAsync(access.Thread, actor.UserId, original: null, messageId: null, cancellationToken);
	}, false, cancellationToken);

	public async Task RecordInboundAsync(IntakeConversation thread, IntakeConversationMessage message, string original, CancellationToken cancellationToken)
	{
		if (thread?.ChannelType != (int)IntakeChannelTypes.Sms || !thread.IsOpen || thread.OptedOut ||
			!thread.CallId.HasValue || message?.CallNoteId == null || string.IsNullOrWhiteSpace(message.ProviderMessageId) ||
			!Guid.TryParse(message.IntakeConversationMessageId, out _) || !Guid.TryParse(thread.IntakeConversationId, out _))
			return;

		var prior = await LatestAsync(thread.DepartmentId, ReporterKey(thread), cancellationToken);
		var words = original?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		var boundCode = words is { Length: 2 } && prior?.Code != null && string.Equals(words[1], prior.Code, StringComparison.OrdinalIgnoreCase);
		if (boundCode && string.Equals(words[0], "ORIGINAL", StringComparison.OrdinalIgnoreCase))
		{
			await StopAsync(thread, actorId: null, original, message.ProviderMessageId, cancellationToken);
			return;
		}

		if (!Enabled || prior?.Kind == EntryKind.OriginalOnly)
			return;

		var grant = await GrantAsync(thread, cancellationToken);
		if (grant == null)
			return;

		if (words is { Length: 2 } && words[1].Length == 10 && words[1].All(char.IsAsciiHexDigit) &&
			words[0].ToUpperInvariant() is "EN" or "ES" or "ORIGINAL")
		{
			var language = words[0].ToLowerInvariant();
			if (boundCode && HostedDispatchAiLanguages.Allows(language) && prior.Kind == EntryKind.NoticePresented && prior.ApprovalRevision == grant.Revision &&
				prior.ExpiresOnUtc > clock.GetUtcNow() && prior.CallId == thread.CallId && await UniqueAsync(thread, cancellationToken))
				await AppendAsync(Next(prior, EntryKind.Reporter) with { Language = language, AcceptedText = original, SourceProviderId = message.ProviderMessageId },
					grant.Revision, cancellationToken);
			return;
		}

		if (original is not { Length: > 0 and <= MaximumText })
			return;
		var key = MessageKey("source", thread, message.IntakeConversationMessageId);
		if (await LatestAsync(thread.DepartmentId, key, cancellationToken) == null)
			await AppendAsync(New(thread.DepartmentId, key, null, EntryKind.Source, grant.Revision) with
			{
				CallId = thread.CallId, Original = original, SourceProviderId = message.ProviderMessageId
			}, grant.Revision, cancellationToken);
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
		if (source?.Kind != EntryKind.Source || source.CallId != access.Thread.CallId || source.ApprovalRevision != access.Grant.Revision ||
			ProtectedOutboundGuard.MightContainEnvelope(source.Original))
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
		if (!await AppendAsync(attempt, access.Grant.Revision, cancellationToken))
			return null;

		string translated = null;
		try
		{
			if (await StillPermittedAsync(ready, actor, itemId, target, cancellationToken))
				translated = await translate(new(source.Original, reporter.Language, target, attempt.Region, attempt.Id), cancellationToken);
		}
		finally
		{
			// Failed or uncertain calls leave the original in place. A retry requires another dispatcher action.
			if (string.IsNullOrWhiteSpace(translated))
				await AppendAsync(Next(attempt, EntryKind.TranslationFailed), null, CancellationToken.None);
		}

		if (translated is not { Length: > 0 and <= MaximumText } ||
			!await StillPermittedAsync(ready, actor, itemId, target, cancellationToken) ||
			!await AppendAsync(Next(attempt, EntryKind.Translated) with { Translated = translated }, access.Grant.Revision, cancellationToken))
			return null;

		return await StillPermittedAsync(ready, actor, itemId, target, cancellationToken)
			? new HostedSmsTranslation(messageId, source.Original, translated, reporter.Language, target) : null;
	}, null, cancellationToken);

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
		if (access?.Grant == null || !await UniqueAsync(access.Thread, cancellationToken))
			return null;
		var operatorReceipt = await OperatorAsync(access, cancellationToken);
		var reporter = await LatestAsync(actor.DepartmentId, access.ReporterKey, cancellationToken);
		if (operatorReceipt == null || !CurrentReporter(access, reporter) || !HostedDispatchAiLanguages.AllowsTranslation(reporter.Language, target))
			return null;

		return await HasWrittenMatchAsync(access, reporter.Language, cancellationToken) ? null : new(access, operatorReceipt, reporter);
	}

	private async Task<bool> HasWrittenMatchAsync(Access access, string language, CancellationToken cancellationToken)
	{
		if (language == null)
			return false;
		var skills = await profiles.GetForDepartmentAsync(access.Thread.DepartmentId, cancellationToken);
		return DispatcherLanguageRules.Weight(skills.GetValueOrDefault(access.ActorId), DispatcherQueueItemKinds.Text, language) > 0;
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

	private Task<bool> UniqueAsync(IntakeConversation thread, CancellationToken cancellationToken) => threads.HasUniqueSmsReplyRouteAsync(thread,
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

	private async Task<Evidence> LatestAsync(int departmentId, string key, CancellationToken cancellationToken)
	{
		var row = await evidence.LatestAsync(departmentId, key, cancellationToken);
		if (row == null)
			return null;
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

	private Task<bool> AppendAsync(Evidence entry, int? approvalRevision, CancellationToken cancellationToken)
	{
		var sealedEntry = encryption.Encrypt(EnvelopePrefix + JsonSerializer.Serialize(entry));
		if (sealedEntry?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Hosted language evidence could not be sealed.");
		return evidence.TryAppendAsync(new(entry.DepartmentId, entry.SubjectKey, entry.Revision, sealedEntry), approvalRevision, cancellationToken);
	}

	private Evidence New(int departmentId, string key, Evidence previous, EntryKind kind, int grantRevision) =>
		new(departmentId, key, (previous?.Revision ?? 0) + 1, Guid.NewGuid().ToString("N"), kind, grantRevision, clock.GetUtcNow());

	private Evidence Next(Evidence entry, EntryKind kind) => entry with { Revision = entry.Revision + 1, Kind = kind, WhenUtc = clock.GetUtcNow() };
	private static string ReporterKey(IntakeConversation thread) => "reporter/" + thread.IntakeConversationId;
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
	private enum EntryKind { Operator, NoticeClaim, NoticePresented, Reporter, OriginalOnly, Source, Translating, Translated, TranslationFailed }
	private sealed record Evidence(int DepartmentId, string SubjectKey, int Revision, string Id, EntryKind Kind, int ApprovalRevision, DateTimeOffset WhenUtc)
	{
		public int? CallId { get; init; }
		public string ActorId { get; init; }
		public string Notice { get; init; }
		public string AcceptedText { get; init; }
		public string Code { get; init; }
		public string ProviderId { get; init; }
		public string SourceProviderId { get; init; }
		public string Language { get; init; }
		public string Target { get; init; }
		public string Original { get; init; }
		public string Translated { get; init; }
		public string OperatorReceiptId { get; init; }
		public string ReporterReceiptId { get; init; }
		public string Region { get; init; }
		public DateTimeOffset? ExpiresOnUtc { get; init; }
	}
}
