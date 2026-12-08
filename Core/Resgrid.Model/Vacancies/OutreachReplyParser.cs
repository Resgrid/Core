using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Resgrid.Model
{
	/// <summary>What a member's SMS (or chat) answer to a vacancy offer or recall means (shifts plan §4.10, SM5).</summary>
	public enum OutreachReplyKinds
	{
		Unknown = 0,
		/// <summary>Yes: take the shift (an offer), or coming without an ETA (a recall).</summary>
		Accept = 1,
		/// <summary>No: pass on the shift (an offer), or can't come (a recall).</summary>
		Decline = 2,
		/// <summary>Coming, with the minutes until arrival when the member gave them ("YES 15").</summary>
		Coming = 3,
		/// <summary>Can't come ("can't", "kann nicht", "no puedo").</summary>
		Cant = 4
	}

	/// <summary>A parsed answer: only this outcome is ever stored, never the text it came from (§12.5 SM5 row).</summary>
	public readonly struct OutreachReply
	{
		public OutreachReply(OutreachReplyKinds kind, int? etaMinutes = null)
		{
			Kind = kind;
			EtaMinutes = kind == OutreachReplyKinds.Coming ? etaMinutes : null;
		}

		public OutreachReplyKinds Kind { get; }

		/// <summary>Minutes until arrival (Coming only; 0–<see cref="RecallResponse.MaxEtaMinutes"/>).</summary>
		public int? EtaMinutes { get; }

		public bool IsKnown => Kind != OutreachReplyKinds.Unknown;

		/// <summary>Accept or Coming: take the offer, or coming to the recall.</summary>
		public bool IsYes => Kind == OutreachReplyKinds.Accept || Kind == OutreachReplyKinds.Coming;

		/// <summary>Decline or Cant: pass on the offer, or not coming.</summary>
		public bool IsNo => Kind == OutreachReplyKinds.Decline || Kind == OutreachReplyKinds.Cant;

		/// <summary>The outcome as a short code ("Yes", "No", "Yes:15") for a parked selection: the outcome only, never the member's words.</summary>
		public string ToAnswerCode()
		{
			if (IsYes)
				return EtaMinutes.HasValue ? "Yes:" + EtaMinutes.Value.ToString(CultureInfo.InvariantCulture) : "Yes";
			return IsNo ? "No" : null;
		}

		/// <summary>Reads <see cref="ToAnswerCode"/> back ("Yes" alone is Accept; "Yes:15" is Coming in 15 minutes).</summary>
		public static OutreachReply FromAnswerCode(string code)
		{
			if (string.IsNullOrWhiteSpace(code))
				return new OutreachReply(OutreachReplyKinds.Unknown);
			var value = code.Trim();
			if (string.Equals(value, "No", StringComparison.OrdinalIgnoreCase))
				return new OutreachReply(OutreachReplyKinds.Decline);
			if (string.Equals(value, "Yes", StringComparison.OrdinalIgnoreCase))
				return new OutreachReply(OutreachReplyKinds.Accept);
			if (value.StartsWith("Yes:", StringComparison.OrdinalIgnoreCase)
				&& int.TryParse(value.Substring(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var eta)
				&& eta >= 0 && eta <= RecallResponse.MaxEtaMinutes)
				return new OutreachReply(OutreachReplyKinds.Coming, eta);
			return new OutreachReply(OutreachReplyKinds.Unknown);
		}

		public override string ToString() => EtaMinutes.HasValue ? $"{Kind} ({EtaMinutes} min)" : Kind.ToString();
	}

	/// <summary>
	/// Reads an SMS answer to a vacancy offer or recall (shifts plan §4.10, SM5). English YES/NO/Y/N/1/2 work in every language, plus the
	/// member's own language's words (ar, de, el, en, es, fr, it, pl, sv, uk); case- and accent-insensitive. "YES 15" is coming in 15 minutes
	/// ("YES 1h" in 60). A long message is never read as an answer: that is someone talking, not answering. Pure: no I/O.
	/// </summary>
	public static class OutreachReplyParser
	{
		/// <summary>Longest message (in words) still read as an answer ("Yes, I'll be there in 20 minutes" is seven).</summary>
		public const int MaxWords = 8;

		/// <summary>The languages with their own answer words (English is accepted in all of them).</summary>
		public static readonly IReadOnlyList<string> Languages = new[] { "ar", "de", "el", "en", "es", "fr", "it", "pl", "sv", "uk" };

		private sealed class Lexicon
		{
			public readonly HashSet<string> Yes = new HashSet<string>(StringComparer.Ordinal);
			public readonly HashSet<string> No = new HashSet<string>(StringComparer.Ordinal);
			public readonly HashSet<string> Coming = new HashSet<string>(StringComparer.Ordinal);
			public readonly List<string[]> ComingPhrases = new List<string[]>();
			public readonly List<string[]> CantPhrases = new List<string[]>();
		}

		// Comma-separated single words; '|'-separated phrases (a phrase matches at the start of the message). Written naturally: every
		// entry goes through the same Normalize as the message.
		private static readonly Lexicon English = Build(
			"yes,y,yeah,yep,yup,ok,okay,sure,accept,take,1",
			"no,n,nope,nah,pass,decline,2",
			"coming,omw,enroute,responding",
			"on my way|en route|on the way|im coming|i am coming|i'm on my way",
			"cant|cannot|can not|i cant|i cannot|i can not|not coming|unable|unavailable|not available");

		private static readonly Dictionary<string, Lexicon> Locales = new Dictionary<string, Lexicon>(StringComparer.OrdinalIgnoreCase)
		{
			["ar"] = Build("نعم,أجل,حاضر,موافق,حسنا", "لا,كلا,أرفض", "قادم,قادمة,آت",
				"في الطريق|انا قادم|أنا قادم", "لا أستطيع|لن آتي|غير متاح|لا يمكنني"),
			["de"] = Build("ja,j,jawohl,klar,gerne,annehmen", "nein,ne,nö,ablehnen", "komme,unterwegs",
				"ich komme|bin unterwegs", "kann nicht|ich kann nicht|komme nicht|nicht verfügbar"),
			["el"] = Build("ναι,εντάξει,οκ,δέχομαι", "όχι,αρνούμαι", "έρχομαι,φτάνω",
				"καθ οδόν|είμαι καθ οδόν", "δεν μπορώ|δεν έρχομαι|μη διαθέσιμος"),
			["en"] = English,
			["es"] = Build("sí,s,vale,claro,acepto", "no,paso,rechazo", "voy,llego",
				"en camino|voy en camino|ya voy", "no puedo|no voy|no disponible"),
			["fr"] = Build("oui,ouais,d'accord,accepte,j'accepte", "non,refuse", "arrive,j'arrive,viens",
				"je viens|en route|je suis en route", "peux pas|je ne peux pas|ne peux pas|pas dispo|pas disponible|impossible"),
			["it"] = Build("sì,s,certo,accetto", "no,rifiuto", "arrivo,vengo",
				"sto arrivando|in arrivo", "non posso|non vengo|non disponibile"),
			["pl"] = Build("tak,t,dobrze,przyjmuję", "nie,n,odmawiam", "jadę,przyjadę,będę",
				"w drodze|już jadę", "nie mogę|nie dam rady|nie przyjadę|nie będę"),
			["sv"] = Build("ja,j,okej,visst,tar", "nej,n,avböjer", "kommer",
				"på väg|jag kommer", "kan inte|jag kan inte|kommer inte|inte tillgänglig"),
			["uk"] = Build("так,т,ок,добре,згоден,згодна,беру", "ні,н,відмова", "їду,буду,приїду",
				"в дорозі|вже їду", "не можу|не буду|не приїду")
		};

		// Units after an ETA number: hours when the word is one of these, minutes when it is one of the minute words or there is none.
		private static readonly HashSet<string> HourUnits = NormalizedSet(
			"h,hr,hrs,hour,hours,std,stunde,stunden,heure,heures,hora,horas,ora,ore,godz,godzina,godziny,tim,timme,timmar,год,година,години," +
			"ώρα,ώρες,ساعة,ساعات");

		private static readonly HashSet<string> MinuteUnits = NormalizedSet(
			"m,min,mins,minute,minutes,minuten,minuto,minutos,minuti,minut,minuty,minuter,хв,хвилин,хвилини,λεπτά,λεπτό,دقيقة,دقائق");

		/// <summary>Parses <paramref name="text"/> for a member whose language is <paramref name="culture"/> (UserProfile.Language).</summary>
		public static OutreachReply Parse(string text, string culture)
		{
			if (string.IsNullOrWhiteSpace(text))
				return new OutreachReply(OutreachReplyKinds.Unknown);

			var tokens = Tokenize(text);
			if (tokens.Count == 0 || tokens.Count > MaxWords)
				return new OutreachReply(OutreachReplyKinds.Unknown);

			var local = LexiconFor(culture);
			var lexicons = ReferenceEquals(local, English) ? new[] { English } : new[] { English, local };

			// "Can't" first: several start with a "no" word ("no puedo", "nie mogę"), and both read as no anyway, but "kan inte" and "kann
			// nicht" start with a word that is not an answer on its own.
			foreach (var lexicon in lexicons)
			{
				if (StartsWithAny(tokens, lexicon.CantPhrases, out _))
					return new OutreachReply(OutreachReplyKinds.Cant);
			}

			foreach (var lexicon in lexicons)
			{
				if (StartsWithAny(tokens, lexicon.ComingPhrases, out var used))
					return new OutreachReply(OutreachReplyKinds.Coming, ReadEta(tokens, used));
			}

			var first = tokens[0];

			// "YES 15", and "1 15" (the press-one answer with minutes).
			if (lexicons.Any(l => l.Yes.Contains(first)))
			{
				return HasNumber(tokens, 1)
					? new OutreachReply(OutreachReplyKinds.Coming, ReadEta(tokens, 1))
					: new OutreachReply(OutreachReplyKinds.Accept);
			}

			if (lexicons.Any(l => l.Coming.Contains(first)))
				return new OutreachReply(OutreachReplyKinds.Coming, ReadEta(tokens, 1));

			if (lexicons.Any(l => l.No.Contains(first)))
				return new OutreachReply(OutreachReplyKinds.Decline);

			return new OutreachReply(OutreachReplyKinds.Unknown);
		}

		/// <summary>Lower case, accents and Arabic diacritics removed, apostrophes dropped ("Can’t" → "cant", "Sí" → "si", "όχι" → "οχι").</summary>
		public static string Normalize(string text)
		{
			if (string.IsNullOrEmpty(text))
				return string.Empty;

			var decomposed = text.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
			var builder = new StringBuilder(decomposed.Length);
			foreach (var c in decomposed)
			{
				var category = CharUnicodeInfo.GetUnicodeCategory(c);
				if (category == UnicodeCategory.NonSpacingMark || category == UnicodeCategory.SpacingCombiningMark || category == UnicodeCategory.EnclosingMark)
					continue;
				// Apostrophes (straight, curly, modifier) and the Arabic tatweel are dropped inside words: "can't" reads "cant".
				if (c == '\'' || c == '’' || c == '‘' || c == 'ʼ' || c == '`' || c == 'ـ')
					continue;
				builder.Append(c);
			}

			return builder.ToString().Normalize(NormalizationForm.FormC);
		}

		private static List<string> Tokenize(string text)
		{
			var normalized = Normalize(text);
			var builder = new StringBuilder(normalized.Length);
			foreach (var c in normalized)
				builder.Append(char.IsLetterOrDigit(c) ? c : ' ');

			return builder.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
		}

		private static Lexicon LexiconFor(string culture)
		{
			if (string.IsNullOrWhiteSpace(culture))
				return English;

			var language = culture.Trim();
			var separator = language.IndexOfAny(new[] { '-', '_' });
			if (separator > 0)
				language = language.Substring(0, separator);

			return Locales.TryGetValue(language, out var lexicon) ? lexicon : English;
		}

		private static bool StartsWithAny(List<string> tokens, List<string[]> phrases, out int used)
		{
			foreach (var phrase in phrases)
			{
				if (phrase.Length > tokens.Count)
					continue;
				var matches = true;
				for (var i = 0; i < phrase.Length && matches; i++)
					matches = tokens[i] == phrase[i];
				if (matches)
				{
					used = phrase.Length;
					return true;
				}
			}

			used = 0;
			return false;
		}

		private static bool HasNumber(List<string> tokens, int from)
		{
			for (var i = from; i < tokens.Count; i++)
				if (char.IsDigit(tokens[i][0]))
					return true;
			return false;
		}

		/// <summary>The first number after the answer word: "15", "15 min", "15m", "1h", "1 hour"; null when there is none or it is out of range.</summary>
		private static int? ReadEta(List<string> tokens, int from)
		{
			for (var i = from; i < tokens.Count; i++)
			{
				var token = tokens[i];
				if (!char.IsDigit(token[0]))
					continue;

				var digits = 0;
				long value = 0;
				while (digits < token.Length && char.IsDigit(token[digits]))
				{
					// GetNumericValue reads Arabic-Indic and other script digits too ("١٥" is 15).
					var digit = (int)char.GetNumericValue(token[digits]);
					if (digit < 0 || value > 100000)
						return null;
					value = value * 10 + digit;
					digits++;
				}

				var unit = token.Substring(digits);
				if (unit.Length == 0 && i + 1 < tokens.Count && (HourUnits.Contains(tokens[i + 1]) || MinuteUnits.Contains(tokens[i + 1])))
					unit = tokens[i + 1];

				long minutes;
				if (unit.Length == 0 || MinuteUnits.Contains(unit))
					minutes = value;
				else if (HourUnits.Contains(unit))
					minutes = value * 60;
				else
					return null;

				return minutes <= RecallResponse.MaxEtaMinutes ? (int)minutes : (int?)null;
			}

			return null;
		}

		private static Lexicon Build(string yes, string no, string coming, string comingPhrases, string cantPhrases)
		{
			var lexicon = new Lexicon();
			AddWords(lexicon.Yes, lexicon.ComingPhrases, yes, false);
			AddWords(lexicon.No, lexicon.CantPhrases, no, false);
			AddWords(lexicon.Coming, lexicon.ComingPhrases, coming, true);
			foreach (var phrase in comingPhrases.Split('|')) AddPhrase(lexicon.ComingPhrases, phrase);
			foreach (var phrase in cantPhrases.Split('|')) AddPhrase(lexicon.CantPhrases, phrase);

			// Longest phrases first, so "je ne peux pas" is matched whole rather than as a shorter phrase.
			lexicon.CantPhrases.Sort((a, b) => b.Length.CompareTo(a.Length));
			lexicon.ComingPhrases.Sort((a, b) => b.Length.CompareTo(a.Length));
			return lexicon;
		}

		private static void AddWords(HashSet<string> words, List<string[]> phrases, string list, bool phrasesAllowed)
		{
			foreach (var entry in list.Split(','))
			{
				var parts = Tokenize(entry);
				if (parts.Count == 1)
					words.Add(parts[0]);
				else if (parts.Count > 1 && phrasesAllowed)
					phrases.Add(parts.ToArray());
			}
		}

		private static void AddPhrase(List<string[]> phrases, string phrase)
		{
			var parts = Tokenize(phrase);
			if (parts.Count > 0)
				phrases.Add(parts.ToArray());
		}

		private static HashSet<string> NormalizedSet(string list) =>
			new HashSet<string>(list.Split(',').Select(Normalize).Where(w => w.Length > 0), StringComparer.Ordinal);
	}
}
