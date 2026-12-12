using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Resgrid.Services;

/// <summary>
/// Deterministic guardrails for reviewed dispatch SMS translations: detects altered/missing numbers,
/// unit/equipment identifiers, polarity/negation flips, dropped protected glossary terms, and computes
/// carrier GSM-7 vs UCS-2 SMS segment estimates.
/// </summary>
public static partial class HostedDispatchTranslationGuard
{
	private const string Gsm7Basic =
		"@£$¥èéùìòÇ\nØø\rÅåΔ_ΦΓΛΩΠΨΣΘΞ\x1BÆæßÉ !\"#¤%&'()*+,-./0123456789:;<=>?¡" +
		"ABCDEFGHIJKLMNOPQRSTUVWXYZÄÖÑÜ§¿abcdefghijklmnopqrstuvwxyzäöñüà";

	private const string Gsm7Extension = "^{}\\[~]|€";

	private static readonly HashSet<char> Gsm7BasicSet = new(Gsm7Basic);
	private static readonly HashSet<char> Gsm7ExtensionSet = new(Gsm7Extension);

	[GeneratedRegex(@"\b\d+(?:[.,:/-]\d+)*\b", RegexOptions.CultureInvariant)]
	private static partial Regex NumberTokenRegex();

	[GeneratedRegex(@"\b[A-Za-z]{1,6}[-#]?\d+[A-Za-z0-9-]*\b", RegexOptions.CultureInvariant)]
	private static partial Regex IdentifierTokenRegex();

	[GeneratedRegex(@"\b(?:no|not|never|none|nothing|nobody|nowhere|neither|nor|without|don't|doesn't|didn't|won't|wouldn't|can't|cannot|couldn't|shouldn't|isn't|aren't|wasn't|weren't|do\s+not|does\s+not|did\s+not|will\s+not|nunca|jamás|jamas|ningún|ningun|ninguno|ninguna|nadie|nada|sin|tampoco|ni)\b",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex NegationRegex();

	public static (int Segments, string Encoding) EstimateSmsSegments(string text)
	{
		if (string.IsNullOrEmpty(text))
			return (1, "GSM-7");

		var septets = 0;
		var gsm7 = true;
		foreach (var ch in text)
		{
			if (Gsm7BasicSet.Contains(ch))
			{
				septets += 1;
			}
			else if (Gsm7ExtensionSet.Contains(ch))
			{
				septets += 2;
			}
			else
			{
				gsm7 = false;
				break;
			}
		}

		if (gsm7)
		{
			var segments = septets <= 160 ? 1 : (int)Math.Ceiling(septets / 153.0);
			return (segments, "GSM-7");
		}

		var units = text.Length;
		var ucs2Segments = units <= 70 ? 1 : (int)Math.Ceiling(units / 67.0);
		return (ucs2Segments, "UCS-2");
	}

	public static IReadOnlyList<string> Check(string original, string translation, IReadOnlyList<string> protectedTerms = null)
	{
		if (string.IsNullOrWhiteSpace(original) || string.IsNullOrWhiteSpace(translation))
			return Array.Empty<string>();

		var warnings = new List<string>();

		// 1. Numbers / addresses / measurements
		var sourceNumbers = ExtractNumbers(original);
		if (sourceNumbers.Count > 0)
		{
			var targetNumbers = ExtractNumbers(translation);
			var missingNumbers = sourceNumbers.Where(n => !targetNumbers.Contains(n)).Distinct(StringComparer.Ordinal).ToArray();
			if (missingNumbers.Length > 0)
				warnings.Add($"Number or measurement mismatch: {string.Join(", ", missingNumbers)}");
		}

		// 2. Unit / equipment / bay / gate / valve identifiers (e.g. E-4, M12, Gate-3, B4)
		var sourceIds = IdentifierTokenRegex().Matches(original).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		if (sourceIds.Length > 0)
		{
			var missingIds = sourceIds
				.Where(id => !ContainsIdentifier(translation, id))
				.ToArray();
			if (missingIds.Length > 0)
				warnings.Add($"Unit or site identifier changed or missing: {string.Join(", ", missingIds)}");
		}

		// 3. Negation polarity check
		var originalHasNegation = NegationRegex().IsMatch(original);
		var translationHasNegation = NegationRegex().IsMatch(translation);
		if (originalHasNegation != translationHasNegation)
			warnings.Add("Negation polarity may have changed between source and translation. Verify before sending.");

		// 4. Protected department glossary / recognition terms present in source
		if (protectedTerms is { Count: > 0 })
		{
			var droppedTerms = new List<string>();
			foreach (var term in protectedTerms)
			{
				var cleaned = term?.Trim();
				if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length < 2)
					continue;
				if (ContainsTerm(original, cleaned) && !ContainsTerm(translation, cleaned))
					droppedTerms.Add(cleaned);
			}
			if (droppedTerms.Count > 0)
				warnings.Add($"Department term not preserved verbatim: {string.Join(", ", droppedTerms.Distinct(StringComparer.OrdinalIgnoreCase))}");
		}

		return warnings;
	}

	private static HashSet<string> ExtractNumbers(string text)
	{
		var set = new HashSet<string>(StringComparer.Ordinal);
		foreach (Match match in NumberTokenRegex().Matches(text))
		{
			set.Add(NormalizeNumber(match.Value));
		}
		return set;
	}

	private static string NormalizeNumber(string token) => token.Replace(',', '.');

	private static bool ContainsIdentifier(string text, string identifier)
	{
		if (text.Contains(identifier, StringComparison.OrdinalIgnoreCase))
			return true;
		var compact = identifier.Replace("-", string.Empty).Replace("#", string.Empty);
		return compact.Length >= 2 && text.Replace("-", string.Empty).Replace("#", string.Empty)
			.Contains(compact, StringComparison.OrdinalIgnoreCase);
	}

	private static bool ContainsTerm(string text, string term)
	{
		var index = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
		while (index >= 0)
		{
			var beforeOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
			var afterIndex = index + term.Length;
			var afterOk = afterIndex >= text.Length || !char.IsLetterOrDigit(text[afterIndex]);
			if (beforeOk && afterOk)
				return true;
			index = text.IndexOf(term, index + 1, StringComparison.OrdinalIgnoreCase);
		}
		return false;
	}
}
