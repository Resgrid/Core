using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class HostedDispatchVoiceProfileService(IHostedDispatchLanguageApprovalService approvals, IDepartmentPhoneNumbersService numbers,
	IHostedDispatchLanguageEvidenceRepository evidence, IEncryptionService encryption, TimeProvider clock) : IHostedDispatchVoiceProfileService
{
	private const string Key = "voiceProfiles";
	private const string EvidencePrefix = "resgrid-voice-profile-v1|";

	public async Task<HostedVoiceProfileEditor> ReadAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken cancellationToken)
	{
		var number = await EditableNumberAsync(actor, cancellationToken);
		if (number == null)
			return null;

		var state = await LatestAsync(actor.DepartmentId, cancellationToken);
		var current = state?.NumberId == number.DepartmentPhoneNumberId;
		return new(state?.Revision ?? 0, current ? state.Draft : [], current ? Digest(state.Draft) : null,
			current ? Digest(state.Published) : null);
	}

	public async Task<bool> SaveAsync(HostedDispatchLanguageApprovalActor actor, int revision, HostedVoiceProfile[] profiles, CancellationToken cancellationToken)
	{
		if (profiles is not { Length: > 0 and <= 2 } || profiles.Any(profile => profile?.ProcessingNotice == null || profile.RecordingNotice == null))
			return false;
		var number = await EditableNumberAsync(actor, cancellationToken);
		if (number == null)
			return false;

		var draft = profiles.Select(profile => profile with
		{
			DepartmentId = actor.DepartmentId,
			NumberId = number.DepartmentPhoneNumberId,
			ProcessingNotice = profile.ProcessingNotice with { Text = HostedVoiceConsentCopy.Processing(profile.Language) },
			RecordingNotice = profile.RecordingNotice with { Text = HostedVoiceConsentCopy.Recording(profile.Language) },
			SpokenReplyNotice = profile.SpokenReplyNotice == null ? null : profile.SpokenReplyNotice with { Text = HostedVoiceConsentCopy.SpokenReplies(profile.Language) },
			CaptionsNotice = profile.CaptionsNotice == null ? null : profile.CaptionsNotice with { Text = HostedVoiceConsentCopy.Captions(profile.Language) }
		}).OrderBy(profile => profile.Language, StringComparer.Ordinal).ToArray();
		if (!draft.All(HostedDispatchVoiceIntakeService.ValidProfile) ||
			draft.Select(profile => profile.Language).Distinct(StringComparer.Ordinal).Count() != draft.Length)
			return false;

		var prior = await LatestAsync(actor.DepartmentId, cancellationToken);
		if ((prior?.Revision ?? 0) != revision || revision == int.MaxValue)
			return false;

		var previousPackage = prior?.NumberId == number.DepartmentPhoneNumberId ? prior.Published : null;
		var entry = new ProfileEvidence(actor.DepartmentId, number.DepartmentPhoneNumberId, revision + 1, actor.UserId, clock.GetUtcNow(),
			draft, previousPackage);
		return await AppendAsync(entry, null, cancellationToken);
	}

	public async Task<bool> PublishAsync(HostedDispatchLanguageApprovalActor actor, int revision, CancellationToken cancellationToken)
	{
		var number = await EditableNumberAsync(actor, cancellationToken);
		if (number == null)
			return false;
		var profile = await LatestAsync(actor.DepartmentId, cancellationToken);
		if (profile?.Revision != revision || revision == int.MaxValue || profile.NumberId != number.DepartmentPhoneNumberId || profile.Draft is not { Length: > 0 })
			return false;

		var grant = await approvals.GetCurrentGrantAsync(actor.DepartmentId, number.DepartmentPhoneNumberId, cancellationToken);
		if (grant?.Purposes.HasFlag(HostedDispatchLanguagePurposes.GuidedVoice) != true ||
			grant.Qualification.PublishedProfileReference != Digest(profile.Draft))
			return false;

		return await AppendAsync(profile with
		{
			Revision = revision + 1, ActorId = actor.UserId, RecordedOnUtc = clock.GetUtcNow(), Published = profile.Draft
		}, grant.Revision, cancellationToken);
	}

	public async Task<HostedVoiceProfile[]> ReadPublishedAsync(int departmentId, string numberId, CancellationToken cancellationToken)
	{
		var state = await LatestAsync(departmentId, cancellationToken);
		return state?.NumberId == numberId ? state.Published : null;
	}

	private async Task<DepartmentPhoneNumber> EditableNumberAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token)
	{
		if (actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId))
			return null;
		var access = await approvals.GetAsync(actor, "en", token);
		if (access.Error != HostedDispatchLanguageApprovalError.None)
			return null;
		var number = await numbers.GetActiveForDepartmentAsync(actor.DepartmentId);
		return number?.DepartmentId == actor.DepartmentId && number.VoiceCapable && number.Status == (int)DepartmentPhoneNumberStatuses.Active
			? number : null;
	}

	private async Task<ProfileEvidence> LatestAsync(int department, CancellationToken token)
	{
		var row = await evidence.LatestAsync(department, Key, token);
		if (row == null)
			return null;
		if (row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid voice profile evidence envelope.");
		var plaintext = encryption.Decrypt(row.Evidence);
		if (plaintext?.StartsWith(EvidencePrefix, StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid voice profile evidence purpose.");
		var record = JsonSerializer.Deserialize<ProfileEvidence>(plaintext[EvidencePrefix.Length..]);
		if (record?.DepartmentId != department || record.Revision != row.Revision)
			throw new CryptographicException("Invalid voice profile evidence binding.");
		return record;
	}

	private Task<bool> AppendAsync(ProfileEvidence record, int? approvalRevision, CancellationToken token)
	{
		var sealedEvidence = encryption.Encrypt(EvidencePrefix + JsonSerializer.Serialize(record));
		if (sealedEvidence?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Voice profile evidence could not be sealed.");
		return evidence.TryAppendAsync(new(record.DepartmentId, Key, record.Revision, sealedEvidence), approvalRevision, token);
	}

	private static string Digest(HostedVoiceProfile[] package) => package is { Length: > 0 }
		? HostedDispatchLanguageApprovalChallenge.Digest(package) : null;

	private sealed record ProfileEvidence(int DepartmentId, string NumberId, int Revision, string ActorId, DateTimeOffset RecordedOnUtc,
		HostedVoiceProfile[] Draft, HostedVoiceProfile[] Published);
}
