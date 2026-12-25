using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;

namespace Resgrid.Providers.PdfProvider.Sealing
{
	/// <summary>
	/// A Cloud Signature Consortium API v2.0 client: the remote hash signer used when SealingConfig.CertificateSource is "remote"
	/// and the SealingConfig.Csc* settings are set. Resgrid's hosted clusters seal with a PKCS#12 seal certificate from the Resgrid
	/// CA (decision 2026-12-07), so this is the option for a self-hoster or a later move to a remote signing service. The flow:
	/// an OAuth 2.0 access token (client credentials at {base}/oauth2/token, or a static bearer token), credentials/info once per
	/// process (certificate chain and key), then for every seal credentials/authorize (the SAD for exactly this hash, with the
	/// credential PIN as authData when the credential uses explicit authorization) and signatures/signHash. Only the SHA-256
	/// digest leaves Resgrid; the SAD is used once and never stored. Every failure throws, so the document stays "sealing
	/// pending" and worker 90 retries; there is no fallback to another key.
	/// </summary>
	public sealed class CscRemoteHashSigner : IRemoteHashSigner
	{
		/// <summary>id-sha256, the hash algorithm of every digest sent.</summary>
		public const string Sha256Oid = "2.16.840.1.101.3.4.2.1";

		/// <summary>sha256WithRSAEncryption (RSA PKCS#1 v1.5 with SHA-256), what DSS's "RSA_SHA256" signature value is.</summary>
		public const string RsaSha256Oid = "1.2.840.113549.1.1.11";

		/// <summary>ecdsa-with-SHA256, what DSS's "ECDSA_SHA256" signature value is.</summary>
		public const string EcdsaSha256Oid = "1.2.840.10045.4.3.2";

		/// <summary>RSASSA-PSS: not used (DSS's RSA_SHA256 is PKCS#1 v1.5); a key restricted to PSS is refused.</summary>
		public const string RsaPssOid = "1.2.840.113549.1.1.10";

		private const string SealDescription = "Resgrid document seal";

		private static readonly HttpClient SharedClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
		private static readonly Regex ErrorCode = new Regex("^[A-Za-z0-9_.-]{1,64}$", RegexOptions.CultureInvariant);

		private readonly HttpClient _http;
		private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
		private readonly SemaphoreSlim _credentialLock = new SemaphoreSlim(1, 1);
		private string _accessToken;
		private DateTime _accessTokenExpiresUtc;
		private CscCredentialInfo _credential;

		public CscRemoteHashSigner() : this(SharedClient) { }

		/// <summary>Test seam: a client over a mocked handler.</summary>
		public CscRemoteHashSigner(HttpClient http)
		{
			_http = http ?? SharedClient;
		}

		/// <summary>The CSC settings are complete: base URL, credential id, and client credentials or a bearer token.</summary>
		public static bool IsCscConfigured =>
			!string.IsNullOrWhiteSpace(SealingConfig.CscBaseUrl)
			&& !string.IsNullOrWhiteSpace(SealingConfig.CscCredentialId)
			&& ((!string.IsNullOrWhiteSpace(SealingConfig.CscClientId) && !string.IsNullOrWhiteSpace(SealingConfig.CscClientSecret))
				|| !string.IsNullOrWhiteSpace(SealingConfig.CscBearerToken));

		/// <summary>
		/// The remote hash signer for a certificate source: the CSC client only when the source is "remote" and the CSC settings are
		/// complete; anything else gets the not-configured signer (fail closed). "pkcs12" never constructs the CSC client.
		/// </summary>
		public static IRemoteHashSigner Select(string certificateSource)
		{
			if (string.Equals((certificateSource ?? string.Empty).Trim(), "remote", StringComparison.OrdinalIgnoreCase) && IsCscConfigured)
				return new CscRemoteHashSigner();

			return new NotConfiguredRemoteHashSigner();
		}

		/// <summary>The registration choice (PdfProviderModule): <see cref="Select"/> with SealingConfig.CertificateSource.</summary>
		public static IRemoteHashSigner FromConfig() => Select(SealingConfig.CertificateSource);

		public bool IsConfigured => IsCscConfigured;

		public async Task<SigningCertificateInfo> GetCertificateAsync(CancellationToken cancellationToken = default)
		{
			var credential = await GetCredentialAsync(cancellationToken);
			return new SigningCertificateInfo
			{
				Certificate = credential.Certificate,
				Chain = credential.Chain.ToList(),
				Thumbprint = Convert.ToHexString(SHA256.HashData(credential.Certificate)).ToLowerInvariant(),
				KeyAlgorithm = credential.KeyAlgorithm
			};
		}

