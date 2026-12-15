using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model;

public enum HostedVoiceRoutingMode
{
	GuidedFirst,
	LiveFirst
}

public sealed record HostedVoiceSiteScope(int Digit, string Version)
{
	public static HostedVoiceSiteScope FromRoute(PrivateDispatchSiteRoute site) =>
		new(site.Digit, PrivateDispatchSiteRoute.MenuVersion(null, [site]));

	public bool Matches(PrivateDispatchSiteRoute site) => site != null && site.Digit == Digit && this == FromRoute(site);

	public bool IsValid() => Digit is >= 1 and <= 9 && Version is { Length: 64 } && Version.All(char.IsAsciiHexDigit);
}

public sealed record HostedVoiceSchedule(string TimeZoneId, DayOfWeek[] Days, TimeOnly? Start, TimeOnly? End,
	DateOnly? From, DateOnly? Through)
{
	public bool IsValid() => TryGetZone(out _) &&
		(Days == null || Days.Length <= 7 && Days.All(Enum.IsDefined) && Days.Distinct().Count() == Days.Length) &&
		Start.HasValue == End.HasValue && (!Start.HasValue || Start != End) &&
		(!From.HasValue || !Through.HasValue || From <= Through);

	public bool Contains(DateTimeOffset instant)
	{
		if (!TryGetZone(out var zone))
			return false;

		var local = TimeZoneInfo.ConvertTime(instant, zone);
		var day = DateOnly.FromDateTime(local.DateTime);
		var time = TimeOnly.FromDateTime(local.DateTime);
		if (Start is { } start && End is { } end)
		{
			if (start < end && (time < start || time >= end) || start > end && time >= end && time < start)
				return false;
			// An overnight window belongs to the day on which it started.
			if (start > end && time < end)
			{
				if (day == DateOnly.MinValue)
					return false;
				day = day.AddDays(-1);
			}
		}

		return (!From.HasValue || day >= From) && (!Through.HasValue || day <= Through) &&
			(Days is not { Length: > 0 } || Days.Contains(day.DayOfWeek));
	}

	private bool TryGetZone(out TimeZoneInfo zone)
	{
		zone = null;
		return TimeZoneId is { Length: > 0 and <= 100 } && TimeZoneInfo.TryFindSystemTimeZoneById(TimeZoneId, out zone);
	}
}

public sealed record HostedVoiceProfileRouting(HostedVoiceSiteScope Site, HostedVoiceSchedule Schedule,
	HostedVoiceRoutingMode Mode, int Priority)
{
	public bool IsValid() => Enum.IsDefined(Mode) && Priority is >= 0 and <= 99 &&
		(Site == null || Site.IsValid()) && (Schedule == null || Schedule.IsValid());
}

public sealed record HostedVoiceKeytermSet(HostedVoiceSiteScope Site, string QuestionKey, string[] Terms);

public static class HostedVoiceProfiles
{
	public const int MaximumProfiles = 24;
	public const int MaximumKeytermSets = 24;

	public static HostedVoiceProfile[] Order(IEnumerable<HostedVoiceProfile> profiles) =>
		profiles.OrderBy(profile => profile.Language, StringComparer.Ordinal)
			.ThenBy(profile => profile.Id, StringComparer.Ordinal).ToArray();

	public static string EditorId(HostedVoiceProfile profile) => profile.Id ?? profile.Language;

	public static HostedVoiceProfile Select(IEnumerable<HostedVoiceProfile> profiles, string language, PrivateDispatchSiteRoute site,
		DateTimeOffset now) => profiles
		.Where(profile => profile.Language == language &&
			(profile.Routing?.Site == null || profile.Routing.Site.Matches(site)) &&
			(profile.Routing?.Schedule == null || profile.Routing.Schedule.Contains(now)))
		.OrderByDescending(profile => profile.Routing?.Site != null)
		.ThenByDescending(profile => profile.Routing?.Schedule != null)
		.ThenByDescending(profile => profile.Routing?.Priority ?? 0)
		.ThenBy(EditorId, StringComparer.Ordinal).FirstOrDefault();

