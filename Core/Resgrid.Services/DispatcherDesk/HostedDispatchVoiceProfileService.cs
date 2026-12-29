using System;
using System.Data.Common;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed partial class HostedDispatchVoiceProfileService(IHostedDispatchLanguageApprovalService approvals, IDepartmentPhoneNumbersService numbers,
	IHostedDispatchLanguageEvidenceRepository evidence, IEncryptionService encryption, TimeProvider clock,
	IDispatcherDeskConfigService dispatcherConfig, ICacheProvider cache, IHostedEvidenceLifecycleRepository lifecycle = null) : IHostedDispatchVoiceProfileService
{
	private const string Key = "voiceProfiles";
	private const string EvidencePrefix = "resgrid-voice-profile-v1|";
	private const string SnapshotPrefix = "resgrid-guided-voice-snapshot-v1";
	private static readonly TimeSpan SnapshotIoTimeout = TimeSpan.FromSeconds(2);

	public async Task<HostedVoiceProfileEditor> ReadAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken cancellationToken)
	{
		var number = await EditableNumberAsync(actor, cancellationToken);
		if (number == null)
			return null;

		var state = await LatestAsync(actor.DepartmentId, cancellationToken);
		var current = state?.NumberId == number.DepartmentPhoneNumberId;
		return new(state?.Revision ?? 0, current ? state.Draft : [], current ? Digest(state.Draft) : null,
			current ? Digest(state.Published) : null, current && await RestorableAsync(state, cancellationToken) != null)
		{
			Sites = await ReadSitesAsync(actor.DepartmentId)
		};
	}

	public async Task<bool> SaveAsync(HostedDispatchLanguageApprovalActor actor, int revision, HostedVoiceProfile[] profiles, CancellationToken cancellationToken)
	{
		if (profiles is not { Length: <= HostedVoiceProfiles.MaximumProfiles } || profiles.Any(profile => profile == null))
			return false;
		var number = await EditableNumberAsync(actor, cancellationToken);
		if (number == null)
			return false;

		var glossary = await ReadGlossaryCoreAsync(actor.DepartmentId, cancellationToken);
		var draft = HostedVoiceProfiles.Order(profiles.Select(profile => profile with
		{
			DepartmentId = actor.DepartmentId,
			NumberId = number.DepartmentPhoneNumberId,
			Glossary = ApprovedTerms(glossary, profile.Language),
			ProcessingNotice = profile.ProcessingNotice == null ? null : profile.ProcessingNotice with { Text = HostedVoiceConsentCopy.Processing(profile.Language, profile.UsesReadback) },
			RecordingNotice = profile.RecordingNotice == null ? null : profile.RecordingNotice with { Text = HostedVoiceConsentCopy.Recording(profile.Language) },
			SpokenReplyNotice = profile.SpokenReplyNotice == null ? null : profile.SpokenReplyNotice with { Text = HostedVoiceConsentCopy.SpokenReplies(profile.Language, profile.HasGuidedQuestions) },
			CaptionsNotice = profile.CaptionsNotice == null ? null : profile.CaptionsNotice with { Text = HostedVoiceConsentCopy.Captions(profile.Language, profile.HasGuidedQuestions) }
		}));
		if (!HostedDispatchVoiceIntakeService.ValidPackage(draft))
			return false;

		var prior = await LatestAsync(actor.DepartmentId, cancellationToken);
		if ((prior?.Revision ?? 0) != revision || revision == int.MaxValue)
			return false;

		var current = prior?.NumberId == number.DepartmentPhoneNumberId ? prior : null;
		var previous = current == null ? null : await PreviousPublicationAsync(current, cancellationToken);
		var entry = new ProfileEvidence(actor.DepartmentId, number.DepartmentPhoneNumberId, revision + 1, actor.UserId, clock.GetUtcNow(),
			draft, current?.Published, previous, PreviousPublicationKnown: true);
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
		if (grant == null || grant.Qualification.PublishedProfileReference != Digest(profile.Draft) || !HostedDispatchVoiceIntakeService.ValidPackage(profile.Draft) ||
			profile.Draft.Any(entry => !HasApprovedMode(entry, grant.Purposes) || entry.UsesReadback &&
				!HostedDispatchLanguageConfig.IsAzureSpeechConfigured(grant.Qualification.AzureSpeechRegion)))
			return false;

		var sites = (await ReadSitesAsync(actor.DepartmentId)).Select(HostedVoiceSiteScope.FromRoute).ToHashSet();
		if (profile.Draft.Any(entry => entry.Routing?.Site != null && !sites.Contains(entry.Routing.Site) ||
			(entry.ScopedKeyterms ?? []).Any(set => set.Site != null && !sites.Contains(set.Site))))
			return false;

		var preview = await BuildPublicationPreviewAsync(profile, cancellationToken);
		if (profile.Draft.Select(entry => entry.Language).Distinct().Any(language => !preview.Reviews.Any(review => review.Language == language)))
			return false;
		var previous = Digest(profile.Draft) == Digest(profile.Published)
			? await PreviousPublicationAsync(profile, cancellationToken) : profile.Published;
		var published = profile with
		{
			Revision = revision + 1, ActorId = actor.UserId, RecordedOnUtc = clock.GetUtcNow(), Published = profile.Draft,
			PreviousPublished = previous, PreviousPublicationKnown = true
		};
		if (!await AppendAsync(published, grant.Revision, cancellationToken))
			return false;
		await PublishSnapshotAsync(published, grant, cancellationToken);
		return true;
	}

	private static bool HasApprovedMode(HostedVoiceProfile profile, HostedDispatchLanguagePurposes purposes) =>
		profile.HasGuidedQuestions ? purposes.HasFlag(HostedDispatchLanguagePurposes.GuidedVoice) :
			profile.SpokenReplyNotice != null && purposes.HasFlag(HostedDispatchLanguagePurposes.SpokenReplies) ||
			profile.CaptionsNotice != null && purposes.HasFlag(HostedDispatchLanguagePurposes.LiveCaptions);

	public async Task<bool> RestoreAsync(HostedDispatchLanguageApprovalActor actor, int revision, CancellationToken cancellationToken)
	{
		var number = await EditableNumberAsync(actor, cancellationToken);
		if (number == null)
			return false;
		var current = await LatestAsync(actor.DepartmentId, cancellationToken);
		if (current?.Revision != revision || revision == int.MaxValue || current.NumberId != number.DepartmentPhoneNumberId)
			return false;

		var restore = await RestorableAsync(current, cancellationToken);
		return restore != null && await AppendAsync(current with
		{
			Revision = revision + 1, ActorId = actor.UserId, RecordedOnUtc = clock.GetUtcNow(), Draft = restore,
			PreviousPublished = await PreviousPublicationAsync(current, cancellationToken), PreviousPublicationKnown = true
		}, null, cancellationToken);
	}

	private async Task<HostedVoiceProfile[]> RestorableAsync(ProfileEvidence current, CancellationToken cancellationToken)
	{
		var restore = Digest(current.Published) == Digest(current.Draft)
			? await PreviousPublicationAsync(current, cancellationToken) : current.Published;
		return restore is { Length: > 0 } && HostedDispatchVoiceIntakeService.ValidPackage(restore) ? restore : null;
	}

	private async Task<HostedVoiceProfile[]> PreviousPublicationAsync(ProfileEvidence current, CancellationToken token)
	{
		if (current.PreviousPublicationKnown || current.Published == null)
			return current.PreviousPublished;

		// Older revisions lack the index. The next write stores the result so subsequent editor reads need only the current row.
		var publishedDigest = Digest(current.Published);
		var cursor = current.Revision;
		while (cursor > 1)
		{
			var rows = await evidence.ReadBeforeAsync(current.DepartmentId, Key, cursor, 32, token);
			if (rows.Count == 0)
				break;
			foreach (var row in rows)
			{
				var record = Decode(current.DepartmentId, row);
				if (record.NumberId == current.NumberId && record.Published is { Length: > 0 } && Digest(record.Published) != publishedDigest)
					return record.Published;
			}
			cursor = rows[^1].Revision;
		}
		return null;
	}

	public async Task<HostedVoiceProfile[]> ReadPublishedAsync(int departmentId, string numberId, CancellationToken cancellationToken)
	{
		using var designer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		designer.CancelAfter(SnapshotIoTimeout);
		try
		{
			var state = await LatestAsync(departmentId, designer.Token);
			return state?.NumberId == numberId ? state.Published : null;
		}
		catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is DbException or TimeoutException or OperationCanceledException)
		{
			// A successful read of an empty publication stays authoritative. A bad signature also fails closed.
			var snapshot = await ReadSnapshotAsync(departmentId, numberId, cancellationToken);
			if (snapshot == null)
				throw;
			return snapshot;
		}
	}

	private async Task PublishSnapshotAsync(ProfileEvidence published, HostedDispatchLanguageReceipt grant, CancellationToken token)
	{
		if (published.Published is not { Length: > 0 })
			return;
		var expires = grant.Qualification.ExpiresOnUtc;
		var remaining = expires - clock.GetUtcNow();
		if (remaining <= TimeSpan.Zero)
			return;
		try
		{
			var key = SnapshotKey(published.DepartmentId, published.NumberId, Digest(published.Published));
			var value = encryption.Encrypt(key + "|" + JsonSerializer.Serialize(new OfflineProfileSnapshot(published.Revision, expires, published.Published, grant.Purposes, grant.Revision)));
			if (value?.StartsWith("enc2:", StringComparison.Ordinal) == true &&
				await cache.SetStringAsync(key, value, remaining).WaitAsync(SnapshotIoTimeout, token))
				return;
			Logging.LogWarning("Guided intake published without an available offline snapshot store.");
		}
		catch (Exception error) when (!token.IsCancellationRequested)
		{
			Logging.LogWarning("Guided intake offline snapshot publication failed (" + error.GetType().Name + ").");
		}
	}

	private async Task<HostedVoiceProfile[]> ReadSnapshotAsync(int departmentId, string numberId, CancellationToken token)
	{
		if (!cache.IsConnected() || HostedDispatchLanguageConfig.EvidenceRestoreInProgress)
			return null;
		try
		{
			var now = clock.GetUtcNow();
			HostedDispatchLanguageQualification qualification;
			var approvedPurposes = HostedDispatchLanguagePurposes.None;
			int? grantRevision = null;
			var verifiedFromDatabase = false;
			try
			{
				using var grantRead = CancellationTokenSource.CreateLinkedTokenSource(token);
				grantRead.CancelAfter(SnapshotIoTimeout);
				// GetCurrentGrantAsync reads an outage as "no grant"; this variant throws it so the catch below can fail over.
				var grant = await approvals.GetCurrentGrantOrThrowOnOutageAsync(departmentId, numberId, grantRead.Token);
				if (grant == null)
					return null;
				qualification = grant.Qualification;
				approvedPurposes = grant.Purposes;
				grantRevision = grant.Revision;
				verifiedFromDatabase = true;
			}
			catch (Exception error) when (!token.IsCancellationRequested && error is DbException or TimeoutException or OperationCanceledException)
			{
				// Primary database is unreachable: verify against in-memory release qualification and the local signed
				// retention journal before decrypting the authenticated Redis snapshot.
				qualification = HostedDispatchLanguageApprovalService.FindQualifiedDeployment(departmentId, numberId, now);
			}

			if (qualification?.PublishedProfileReference is not { Length: 64 } digest || qualification.ExpiresOnUtc <= now)
				return null;
			using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
			read.CancelAfter(SnapshotIoTimeout);
			var key = SnapshotKey(departmentId, numberId, digest);
			var context = key + "|";
			var value = await cache.GetStringAsync(key).WaitAsync(read.Token);
			var clear = value?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(value) : null;
			var snapshot = clear?.StartsWith(context, StringComparison.Ordinal) == true
				? JsonSerializer.Deserialize<OfflineProfileSnapshot>(clear[context.Length..]) : null;
			if (snapshot == null)
				return null;
			if (!verifiedFromDatabase &&
				lifecycle?.HasJournalWithdrawalOrClosure(departmentId, snapshot.ApprovalRevision > 0 ? snapshot.ApprovalRevision : null) == true)
				return null;
			var effectivePurposes = verifiedFromDatabase
				? approvedPurposes
				: (snapshot.ApprovedPurposes != HostedDispatchLanguagePurposes.None
					? snapshot.ApprovedPurposes & qualification.Purposes
					: qualification.Purposes);
			return snapshot is { PublicationRevision: > 0, Profiles: not null } && snapshot.ExpiresOnUtc > now &&
				(!grantRevision.HasValue || snapshot.ApprovalRevision == 0 || snapshot.ApprovalRevision <= grantRevision.Value) &&
				effectivePurposes != HostedDispatchLanguagePurposes.None &&
				HostedDispatchVoiceIntakeService.ValidPackage(snapshot.Profiles) && Digest(snapshot.Profiles) == digest &&
				snapshot.Profiles.All(profile => profile.DepartmentId == departmentId && profile.NumberId == numberId && HasApprovedMode(profile, effectivePurposes))
				? snapshot.Profiles : null;
		}
		catch (Exception error) when (!token.IsCancellationRequested)
		{
			Logging.LogWarning("Guided intake offline snapshot validation failed (" + error.GetType().Name + ").");
			return null;
		}
	}

	private static string SnapshotKey(int departmentId, string numberId, string digest) => $"{SnapshotPrefix}/{departmentId}/{numberId}/{digest}";
	private sealed record OfflineProfileSnapshot(int PublicationRevision, DateTimeOffset ExpiresOnUtc, HostedVoiceProfile[] Profiles,
		HostedDispatchLanguagePurposes ApprovedPurposes = HostedDispatchLanguagePurposes.None, int ApprovalRevision = 0);

	private async Task<PrivateDispatchSiteRoute[]> ReadSitesAsync(int department) =>
		(await dispatcherConfig.GetConfigAsync(department, bypassCache: true))?.GetPrivateNumberSiteRoutes() ?? [];

	private async Task<DepartmentPhoneNumber> EditableNumberAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token)
	{
		if (actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId))
			return null;
		var access = await approvals.GetAsync(actor, "en", token);
		if (access.Error != HostedDispatchLanguageApprovalError.None)
			return null;
		// A department has one hosted profile, for one number: the number its deployment is qualified for, else the one the profile was
		// written for, else its longest-held voice number.
		var active = (await numbers.GetAllForDepartmentAsync(actor.DepartmentId) ?? [])
			.Where(n => n.DepartmentId == actor.DepartmentId && n.VoiceCapable && n.Status == (int)DepartmentPhoneNumberStatuses.Active)
			.OrderBy(n => n.CreatedOn).ToList();
		if (active.Count <= 1)
			return active.FirstOrDefault();
		var qualified = active.FirstOrDefault(n =>
			HostedDispatchLanguageApprovalService.FindQualifiedDeployment(actor.DepartmentId, n.DepartmentPhoneNumberId, clock.GetUtcNow()) != null);
		if (qualified != null)
			return qualified;
		var profiled = (await LatestAsync(actor.DepartmentId, token))?.NumberId;
		return active.FirstOrDefault(n => n.DepartmentPhoneNumberId == profiled) ?? active[0];
	}

	private async Task<ProfileEvidence> LatestAsync(int department, CancellationToken token)
	{
		var row = await evidence.LatestAsync(department, Key, token);
		return row == null ? null : Decode(department, row);
	}

	private ProfileEvidence Decode(int department, HostedDispatchLanguageEvidenceRow row)
	{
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
		HostedVoiceProfile[] Draft, HostedVoiceProfile[] Published, HostedVoiceProfile[] PreviousPublished = null, bool PreviousPublicationKnown = false);
}
