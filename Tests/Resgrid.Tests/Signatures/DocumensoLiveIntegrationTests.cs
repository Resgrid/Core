using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.Providers;
using Resgrid.Providers.PdfProvider.ESign;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// e-Signature S2 (protocols-training-knowledge-plan §22.3): the Documenso adapter against a real Documenso instance (a QA or dev team,
	/// never production). It checks the team token, creates and distributes an envelope with no Documenso mail, reads it back, builds the
	/// embed URL and deletes the envelope. Completing a signature needs a person in the embed, so it is not part of this check; the
	/// webhook path is covered by the unit tests. Skipped unless RESGRID_DOCUMENSO_URL and RESGRID_DOCUMENSO_TOKEN are set (the team API token
	/// of a throw-away team). Run it by hand after a Documenso upgrade (runbook esign-documenso-bringup-2026-12).
	/// </summary>
	[TestFixture, NonParallelizable, Category("DocumensoLive")]
	public class DocumensoLiveIntegrationTests
	{
		private const string UrlVariable = "RESGRID_DOCUMENSO_URL";
		private const string TokenVariable = "RESGRID_DOCUMENSO_TOKEN";

		private string _baseUrl;
		private string _publicUrl;
		private string _token;

		[SetUp]
		public void SetUp()
		{
			var url = Environment.GetEnvironmentVariable(UrlVariable);
			_token = Environment.GetEnvironmentVariable(TokenVariable);
			if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(_token))
				Assert.Ignore($"{UrlVariable} and {TokenVariable} are not set; the live Documenso check runs by hand against a QA team.");

			_baseUrl = ESignConfig.DocumensoBaseUrl;
			_publicUrl = ESignConfig.DocumensoPublicUrl;
			ESignConfig.DocumensoBaseUrl = url.Trim();
			ESignConfig.DocumensoPublicUrl = string.Empty;
		}

		[TearDown]
		public void TearDown()
		{
			if (_baseUrl == null)
				return;
			ESignConfig.DocumensoBaseUrl = _baseUrl;
			ESignConfig.DocumensoPublicUrl = _publicUrl;
		}

		[Test]
		public async Task The_team_token_is_accepted_and_a_wrong_token_is_refused()
		{
			var provider = new DocumensoESignProvider(new HttpClient());

			(await provider.CheckTokenAsync(_token)).Should().BeTrue();
			(await provider.CheckTokenAsync("api_resgrid_ci_not_a_token")).Should().BeFalse();
		}

		[Test]
		public async Task An_envelope_is_created_without_mail_read_back_embedded_and_deleted()
		{
			var provider = new DocumensoESignProvider(new HttpClient());
			var reference = "ci" + Guid.NewGuid().ToString("N").Substring(0, 8);
			ESignEnvelope envelope = null;
			try
			{
				envelope = await provider.CreateEnvelopeAsync(_token, new ESignEnvelopeRequest
				{
					Title = "Resgrid CI check " + reference,
					ExternalId = "resgrid:0:" + reference,
					Pdf = SealingDssIntegrationTests.MinimalPdf("Resgrid Documenso check " + reference),
					FileName = "ci-check.pdf",
					Ordered = true,
					Recipients =
					{
						// No e-mail: the adapter gives each signer a placeholder address on the .invalid domain, so nothing is ever delivered.
						new ESignRecipient { Reference = reference + "-1", Name = "CI Signer One", SigningOrder = 1 },
						new ESignRecipient { Reference = reference + "-2", Name = "CI Signer Two", SigningOrder = 2 }
					}
				});

				envelope.EnvelopeId.Should().NotBeNullOrWhiteSpace();
				envelope.Status.Should().Be("PENDING");
				envelope.Recipients.Should().HaveCount(2);
				envelope.Recipients.Should().OnlyContain(r => !string.IsNullOrWhiteSpace(r.SigningToken) && !r.Signed);
				envelope.Recipients.Select(r => r.Reference).Should().BeEquivalentTo(reference + "-1", reference + "-2");
				envelope.Recipients.Should().OnlyContain(r => r.Email.EndsWith("@" + ESignConfig.PlaceholderEmailDomain, StringComparison.OrdinalIgnoreCase));

				var read = await provider.GetEnvelopeAsync(_token, envelope.EnvelopeId);
				read.Should().NotBeNull();
				read.EnvelopeId.Should().Be(envelope.EnvelopeId);
				read.Completed.Should().BeFalse();

				var token = envelope.Recipients.OrderBy(r => r.SigningOrder).First().SigningToken;
				var embed = provider.BuildEmbedUrl(token, "CI Signer One");
				embed.Should().Contain("/embed/sign/" + Uri.EscapeDataString(token) + "#");
			}
			finally
			{
				if (!string.IsNullOrWhiteSpace(envelope?.EnvelopeId))
					(await provider.DeleteEnvelopeAsync(_token, envelope.EnvelopeId)).Should().BeTrue("the check leaves nothing behind on the team");
			}
		}
	}
}
