using System;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Web.Controllers;
using Resgrid.WebCore.Models;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// The public "trust Resgrid document seals" page (/verify/seal): it shows and serves only the public seal certificate, and
	/// answers "not set up" / NotFound while sealing has no key on the site.
	/// </summary>
	[TestFixture]
	public class SealCertificateControllerTests
	{
		private static X509Certificate2 SealCertificate()
		{
			using var rsa = RSA.Create(2048);
			var request = new CertificateRequest("CN=Resgrid Document Seal (QA), O=Resgrid", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
			return request.CreateSelfSigned(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2031, 12, 1, 0, 0, 0, TimeSpan.Zero));
		}

		private static Mock<ISigningKeyProvider> Provider(byte[] der)
		{
			var provider = new Mock<ISigningKeyProvider>();
			provider.SetupGet(x => x.IsConfigured).Returns(der != null);
			provider.Setup(x => x.GetCertificateAsync(It.IsAny<CancellationToken>()))
				.ReturnsAsync(new SigningCertificateInfo { Certificate = der, KeyAlgorithm = "RSA" });
			return provider;
		}

		[Test]
		public async Task The_page_says_not_set_up_when_sealing_has_no_key()
		{
			var provider = Provider(null);
			var controller = new SealCertificateController(provider.Object);

			var result = await controller.Index(CancellationToken.None);

			var view = result.Should().BeOfType<ViewResult>().Subject;
			view.Model.Should().BeOfType<SealCertificateView>().Which.Configured.Should().BeFalse();
			provider.Verify(x => x.GetCertificateAsync(It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task The_page_shows_the_seal_certificate_details_and_fingerprint()
		{
			using var certificate = SealCertificate();
			var der = certificate.RawData;
			var controller = new SealCertificateController(Provider(der).Object);

			var result = await controller.Index(CancellationToken.None);

			var model = result.Should().BeOfType<ViewResult>().Subject.Model.Should().BeOfType<SealCertificateView>().Subject;
			model.Configured.Should().BeTrue();
			model.SubjectName.Should().Be("Resgrid Document Seal (QA)");
			model.IssuerName.Should().Be("Resgrid Document Seal (QA)");
			model.NotBeforeUtc.Should().Be(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
			model.NotAfterUtc.Should().Be(new DateTime(2031, 12, 1, 0, 0, 0, DateTimeKind.Utc));
			model.Sha256Fingerprint.Should().Be(string.Join(":", SHA256.HashData(der).Select(b => b.ToString("X2"))));
		}

		[Test]
		public void The_fingerprint_is_colon_separated_upper_case_sha256()
		{
			var fingerprint = SealCertificateView.Fingerprint(new byte[] { 1, 2, 3 });

			fingerprint.Should().MatchRegex("^([0-9A-F]{2}:){31}[0-9A-F]{2}$");
			fingerprint.Replace(":", string.Empty).Should().Be(Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 })));
		}

		[Test]
		public async Task The_download_is_not_found_when_sealing_has_no_key()
		{
			var controller = new SealCertificateController(Provider(null).Object);

			(await controller.Certificate(CancellationToken.None)).Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task The_download_serves_only_the_public_certificate()
		{
			using var certificate = SealCertificate();
			certificate.HasPrivateKey.Should().BeTrue("the fixture has a key, so the test proves the download leaves it out");
			var controller = new SealCertificateController(Provider(certificate.RawData).Object);

			var file = (await controller.Certificate(CancellationToken.None)).Should().BeOfType<FileContentResult>().Subject;

			file.ContentType.Should().Be("application/pkix-cert");
			file.FileDownloadName.Should().Be("resgrid-document-seal.cer");
			file.FileContents.Should().Equal(certificate.RawData);
			using var served = X509CertificateLoader.LoadCertificate(file.FileContents);
			served.HasPrivateKey.Should().BeFalse();
		}

		[Test]
		public async Task A_provider_failure_reads_as_not_set_up()
		{
			var provider = new Mock<ISigningKeyProvider>();
			provider.SetupGet(x => x.IsConfigured).Returns(true);
			provider.Setup(x => x.GetCertificateAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("sealing_key_not_configured"));
			var controller = new SealCertificateController(provider.Object);

			var view = (await controller.Index(CancellationToken.None)).Should().BeOfType<ViewResult>().Subject;
			view.Model.Should().BeOfType<SealCertificateView>().Which.Configured.Should().BeFalse();
			(await controller.Certificate(CancellationToken.None)).Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task Unreadable_certificate_bytes_read_as_not_set_up()
		{
			var controller = new SealCertificateController(Provider(new byte[] { 0x30, 0x03, 0x01, 0x02, 0x03 }).Object);

			var view = (await controller.Index(CancellationToken.None)).Should().BeOfType<ViewResult>().Subject;
			view.Model.Should().BeOfType<SealCertificateView>().Which.Configured.Should().BeFalse();
		}

		[Test]
		public void The_page_is_public_at_verify_seal()
		{
			var type = typeof(SealCertificateController);

			type.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull();
			type.GetCustomAttribute<RouteAttribute>()!.Template.Should().Be("verify/seal");
			type.GetMethod(nameof(SealCertificateController.Certificate))!.GetCustomAttribute<HttpGetAttribute>()!.Template.Should().Be("certificate");
		}
	}
}
