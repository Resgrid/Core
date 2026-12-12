using Resgrid.Model.Services;
using System;
using System.Collections.Generic;

namespace Resgrid.Model;

public enum HostedSmsLanguageStatus
{
	Unavailable,
	OperatorReview,
	ReporterNoticeRequired,
	AwaitingReporter,
	Consented,
	OriginalOnly
}

public sealed record HostedSmsLanguageState(HostedSmsLanguageStatus Status, string ReporterLanguage);
public sealed record HostedSmsTranslation(string MessageId, string Original, string Translation, string From, string To);
public sealed record HostedSmsReplyPreview(string Id, string Original, string Translation, string SmsText, string To, DateTimeOffset ExpiresOnUtc,
	int EstimatedSegments = 1, string Encoding = "GSM-7", string Recipient = null, string Channel = "sms",
	IReadOnlyList<string> ConflictWarnings = null);
public enum HostedSmsReplyStatus { Pending, CarrierAccepted, Refused, Unconfirmed, Delivered, DeliveryFailed }
public sealed record HostedSmsReplyResult(HostedSmsReplyStatus Status);

public sealed record HostedSmsTranslationRequest(string Text, string From, string To, string Region, string RequestId, int DepartmentId = 0,
	HostedDispatchUsageKind UsageKind = HostedDispatchUsageKind.TranslatorCharacters);

public sealed record HostedSmsEvidenceEntry(string SubjectKey, int Revision, string Kind, DateTimeOffset RecordedOnUtc,
	string Original, string Translation, string ApprovedWireText, string Language, string Target, string ProviderMessageId,
	HostedSmsReplyStatus? Delivery, string ActorId, int ApprovalRevision, string OperatorReceiptId, string ReporterReceiptId);
public sealed record HostedSmsEvidencePage(int CallId, string ThreadId, IReadOnlyList<HostedSmsEvidenceEntry> Entries, string AfterKey, int AfterRevision);

/// <summary>An append-only, sealed entry. Subject keys distinguish member acknowledgments, threads and message evidence.</summary>
public sealed record HostedDispatchLanguageEvidenceRow(int DepartmentId, string SubjectKey, int Revision, string Evidence)
{
	// Repository readers project the columns needed for their authorization and evidence view.
	private HostedDispatchLanguageEvidenceRow() : this(0, null, 0, null) { }

	public HostedDispatchLanguageEvidenceRow(int departmentId, string subjectKey, int revision, string evidence, DateTime? expiresOnUtc)
		: this(departmentId, subjectKey, revision, evidence) => ExpiresOnUtc = expiresOnUtc;

	public int? CallId { get; init; }
	public string InteractionKey { get; init; }
	public DateTime? RecordedOnUtc { get; init; }
	public DateTime? ExpiresOnUtc { get; init; }
	public DateTime? NextGuidedReportAttemptOnUtc { get; init; }
	public bool RevokesParticipantAssistance { get; init; }
	public DateTime? RecordingWithdrawalOnUtc { get; init; }
}
