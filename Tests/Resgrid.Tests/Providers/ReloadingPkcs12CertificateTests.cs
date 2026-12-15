using System;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Providers.ProtectedData;
using Resgrid.Tests.Helpers;

namespace Resgrid.Tests.Providers
{
	/// <summary>
	/// The broker's certificates are short-lived step-ca leaves renewed in place by a sidecar. What these tests protect:
	/// a renewed file reaches the next handshake without a restart, the handshake path does not re-read an unchanged
	/// file, and a bad or missing file never takes away a certificate that is already loaded.
	/// </summary>
	[TestFixture]
	public class ReloadingPkcs12CertificateTests
	{
		private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 11, 12, 8, 0, 0, TimeSpan.Zero);

		private Pkcs12TestFile _file;
		private Clock _clock;
		private int _originalPollSeconds;

		[SetUp]
		public void SetUp()
		{
			_file = new Pkcs12TestFile();
			_clock = new Clock(Start);
			_originalPollSeconds = DataProtectionConfig.BrokerCertificatePollSeconds;
		}

		[TearDown]
		public void TearDown()
		{
			_file.Dispose();
			DataProtectionConfig.BrokerCertificatePollSeconds = _originalPollSeconds;
		}

		private ReloadingPkcs12Certificate Holder(TimeSpan pollInterval) =>
			new ReloadingPkcs12Certificate(_file.Path, Pkcs12TestFile.Password, pollInterval, _clock);

		[Test]
		public void Initial_load_presents_the_certificate_on_disk()
		{
			var thumbprint = _file.Write("CN=broker.protected.internal");

			var holder = Holder(TimeSpan.FromMinutes(1));

			holder.Current.Thumbprint.Should().Be(thumbprint);
			holder.Current.HasPrivateKey.Should().BeTrue("the certificate is presented on a TLS handshake");
			holder.Path.Should().Be(_file.Path);
		}

		[Test]
		public void Initial_load_failure_throws_so_the_host_stops_at_startup()
		{
			// Missing file.
			FluentActions.Invoking(() => Holder(TimeSpan.Zero)).Should().Throw<InvalidOperationException>()
				.WithMessage($"*{_file.Path}*");

			// Not a PKCS#12.
			_file.Corrupt();
			FluentActions.Invoking(() => Holder(TimeSpan.Zero)).Should().Throw<InvalidOperationException>();

			// Wrong password.
			_file.Write("CN=broker.protected.internal", password: "some-other-password");
			FluentActions.Invoking(() => Holder(TimeSpan.Zero)).Should().Throw<InvalidOperationException>();
		}

