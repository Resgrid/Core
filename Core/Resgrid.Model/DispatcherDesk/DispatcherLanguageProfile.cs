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
			var declared = channel switch
			{
				DispatcherQueueItemKinds.Voice => profile?.SpokenLanguages,
				DispatcherQueueItemKinds.Text => profile?.WrittenLanguages,
				_ => null
			};
			if (requested == null || declared == null)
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

		private static string StandardPilotLanguage(string tag)
		{
			var parts = tag.Split('-');
			return parts is [("en" or "es")] || parts is [("en" or "es"), { Length: 2 }] ||
				parts is ["es", "419"] ? parts[0] : null;
		}
	}
}
