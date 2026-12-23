using System;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	[NonParallelizable]
	public class SignedLinkTokensTests
	{
		private string _originalPassphrase;

		[SetUp]
		public void SetUp()
		{
			_originalPassphrase = SystemBehaviorConfig.ExternalLinkUrlParamPassphrase;
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = "a private test passphrase";
		}

		[TearDown]
		public void TearDown() => SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = _originalPassphrase;

		[Test]
		public void A_token_reads_back_only_for_its_own_purpose()
		{
			var token = SignedLinkTokens.CreateForIds(SignedLinkTokens.CallFile, 42, 17, DateTime.UtcNow.AddMinutes(5));

			SignedLinkTokens.TryReadIds(SignedLinkTokens.CallFile, token, out var department, out var file).Should().BeTrue();
			department.Should().Be(42);
			file.Should().Be(17);
			SignedLinkTokens.TryReadIds(SignedLinkTokens.ContactFile, token, out _, out _).Should().BeFalse();
			SignedLinkTokens.TryReadIds(SignedLinkTokens.CallImage, token, out _, out _).Should().BeFalse();
			Uri.EscapeDataString(token).Should().Be(token, "it goes in a query string");
		}

		[Test]
		public void An_expired_or_altered_token_is_refused()
		{
			var token = SignedLinkTokens.CreateForIds(SignedLinkTokens.CallFile, 42, 17, DateTime.UtcNow.AddMinutes(5));
			var parts = token.Split('.');
			var otherBody = SignedLinkTokens.CreateForIds(SignedLinkTokens.CallFile, 42, 18, DateTime.UtcNow.AddMinutes(5)).Split('.')[0];

			SignedLinkTokens.TryRead(SignedLinkTokens.CallFile, token, out _, DateTime.UtcNow.AddMinutes(6)).Should().BeFalse();
			SignedLinkTokens.TryRead(SignedLinkTokens.CallFile, $"{otherBody}.{parts[1]}.{parts[2]}", out _).Should().BeFalse();
			SignedLinkTokens.TryRead(SignedLinkTokens.CallFile, $"{parts[0]}.{long.Parse(parts[1]) + 9999}.{parts[2]}", out _).Should().BeFalse();
			SignedLinkTokens.TryRead(SignedLinkTokens.CallFile, new string('a', 5000), out _).Should().BeFalse();
		}

		[TestCase("")]
		[TestCase(null)]
		public void Nothing_is_signed_or_accepted_without_a_private_passphrase(string passphrase)
		{
			var token = SignedLinkTokens.CreateForIds(SignedLinkTokens.CallFile, 42, 17, DateTime.UtcNow.AddMinutes(5));
			SystemBehaviorConfig.ExternalLinkUrlParamPassphrase = passphrase;

			SignedLinkTokens.CreateForIds(SignedLinkTokens.CallFile, 42, 17, DateTime.UtcNow.AddMinutes(5)).Should().BeNull();
			SignedLinkTokens.TryRead(SignedLinkTokens.CallFile, token, out _).Should().BeFalse();
		}

		[Test]
		public void A_printer_key_is_never_usable_as_a_link_and_older_saved_keys_still_read()
		{
			var stored = PrinterKeyProtection.Protect("42|17|9999999999999999999");

			PrinterKeyProtection.Unprotect(stored).Should().Be("42|17|9999999999999999999");
			PrinterKeyProtection.Protect("same").Should().NotBe(PrinterKeyProtection.Protect("same"));
			SignedLinkTokens.TryRead(SignedLinkTokens.CallFile, stored, out _).Should().BeFalse();

			var old = SymmetricEncryption.Encrypt("printer-key", SystemBehaviorConfig.ExternalLinkUrlParamPassphrase);
			PrinterKeyProtection.Unprotect(old).Should().Be("printer-key");
		}
	}
}
