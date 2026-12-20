using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;

namespace Resgrid.Providers.ProtectedData
{
	/// <summary>
	/// OpenBao Transit implementation of <see cref="IKeyWrappingProvider"/> (ADP plan sections 2.4,
	/// 4.1, 13, A.8-A.9). Authenticates with the cert auth method over mTLS and uses exactly the two
	/// paths the broker policy grants: transit/datakey/wrapped/{key} and transit/decrypt/{key}, both
	/// with the mandatory per-department derived-key context (context = base64(DepartmentId)), so
	/// cross-department unwrap fails cryptographically at the KMS, not merely in broker code.
	///
	/// Fail-closed by design: authentication failure, HTTP errors, timeouts and malformed responses
	/// all throw — there is no fallback token, no cached credential, and no degradation to local
	/// crypto. Tokens are short-lived; an expiring token is replaced by a fresh cert login rather
	/// than renewed, so a revoked certificate stops service at the next refresh. This type belongs
	/// on Protected Data Broker hosts ONLY (register via ProtectedDataProviderModule); Web/API/worker
	/// hosts keep the fail-closed NotConfiguredKeyWrappingProvider.
	/// </summary>
	public class OpenBaoTransitKeyWrappingProvider : IKeyWrappingProvider, IKeyWrappingProviderStatus, IDisposable
	{
		// Refresh the token this many seconds before its lease actually expires.
		private const int TokenRefreshSkewSeconds = 60;

		// A pooled connection keeps the client certificate it handshook with. Retiring connections after this long
		// makes a renewed certificate reach OpenBao within minutes, and well before the old one can expire.
		private static readonly TimeSpan ClientConnectionLifetime = TimeSpan.FromMinutes(5);

		private readonly HttpClient _httpClient;
		private readonly SemaphoreSlim _tokenLock = new SemaphoreSlim(1, 1);
		private string _token;
		private DateTime _tokenExpiresUtc = DateTime.MinValue;

		/// <summary>
		/// Production constructor. Autofac resolves <paramref name="clientCertificate"/> first, and it throws when the
		/// certificate path is unset or the file cannot be loaded, so the broker still fails at startup on bad config.
		/// </summary>
		public OpenBaoTransitKeyWrappingProvider(OpenBaoClientCertificate clientCertificate)
			: this(CreateMtlsHandler(clientCertificate))
		{
		}

