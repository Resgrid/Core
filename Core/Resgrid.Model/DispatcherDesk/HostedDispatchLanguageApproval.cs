using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;

namespace Resgrid.Model;

[Flags]
public enum HostedDispatchLanguagePurposes
{
	None = 0,
	WrittenTranslation = 1,
	GuidedVoice = 2,
	LiveCaptions = 4,
	RecognitionKeywords = 8,
	SpokenReplies = 16
}

public static class HostedDispatchLanguageScope
{
	public const HostedDispatchLanguagePurposes All = HostedDispatchLanguagePurposes.WrittenTranslation | Voice;
	public const HostedDispatchLanguagePurposes Voice = HostedDispatchLanguagePurposes.GuidedVoice |
		HostedDispatchLanguagePurposes.LiveCaptions | HostedDispatchLanguagePurposes.RecognitionKeywords | HostedDispatchLanguagePurposes.SpokenReplies;

	public static bool IsValid(HostedDispatchLanguagePurposes purposes) =>
		purposes != HostedDispatchLanguagePurposes.None && (purposes & ~All) == 0 &&
		(!purposes.HasFlag(HostedDispatchLanguagePurposes.RecognitionKeywords) ||
			(purposes & (HostedDispatchLanguagePurposes.GuidedVoice | HostedDispatchLanguagePurposes.LiveCaptions)) != 0);
}

/// <summary>Release evidence maintained by the hosted deployment operator.</summary>
public sealed record HostedDispatchLanguageQualification
{
	public int DepartmentId { get; init; }
	public string NumberId { get; init; }
	public HostedDispatchLanguagePurposes Purposes { get; init; }
	public string PolicyVersion { get; init; }
	public string SiteName { get; init; }
	public string DeepgramRegion { get; init; }
	public string AzureTranslatorRegion { get; init; }
	public string AzureSpeechRegion { get; init; }
	public string TwilioRegion { get; init; }
	public string ProviderReviewReference { get; init; }
	public string RetentionPolicyReference { get; init; }
	[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
	public bool CarrierRecordingAllowed { get; init; }
	public string FallbackDrillReference { get; init; }
	public string PublishedProfileReference { get; init; }
	public string StaffedFallbackNumber { get; init; }
	public DateTimeOffset ExpiresOnUtc { get; init; }
}

public enum HostedDispatchLanguageApprovalSurface
{
	Web = 1,
	Api = 2
}

public sealed record HostedDispatchLanguageApprovalActor(int DepartmentId, string UserId, HostedDispatchLanguageApprovalSurface Surface)
{
	public static HostedDispatchLanguageApprovalActor FromPrincipal(ClaimsPrincipal principal, HostedDispatchLanguageApprovalSurface surface)
	{
		// Resgrid stores the department name in ClaimTypes.Actor (ClaimsLogic.AddGeneralClaims / ClaimsAuthorizationHelper.GetDepartmentName),
		// so delegation and non-interactive caller checks must inspect ClaimsIdentity.Actor and explicit claim types instead.
		if (principal?.Identity?.IsAuthenticated != true || principal.Identities.Any(identity => identity.Actor != null) ||
			principal.HasClaim(claim => claim.Type is "act" or "impersonator" or "impersonated" or DepartmentApiKeyScopes.KeyIdClaimType ||
				(claim.Type == "ServiceAccount" && string.Equals(claim.Value, "true", StringComparison.OrdinalIgnoreCase))))
			return null;

		return int.TryParse(principal.FindFirst(ClaimTypes.PrimaryGroupSid)?.Value, out var departmentId)
			? new(departmentId, principal.FindFirst(ClaimTypes.PrimarySid)?.Value, surface) : null;
	}
}
public sealed record HostedDispatchLanguageChoice(HostedDispatchLanguagePurposes Purpose, string Label);
public sealed record HostedDispatchLanguageAcknowledgment(string Key, string Text);

public sealed record HostedDispatchLanguageApprovalNotice(string Version, string Locale, string Text,
	IReadOnlyList<HostedDispatchLanguageAcknowledgment> Acknowledgments);

public sealed record HostedDispatchLanguageApprovalPreview(HostedDispatchLanguagePurposes Purposes,
	HostedDispatchLanguageApprovalNotice Notice, string Challenge, DateTimeOffset ExpiresOnUtc, int ExpectedRevision, bool HasRecordedApproval);

/// <summary>One immutable approval or withdrawal. The notice is retained in the language the actor saw.</summary>
public sealed record HostedDispatchLanguageReceipt
{
	public int DepartmentId { get; init; }
	public int Revision { get; init; }
	public string DecisionId { get; init; }
	public string ActorUserId { get; init; }
	public string ActorRole { get; init; }
	public int? DelegatedMemberId { get; init; }
	public int? DelegationRevision { get; init; }
	public HostedDispatchLanguageApprovalSurface Surface { get; init; }
	public HostedDispatchLanguagePurposes PreviousPurposes { get; init; }
	public HostedDispatchLanguagePurposes Purposes { get; init; }
	public string NumberId { get; init; }
	public string Number { get; init; }
	public HostedDispatchLanguageQualification Qualification { get; init; }
	public string QualificationDigest { get; init; }
	public HostedDispatchLanguageApprovalNotice Notice { get; init; }
	public string NoticeDigest { get; init; }
	public IReadOnlyList<string> AcknowledgedKeys { get; init; }
	public DateTimeOffset RecordedOnUtc { get; init; }
}

public sealed record HostedDispatchLanguageApprovalState(int Revision, string Number, HostedDispatchLanguagePurposes RecordedPurposes,
	HostedDispatchLanguagePurposes CurrentPurposes, IReadOnlyList<HostedDispatchLanguageChoice> AvailablePurposes)
{
	public bool CanManageDelegation { get; init; }
}

public sealed record HostedDispatchLanguageDelegateOption(string UserId, string Name, int Revision, bool Active);

public enum HostedDispatchLanguageApprovalError
{
	None,
	Forbidden,
	Unavailable,
	InvalidScope,
	InvalidChallenge,
	AcknowledgmentRequired,
	Conflict
}

public sealed record HostedDispatchLanguageApprovalResult<T>(T Value, HostedDispatchLanguageApprovalError Error)
{
	public static HostedDispatchLanguageApprovalResult<T> Ok(T value) => new(value, HostedDispatchLanguageApprovalError.None);

	public static HostedDispatchLanguageApprovalResult<T> Refused(HostedDispatchLanguageApprovalError error) => new(default, error);
}
