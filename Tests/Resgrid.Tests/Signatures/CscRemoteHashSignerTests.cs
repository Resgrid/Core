using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Providers.PdfProvider.Sealing;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// The Cloud Signature Consortium API v2.0 remote hash signer (SealingConfig.CertificateSource "remote"): the token,
	/// credentials/info (chain order, key algorithm, status checks), credentials/authorize (SAD for exactly the digest, PIN as
	/// authData only for explicit authorization) and signatures/signHash request bodies, error statuses failing closed, and the
	/// registration choice: anything but "remote" with complete CSC settings keeps the not-configured signer, and "pkcs12" never
	/// touches the CSC client. The CSC service is a recording fake that signs with a test key; no real CSC service is called.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class CscRemoteHashSignerTests
	{
		private const string BaseUrl = "https://csc.test/csc/v2";
		private const string CredentialId = "resgrid-seal-qa";
		private const string Pin = "4711";

		private sealed class Call
		{
			public string Method { get; set; }
			public string Path { get; set; }
			public string Authorization { get; set; }
			public string ContentType { get; set; }
			public string Body { get; set; }
			public JObject Json => Body != null && Body.TrimStart().StartsWith("{") ? JObject.Parse(Body) : null;
		}

		/// <summary>A CSC v2 service: OAuth token, credentials/info, credentials/authorize, signatures/signHash; signs with the leaf key.</summary>
		private sealed class FakeCsc : HttpMessageHandler
		{
			public List<Call> Calls { get; } = new List<Call>();
			public List<X509Certificate2> Certificates { get; set; } = new List<X509Certificate2>();
			public JObject Auth { get; set; } = new JObject
			{
				["mode"] = "explicit",
				["expression"] = "PIN",
				["objects"] = new JArray(new JObject { ["type"] = "Password", ["id"] = "PIN", ["format"] = "N", ["label"] = "PIN" })
			};
			public Func<byte[], byte[]> Sign { get; set; }
			public Dictionary<string, (HttpStatusCode Status, string Body)> Failures { get; } = new Dictionary<string, (HttpStatusCode, string)>();
			public int TokensIssued { get; private set; }

			public IEnumerable<string> Paths => Calls.Select(c => c.Path);

			protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var call = new Call
				{
					Method = request.Method.Method,
					Path = request.RequestUri.AbsolutePath,
					Authorization = request.Headers.Authorization?.ToString(),
					ContentType = request.Content?.Headers.ContentType?.MediaType,
					Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken)
				};
				Calls.Add(call);

				var method = call.Path.Substring(call.Path.IndexOf("/csc/v2/", StringComparison.Ordinal) + "/csc/v2/".Length);
				if (Failures.TryGetValue(method, out var failure))
					return new HttpResponseMessage(failure.Status) { Content = new StringContent(failure.Body ?? string.Empty, Encoding.UTF8, "application/json") };

				switch (method)
				{
					case "oauth2/token":
						TokensIssued++;
						return Json(new JObject { ["access_token"] = "tok-" + TokensIssued, ["token_type"] = "Bearer", ["expires_in"] = 3600 });
					case "credentials/info":
						return Json(new JObject
						{
							["description"] = "Resgrid document seal (QA)",
							["key"] = new JObject { ["status"] = "enabled", ["algo"] = new JArray("1.2.840.113549.1.1.1", "1.2.840.10045.2.1"), ["len"] = 2048 },
							["cert"] = new JObject
							{
								["status"] = "valid",
								["certificates"] = new JArray(Certificates.Select(c => (object)Convert.ToBase64String(c.RawData)).ToArray())
							},
							["auth"] = Auth,
							["SCAL"] = "1",
							["multisign"] = 1
						});
					case "credentials/authorize":
						return Json(new JObject { ["SAD"] = "sad-" + Calls.Count(c => c.Path.EndsWith("/credentials/authorize")), ["expiresIn"] = 300 });
					case "signatures/signHash":
						var hash = Convert.FromBase64String((string)call.Json["hashes"][0]);
						return Json(new JObject { ["signatures"] = new JArray(Convert.ToBase64String(Sign(hash))) });
					default:
						return new HttpResponseMessage(HttpStatusCode.NotFound);
				}
			}

			private static HttpResponseMessage Json(JObject body) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json") };
		}

		private static X509Certificate2 _root, _intermediate, _leaf, _ecLeaf, _otherLeaf;

		private readonly Dictionary<string, object> _saved = new Dictionary<string, object>();

		private static readonly string[] Fields =
		{
			nameof(SealingConfig.CertificateSource), nameof(SealingConfig.CscBaseUrl), nameof(SealingConfig.CscTokenUrl), nameof(SealingConfig.CscClientId),
			nameof(SealingConfig.CscClientSecret), nameof(SealingConfig.CscTokenScope), nameof(SealingConfig.CscBearerToken), nameof(SealingConfig.CscCredentialId),
			nameof(SealingConfig.CscCredentialPin), nameof(SealingConfig.CscTimeoutSeconds), nameof(SealingConfig.Pkcs12Base64), nameof(SealingConfig.Pkcs12Path),
			nameof(SealingConfig.Pkcs12Password)
		};

		[OneTimeSetUp]
		public void CreateTestPki()
		{
			var notBefore = DateTimeOffset.UtcNow.AddDays(-1);

			using var rootKey = RSA.Create(2048);
			var rootRequest = new CertificateRequest("CN=Test Root CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
			_root = rootRequest.CreateSelfSigned(notBefore, notBefore.AddDays(365));

			using var intermediateKey = RSA.Create(2048);
			var intermediateRequest = new CertificateRequest("CN=Test Document Seal Issuing CA", intermediateKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			intermediateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
			using (var intermediatePublic = intermediateRequest.Create(_root, notBefore, notBefore.AddDays(300), new byte[] { 1, 2, 3, 4 }))
				_intermediate = intermediatePublic.CopyWithPrivateKey(intermediateKey);

			using var leafKey = RSA.Create(2048);
			var leafRequest = new CertificateRequest("CN=Resgrid Document Seal (Test), O=Resgrid", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
			using (var leafPublic = leafRequest.Create(_intermediate, notBefore, notBefore.AddDays(200), new byte[] { 5, 6, 7, 8 }))
				_leaf = leafPublic.CopyWithPrivateKey(leafKey);

			using var ecKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
			_ecLeaf = new CertificateRequest("CN=Resgrid Document Seal EC (Test)", ecKey, HashAlgorithmName.SHA256).CreateSelfSigned(notBefore, notBefore.AddDays(200));

			using var otherKey = RSA.Create(2048);
			_otherLeaf = new CertificateRequest("CN=Some Other Key", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(notBefore, notBefore.AddDays(200));
		}

		[OneTimeTearDown]
		public void DisposeTestPki()
		{
			foreach (var c in new[] { _root, _intermediate, _leaf, _ecLeaf, _otherLeaf })
				c?.Dispose();
		}

		[SetUp]
		public void SetUp()
		{
			foreach (var name in Fields)
				_saved[name] = typeof(SealingConfig).GetField(name).GetValue(null);

			SealingConfig.CertificateSource = "remote";
			SealingConfig.CscBaseUrl = BaseUrl + "/";
			SealingConfig.CscTokenUrl = "";
			SealingConfig.CscClientId = "resgrid-qa";
			SealingConfig.CscClientSecret = "client-secret-value";
			SealingConfig.CscTokenScope = "";
			SealingConfig.CscBearerToken = "";
			SealingConfig.CscCredentialId = CredentialId;
			SealingConfig.CscCredentialPin = Pin;
			SealingConfig.CscTimeoutSeconds = 30;
		}

		[TearDown]
		public void TearDown()
		{
			foreach (var name in Fields)
				typeof(SealingConfig).GetField(name).SetValue(null, _saved[name]);
		}

		private static FakeCsc RsaService() => new FakeCsc
		{
			Certificates = { _leaf, _intermediate, _root },
			Sign = hash => { using var key = _leaf.GetRSAPrivateKey(); return key.SignHash(hash, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); }
		};

		private static Dictionary<string, string> Form(string body) => body.Split('&')
			.Select(p => p.Split('='))
			.ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));

		#region The signing flow

		[Test]
		public async Task A_digest_is_sealed_through_token_info_authorize_and_signHash()
		{
			var csc = RsaService();
			var signer = new CscRemoteHashSigner(new HttpClient(csc));
			var key = ConfiguredSigningKeyProvider.Select("remote", signer);
			var digest = SHA256.HashData(Encoding.UTF8.GetBytes("DSS data to sign"));

			var certificate = await key.GetCertificateAsync();
			var signature = await key.SignDigestAsync(digest);

			key.IsConfigured.Should().BeTrue();
			csc.Paths.Should().Equal("/csc/v2/oauth2/token", "/csc/v2/credentials/info", "/csc/v2/credentials/authorize", "/csc/v2/signatures/signHash");
			csc.Calls.Should().OnlyContain(c => c.Method == "POST");

			var token = csc.Calls[0];
			token.ContentType.Should().Be("application/x-www-form-urlencoded");
			token.Authorization.Should().BeNull();
			Form(token.Body).Should().BeEquivalentTo(new Dictionary<string, string>
			{
				["grant_type"] = "client_credentials",
				["client_id"] = "resgrid-qa",
				["client_secret"] = "client-secret-value"
			});

			csc.Calls.Skip(1).Should().OnlyContain(c => c.Authorization == "Bearer tok-1" && c.ContentType == "application/json");

			var info = csc.Calls[1].Json;
			((string)info["credentialID"]).Should().Be(CredentialId);
			((string)info["certificates"]).Should().Be("chain");
			((bool)info["certInfo"]).Should().BeTrue();
			((bool)info["authInfo"]).Should().BeTrue();

			var authorize = csc.Calls[2].Json;
			((string)authorize["credentialID"]).Should().Be(CredentialId);
			((int)authorize["numSignatures"]).Should().Be(1);
			authorize["hashes"].Values<string>().Should().Equal(Convert.ToBase64String(digest));
			((string)authorize["hashAlgorithmOID"]).Should().Be("2.16.840.1.101.3.4.2.1");
			JToken.DeepEquals(authorize["authData"], new JArray(new JObject { ["id"] = "PIN", ["value"] = Pin })).Should().BeTrue(authorize.ToString());

			var signHash = csc.Calls[3].Json;
			((string)signHash["credentialID"]).Should().Be(CredentialId);
			((string)signHash["SAD"]).Should().Be("sad-1");
			signHash["hashes"].Values<string>().Should().Equal(Convert.ToBase64String(digest));
			((string)signHash["hashAlgorithmOID"]).Should().Be("2.16.840.1.101.3.4.2.1");
			((string)signHash["signAlgo"]).Should().Be("1.2.840.113549.1.1.11", "RSA PKCS#1 v1.5 with SHA-256 is DSS's RSA_SHA256");
			signHash.ContainsKey("PIN").Should().BeFalse();
			signHash.ContainsKey("authData").Should().BeFalse("the PIN goes to credentials/authorize only");

			certificate.KeyAlgorithm.Should().Be("RSA");
			certificate.Certificate.Should().Equal(_leaf.RawData);
			certificate.Thumbprint.Should().Be(Convert.ToHexString(SHA256.HashData(_leaf.RawData)).ToLowerInvariant());
			_leaf.GetRSAPublicKey().VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).Should().BeTrue();
		}

		[Test]
		public async Task The_token_and_credential_are_reused_but_every_seal_gets_its_own_SAD()
		{
			var csc = RsaService();
			var signer = new CscRemoteHashSigner(new HttpClient(csc));

			await signer.SignHashAsync(SHA256.HashData(new byte[] { 1 }), "RSA");
			await signer.SignHashAsync(SHA256.HashData(new byte[] { 2 }), "RSA");

			csc.Paths.Should().Equal("/csc/v2/oauth2/token", "/csc/v2/credentials/info",
				"/csc/v2/credentials/authorize", "/csc/v2/signatures/signHash",
				"/csc/v2/credentials/authorize", "/csc/v2/signatures/signHash");
			((string)csc.Calls[5].Json["SAD"]).Should().Be("sad-2");
			((string)csc.Calls[5].Json["hashes"][0]).Should().Be(Convert.ToBase64String(SHA256.HashData(new byte[] { 2 })));
		}

		[Test]
		public async Task A_configured_token_url_and_scope_are_used()
		{
			SealingConfig.CscTokenUrl = BaseUrl + "/oauth2/token?realm=seal";
			SealingConfig.CscTokenScope = "service";
			var csc = RsaService();

			await new CscRemoteHashSigner(new HttpClient(csc)).GetCertificateAsync();

			csc.Calls[0].Path.Should().Be("/csc/v2/oauth2/token");
			Form(csc.Calls[0].Body)["scope"].Should().Be("service");
		}

		[Test]
		public async Task A_static_bearer_token_skips_the_token_request_and_implicit_authorization_sends_no_pin()
		{
			SealingConfig.CscClientId = "";
			SealingConfig.CscClientSecret = "";
			SealingConfig.CscBearerToken = "static-abc";
			var csc = RsaService();
			csc.Auth = new JObject { ["mode"] = "implicit" };

			await new CscRemoteHashSigner(new HttpClient(csc)).SignHashAsync(new byte[32], "RSA");

			csc.Paths.Should().Equal("/csc/v2/credentials/info", "/csc/v2/credentials/authorize", "/csc/v2/signatures/signHash");
			csc.Calls.Should().OnlyContain(c => c.Authorization == "Bearer static-abc");
			var authorize = csc.Calls[1].Json;
			authorize.ContainsKey("authData").Should().BeFalse();
			authorize.ContainsKey("PIN").Should().BeFalse();
			csc.Calls.Should().NotContain(c => c.Body.Contains(Pin));
		}

		[Test]
		public async Task An_ecdsa_credential_signs_with_ecdsa_sha256_and_a_raw_r_s_value_comes_back_as_der()
		{
			byte[] raw = null;
			var csc = new FakeCsc
			{
				Certificates = { _ecLeaf },
				Sign = hash => { using var key = _ecLeaf.GetECDsaPrivateKey(); return raw = key.SignHash(hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation); }
			};
			var signer = new CscRemoteHashSigner(new HttpClient(csc));
			var digest = SHA256.HashData(Encoding.UTF8.GetBytes("ec data"));

			var certificate = await signer.GetCertificateAsync();
			var signature = await signer.SignHashAsync(digest, certificate.KeyAlgorithm);

			certificate.KeyAlgorithm.Should().Be("ECDSA");
			certificate.Chain.Should().BeEmpty();
			((string)csc.Calls.Last().Json["signAlgo"]).Should().Be("1.2.840.10045.4.3.2");
			raw.Should().HaveCount(64);
			signature.Should().NotEqual(raw);
			signature[0].Should().Be(0x30, "a DER SEQUENCE, as the key provider contract and DSS expect");
			using var publicKey = _ecLeaf.GetECDsaPublicKey();
			publicKey.VerifyHash(digest, signature, DSASignatureFormat.Rfc3279DerSequence).Should().BeTrue();
		}

		[Test]
		public async Task A_der_ecdsa_value_is_returned_unchanged()
		{
			byte[] der = null;
			var csc = new FakeCsc
			{
				Certificates = { _ecLeaf },
				Sign = hash => { using var key = _ecLeaf.GetECDsaPrivateKey(); return der = key.SignHash(hash, DSASignatureFormat.Rfc3279DerSequence); }
			};

			var signature = await new CscRemoteHashSigner(new HttpClient(csc)).SignHashAsync(new byte[32], "ECDSA");

			signature.Should().Equal(der);
		}

		#endregion

		#region credentials/info

		[TestCase(new[] { 0, 1, 2 }, TestName = "Chain_order_leaf_intermediate_root")]
		[TestCase(new[] { 2, 0, 1 }, TestName = "Chain_order_root_leaf_intermediate")]
		[TestCase(new[] { 1, 2, 0 }, TestName = "Chain_order_intermediate_root_leaf")]
		public void The_chain_is_returned_issuer_first_whatever_order_the_service_used(int[] order)
		{
			var all = new[] { _leaf, _intermediate, _root };
			var info = new JObject
			{
				["key"] = new JObject { ["status"] = "enabled", ["algo"] = new JArray("1.2.840.113549.1.1.1") },
				["cert"] = new JObject { ["status"] = "valid", ["certificates"] = new JArray(order.Select(i => (object)Convert.ToBase64String(all[i].RawData)).ToArray()) },
				["auth"] = new JObject { ["mode"] = "implicit" }
			};

			var credential = CscRemoteHashSigner.ParseCredentialInfo(info);

			credential.Certificate.Should().Equal(_leaf.RawData);
			credential.Chain.Should().HaveCount(2);
			credential.Chain[0].Should().Equal(_intermediate.RawData);
			credential.Chain[1].Should().Equal(_root.RawData);
			credential.KeyAlgorithm.Should().Be("RSA");
			credential.AuthMode.Should().Be("implicit");
		}

		[Test]
		public void Credential_info_auth_is_read_from_the_v2_object_and_the_v1_fields()
		{
			var v2 = CscRemoteHashSigner.ParseCredentialInfo(new JObject
			{
				["cert"] = new JObject { ["certificates"] = new JArray(Convert.ToBase64String(_leaf.RawData)) },
				["auth"] = new JObject { ["mode"] = "explicit", ["expression"] = "PIN AND OTP", ["objects"] = new JArray(new JObject { ["type"] = "Password", ["id"] = "PIN" }, new JObject { ["type"] = "Otp", ["id"] = "OTP" }) }
			});
			v2.AuthMode.Should().Be("explicit");
			v2.AuthExpression.Should().Be("PIN AND OTP");
			v2.AuthObjects.Select(o => o.Type).Should().Equal("Password", "Otp");

			var v1 = CscRemoteHashSigner.ParseCredentialInfo(new JObject
			{
				["cert"] = new JObject { ["certificates"] = new JArray(Convert.ToBase64String(_leaf.RawData)) },
				["authMode"] = "explicit",
				["PIN"] = new JObject { ["presence"] = "true" },
				["OTP"] = new JObject { ["presence"] = "false" }
			});
			v1.AuthMode.Should().Be("explicit");
			v1.LegacyPinRequired.Should().BeTrue();
			v1.LegacyOtpRequired.Should().BeFalse();
			CscRemoteHashSigner.BuildAuthorizeBody(v1, "aGFzaA==")["PIN"].ToString().Should().Be(Pin);
		}

		[TestCase("{ 'key': { 'status': 'disabled' }, 'cert': { 'status': 'valid', 'certificates': [ '#LEAF#' ] } }", "sealing_remote_signer_key_disabled")]
		[TestCase("{ 'key': { 'status': 'enabled' }, 'cert': { 'status': 'revoked', 'certificates': [ '#LEAF#' ] } }", "sealing_remote_signer_certificate_revoked")]
		[TestCase("{ 'key': { 'status': 'enabled' }, 'cert': { 'status': 'expired', 'certificates': [ '#LEAF#' ] } }", "sealing_remote_signer_certificate_expired")]
		[TestCase("{ 'key': { 'status': 'enabled' }, 'cert': { 'status': 'valid', 'certificates': [ ] } }", "sealing_remote_signer_no_certificate")]
		[TestCase("{ 'key': { 'status': 'enabled', 'algo': [ '1.2.840.113549.1.1.10' ] }, 'cert': { 'certificates': [ '#LEAF#' ] } }", "sealing_remote_signer_algorithm_unsupported")]
		public void An_unusable_credential_is_refused(string json, string error)
		{
			var info = JObject.Parse(json.Replace("#LEAF#", Convert.ToBase64String(_leaf.RawData)));

			FluentActions.Invoking(() => CscRemoteHashSigner.ParseCredentialInfo(info)).Should().Throw<InvalidOperationException>().WithMessage(error);
		}

		#endregion

		#region Authorization

		[Test]
		public void An_explicit_credential_needs_the_configured_pin()
		{
			SealingConfig.CscCredentialPin = "";
			var credential = new CscCredentialInfo { AuthMode = "explicit", AuthObjects = { new CscAuthObject { Type = "Password", Id = "PIN" } } };

			FluentActions.Invoking(() => CscRemoteHashSigner.BuildAuthorizeBody(credential, "aGFzaA==")).Should().Throw<InvalidOperationException>().WithMessage("sealing_remote_signer_pin_not_configured");
		}

		[Test]
		public void A_password_object_id_from_the_service_is_used_and_pin_or_otp_sends_only_the_pin()
		{
			var credential = new CscCredentialInfo
			{
				AuthMode = "explicit",
				AuthExpression = "PIN OR OTP",
				AuthObjects = { new CscAuthObject { Type = "Password", Id = "seal-pin" }, new CscAuthObject { Type = "Otp", Id = "OTP" } }
			};

			var body = CscRemoteHashSigner.BuildAuthorizeBody(credential, "aGFzaA==");

			JToken.DeepEquals(body["authData"], new JArray(new JObject { ["id"] = "seal-pin", ["value"] = Pin })).Should().BeTrue(body.ToString());
		}

		[TestCase("explicit", "PIN AND OTP", "sealing_remote_signer_otp_unsupported")]
		[TestCase("oauth2code", null, "sealing_remote_signer_oauth2code_unsupported")]
		public async Task A_credential_that_cannot_be_authorized_unattended_is_refused_before_anything_is_signed(string mode, string expression, string error)
		{
			var csc = RsaService();
			csc.Auth = new JObject
			{
				["mode"] = mode,
				["expression"] = expression,
				["objects"] = mode == "explicit" ? new JArray(new JObject { ["type"] = "Password", ["id"] = "PIN" }, new JObject { ["type"] = "Otp", ["id"] = "OTP" }) : new JArray()
			};
			var signer = new CscRemoteHashSigner(new HttpClient(csc));

			await FluentActions.Awaiting(() => signer.SignHashAsync(new byte[32], "RSA")).Should().ThrowAsync<InvalidOperationException>().WithMessage(error);

			csc.Paths.Should().NotContain(p => p.EndsWith("/credentials/authorize") || p.EndsWith("/signatures/signHash"));
		}

		#endregion

		#region Failures stay pending

		[TestCase("oauth2/token", HttpStatusCode.Unauthorized, "{\"error\":\"invalid_client\",\"error_description\":\"bad secret client-secret-value\"}", "sealing_remote_signer_http_401_invalid_client")]
		[TestCase("credentials/info", HttpStatusCode.InternalServerError, "", "sealing_remote_signer_http_500")]
		[TestCase("credentials/authorize", HttpStatusCode.BadRequest, "{\"error\":\"invalid_request\",\"error_description\":\"Invalid PIN 4711\"}", "sealing_remote_signer_http_400_invalid_request")]
		[TestCase("signatures/signHash", HttpStatusCode.ServiceUnavailable, "<html>down</html>", "sealing_remote_signer_http_503")]
		public async Task An_error_status_throws_with_the_status_and_error_code_but_nothing_secret(string method, HttpStatusCode status, string body, string error)
		{
			var csc = RsaService();
			csc.Failures[method] = (status, body);
			var key = ConfiguredSigningKeyProvider.Select("remote", new CscRemoteHashSigner(new HttpClient(csc)));

			var thrown = await FluentActions.Awaiting(async () =>
			{
				await key.GetCertificateAsync();
				await key.SignDigestAsync(new byte[32]);
			}).Should().ThrowAsync<InvalidOperationException>();

			thrown.Which.Message.Should().Be(error);
			thrown.Which.Message.Should().NotContain(Pin).And.NotContain("client-secret-value");
		}

		[Test]
		public async Task A_401_drops_the_cached_token_so_the_retry_asks_for_a_new_one()
		{
			var csc = RsaService();
			csc.Failures["signatures/signHash"] = (HttpStatusCode.Unauthorized, "{\"error\":\"invalid_token\"}");
			var signer = new CscRemoteHashSigner(new HttpClient(csc));

			await FluentActions.Awaiting(() => signer.SignHashAsync(new byte[32], "RSA")).Should().ThrowAsync<InvalidOperationException>().WithMessage("sealing_remote_signer_http_401_invalid_token");
			csc.Failures.Clear();
			await signer.SignHashAsync(new byte[32], "RSA");

			csc.TokensIssued.Should().Be(2);
			csc.Calls.Last().Authorization.Should().Be("Bearer tok-2");
		}

		[Test]
		public async Task A_signature_that_does_not_match_the_credential_certificate_is_refused()
		{
			var csc = RsaService();
			csc.Sign = hash => { using var key = _otherLeaf.GetRSAPrivateKey(); return key.SignHash(hash, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1); };

			await FluentActions.Awaiting(() => new CscRemoteHashSigner(new HttpClient(csc)).SignHashAsync(new byte[32], "RSA"))
				.Should().ThrowAsync<InvalidOperationException>().WithMessage("sealing_remote_signer_signature_mismatch");
		}

		[Test]
		public async Task A_key_algorithm_other_than_the_credential_one_or_a_non_sha256_digest_is_refused()
		{
			var signer = new CscRemoteHashSigner(new HttpClient(RsaService()));

			await FluentActions.Awaiting(() => signer.SignHashAsync(new byte[32], "ECDSA")).Should().ThrowAsync<InvalidOperationException>().WithMessage("sealing_remote_signer_algorithm_mismatch");
			await FluentActions.Awaiting(() => signer.SignHashAsync(new byte[20], "RSA")).Should().ThrowAsync<ArgumentException>();
		}

		#endregion

		#region Registration choice

		[Test]
		public void Only_remote_with_complete_csc_settings_selects_the_csc_client()
		{
			CscRemoteHashSigner.Select("remote").Should().BeOfType<CscRemoteHashSigner>().Which.IsConfigured.Should().BeTrue();
			CscRemoteHashSigner.Select(" Remote ").Should().BeOfType<CscRemoteHashSigner>();
			CscRemoteHashSigner.Select("pkcs12").Should().BeOfType<NotConfiguredRemoteHashSigner>();
			CscRemoteHashSigner.Select("").Should().BeOfType<NotConfiguredRemoteHashSigner>();
			CscRemoteHashSigner.Select(null).Should().BeOfType<NotConfiguredRemoteHashSigner>();

			SealingConfig.CscClientSecret = "";
			CscRemoteHashSigner.Select("remote").Should().BeOfType<NotConfiguredRemoteHashSigner>("client credentials need the secret");

			SealingConfig.CscClientId = "";
			SealingConfig.CscBearerToken = "static-abc";
			CscRemoteHashSigner.Select("remote").Should().BeOfType<CscRemoteHashSigner>("a static bearer token is the alternative");

			SealingConfig.CscCredentialId = "";
			CscRemoteHashSigner.Select("remote").Should().BeOfType<NotConfiguredRemoteHashSigner>();

			SealingConfig.CscCredentialId = CredentialId;
			SealingConfig.CscBaseUrl = " ";
			CscRemoteHashSigner.Select("remote").Should().BeOfType<NotConfiguredRemoteHashSigner>();

			SealingConfig.CertificateSource = "remote";
			CscRemoteHashSigner.FromConfig().Should().BeOfType<NotConfiguredRemoteHashSigner>();
		}

		[Test]
		public async Task Remote_without_csc_settings_fails_closed_and_calls_nothing()
		{
			SealingConfig.CscBaseUrl = "";
			var csc = RsaService();
			var signer = new CscRemoteHashSigner(new HttpClient(csc));
			var key = ConfiguredSigningKeyProvider.Select("remote", CscRemoteHashSigner.FromConfig());

			key.IsConfigured.Should().BeFalse();
			await FluentActions.Awaiting(() => key.SignDigestAsync(new byte[32])).Should().ThrowAsync<InvalidOperationException>();
			signer.IsConfigured.Should().BeFalse();
			await FluentActions.Awaiting(() => signer.SignHashAsync(new byte[32], "RSA")).Should().ThrowAsync<InvalidOperationException>().WithMessage("sealing_remote_signer_not_configured");
			csc.Calls.Should().BeEmpty();
		}

		[Test]
		public async Task Pkcs12_never_touches_the_csc_client_even_when_csc_is_configured()
		{
			using var rsa = RSA.Create(2048);
			using (var self = new CertificateRequest("CN=Resgrid Sealing PKCS12 Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)))
				SealingConfig.Pkcs12Base64 = Convert.ToBase64String(self.Export(X509ContentType.Pkcs12, "pw"));
			SealingConfig.Pkcs12Path = "";
			SealingConfig.Pkcs12Password = "pw";
			SealingConfig.CertificateSource = "pkcs12";
			var csc = RsaService();
			var digest = SHA256.HashData(Encoding.UTF8.GetBytes("pkcs12 data"));

			var selected = ConfiguredSigningKeyProvider.Select("pkcs12", new CscRemoteHashSigner(new HttpClient(csc)));
			var configured = new ConfiguredSigningKeyProvider(new CscRemoteHashSigner(new HttpClient(csc)));
			var strict = new Mock<IRemoteHashSigner>(MockBehavior.Strict);
			var withMock = new ConfiguredSigningKeyProvider(strict.Object);

			foreach (var key in new[] { selected, configured, withMock })
			{
				key.IsConfigured.Should().BeTrue();
				var certificate = await key.GetCertificateAsync();
				var signature = await key.SignDigestAsync(digest);
				using var leaf = X509CertificateLoader.LoadCertificate(certificate.Certificate);
				leaf.GetRSAPublicKey().VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).Should().BeTrue();
			}

			csc.Calls.Should().BeEmpty("the PKCS#12 key signs locally; the CSC service is never called");
			strict.VerifyNoOtherCalls();
			CscRemoteHashSigner.FromConfig().Should().BeOfType<NotConfiguredRemoteHashSigner>("pkcs12 never constructs the CSC client");
		}

		#endregion
	}
}
