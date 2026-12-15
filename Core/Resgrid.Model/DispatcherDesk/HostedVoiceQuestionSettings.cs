using System;
using System.Linq;
using System.Text;

namespace Resgrid.Model;

public enum HostedVoiceAnswerKind { Text, Digits, Identifier }

public sealed record HostedVoiceQuestionSettings(string Field, HostedVoiceAnswerKind AnswerKind, int? TimeoutSeconds, int? Retries,
	bool AllowUnknown, bool AllowSkip, bool ConfirmAnswer, HostedVoiceBranchRule[] Branches);

public sealed record HostedVoiceBranchRule(string Outcome, string Value, string Destination);

public static class HostedVoiceOutcomes
{
	public const string Answered = nameof(Answered);
	public const string Confirmed = nameof(Confirmed);
	public const string Unknown = nameof(Unknown);
	public const string Skipped = nameof(Skipped);
	public const string TimedOut = nameof(TimedOut);
	public const string Invalid = nameof(Invalid);
	public const string Unconfirmed = nameof(Unconfirmed);
	public const string RecognitionFailed = nameof(RecognitionFailed);
	public const string UnknownDigit = "8";
	public const string SkipDigit = "9";

	public static string ChoiceOutcome(HostedVoiceQuestionSettings settings, string digit) => digit switch
	{
		UnknownDigit when settings?.AllowUnknown == true => Unknown,
		SkipDigit when settings?.AllowSkip == true => Skipped,
		_ => null
	};

	public static string[] Available(HostedVoiceQuestion question)
	{
		var settings = question.Settings;
		return settings == null ? [] : [settings.ConfirmAnswer ? Confirmed : Answered, TimedOut, Invalid,
			.. (settings.AllowUnknown ? new[] { Unknown } : []), .. (settings.AllowSkip ? new[] { Skipped } : []),
			.. (settings.ConfirmAnswer ? new[] { Unconfirmed } : []), .. (!question.UsesKeypad ? new[] { RecognitionFailed } : [])];
	}
}

public static class HostedVoiceValues
{
	private static readonly string[] EnglishDigits = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];
	private static readonly string[] SpanishDigits = ["cero", "uno", "dos", "tres", "cuatro", "cinco", "seis", "siete", "ocho", "nueve"];

	// Preserve the source separately. A structured value never infers a digit from a partial match.
	public static string Normalize(string source, HostedVoiceAnswerKind kind, string language)
	{
		var value = source?.Trim();
		if (string.IsNullOrEmpty(value) || value.Length > 4096 || value.Any(char.IsControl))
			return null;
		if (kind == HostedVoiceAnswerKind.Text)
			return value;

		var digits = language == "es" ? SpanishDigits : EnglishDigits;
		var parts = value.TrimEnd('.').Split(' ', StringSplitOptions.RemoveEmptyEntries);
		var normalized = new StringBuilder();
		foreach (var part in parts)
		{
			var word = Array.FindIndex(digits, digit => string.Equals(digit, part, StringComparison.OrdinalIgnoreCase));
			if (word >= 0)
				normalized.Append((char)('0' + word));
			else if (kind == HostedVoiceAnswerKind.Digits ? part.All(char.IsAsciiDigit) : part.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
				normalized.Append(part.ToUpperInvariant());
			else
				return null;
		}
		if (normalized.Length == 0 || normalized.Length > (kind == HostedVoiceAnswerKind.Digits ? 20 : 32) ||
			!normalized.ToString().Any(char.IsAsciiLetterOrDigit))
			return null;
		return normalized.ToString();
	}

	public static string Readback(HostedVoiceQuestion question, HostedVoiceAnswer answer, string language)
	{
		if (question.Settings.AnswerKind == HostedVoiceAnswerKind.Text)
			return answer.SelectedLabel ?? answer.Value;
		var digits = language == "es" ? SpanishDigits : EnglishDigits;
		var dash = language == "es" ? "guion" : "dash";
		return string.Join(", ", answer.Value.Select(character => char.IsAsciiDigit(character) ? digits[character - '0'] :
			character == '-' ? dash : character.ToString()));
	}
}