		public async Task<byte[]> SignHashAsync(byte[] sha256Digest, string keyAlgorithm, CancellationToken cancellationToken = default)
		{
			if (sha256Digest == null || sha256Digest.Length != 32)
				throw new ArgumentException("A SHA-256 digest is required.", nameof(sha256Digest));

			var credential = await GetCredentialAsync(cancellationToken);
			if (!string.IsNullOrWhiteSpace(keyAlgorithm) && !string.Equals(keyAlgorithm, credential.KeyAlgorithm, StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("sealing_remote_signer_algorithm_mismatch");

			var hash = Convert.ToBase64String(sha256Digest);
			var sad = await AuthorizeAsync(credential, hash, cancellationToken);

			var response = await PostAsync("signatures/signHash", new JObject
			{
				["credentialID"] = SealingConfig.CscCredentialId.Trim(),
				["SAD"] = sad,
				["hashes"] = new JArray(hash),
				["hashAlgorithmOID"] = Sha256Oid,
				["signAlgo"] = SignAlgorithmFor(credential.KeyAlgorithm)
			}, cancellationToken);

			var signatures = response?["signatures"] as JArray;
			if (signatures == null || signatures.Count != 1)
				throw new InvalidOperationException("sealing_remote_signer_bad_response");

			return CheckSignature(credential, sha256Digest, Base64(signatures[0]) ?? throw new InvalidOperationException("sealing_remote_signer_bad_response"));
		}

		/// <summary>The CSC signAlgo for the key: sha256WithRSAEncryption or ecdsa-with-SHA256.</summary>
		public static string SignAlgorithmFor(string keyAlgorithm) =>
			string.Equals(keyAlgorithm, "ECDSA", StringComparison.OrdinalIgnoreCase) ? EcdsaSha256Oid
			: string.Equals(keyAlgorithm, "RSA", StringComparison.OrdinalIgnoreCase) ? RsaSha256Oid
			: throw new InvalidOperationException("sealing_remote_signer_algorithm_unsupported");

		/// <summary>
		/// Reads a credentials/info response (CSC v2 "auth" object, or the v1 authMode / PIN / OTP fields some services still send).
		/// The certificates come end entity first by the specification; the end entity is still found by issuer links, so the chain
		/// is returned issuer first whatever order the service used. A disabled key, a certificate that is not "valid", no
		/// certificate, or an RSA key restricted to PSS throws.
		/// </summary>
		public static CscCredentialInfo ParseCredentialInfo(JObject info)
		{
			if (info == null)
				throw new InvalidOperationException("sealing_remote_signer_bad_response");

			var keyStatus = (string)(info["key"] as JObject)?["status"];
			if (!string.IsNullOrWhiteSpace(keyStatus) && !string.Equals(keyStatus, "enabled", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("sealing_remote_signer_key_disabled");

			var cert = info["cert"] as JObject;
			var certStatus = (string)cert?["status"];
			if (!string.IsNullOrWhiteSpace(certStatus) && !string.Equals(certStatus, "valid", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("sealing_remote_signer_certificate_" + Code(certStatus));

			var ders = (cert?["certificates"] as JArray)?.Select(Base64).Where(b => b != null && b.Length > 0).ToList() ?? new List<byte[]>();
			if (ders.Count == 0)
				throw new InvalidOperationException("sealing_remote_signer_no_certificate");

			var certificates = ders.Select(d => X509CertificateLoader.LoadCertificate(d)).ToList();
			try
			{
				var (leaf, chain) = OrderChain(certificates);
				var keyAlgorithm = KeyAlgorithmOf(leaf);
				var algorithms = ((info["key"] as JObject)?["algo"] as JArray)?.Select(a => (string)a).Where(a => !string.IsNullOrWhiteSpace(a)).ToList() ?? new List<string>();
				if (keyAlgorithm == "RSA" && algorithms.Count > 0 && algorithms.All(a => a == RsaPssOid))
					throw new InvalidOperationException("sealing_remote_signer_algorithm_unsupported");

				var result = new CscCredentialInfo
				{
					Certificate = leaf.RawData,
					Chain = chain.Select(c => c.RawData).ToList(),
					KeyAlgorithm = keyAlgorithm
				};

				var auth = info["auth"] as JObject;
				if (auth != null)
				{
					result.AuthMode = (string)auth["mode"];
					result.AuthExpression = (string)auth["expression"];
					foreach (var obj in (auth["objects"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
						result.AuthObjects.Add(new CscAuthObject { Type = (string)obj["type"], Id = (string)obj["id"] });
				}
				else
				{
					result.AuthMode = (string)info["authMode"];
					result.LegacyPinRequired = string.Equals((string)(info["PIN"] as JObject)?["presence"], "true", StringComparison.OrdinalIgnoreCase);
					result.LegacyOtpRequired = string.Equals((string)(info["OTP"] as JObject)?["presence"], "true", StringComparison.OrdinalIgnoreCase);
				}

				return result;
			}
			finally
			{
				foreach (var c in certificates)
					c.Dispose();
			}
		}

		/// <summary>
		/// The credentials/authorize body for one hash. Explicit authorization sends the configured PIN as authData for each
		/// password object (CSC v2) or as "PIN" (v1 fields); a one-time password cannot be answered unattended, so a credential that
		/// needs one is refused unless its expression lets the PIN alone ("PIN OR OTP"); "oauth2code" (a user's interactive OAuth
		/// consent) is refused. Implicit authorization sends no authorization data.
		/// </summary>
		public static JObject BuildAuthorizeBody(CscCredentialInfo credential, string hashBase64)
		{
			var body = new JObject
			{
				["credentialID"] = (SealingConfig.CscCredentialId ?? string.Empty).Trim(),
				["numSignatures"] = 1,
				["hashes"] = new JArray(hashBase64),
				["hashAlgorithmOID"] = Sha256Oid,
				["description"] = SealDescription
			};

			var mode = (credential.AuthMode ?? string.Empty).Trim();
			if (string.Equals(mode, "oauth2code", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("sealing_remote_signer_oauth2code_unsupported");
			if (!string.Equals(mode, "explicit", StringComparison.OrdinalIgnoreCase))
				return body;

			var pin = SealingConfig.CscCredentialPin;
			string RequirePin() => string.IsNullOrEmpty(pin) ? throw new InvalidOperationException("sealing_remote_signer_pin_not_configured") : pin;

			if (credential.AuthObjects.Count > 0)
			{
				var passwords = credential.AuthObjects.Where(o => string.Equals(o.Type, "Password", StringComparison.OrdinalIgnoreCase)).ToList();
				var others = credential.AuthObjects.Except(passwords).ToList();
				var passwordAlone = passwords.Count > 0 && Regex.IsMatch(credential.AuthExpression ?? string.Empty, @"\bOR\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
				if (others.Count > 0 && !passwordAlone)
					throw new InvalidOperationException(others.Any(o => string.Equals(o.Type, "Otp", StringComparison.OrdinalIgnoreCase))
						? "sealing_remote_signer_otp_unsupported" : "sealing_remote_signer_auth_unsupported");

				var authData = new JArray();
				foreach (var password in passwords)
					authData.Add(new JObject { ["id"] = string.IsNullOrWhiteSpace(password.Id) ? "PIN" : password.Id, ["value"] = RequirePin() });
				body["authData"] = authData;
			}
			else if (credential.LegacyPinRequired || credential.LegacyOtpRequired)
			{
				if (credential.LegacyOtpRequired)
					throw new InvalidOperationException("sealing_remote_signer_otp_unsupported");
				body["PIN"] = RequirePin();
			}
			else if (!string.IsNullOrEmpty(pin))
			{
				// Explicit without a description of what it needs: the PIN is the only thing an unattended seal can give.
				body["authData"] = new JArray(new JObject { ["id"] = "PIN", ["value"] = pin });
			}

			return body;
		}

		/// <summary>
		/// Checks the returned signature against the credential's certificate before DSS embeds it (a credential whose key does not
		/// match its certificate would otherwise produce a broken seal). An ECDSA value in IEEE P1363 form (r||s) is re-encoded as
		/// the DER sequence the key provider contract and DSS expect.
		/// </summary>
		public static byte[] CheckSignature(CscCredentialInfo credential, byte[] sha256Digest, byte[] signature)
		{
			using var leaf = X509CertificateLoader.LoadCertificate(credential.Certificate);
			if (credential.KeyAlgorithm == "ECDSA")
			{
				using var ecdsa = leaf.GetECDsaPublicKey();
				if (Verifies(() => ecdsa.VerifyHash(sha256Digest, signature, DSASignatureFormat.Rfc3279DerSequence)))
					return signature;
				if (Verifies(() => ecdsa.VerifyHash(sha256Digest, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)))
					return P1363ToDer(signature);
				throw new InvalidOperationException("sealing_remote_signer_signature_mismatch");
			}

			using var rsa = leaf.GetRSAPublicKey();
			if (rsa != null && Verifies(() => rsa.VerifyHash(sha256Digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)))
				return signature;
			throw new InvalidOperationException("sealing_remote_signer_signature_mismatch");
		}

		private static bool Verifies(Func<bool> verify)
		{
			try { return verify(); }
			catch (CryptographicException) { return false; }
		}

		private static byte[] P1363ToDer(byte[] signature)
		{
			var half = signature.Length / 2;
			var writer = new AsnWriter(AsnEncodingRules.DER);
			using (writer.PushSequence())
			{
				writer.WriteIntegerUnsigned(TrimLeadingZeros(signature.AsSpan(0, half)));
				writer.WriteIntegerUnsigned(TrimLeadingZeros(signature.AsSpan(half)));
			}
			return writer.Encode();
		}

		private static ReadOnlySpan<byte> TrimLeadingZeros(ReadOnlySpan<byte> value)
		{
			var start = 0;
			while (start < value.Length - 1 && value[start] == 0)
				start++;
			return value.Slice(start);
		}

		/// <summary>The end entity (the certificate no other one names as its issuer) and the chain from its issuer upwards; any
		/// certificate not on that path is kept at the end in the service's order.</summary>
		private static (X509Certificate2 Leaf, List<X509Certificate2> Chain) OrderChain(List<X509Certificate2> certificates)
		{
			bool IsEndEntity(X509Certificate2 c) => !certificates.Any(o => !ReferenceEquals(o, c) && SameName(o.IssuerName, c.SubjectName));
			var leaf = IsEndEntity(certificates[0]) ? certificates[0] : certificates.FirstOrDefault(IsEndEntity) ?? certificates[0];

			var chain = new List<X509Certificate2>();
			var used = new HashSet<X509Certificate2>(ReferenceEqualityComparer.Instance) { leaf };
			var current = leaf;
			while (!SameName(current.SubjectName, current.IssuerName))
			{
				var issuer = certificates.FirstOrDefault(c => !used.Contains(c) && SameName(c.SubjectName, current.IssuerName));
				if (issuer == null)
					break;
				chain.Add(issuer);
				used.Add(issuer);
				current = issuer;
			}

			chain.AddRange(certificates.Where(c => !used.Contains(c) && !c.RawData.AsSpan().SequenceEqual(leaf.RawData)));
			return (leaf, chain);
		}

		private static bool SameName(X500DistinguishedName a, X500DistinguishedName b) => a.RawData.AsSpan().SequenceEqual(b.RawData);

		private static string KeyAlgorithmOf(X509Certificate2 leaf)
		{
			using (var ecdsa = leaf.GetECDsaPublicKey())
			{
				if (ecdsa != null)
					return "ECDSA";
			}

			try
			{
				using var rsa = leaf.GetRSAPublicKey();
				if (rsa != null)
					return "RSA";
			}
			catch (CryptographicException)
			{
				// An RSASSA-PSS-only public key: not usable for RSA_SHA256 (PKCS#1 v1.5).
			}

			throw new InvalidOperationException("sealing_remote_signer_algorithm_unsupported");
		}

		private async Task<CscCredentialInfo> GetCredentialAsync(CancellationToken cancellationToken)
		{
			if (!IsConfigured)
				throw new InvalidOperationException("sealing_remote_signer_not_configured");
			if (_credential != null)
				return _credential;

			await _credentialLock.WaitAsync(cancellationToken);
			try
			{
				if (_credential != null)
					return _credential;

				var info = await PostAsync("credentials/info", new JObject
				{
					["credentialID"] = SealingConfig.CscCredentialId.Trim(),
					["certificates"] = "chain",
					["certInfo"] = true,
					["authInfo"] = true
				}, cancellationToken);

				// Read once per process (like the PKCS#12 key): a renewed certificate at the service needs a restart.
				return _credential = ParseCredentialInfo(info);
			}
			finally
			{
				_credentialLock.Release();
			}
		}

		private async Task<string> AuthorizeAsync(CscCredentialInfo credential, string hashBase64, CancellationToken cancellationToken)
		{
			var response = await PostAsync("credentials/authorize", BuildAuthorizeBody(credential, hashBase64), cancellationToken);
			var sad = (string)response?["SAD"];
			return string.IsNullOrWhiteSpace(sad) ? throw new InvalidOperationException("sealing_remote_signer_no_sad") : sad;
		}

		private static string BaseUrl => SealingConfig.CscBaseUrl.Trim().TrimEnd('/');

		private static string TokenUrl => string.IsNullOrWhiteSpace(SealingConfig.CscTokenUrl) ? BaseUrl + "/oauth2/token" : SealingConfig.CscTokenUrl.Trim();

		private static TimeSpan CallTimeout => TimeSpan.FromSeconds(Math.Max(5, SealingConfig.CscTimeoutSeconds));

		private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(SealingConfig.CscClientId))
				return SealingConfig.CscBearerToken.Trim();

			await _tokenLock.WaitAsync(cancellationToken);
			try
			{
				if (_accessToken != null && DateTime.UtcNow < _accessTokenExpiresUtc)
					return _accessToken;

				var form = new List<KeyValuePair<string, string>>
				{
					new KeyValuePair<string, string>("grant_type", "client_credentials"),
					new KeyValuePair<string, string>("client_id", SealingConfig.CscClientId.Trim()),
					new KeyValuePair<string, string>("client_secret", SealingConfig.CscClientSecret)
				};
				if (!string.IsNullOrWhiteSpace(SealingConfig.CscTokenScope))
					form.Add(new KeyValuePair<string, string>("scope", SealingConfig.CscTokenScope.Trim()));

				using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(form) };
				request.Headers.Accept.ParseAdd("application/json");
				var response = await SendAsync(request, cancellationToken);

				var token = (string)response?["access_token"];
				if (string.IsNullOrWhiteSpace(token))
					throw new InvalidOperationException("sealing_remote_signer_no_token");

				var expiresIn = int.TryParse((string)response["expires_in"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : 300;
				_accessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(expiresIn > 120 ? expiresIn - 60 : Math.Max(0, expiresIn / 2));
				return _accessToken = token;
			}
			finally
			{
				_tokenLock.Release();
			}
		}

		private async Task<JObject> PostAsync(string method, JObject body, CancellationToken cancellationToken)
		{
			var token = await GetAccessTokenAsync(cancellationToken);
			using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/" + method)
			{
				Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json")
			};
			request.Headers.Accept.ParseAdd("application/json");
			request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
			return await SendAsync(request, cancellationToken);
		}

		private async Task<JObject> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(CallTimeout);
			using var response = await _http.SendAsync(request, timeout.Token);
			var text = await response.Content.ReadAsStringAsync(timeout.Token);

			if (!response.IsSuccessStatusCode)
			{
				if (response.StatusCode == HttpStatusCode.Unauthorized)
					_accessToken = null; // the next attempt (worker 90's retry) asks for a fresh token

				// The CSC / OAuth error code only (never the description or the request, which may carry the PIN or the SAD).
				string error = null;
				try { error = (string)JObject.Parse(text)?["error"]; }
				catch (JsonException) { }
				var suffix = error != null && ErrorCode.IsMatch(error) ? "_" + error : string.Empty;
				throw new InvalidOperationException("sealing_remote_signer_http_" + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + suffix);
			}

			try
			{
				return string.IsNullOrWhiteSpace(text) ? null : JObject.Parse(text);
			}
			catch (JsonException)
			{
				throw new InvalidOperationException("sealing_remote_signer_bad_response");
			}
		}

		private static byte[] Base64(JToken token)
		{
			var value = token?.Type == JTokenType.String ? (string)token : null;
			if (string.IsNullOrWhiteSpace(value))
				return null;
			try { return Convert.FromBase64String(value.Trim()); }
			catch (FormatException) { return null; }
		}

		private static string Code(string value)
		{
			var lowered = (value ?? string.Empty).Trim().ToLowerInvariant();
			return ErrorCode.IsMatch(lowered) ? lowered : "invalid";
		}
	}

	/// <summary>What credentials/info said about the seal credential (public parts and how it is authorized).</summary>
	public sealed class CscCredentialInfo
	{
		/// <summary>DER of the end-entity certificate.</summary>
		public byte[] Certificate { get; set; }

		/// <summary>DER of the chain, end entity excluded, issuer first.</summary>
		public List<byte[]> Chain { get; set; } = new List<byte[]>();

		/// <summary>"RSA" or "ECDSA", from the certificate's public key.</summary>
		public string KeyAlgorithm { get; set; }

		/// <summary>"implicit", "explicit" or "oauth2code" (blank = implicit).</summary>
		public string AuthMode { get; set; }

		/// <summary>CSC v2 auth/expression, e.g. "PIN AND OTP".</summary>
		public string AuthExpression { get; set; }

		/// <summary>CSC v2 auth/objects (type "Password" or "Otp", and the id authData uses).</summary>
		public List<CscAuthObject> AuthObjects { get; set; } = new List<CscAuthObject>();

		/// <summary>v1-style PIN/presence "true" (no v2 auth object).</summary>
		public bool LegacyPinRequired { get; set; }

		/// <summary>v1-style OTP/presence "true" (no v2 auth object).</summary>
		public bool LegacyOtpRequired { get; set; }
	}

	public sealed class CscAuthObject
	{
		public string Type { get; set; }
		public string Id { get; set; }
	}
}
