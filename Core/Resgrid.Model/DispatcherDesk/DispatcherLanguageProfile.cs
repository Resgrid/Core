using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Resgrid.Model
{
	/// <summary>A dispatcher's declared abilities within an individual department membership.</summary>
	public sealed class DispatcherLanguageProfile
	{
		public string UserId { get; init; }
		public int Revision { get; init; }
		public IReadOnlyList<string> SpokenLanguages { get; init; } = Array.Empty<string>();
		public IReadOnlyList<string> WrittenLanguages { get; init; } = Array.Empty<string>();
		public DateTime? ConfirmedOnUtc { get; init; }
		public string ConfirmedByUserId { get; init; }
	}

	public sealed record DispatcherLanguageOption(string Tag, string Name, string NativeName);
	public sealed record DispatcherShiftLanguageOverride(int ShiftDayId, string UserId, int Revision,
		IReadOnlyList<string> UnavailableSpoken, IReadOnlyList<string> UnavailableWritten, DateTime ConfirmedOnUtc, string ConfirmedByUserId);
	public sealed record DispatcherLanguageCoverage(string Language, int AvailableSpoken, int AvailableWritten, int ScheduledSpoken, int ScheduledWritten);

	public static class DispatcherLanguageRules
	{
		public const int MaxLanguagesPerList = 24;
		public const int MaxTagLength = 32;

		private static readonly IReadOnlyDictionary<string, DispatcherLanguageOption> Languages = CultureInfo
			.GetCultures(CultureTypes.NeutralCultures | CultureTypes.SpecificCultures)
			.Where(culture => !string.IsNullOrEmpty(culture.Name) && culture.Name.Length <= MaxTagLength &&
				culture.Name.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
			.GroupBy(culture => culture.Name, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(group => group.Key, group =>
			{
				var culture = group.First();
				return new DispatcherLanguageOption(culture.Name, culture.EnglishName, culture.NativeName);
			}, StringComparer.OrdinalIgnoreCase);

		public static IReadOnlyList<DispatcherLanguageOption> Options { get; } = Array.AsReadOnly(Languages.Values
			.OrderBy(language => language.Name, StringComparer.OrdinalIgnoreCase).ThenBy(language => language.Tag, StringComparer.Ordinal).ToArray());

		/// <summary>Read only an explicit prefix on a new private SMS, without inspecting the report for language.</summary>
		public static string PrivateSmsPreference(string body)
		{
			var text = body?.TrimStart();
			if (string.IsNullOrEmpty(text))
				return null;
			if (text.StartsWith("Español:", StringComparison.OrdinalIgnoreCase) || text.TrimEnd().Equals("Español", StringComparison.OrdinalIgnoreCase))
				return "es";
			if (text.StartsWith("English:", StringComparison.OrdinalIgnoreCase) || text.TrimEnd().Equals("English", StringComparison.OrdinalIgnoreCase))
				return "en";
			if (text.StartsWith("ES:", StringComparison.OrdinalIgnoreCase))
				return "es";
			if (text.StartsWith("EN:", StringComparison.OrdinalIgnoreCase))
				return "en";

			var closingBracket = text[0] == '[' ? text.IndexOf(']') : -1;
			return closingBracket is > 1 and <= MaxTagLength + 1 ? Normalize(text[1..closingBracket]) : null;
		}

		public static string Normalize(string tag)
		{
			var trimmed = tag?.Trim();
			return !string.IsNullOrEmpty(trimmed) && trimmed.Length <= MaxTagLength &&
				Languages.TryGetValue(trimmed, out var language) ? language.Tag : null;
		}

		public static bool TryNormalizeList(IReadOnlyList<string> tags, out IReadOnlyList<string> normalized)
		{
			normalized = Array.Empty<string>();
			if (tags == null || tags.Count > MaxLanguagesPerList)
				return false;

			var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var tag in tags)
			{
				var value = Normalize(tag);
				if (value == null)
					return false;
				names.Add(value);
			}

			normalized = names.OrderBy(value => value, StringComparer.Ordinal).ToArray();
			return true;
		}

		public static int Weight(DispatcherLanguageProfile profile, DispatcherQueueItemKinds channel, string requestedTag)
		{
			var requested = Normalize(requestedTag);
			if (requested == null || profile == null)
				return 0;

			if (channel == DispatcherQueueItemKinds.PendingCall)
				return Math.Max(
					WeightForList(profile.SpokenLanguages, requested),
					WeightForList(profile.WrittenLanguages, requested));

			var declared = channel switch
			{
				DispatcherQueueItemKinds.Voice => profile.SpokenLanguages,
				DispatcherQueueItemKinds.Text => profile.WrittenLanguages,
				_ => null
			};
			return WeightForList(declared, requested);
		}

		private static int WeightForList(IReadOnlyList<string> declared, string requested)
		{
			if (declared == null)
				return 0;

			if (declared.Contains(requested, StringComparer.OrdinalIgnoreCase))
				return 2;

			// In the pilot, standard English and Spanish cover ordinary regional variants of the
			// same language. Specific dialects require an exact match to one another.
			var standard = StandardPilotLanguage(requested);
			return standard != null && declared.Any(tag =>
				string.Equals(StandardPilotLanguage(tag), standard, StringComparison.OrdinalIgnoreCase) &&
				(string.Equals(tag, standard, StringComparison.OrdinalIgnoreCase) ||
				 string.Equals(requested, standard, StringComparison.OrdinalIgnoreCase))) ? 1 : 0;
		}

		public static DispatcherLanguageProfile ForDuty(DispatcherLanguageProfile profile, DispatcherShiftLanguageOverride shift)
		{
			if (profile == null || shift == null || !string.Equals(profile.UserId, shift.UserId, StringComparison.OrdinalIgnoreCase))
				return profile;

			return new DispatcherLanguageProfile
			{
				UserId = profile.UserId, Revision = profile.Revision, ConfirmedOnUtc = profile.ConfirmedOnUtc,
				ConfirmedByUserId = profile.ConfirmedByUserId,
				SpokenLanguages = profile.SpokenLanguages.Except(shift.UnavailableSpoken, StringComparer.OrdinalIgnoreCase).ToArray(),
				WrittenLanguages = profile.WrittenLanguages.Except(shift.UnavailableWritten, StringComparer.OrdinalIgnoreCase).ToArray()
			};
		}

		public static IReadOnlyList<DispatcherLanguageCoverage> Coverage(DispatcherDeskSnapshot snapshot, DispatcherDeskConfig config, DateTime now)
		{
			if (!snapshot.LanguageCoverageKnown)
				return [];

			var members = snapshot.Members.Where(member => member.LanguageProfile != null && member.IsOnDuty).ToList();
			var available = members.Where(member => DispatcherRoutingPolicy.IsRoutable(member, now, config.EffectiveHeartbeatTimeoutMinutes())).ToList();
			var spoken = config.Routes(DispatcherQueueItemKinds.Voice)
				? available.Where(member => member.HasVoiceEndpoint && !member.IsVoiceOccupied).ToList() : [];
			var written = config.Routes(DispatcherQueueItemKinds.Text) ? available : [];
			var scheduled = members.Where(member => member.Duty != null).ToList();
			var languages = members.SelectMany(member => member.LanguageProfile.SpokenLanguages.Concat(member.LanguageProfile.WrittenLanguages))
				.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase);
			return languages.Select(tag => new DispatcherLanguageCoverage(tag,
				CountMatches(spoken, DispatcherQueueItemKinds.Voice, tag),
				CountMatches(written, DispatcherQueueItemKinds.Text, tag),
				CountMatches(scheduled, DispatcherQueueItemKinds.Voice, tag),
				CountMatches(scheduled, DispatcherQueueItemKinds.Text, tag))).ToArray();
		}

		/// <summary>
		/// Languages whose available spoken or written coverage would drop to zero if <paramref name="leavingUserId"/>
		/// goes on break, steps away, or signs off. Never blocks; used to surface a non-blocking desk warning.
		/// </summary>
		public static IReadOnlyList<string> LastAvailableMatchLanguages(DispatcherDeskSnapshot snapshot, DispatcherDeskConfig config,
			string leavingUserId, DateTime now)
		{
			if (snapshot == null || !snapshot.LanguageCoverageKnown || config == null || string.IsNullOrWhiteSpace(leavingUserId))
				return [];

			var members = snapshot.Members.Where(member => member.LanguageProfile != null && member.IsOnDuty).ToList();
			var available = members.Where(member => DispatcherRoutingPolicy.IsRoutable(member, now, config.EffectiveHeartbeatTimeoutMinutes())).ToList();
			var leaving = available.FirstOrDefault(member => string.Equals(member.UserId, leavingUserId, StringComparison.OrdinalIgnoreCase));
			if (leaving == null)
				return [];

			var remaining = available.Where(member => !string.Equals(member.UserId, leavingUserId, StringComparison.OrdinalIgnoreCase)).ToList();
			var spokenBefore = config.Routes(DispatcherQueueItemKinds.Voice)
				? available.Where(member => member.HasVoiceEndpoint && !member.IsVoiceOccupied).ToList() : [];
			var spokenAfter = config.Routes(DispatcherQueueItemKinds.Voice)
				? remaining.Where(member => member.HasVoiceEndpoint && !member.IsVoiceOccupied).ToList() : [];
			var writtenBefore = config.Routes(DispatcherQueueItemKinds.Text) ? available : [];
			var writtenAfter = config.Routes(DispatcherQueueItemKinds.Text) ? remaining : [];

			var languages = leaving.LanguageProfile.SpokenLanguages.Concat(leaving.LanguageProfile.WrittenLanguages)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase);

			var impacted = new List<string>();
			foreach (var tag in languages)
			{
				var losesSpoken = CountMatches(spokenBefore, DispatcherQueueItemKinds.Voice, tag) > 0 &&
					CountMatches(spokenAfter, DispatcherQueueItemKinds.Voice, tag) == 0;
				var losesWritten = CountMatches(writtenBefore, DispatcherQueueItemKinds.Text, tag) > 0 &&
					CountMatches(writtenAfter, DispatcherQueueItemKinds.Text, tag) == 0;
				if (losesSpoken || losesWritten)
					impacted.Add(tag);
			}

			return impacted;
		}

		private static int CountMatches(IEnumerable<DispatcherDeskMember> members, DispatcherQueueItemKinds channel, string tag) =>
			members.Count(member => Weight(member.LanguageProfile, channel, tag) > 0);

		private static string StandardPilotLanguage(string tag)
		{
			var parts = tag.Split('-');
			return parts is [("en" or "es")] || parts is [("en" or "es"), { Length: 2 }] ||
				parts is ["es", "419"] ? parts[0] : null;
		}
	}
}
