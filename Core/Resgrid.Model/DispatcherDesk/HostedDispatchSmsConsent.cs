using System;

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
public sealed record HostedSmsTranslationRequest(string Text, string From, string To, string Region, string RequestId);

/// <summary>An append-only, sealed entry. Subject keys distinguish member acknowledgments, threads and message evidence.</summary>
public sealed record HostedDispatchLanguageEvidenceRow(int DepartmentId, string SubjectKey, int Revision, string Evidence);
