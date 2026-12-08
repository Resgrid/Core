using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM5 SMS answers to a vacancy offer or recall (shifts plan §4.10): English YES/NO/Y/N/1/2 everywhere, each language's own words,
	/// case and accents ignored, "YES 15" coming in 15 minutes, and only the outcome kept.
	/// </summary>
	[TestFixture]
	public class OutreachReplyParserTests
	{
		[TestCase("YES", "en", OutreachReplyKinds.Accept, null)]
		[TestCase("y", "en", OutreachReplyKinds.Accept, null)]
		[TestCase("Yes!", "en", OutreachReplyKinds.Accept, null)]
		[TestCase("1", "en", OutreachReplyKinds.Accept, null)]
		[TestCase("No", "en", OutreachReplyKinds.Decline, null)]
		[TestCase("n", "en", OutreachReplyKinds.Decline, null)]
		[TestCase("2", "en", OutreachReplyKinds.Decline, null)]
		[TestCase("YES 15", "en", OutreachReplyKinds.Coming, 15)]
		[TestCase("yes, 20 min", "en", OutreachReplyKinds.Coming, 20)]
		[TestCase("Yes 1h", "en", OutreachReplyKinds.Coming, 60)]
		[TestCase("yes 2 hours", "en", OutreachReplyKinds.Coming, 120)]
		[TestCase("1 10", "en", OutreachReplyKinds.Coming, 10)]
		[TestCase("on my way", "en", OutreachReplyKinds.Coming, null)]
		[TestCase("omw 10", "en", OutreachReplyKinds.Coming, 10)]
		[TestCase("Can't", "en", OutreachReplyKinds.Cant, null)]
		[TestCase("Can’t make it", "en", OutreachReplyKinds.Cant, null)]
		[TestCase("not available", "en", OutreachReplyKinds.Cant, null)]
		[TestCase("maybe later", "en", OutreachReplyKinds.Unknown, null)]
		[TestCase("", "en", OutreachReplyKinds.Unknown, null)]
		public void English(string text, string culture, OutreachReplyKinds kind, int? eta) => Expect(text, culture, kind, eta);

		[TestCase("Ja", OutreachReplyKinds.Accept, null)]
		[TestCase("NEIN", OutreachReplyKinds.Decline, null)]
		[TestCase("kann nicht", OutreachReplyKinds.Cant, null)]
		[TestCase("komme 20", OutreachReplyKinds.Coming, 20)]
		[TestCase("ja 15 Minuten", OutreachReplyKinds.Coming, 15)]
		[TestCase("bin unterwegs", OutreachReplyKinds.Coming, null)]
		public void German(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "de", kind, eta);

		[TestCase("Sí", OutreachReplyKinds.Accept, null)]
		[TestCase("si", OutreachReplyKinds.Accept, null)]
		[TestCase("no", OutreachReplyKinds.Decline, null)]
		[TestCase("No puedo", OutreachReplyKinds.Cant, null)]
		[TestCase("voy 10", OutreachReplyKinds.Coming, 10)]
		[TestCase("en camino", OutreachReplyKinds.Coming, null)]
		public void Spanish(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "es", kind, eta);

		[TestCase("Oui", OutreachReplyKinds.Accept, null)]
		[TestCase("d'accord", OutreachReplyKinds.Accept, null)]
		[TestCase("non", OutreachReplyKinds.Decline, null)]
		[TestCase("Je ne peux pas", OutreachReplyKinds.Cant, null)]
		[TestCase("j'arrive 5", OutreachReplyKinds.Coming, 5)]
		public void French(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "fr", kind, eta);

		[TestCase("Sì", OutreachReplyKinds.Accept, null)]
		[TestCase("no", OutreachReplyKinds.Decline, null)]
		[TestCase("non posso", OutreachReplyKinds.Cant, null)]
		[TestCase("arrivo 10 minuti", OutreachReplyKinds.Coming, 10)]
		public void Italian(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "it", kind, eta);

		[TestCase("Tak", OutreachReplyKinds.Accept, null)]
		[TestCase("nie", OutreachReplyKinds.Decline, null)]
		[TestCase("nie mogę", OutreachReplyKinds.Cant, null)]
		[TestCase("nie moge", OutreachReplyKinds.Cant, null)]
		[TestCase("jadę 15", OutreachReplyKinds.Coming, 15)]
		public void Polish(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "pl", kind, eta);

		[TestCase("Ja", OutreachReplyKinds.Accept, null)]
		[TestCase("nej", OutreachReplyKinds.Decline, null)]
		[TestCase("kan inte", OutreachReplyKinds.Cant, null)]
		[TestCase("kommer 30", OutreachReplyKinds.Coming, 30)]
		[TestCase("på väg", OutreachReplyKinds.Coming, null)]
		public void Swedish(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "sv", kind, eta);

		[TestCase("Так", OutreachReplyKinds.Accept, null)]
		[TestCase("ні", OutreachReplyKinds.Decline, null)]
		[TestCase("не можу", OutreachReplyKinds.Cant, null)]
		[TestCase("їду 20", OutreachReplyKinds.Coming, 20)]
		public void Ukrainian(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "uk", kind, eta);

		[TestCase("نعم", OutreachReplyKinds.Accept, null)]
		[TestCase("لا", OutreachReplyKinds.Decline, null)]
		[TestCase("لا أستطيع", OutreachReplyKinds.Cant, null)]
		[TestCase("قادم ١٥", OutreachReplyKinds.Coming, 15)]
		public void Arabic(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "ar", kind, eta);

		[TestCase("Ναι", OutreachReplyKinds.Accept, null)]
		[TestCase("όχι", OutreachReplyKinds.Decline, null)]
		[TestCase("ΟΧΙ", OutreachReplyKinds.Decline, null)]
		[TestCase("δεν μπορώ", OutreachReplyKinds.Cant, null)]
		[TestCase("έρχομαι 10", OutreachReplyKinds.Coming, 10)]
		public void Greek(string text, OutreachReplyKinds kind, int? eta) => Expect(text, "el", kind, eta);

		[TestCase("YES", "de")]
		[TestCase("y", "uk")]
		[TestCase("1", "ar")]
		[TestCase("OK", "el")]
		public void EnglishYes_WorksInEveryLanguage(string text, string culture) => Expect(text, culture, OutreachReplyKinds.Accept, null);

		[TestCase("NO", "pl")]
		[TestCase("2", "sv")]
		[TestCase("n", "fr")]
		public void EnglishNo_WorksInEveryLanguage(string text, string culture) => Expect(text, culture, OutreachReplyKinds.Decline, null);

		[Test]
		public void LocaleWords_AreReadOnlyForThatLanguage()
		{
			OutreachReplyParser.Parse("ja", "en").Kind.Should().Be(OutreachReplyKinds.Unknown);
			OutreachReplyParser.Parse("tak", "de").Kind.Should().Be(OutreachReplyKinds.Unknown);
		}

		[Test]
		public void RegionalCulture_UsesItsLanguage()
		{
			OutreachReplyParser.Parse("Ja", "de-AT").Kind.Should().Be(OutreachReplyKinds.Accept);
			OutreachReplyParser.Parse("oui", "fr_CA").Kind.Should().Be(OutreachReplyKinds.Accept);
		}

		[Test]
		public void LongMessage_IsNotAnAnswer()
		{
			OutreachReplyParser.Parse("yes I think so but let me check with my wife first and get back to you", "en").Kind
				.Should().Be(OutreachReplyKinds.Unknown);
		}

		[Test]
		public void EtaBeyondTwelveHours_IsComingWithoutMinutes()
		{
			var reply = OutreachReplyParser.Parse("yes 900", "en");
			reply.Kind.Should().Be(OutreachReplyKinds.Coming);
			reply.EtaMinutes.Should().BeNull();
		}

		[TestCase("YES", "Yes")]
		[TestCase("yes 15", "Yes:15")]
		[TestCase("no", "No")]
		[TestCase("can't", "No")]
		[TestCase("hello there", null)]
		public void AnswerCode_KeepsOnlyTheOutcome(string text, string code)
		{
			OutreachReplyParser.Parse(text, "en").ToAnswerCode().Should().Be(code);
		}

		[Test]
		public void AnswerCode_RoundTrips()
		{
			var coming = OutreachReply.FromAnswerCode("Yes:15");
			coming.Kind.Should().Be(OutreachReplyKinds.Coming);
			coming.EtaMinutes.Should().Be(15);
			OutreachReply.FromAnswerCode("Yes").Kind.Should().Be(OutreachReplyKinds.Accept);
			OutreachReply.FromAnswerCode("No").IsNo.Should().BeTrue();
			OutreachReply.FromAnswerCode("Yes:9999").IsKnown.Should().BeFalse();
			OutreachReply.FromAnswerCode(null).IsKnown.Should().BeFalse();
		}

		private static void Expect(string text, string culture, OutreachReplyKinds kind, int? eta)
		{
			var reply = OutreachReplyParser.Parse(text, culture);
			reply.Kind.Should().Be(kind, $"\"{text}\" ({culture})");
			reply.EtaMinutes.Should().Be(eta, $"\"{text}\" ({culture})");
		}
	}
}
