using System;
using System.IO;
using System.Security.Cryptography;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Tests.Helpers;

namespace Resgrid.Tests.Framework
{
	[TestFixture]
	public class Pkcs12CertificateLoaderTests
	{
		private Pkcs12TestFile _file;

		[SetUp]
		public void SetUp() => _file = new Pkcs12TestFile();

		[TearDown]
		public void TearDown() => _file?.Dispose();

		[Test]
		public void Loads_certificate_with_exact_password()
		{
			var thumbprint = _file.Write("CN=pkcs12-exact");

			using var loaded = Pkcs12CertificateLoader.LoadFromFile(_file.Path, Pkcs12TestFile.Password);

			loaded.Thumbprint.Should().Be(thumbprint);
			loaded.HasPrivateKey.Should().BeTrue();
		}

		[Test]
		public void Retries_with_trimmed_password_when_secret_has_trailing_newline()
		{
			var thumbprint = _file.Write("CN=pkcs12-trailing-newline");

			using var loaded = Pkcs12CertificateLoader.LoadFromFile(_file.Path, Pkcs12TestFile.Password + "\n");

			loaded.Thumbprint.Should().Be(thumbprint);
			loaded.HasPrivateKey.Should().BeTrue();
		}

		[Test]
		public void Retries_with_null_password_when_secret_is_whitespace_only_for_passwordless_pfx()
		{
			var thumbprint = _file.Write("CN=pkcs12-passwordless", password: null);

			using var loaded = Pkcs12CertificateLoader.LoadFromFile(_file.Path, " \r\n ");

			loaded.Thumbprint.Should().Be(thumbprint);
			loaded.HasPrivateKey.Should().BeTrue();
		}

		[Test]
		public void Preserves_password_with_intentional_surrounding_spaces()
		{
			const string spacedPassword = " keep-these-spaces ";
			var thumbprint = _file.Write("CN=pkcs12-spaced", password: spacedPassword);

			using var loaded = Pkcs12CertificateLoader.LoadFromFile(_file.Path, spacedPassword);

			loaded.Thumbprint.Should().Be(thumbprint);
		}

		[Test]
		public void Trims_surrounding_whitespace_from_path()
		{
			var thumbprint = _file.Write("CN=pkcs12-trimmed-path");

			using var loaded = Pkcs12CertificateLoader.LoadFromFile($" {_file.Path}\n", Pkcs12TestFile.Password);

			loaded.Thumbprint.Should().Be(thumbprint);
		}

		[Test]
		public void Wrong_password_throws_cryptographic_exception_with_non_secret_diagnostics()
		{
			_file.Write("CN=pkcs12-wrong-pw", password: "real-secret-value");

			var ex = FluentActions.Invoking(() => Pkcs12CertificateLoader.LoadFromFile(_file.Path, "wrong-secret-value\n"))
				.Should().Throw<CryptographicException>()
				.Which;

			ex.Message.Should().Contain(_file.Path);
			ex.Message.Should().Contain("passwordConfigured=True");
			ex.Message.Should().Contain("passwordHadOuterWhitespace=True");
			ex.Message.Should().NotContain("wrong-secret-value");
			ex.Message.Should().NotContain("real-secret-value");
			ex.InnerException.Should().BeOfType<CryptographicException>();
		}

		[Test]
		public void Missing_password_reports_password_not_configured()
		{
			_file.Write("CN=pkcs12-missing-pw", password: "real-secret-value");

			var ex = FluentActions.Invoking(() => Pkcs12CertificateLoader.LoadFromFile(_file.Path, ""))
				.Should().Throw<CryptographicException>()
				.Which;

			ex.Message.Should().Contain("passwordConfigured=False");
			ex.Message.Should().Contain("passwordHadOuterWhitespace=False");
			ex.Message.Should().NotContain("real-secret-value");
		}

		[Test]
		public void Missing_file_preserves_underlying_file_not_found_without_password_diagnostics()
		{
			var ex = FluentActions.Invoking(() => Pkcs12CertificateLoader.LoadFromFile(_file.Path, Pkcs12TestFile.Password + "\n"))
				.Should().Throw<CryptographicException>()
				.Which;

			ex.InnerException.Should().BeOfType<FileNotFoundException>();
			ex.Message.Should().NotContain("passwordConfigured");
		}

		[Test]
		public void Blank_path_throws_argument_exception()
		{
			FluentActions.Invoking(() => Pkcs12CertificateLoader.LoadFromFile("  ", Pkcs12TestFile.Password))
				.Should().Throw<ArgumentException>();
		}
	}
}
