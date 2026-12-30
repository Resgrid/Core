using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.PdfProvider.Sealing;
using Resgrid.Services.Signatures;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// e-Signature S1, plan §22.2 "reuse the same DSS validation endpoint in CI to prove every sealed artifact validates": seals a real
	/// PDF through <see cref="DocumentSealingService"/> with the real <see cref="DssRestClient"/> against a running resgrid-sealing sidecar
	/// (the published resgridllc/resgridsealing image, its demo mock TSA) and a throw-away self-signed PKCS#12 key, then has DSS validate the
	/// sealed bytes: one PAdES baseline signature with a timestamp, not TOTAL_FAILED; and a byte changed inside the signed range fails.
	///
	/// Runs only when RESGRID_SEALING_DSS_URL names the sidecar's REST base ("http://localhost:8080/services/rest"); CI's sealing-validation
	/// job sets it (.github/workflows/dotnet.yml). Locally: docker run -p 8080:8080 resgridllc/resgridsealing:6.5.1.
	/// A self-signed certificate is outside every trust list, so DSS reports INDETERMINATE (Acrobat's "validity unknown"), which is what
	/// DocumentSealingService accepts for a self-hosted certificate; B-LT/B-LTA need a CA chain with revocation data and are checked in staging
	/// with the real certificate.
	/// </summary>
	[TestFixture, NonParallelizable, Category("SealingDss")]
	public class SealingDssIntegrationTests
	{
		public const string SidecarVariable = "RESGRID_SEALING_DSS_URL";
		private const int Dept = 11;
		private const string Marker = "Resgrid sealing check";

		private string _baseUrl, _apiKey, _tsa;
		private int _timeout;
		private List<SealedDocument> _documents;
		private Dictionary<string, byte[]> _objects;
		private DocumentSealingService _service;
		private DssRestClient _dss;
		private Pkcs12SigningKeyProvider _keys;

		[SetUp]
		public void SetUp()
		{
			var url = Environment.GetEnvironmentVariable(SidecarVariable);
			if (string.IsNullOrWhiteSpace(url))
				Assert.Ignore($"{SidecarVariable} is not set; the DSS sealing check runs in CI's sealing-validation job.");

			_baseUrl = SealingConfig.SidecarBaseUrl;
			_apiKey = SealingConfig.SidecarApiKey;
			_tsa = SealingConfig.TsaUrl;
			_timeout = SealingConfig.SidecarTimeoutSeconds;
			SealingConfig.SidecarBaseUrl = url.Trim();
			SealingConfig.SidecarApiKey = Environment.GetEnvironmentVariable("RESGRID_SEALING_DSS_KEY") ?? string.Empty;
			// The sidecar's own TSP source does the timestamping; Resgrid only needs to know one is configured (fails closed otherwise).
			SealingConfig.TsaUrl = "sidecar";
			SealingConfig.SidecarTimeoutSeconds = 120;

			_documents = new List<SealedDocument>();
			_objects = new Dictionary<string, byte[]>();

			var documents = new Mock<ISealedDocumentsRepository>();
			documents.Setup(x => x.InsertAsync(It.IsAny<SealedDocument>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((SealedDocument d, CancellationToken _, bool __) => { d.SealedDocumentId = _documents.Count + 1; _documents.Add(d); return d; });
			documents.Setup(x => x.UpdateAsync(It.IsAny<SealedDocument>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((SealedDocument d, CancellationToken _, bool __) => d);
			documents.Setup(x => x.GetByIdForDepartmentAsync(It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync((int dept, int id) => _documents.FirstOrDefault(d => d.DepartmentId == dept && d.SealedDocumentId == id));
			documents.Setup(x => x.GetForSubjectAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>()))
				.ReturnsAsync(new List<SealedDocument>());
			documents.Setup(x => x.GetBySha256Async(It.IsAny<string>()))
				.ReturnsAsync((string sha) => _documents.Where(d => d.Sha256 == sha).ToList());
			documents.Setup(x => x.ClaimAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			var inputs = new Mock<ISealedDocumentInputsRepository>();
			inputs.Setup(x => x.InsertAsync(It.IsAny<SealedDocumentInput>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((SealedDocumentInput i, CancellationToken _, bool __) => i);

			var store = new Mock<ISealedDocumentStore>();
			store.SetupGet(x => x.IsConfigured).Returns(true);
			store.Setup(x => x.PutAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((string key, byte[] bytes, string type, CancellationToken _) => _objects[key] = bytes).Returns(Task.CompletedTask);
			store.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((string key, CancellationToken _) => _objects.TryGetValue(key, out var b) ? b : null);

			var encryption = new Mock<IEncryptionService>();
			encryption.Setup(x => x.Encrypt(It.IsAny<string>())).Returns((string s) => "enc:" + s);
			encryption.Setup(x => x.Decrypt(It.IsAny<string>())).Returns((string s) => s.Substring(4));

			_dss = new DssRestClient();
			_keys = new Pkcs12SigningKeyProvider(SelfSignedPkcs12("password"), "password");
			_service = new DocumentSealingService(documents.Object, inputs.Object, _dss, _keys, store.Object, new Mock<IPdfProvider>().Object,
				encryption.Object, new Mock<IEventAggregator>().Object, new Mock<IDepartmentDataProtectionService>().Object);
		}

		[TearDown]
		public void TearDown()
		{
			if (_keys == null)
				return;
			_keys.Dispose();
			SealingConfig.SidecarBaseUrl = _baseUrl;
			SealingConfig.SidecarApiKey = _apiKey;
			SealingConfig.TsaUrl = _tsa;
			SealingConfig.SidecarTimeoutSeconds = _timeout;
		}

		private async Task<SealOutcome> SealAsync() => await _service.SealPdfAsync(new SealPdfRequest
		{
			DepartmentId = Dept,
			SubjectKind = SignatureSubjectKinds.TrainingCertificate,
			SubjectId = "ci-" + Guid.NewGuid().ToString("N"),
			Title = "CI sealing check",
			FileName = "ci-sealing-check.pdf",
			Pdf = MinimalPdf(Marker),
			ReuseExisting = false
		});

		[Test]
		public async Task A_sealed_pdf_validates_in_dss_as_a_timestamped_pades_signature()
		{
			_service.GetAvailability().Ready.Should().BeTrue("the sidecar, the test key, the store and the timestamp setting are all configured");

			var outcome = await SealAsync();

			outcome.Sealed.Should().BeTrue($"the sidecar sealed the document (reason: {outcome.Reason}; last error: {outcome.Document?.LastError})");
			outcome.Document.TimestampedOn.Should().NotBeNull("a seal without a timestamp is refused");
			SealingPolicy.LooksLikePdf(outcome.Bytes).Should().BeTrue();

			var report = await _dss.ValidateAsync(outcome.Bytes, "ci-sealing-check.pdf");
			report.Completed.Should().BeTrue(report.Error);
			report.SignaturesCount.Should().Be(1);
			var seal = report.Signatures.Single();
			seal.SignatureFormat.Should().StartWith("PAdES").And.Contain("BASELINE");
			seal.Indication.Should().NotBe("TOTAL_FAILED", "the signature over the bytes is intact (sub-indication {0})", seal.SubIndication);
			new[] { "HASH_FAILURE", "SIG_CRYPTO_FAILURE", "FORMAT_FAILURE" }.Should().NotContain(seal.SubIndication ?? string.Empty);
			seal.HasTimestamp.Should().BeTrue("B-T carries a signature timestamp from the sidecar's TSA");
			seal.SignedBy.Should().Contain("Resgrid CI Sealing");
		}

		[Test]
		public async Task A_byte_changed_inside_the_signed_range_fails_dss_validation_and_is_not_issued_by_resgrid()
		{
			var outcome = await SealAsync();
			outcome.Sealed.Should().BeTrue($"the sidecar sealed the document (reason: {outcome.Reason}; last error: {outcome.Document?.LastError})");

			var tampered = (byte[])outcome.Bytes.Clone();
			var at = IndexOf(tampered, Encoding.ASCII.GetBytes(Marker));
			at.Should().BeGreaterThan(0, "the page text is inside the signed byte range");
			tampered[at] = (byte)'r';

			var report = await _dss.ValidateAsync(tampered, "tampered.pdf");
			report.Completed.Should().BeTrue(report.Error);
			report.Signatures.Should().NotBeEmpty();
			report.Signatures.Last().Indication.Should().Be("TOTAL_FAILED");

			var verified = await _service.VerifyAsync(Dept, tampered);
			verified.IssuedByResgrid.Should().BeFalse("the hash of changed bytes matches no sealed document");
			(await _service.VerifyAsync(Dept, outcome.Bytes)).IssuedByThisDepartment.Should().BeTrue();
		}

		private static int IndexOf(byte[] haystack, byte[] needle)
		{
			for (var i = 0; i <= haystack.Length - needle.Length; i++)
			{
				var match = true;
				for (var j = 0; j < needle.Length && match; j++)
					match = haystack[i + j] == needle[j];
				if (match)
					return i;
			}
			return -1;
		}

		/// <summary>A throw-away RSA 3072 self-signed document-signing certificate (never a real key; lives for this test run).</summary>
		private static byte[] SelfSignedPkcs12(string password)
		{
			using var rsa = RSA.Create(3072);
			var request = new CertificateRequest("CN=Resgrid CI Sealing, O=Resgrid CI", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
			request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
			request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
			using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
			return certificate.Export(X509ContentType.Pkcs12, password);
		}

		/// <summary>A one-page PDF 1.7 with a correct cross-reference table (DSS parses it with PDFBox).</summary>
		public static byte[] MinimalPdf(string text)
		{
			var content = "BT /F1 18 Tf 72 720 Td (" + text + ") Tj ET";
			var objects = new[]
			{
				"<< /Type /Catalog /Pages 2 0 R >>",
				"<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
				"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
				"<< /Length " + content.Length.ToString(CultureInfo.InvariantCulture) + " >>\nstream\n" + content + "\nendstream",
				"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
			};

			var pdf = new StringBuilder("%PDF-1.7\n");
			var offsets = new List<int>();
			for (var i = 0; i < objects.Length; i++)
			{
				offsets.Add(pdf.Length);
				pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
			}

			var xref = pdf.Length;
			pdf.Append("xref\n0 ").Append(objects.Length + 1).Append('\n').Append("0000000000 65535 f \n");
			foreach (var offset in offsets)
				pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
			pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
			return Encoding.ASCII.GetBytes(pdf.ToString());
		}
	}
}
