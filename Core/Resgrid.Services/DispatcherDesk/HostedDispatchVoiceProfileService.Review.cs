using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed partial class HostedDispatchVoiceProfileService
{
	private const string GlossarySubject = "voiceRecognitionGlossary";
	private const string ReviewEvidencePrefix = "resgrid-voice-publication-review-v1|";

	public async Task<HostedVoiceGlossary> ReadGlossaryAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token) =>
		await EditableNumberAsync(actor, token) == null ? null : await ReadGlossaryCoreAsync(actor.DepartmentId, token);

	public async Task<bool> SaveGlossaryAsync(HostedDispatchLanguageApprovalActor actor, int revision, HostedVoiceGlossaryTerm[] terms, CancellationToken token)
	{
		if (revision is < 0 or int.MaxValue || terms is not { Length: <= 200 } ||
			await EditableNumberAsync(actor, token) == null)
			return false;
		var current = await ReadGlossaryCoreAsync(actor.DepartmentId, token);
		if (current.Revision != revision)
			return false;
		var existing = current.Terms.ToDictionary(term => term.Id, StringComparer.Ordinal);
		var sites = (await ReadSitesAsync(actor.DepartmentId)).Select(HostedVoiceSiteScope.FromRoute).ToHashSet();
		var processed = new List<HostedVoiceGlossaryTerm>();
		var phrases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (var term in terms)
		{
			if (term == null || !HostedDispatchAiLanguages.Allows(term.Language) ||
				term.Priority is < 0 or > 99 || term.Canonical is not { Length: > 0 } ||
				term.Site != null && !sites.Contains(term.Site) ||
				term.QuestionKey != null && (term.QuestionKey.Length is < 1 or > 32 ||
					!term.QuestionKey.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')) ||
				term.BeginsOnUtc.HasValue && term.ExpiresOnUtc.HasValue && term.BeginsOnUtc >= term.ExpiresOnUtc ||
				!HostedDispatchAiLanguages.AllowsKeyterms((term.Aliases ?? []).Prepend(term.Canonical).ToArray()))
				return false;
			var id = term.Id ?? Guid.NewGuid().ToString("N");
			if (!ids.Add(id) || term.Id != null && !existing.ContainsKey(term.Id))
				return false;
			foreach (var phrase in (term.Aliases ?? []).Prepend(term.Canonical))
				if (!phrases.Add($"{term.Language}/{term.Site?.Version}/{term.QuestionKey}/{phrase.Trim()}"))
					return false;
			processed.Add(term with { Id = id, Canonical = term.Canonical.Trim(),
				Aliases = (term.Aliases ?? []).Select(alias => alias.Trim()).ToArray(),
				ReviewedBy = term.Approved ? actor.UserId : null });
		}
		return await WritePublicationEvidenceAsync(actor.DepartmentId, GlossarySubject, revision + 1,
			new HostedVoiceGlossary(revision + 1, processed.ToArray()), token);
	}

	public async Task<string[]> EffectiveRecognitionTermsAsync(int departmentId, HostedVoiceProfile profile, PrivateDispatchSiteRoute site,
		string question, DateTimeOffset now, CancellationToken token)
	{
		if (profile.Glossary is not { Length: > 0 })
			return HostedVoiceProfiles.RecognitionTerms(profile, site, question, now);
		var current = await ReadGlossaryCoreAsync(departmentId, token);
		var approved = ApprovedTerms(current, profile.Language) ?? [];
		var pinned = profile.Glossary.Where(term => approved.Any(row => row.Id == term.Id && row.Canonical == term.Canonical &&
			(row.Aliases ?? []).SequenceEqual(term.Aliases ?? []) && row.BeginsOnUtc == term.BeginsOnUtc && row.ExpiresOnUtc == term.ExpiresOnUtc &&
			row.Site == term.Site && row.QuestionKey == term.QuestionKey && row.Required == term.Required)).ToArray();
		return HostedVoiceProfiles.RecognitionTerms(profile with { Glossary = pinned }, site, question, now);
	}

	public async Task<string[]> ApprovedGlossaryPhrasesAsync(int departmentId, DateTimeOffset now, CancellationToken token)
	{
		if (departmentId <= 0)
			return [];
		var current = await ReadGlossaryCoreAsync(departmentId, token);
		return (current.Terms ?? []).Where(term => term is { Approved: true } &&
				(!term.BeginsOnUtc.HasValue || term.BeginsOnUtc <= now) && (!term.ExpiresOnUtc.HasValue || term.ExpiresOnUtc > now))
			.SelectMany(term => (term.Aliases ?? []).Prepend(term.Canonical))
			.Where(phrase => !string.IsNullOrWhiteSpace(phrase))
			.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	public async Task<HostedVoicePublicationPreview> PreviewPublicationAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token)
	{
		if (await EditableNumberAsync(actor, token) is not { } number)
			return null;
		var record = await LatestAsync(actor.DepartmentId, token);
		return record?.NumberId == number.DepartmentPhoneNumberId ? await BuildPublicationPreviewAsync(record, token) : null;
	}

	public async Task<bool> ApproveDraftLanguageAsync(HostedDispatchLanguageApprovalActor actor, string language, string digest, CancellationToken token)
	{
		if (!HostedDispatchAiLanguages.Allows(language) || await EditableNumberAsync(actor, token) is not { } number)
			return false;
		var profile = await LatestAsync(actor.DepartmentId, token);
		if (profile?.NumberId != number.DepartmentPhoneNumberId || profile.Draft == null || digest != Digest(profile.Draft) ||
			!profile.Draft.Any(entry => entry.Language == language))
			return false;
		var subject = ReviewSubject(digest, language);
		var latest = await evidence.LatestAsync(actor.DepartmentId, subject, token);
		if (latest != null)
			return true;
		return await WritePublicationEvidenceAsync(actor.DepartmentId, subject, 1,
			new HostedVoicePublicationReview(language, digest, actor.UserId, clock.GetUtcNow()), token);
	}

	private async Task<HostedVoicePublicationPreview> BuildPublicationPreviewAsync(ProfileEvidence state, CancellationToken token)
	{
		var digest = Digest(state.Draft);
		var draft = state.Draft ?? [];
		var old = (state.Published ?? []).ToDictionary(HostedVoiceProfiles.EditorId, StringComparer.OrdinalIgnoreCase);
		var differences = new List<HostedVoiceProfileDifference>();
		foreach (var entry in draft)
		{
			var id = HostedVoiceProfiles.EditorId(entry);
			if (!old.Remove(id, out var prior))
				differences.Add(new(id, entry.Language, "Added"));
			else if (JsonSerializer.Serialize(entry) != JsonSerializer.Serialize(prior))
				differences.Add(new(id, entry.Language, "Changed"));
		}
		differences.AddRange(old.Values.Select(entry => new HostedVoiceProfileDifference(HostedVoiceProfiles.EditorId(entry), entry.Language, "Removed")));
		var reviews = (await evidence.LatestForSubjectsAsync(state.DepartmentId,
			draft.Select(entry => ReviewSubject(digest, entry.Language)).Distinct(), token))
			.Select(row => ReadPublicationEvidence<HostedVoicePublicationReview>(row)).ToArray();
		return new(draft.SelectMany(HostedVoiceProfileSimulation.Routes).ToArray(), differences, reviews);
	}

	private static string ReviewSubject(string digest, string language) => $"voiceProfileReview/{digest}/{language}";
	private static HostedVoiceGlossaryTerm[] ApprovedTerms(HostedVoiceGlossary glossary, string language)
	{
		var terms = glossary.Terms.Where(term => term.Approved && term.Language == language).ToArray();
		return terms.Length == 0 ? null : terms;
	}

	private async Task<HostedVoiceGlossary> ReadGlossaryCoreAsync(int departmentId, CancellationToken token)
	{
		var row = await evidence.LatestAsync(departmentId, GlossarySubject, token);
		return row == null ? new(0, []) : ReadPublicationEvidence<HostedVoiceGlossary>(row);
	}

	private Task<bool> WritePublicationEvidenceAsync<T>(int departmentId, string subject, int revision, T data, CancellationToken token)
	{
		var serialized = encryption.Encrypt($"{ReviewEvidencePrefix}{departmentId}|{subject}|{revision}|" + JsonSerializer.Serialize(data));
		if (serialized?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Voice publication evidence could not be sealed.");
		return evidence.TryAppendAsync(new(departmentId, subject, revision, serialized), null, token);
	}

	private T ReadPublicationEvidence<T>(HostedDispatchLanguageEvidenceRow row)
	{
		var prefix = $"{ReviewEvidencePrefix}{row.DepartmentId}|{row.SubjectKey}|{row.Revision}|";
		var plaintext = encryption.Decrypt(row.Evidence);
		if (plaintext?.StartsWith(prefix, StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid voice publication evidence.");
		return JsonSerializer.Deserialize<T>(plaintext[prefix.Length..]);
	}
}