	public static string[] RecognitionTerms(HostedVoiceProfile profile, PrivateDispatchSiteRoute site, string questionKey, DateTimeOffset? now = null) =>
		RecognitionTerms(profile, site == null ? null : HostedVoiceSiteScope.FromRoute(site), questionKey, now);

	public static string[] OmittedRecognitionTerms(HostedVoiceProfile profile, PrivateDispatchSiteRoute site, string questionKey, DateTimeOffset now)
	{
		var scope = site == null ? null : HostedVoiceSiteScope.FromRoute(site);
		var selected = RecognitionTerms(profile, scope, questionKey, now);
		return MatchingGlossary(profile, scope, questionKey, now).SelectMany(Phrases)
			.Except(selected, StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private static string[] RecognitionTerms(HostedVoiceProfile profile, HostedVoiceSiteScope site, string questionKey, DateTimeOffset? now = null)
	{
		var baseline = (profile.Keyterms ?? []).Concat((profile.ScopedKeyterms ?? [])
			.Where(set => (set.Site == null || set.Site == site) && (set.QuestionKey == null ||
				string.Equals(set.QuestionKey, questionKey, StringComparison.OrdinalIgnoreCase)))
			.SelectMany(set => set.Terms));
		var glossary = MatchingGlossary(profile, site, questionKey, now).ToArray();
		var selected = baseline.Concat(glossary.Where(term => term.Required).SelectMany(Phrases))
			.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		foreach (var term in glossary.Where(term => !term.Required))
		{
			var candidate = selected.Concat(Phrases(term)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
			if (HostedDispatchAiLanguages.AllowsKeyterms(candidate))
				selected = candidate;
		}
		return selected;
	}

	private static IEnumerable<HostedVoiceGlossaryTerm> MatchingGlossary(HostedVoiceProfile profile, HostedVoiceSiteScope site,
		string questionKey, DateTimeOffset? now) => (profile.Glossary ?? []).Where(term => term.Approved &&
			(term.Site == null || term.Site == site) && (term.QuestionKey == null || string.Equals(term.QuestionKey, questionKey, StringComparison.OrdinalIgnoreCase)) &&
			(!now.HasValue || (!term.BeginsOnUtc.HasValue || term.BeginsOnUtc <= now) && (!term.ExpiresOnUtc.HasValue || term.ExpiresOnUtc > now)))
		.OrderByDescending(term => term.Priority).ThenBy(term => term.Id, StringComparer.Ordinal);

	private static IEnumerable<string> Phrases(HostedVoiceGlossaryTerm term) => (term.Aliases ?? []).Prepend(term.Canonical);

	public static bool ValidKeyterms(HostedVoiceProfile profile)
	{
		if (!HostedDispatchAiLanguages.AllowsKeyterms(profile.Keyterms) || profile.ScopedKeyterms is { Length: > MaximumKeytermSets })
			return false;

		var sets = profile.ScopedKeyterms ?? [];
		if (sets.Any(set => set == null || set.Site == null && set.QuestionKey == null ||
			set.Site != null && (!set.Site.IsValid() || profile.Routing?.Site is { } site && set.Site != site) ||
			set.QuestionKey != null && !profile.Questions.Any(question =>
				!question.UsesKeypad && string.Equals(question.Key, set.QuestionKey, StringComparison.OrdinalIgnoreCase)) ||
			set.Terms is not { Length: > 0 } || !HostedDispatchAiLanguages.AllowsKeyterms(set.Terms)) ||
			sets.Select(set => (set.Site, set.QuestionKey?.ToUpperInvariant())).Distinct().Count() != sets.Length)
			return false;

		var sites = sets.Select(set => set.Site).Concat((profile.Glossary ?? []).Select(term => term.Site)).Append(profile.Routing?.Site).Distinct();
		var questions = sets.Select(set => set.QuestionKey).Concat((profile.Glossary ?? []).Select(term => term.QuestionKey))
			.Append(null).Distinct(StringComparer.OrdinalIgnoreCase);
		return sites.All(site => questions.All(question => HostedDispatchAiLanguages.AllowsKeyterms(RecognitionTerms(profile, site, question))));
	}
}