		/// <summary>Test seam: inject a message handler; production uses the mTLS handler above.</summary>
		public OpenBaoTransitKeyWrappingProvider(HttpMessageHandler handler)
		{
			if (string.IsNullOrWhiteSpace(DataProtectionConfig.OpenBaoAddress))
				throw new InvalidOperationException("DataProtectionConfig.OpenBaoAddress is not configured.");

			var baseAddress = new Uri(DataProtectionConfig.OpenBaoAddress.TrimEnd('/') + "/");

			// A plaintext endpoint would carry the cert-auth token AND the unwrapped DEK unencrypted
			// (plan A.14 prohibited configurations) — refuse it outright.
			if (!string.Equals(baseAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("DataProtectionConfig.OpenBaoAddress must use HTTPS; plaintext KMS transport is prohibited.");

			_httpClient = new HttpClient(handler, disposeHandler: true)
			{
				BaseAddress = baseAddress,
				Timeout = TimeSpan.FromMilliseconds(DataProtectionConfig.OpenBaoTimeoutMs > 0
					? DataProtectionConfig.OpenBaoTimeoutMs
					: 10000)
			};
		}

		public string ProviderType => "OpenBaoTransit";

		public bool IsConfigured => true;

		/// <summary>
		/// Readiness probe for the broker's /health/ready. It checks two things: the node reports itself
		/// initialized and unsealed (sys/health, which needs no token), and the broker certificate can still log in
		/// (the token is cached, so this usually sends nothing). It makes no Transit call. Proving the key end to
		/// end would mint a throwaway DEK and an audit entry on every probe.
		/// </summary>
		public async Task<KeyWrappingProviderHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
		{
			try
			{
				// standbyok: a Raft standby forwards requests to the active node, so it can serve the broker.
				using (var response = await _httpClient.GetAsync("v1/sys/health?standbyok=true", cancellationToken))
				{
					switch ((int)response.StatusCode)
					{
						case 503:
							return KeyWrappingProviderHealth.Unhealthy("kms_sealed");
						case 501:
							return KeyWrappingProviderHealth.Unhealthy("kms_not_initialized");
					}

					if (!response.IsSuccessStatusCode)
						return KeyWrappingProviderHealth.Unhealthy("kms_unhealthy",
							$"sys/health returned HTTP {(int)response.StatusCode}");
				}

				await EnsureTokenAsync(cancellationToken);
				return KeyWrappingProviderHealth.Healthy();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (CryptographicException ex)
			{
				return KeyWrappingProviderHealth.Unhealthy("kms_auth_failed", DescribeFailure(ex));
			}
			catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
			{
				// Connection refused, DNS, and a rejected TLS certificate (expired, wrong CA, missing SAN) all land here,
				// so the detail is what tells them apart.
				return KeyWrappingProviderHealth.Unhealthy("kms_unreachable", DescribeFailure(ex));
			}
		}

		/// <summary>
		/// The exception chain as "HttpRequestError -> Type: message -> InnerType: message". Transport and TLS messages
		/// carry the endpoint and the certificate status (e.g. NotTimeValid), never a token or key, so they are safe to log.
		/// </summary>
		private static string DescribeFailure(Exception exception)
		{
			var parts = new List<string>();
			if (exception is HttpRequestException http && http.HttpRequestError != HttpRequestError.Unknown)
				parts.Add(http.HttpRequestError.ToString());

			for (var current = exception; current != null; current = current.InnerException)
				parts.Add($"{current.GetType().Name}: {current.Message}");

			return string.Join(" -> ", parts);
		}

		public async Task<WrappedDataKey> GenerateWrappedDataKeyAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			var mount = DataProtectionConfig.OpenBaoTransitMount;
			var keyName = DataProtectionConfig.OpenBaoTransitKeyName;

			var response = await SendAuthenticatedAsync(
				$"v1/{mount}/datakey/wrapped/{keyName}",
				new JObject
				{
					["context"] = DepartmentContext(departmentId),
					["bits"] = 256
				}, cancellationToken);

			var ciphertext = response["data"]?["ciphertext"]?.Value<string>();
			if (string.IsNullOrWhiteSpace(ciphertext))
				throw new CryptographicException("OpenBao datakey/wrapped returned no ciphertext.");

			return new WrappedDataKey
			{
				// The vault:vN:... token IS the wrapped blob; stored verbatim and handed back to
				// transit/decrypt unchanged.
				WrappedKeyBase64 = ciphertext,
				ProviderType = ProviderType,
				ProviderKeyReference = $"{mount}/{keyName}",
				ProviderKeyVersion = response["data"]?["key_version"]?.Value<int?>() ?? 0
			};
		}

		public async Task<byte[]> UnwrapDataKeyAsync(int departmentId, string wrappedKeyBase64, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(wrappedKeyBase64))
				throw new ArgumentException("Wrapped key is required.", nameof(wrappedKeyBase64));

			var mount = DataProtectionConfig.OpenBaoTransitMount;
			var keyName = DataProtectionConfig.OpenBaoTransitKeyName;

			var response = await SendAuthenticatedAsync(
				$"v1/{mount}/decrypt/{keyName}",
				new JObject
				{
					["ciphertext"] = wrappedKeyBase64,
					["context"] = DepartmentContext(departmentId)
				}, cancellationToken);

			var plaintextBase64 = response["data"]?["plaintext"]?.Value<string>();
			if (string.IsNullOrWhiteSpace(plaintextBase64))
				throw new CryptographicException("OpenBao decrypt returned no plaintext.");

			// Decode straight into pinned memory so the caller's ZeroMemory is not defeated by GC
			// compaction copies; the intermediate managed buffer from FromBase64String is avoided.
			var byteCount = ComputeBase64ByteCount(plaintextBase64);
			var dek = GC.AllocateArray<byte>(byteCount, pinned: true);
			if (!Convert.TryFromBase64String(plaintextBase64, dek, out var written) || written != byteCount)
			{
				CryptographicOperations.ZeroMemory(dek);
				throw new CryptographicException("OpenBao decrypt returned malformed plaintext encoding.");
			}

			return dek;
		}

		/// <summary>Per-department derived-key context: base64(DepartmentId), matching the A.8 ceremony.</summary>
		private static string DepartmentContext(int departmentId) =>
			Convert.ToBase64String(Encoding.UTF8.GetBytes(departmentId.ToString(CultureInfo.InvariantCulture)));

		private async Task<JObject> SendAuthenticatedAsync(string path, JObject body, CancellationToken cancellationToken)
		{
			var token = await EnsureTokenAsync(cancellationToken);

			using var request = new HttpRequestMessage(HttpMethod.Post, path)
			{
				Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json")
			};
			request.Headers.Add("X-Vault-Token", token);

			using var response = await _httpClient.SendAsync(request, cancellationToken);
			var content = await response.Content.ReadAsStringAsync(cancellationToken);

			if (!response.IsSuccessStatusCode)
			{
				// Never log the request body, token, or response content — value-free status only.
				Logging.LogError($"OpenBao request to '{path}' failed with status {(int)response.StatusCode}; failing closed.");
				throw new CryptographicException($"OpenBao request failed with status {(int)response.StatusCode}.");
			}

			try
			{
				return JObject.Parse(content);
			}
			catch (JsonReaderException)
			{
				throw new CryptographicException("OpenBao returned a malformed response.");
			}
		}

		private async Task<string> EnsureTokenAsync(CancellationToken cancellationToken)
		{
			if (TokenIsFresh())
				return _token;

			await _tokenLock.WaitAsync(cancellationToken);
			try
			{
				if (TokenIsFresh())
					return _token;

				// A fresh cert login replaces the expiring token instead of renewing it, so a revoked
				// broker certificate stops service at the next refresh. Login failure fails closed;
				// there is deliberately no cached or long-lived fallback (plan section 2.2).
				var loginBody = new JObject();
				if (!string.IsNullOrWhiteSpace(DataProtectionConfig.OpenBaoCertAuthRoleName))
					loginBody["name"] = DataProtectionConfig.OpenBaoCertAuthRoleName;

				using var request = new HttpRequestMessage(HttpMethod.Post, "v1/auth/cert/login")
				{
					Content = new StringContent(loginBody.ToString(Formatting.None), Encoding.UTF8, "application/json")
				};

				using var response = await _httpClient.SendAsync(request, cancellationToken);
				var content = await response.Content.ReadAsStringAsync(cancellationToken);

				if (!response.IsSuccessStatusCode)
				{
					Logging.LogError($"OpenBao cert login failed with status {(int)response.StatusCode}; protected operations fail closed.");
					throw new CryptographicException($"OpenBao authentication failed with status {(int)response.StatusCode}.");
				}

				JObject parsed;
				try
				{
					parsed = JObject.Parse(content);
				}
				catch (JsonReaderException)
				{
					throw new CryptographicException("OpenBao authentication returned a malformed response.");
				}

				var token = parsed["auth"]?["client_token"]?.Value<string>();
				var leaseSeconds = parsed["auth"]?["lease_duration"]?.Value<int?>() ?? 0;
				if (string.IsNullOrWhiteSpace(token) || leaseSeconds <= 0)
					throw new CryptographicException("OpenBao authentication returned no usable token.");

				_token = token;
				_tokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(leaseSeconds - TokenRefreshSkewSeconds, 1));
				return _token;
			}
			finally
			{
				_tokenLock.Release();
			}
		}

		private bool TokenIsFresh() => !string.IsNullOrEmpty(_token) && DateTime.UtcNow < _tokenExpiresUtc;

		private static int ComputeBase64ByteCount(string base64)
		{
			var padding = 0;
			if (base64.EndsWith("==", StringComparison.Ordinal))
				padding = 2;
			else if (base64.EndsWith("=", StringComparison.Ordinal))
				padding = 1;

			return (base64.Length * 3 / 4) - padding;
		}

		private static SocketsHttpHandler CreateMtlsHandler(OpenBaoClientCertificate clientCertificate)
		{
			ArgumentNullException.ThrowIfNull(clientCertificate);

			var handler = new SocketsHttpHandler { PooledConnectionLifetime = ClientConnectionLifetime };

			// Chosen per handshake rather than fixed in ClientCertificates, so each new connection presents the
			// certificate on disk now: step-ca leaves live about a day and the sidecar renews them in place.
			handler.SslOptions.LocalCertificateSelectionCallback =
				(_, _, _, _, _) => clientCertificate.Current;
			return handler;
		}

		public void Dispose()
		{
			_httpClient.Dispose();
			_tokenLock.Dispose();
		}
	}
}