		[Test]
		public void Password_and_path_with_trailing_newline_load_and_reload()
		{
			var first = _file.Write("CN=broker.protected.internal");

			var holder = new ReloadingPkcs12Certificate(_file.Path + "\n", Pkcs12TestFile.Password + "\r\n", TimeSpan.FromMinutes(1), _clock);
			holder.Path.Should().Be(_file.Path);
			holder.Current.Thumbprint.Should().Be(first);

			var renewed = _file.Write("CN=broker.protected.internal");
			_clock.Advance(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(renewed);
		}

		[Test]
		public void Initial_load_failure_includes_non_secret_password_diagnostics()
		{
			_file.Write("CN=broker.protected.internal", password: "actual-cert-password");

			FluentActions.Invoking(() => new ReloadingPkcs12Certificate(_file.Path, "", TimeSpan.Zero, _clock))
				.Should().Throw<InvalidOperationException>()
				.Which.Message.Should().Contain("passwordConfigured=False")
				.And.NotContain("actual-cert-password");

			FluentActions.Invoking(() => new ReloadingPkcs12Certificate(_file.Path, "wrong-secret-value", TimeSpan.Zero, _clock))
				.Should().Throw<InvalidOperationException>()
				.Which.Message.Should().Contain("passwordConfigured=True")
				.And.NotContain("wrong-secret-value")
				.And.NotContain("actual-cert-password");
		}

		[Test]
		public void A_file_with_no_private_key_is_refused_at_startup()
		{
			// PR 585: it loaded, but no TLS handshake can use a certificate without its key.
			_file.WriteWithoutPrivateKey("CN=broker.protected.internal");

			FluentActions.Invoking(() => Holder(TimeSpan.Zero)).Should().Throw<InvalidOperationException>()
				.WithMessage($"*{_file.Path}*");
		}

		[Test]
		public void A_renewal_without_a_key_or_outside_its_validity_never_replaces_a_working_certificate()
		{
			// Valid at the test clock, as every certificate below is placed relative to it.
			var first = _file.Write("CN=broker.protected.internal", Start.AddMinutes(-5), Start.AddDays(1));
			var holder = Holder(TimeSpan.FromMinutes(1));

			_file.WriteWithoutPrivateKey("CN=broker.protected.internal");
			_clock.Advance(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(first, "a renewal with no key cannot complete a handshake");

			_file.Write("CN=broker.protected.internal", Start.AddDays(-2), Start.AddDays(-1));
			_clock.Advance(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(first, "an expired renewal is worse than the certificate in hand");

			_file.Write("CN=broker.protected.internal", Start.AddHours(6), Start.AddDays(2));
			_clock.Advance(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(first, "a renewal that is not valid yet waits");

			var renewed = _file.Write("CN=broker.protected.internal", Start, Start.AddDays(2));
			_clock.Advance(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(renewed);
		}

		[Test]
		public void A_path_is_required()
		{
			FluentActions.Invoking(() => new ReloadingPkcs12Certificate(" ", null, TimeSpan.Zero, _clock))
				.Should().Throw<ArgumentException>();
		}

		[Test]
		public void Unchanged_file_is_not_reloaded()
		{
			_file.Write("CN=broker.protected.internal");
			var holder = Holder(TimeSpan.FromMinutes(1));
			var first = holder.Current;

			_clock.Advance(TimeSpan.FromMinutes(5));

			holder.Current.Should().BeSameAs(first, "an unchanged file is stat-ed, not re-read");
		}

		[Test]
		public void Changed_file_is_reloaded_once_the_poll_interval_has_passed()
		{
			var first = _file.Write("CN=broker.protected.internal");
			var holder = Holder(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(first);

			// What the sidecar does at renewal: same path, new contents, by rename.
			var renewed = _file.Write("CN=broker.protected.internal");
			renewed.Should().NotBe(first);

			_clock.Advance(TimeSpan.FromSeconds(59));
			holder.Current.Thumbprint.Should().Be(first, "the handshake path checks the file at most once per poll interval");

			_clock.Advance(TimeSpan.FromSeconds(1));
			holder.Current.Thumbprint.Should().Be(renewed);
		}

		[Test]
		public void Failed_reload_keeps_the_previous_certificate_and_retries_on_a_later_poll()
		{
			var first = _file.Write("CN=broker.protected.internal");
			var holder = Holder(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(first);

			// A bad write.
			_file.Corrupt();
			_clock.Advance(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(first);

			// A file that is gone (e.g. the shared volume was emptied).
			_file.Delete();
			_clock.Advance(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(first);

			// The sidecar recovers: the next poll picks the good file up.
			var renewed = _file.Write("CN=broker.protected.internal");
			_clock.Advance(TimeSpan.FromMinutes(1));
			holder.Current.Thumbprint.Should().Be(renewed);
		}

		[TestCase(60, 60)]
		[TestCase(15, 15)]
		[TestCase(0, 60)]
		[TestCase(-5, 60)]
		[TestCase(86400, 3600)]
		public void Configured_poll_interval_falls_back_and_caps(int configuredSeconds, int expectedSeconds)
		{
			DataProtectionConfig.BrokerCertificatePollSeconds = configuredSeconds;

			ReloadingPkcs12Certificate.ConfiguredPollInterval.Should().Be(TimeSpan.FromSeconds(expectedSeconds));
		}

		private sealed class Clock : TimeProvider
		{
			private DateTimeOffset _now;

			public Clock(DateTimeOffset now) => _now = now;

			public void Advance(TimeSpan amount) => _now = _now.Add(amount);

			public override DateTimeOffset GetUtcNow() => _now;
		}
	}
}
