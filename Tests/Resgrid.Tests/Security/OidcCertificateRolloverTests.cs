using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using Resgrid.Config;
using Resgrid.Web.Services.Helpers;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// Verifies OIDC X.509 encryption and signing certificate loading and key rollover for Resgrid.Web.Services
	/// (Sentry #3382 follow-up: operators must be able to rotate expiring/expired OIDC certificates without
	/// immediately invalidating active tokens or crashing OpenIddictServerConfiguration.PostConfigure).
	/// </summary>
	[TestFixture, NonParallelizable]
	public class OidcCertificateRolloverTests
	{
		private string _savedEncryptionCert;
		private string _savedPreviousEncryptionCert;
		private string _savedSigningCert;
		private string _savedPreviousSigningCert;

		[SetUp]
		public void SetUp()
		{
			_savedEncryptionCert = OidcConfig.EncryptionCert;
			_savedPreviousEncryptionCert = OidcConfig.PreviousEncryptionCert;
			_savedSigningCert = OidcConfig.SigningCert;
			_savedPreviousSigningCert = OidcConfig.PreviousSigningCert;
		}

		[TearDown]
		public void TearDown()
		{
			OidcConfig.EncryptionCert = _savedEncryptionCert;
			OidcConfig.PreviousEncryptionCert = _savedPreviousEncryptionCert;
			OidcConfig.SigningCert = _savedSigningCert;
			OidcConfig.PreviousSigningCert = _savedPreviousSigningCert;
		}

		[Test]
		public void AddConfiguredCertificates_WithValidPrimaryAndExpiredPrevious_PassesOpenIddictPostConfigureAndRegistersBoth()
		{
			var now = DateTimeOffset.UtcNow;
			OidcConfig.EncryptionCert = CreateSelfSignedPfxBase64("CN=New Encryption Cert", X509KeyUsageFlags.KeyEncipherment,
				now.AddDays(-1), now.AddYears(5));
			OidcConfig.PreviousEncryptionCert = CreateSelfSignedPfxBase64("CN=Expired Encryption Cert", X509KeyUsageFlags.KeyEncipherment,
				now.AddYears(-6), now.AddMonths(-3));
			OidcConfig.SigningCert = CreateSelfSignedPfxBase64("CN=New Signing Cert", X509KeyUsageFlags.DigitalSignature,
				now.AddDays(-1), now.AddYears(5));
			OidcConfig.PreviousSigningCert = CreateSelfSignedPfxBase64("CN=Expired Signing Cert", X509KeyUsageFlags.DigitalSignature,
				now.AddYears(-6), now.AddMonths(-3));

			var services = new ServiceCollection();
			services.AddLogging();
			services.AddOpenIddict()
				.AddServer(options =>
				{
					options.SetTokenEndpointUris("/api/v4/connect/token");
					options.AllowClientCredentialsFlow();
					options.EnableDegradedMode();
					options.AddEventHandler<OpenIddictServerEvents.ValidateTokenRequestContext>(h => h.UseInlineHandler(_ => default));
					options.AddConfiguredCertificates();
					options.UseAspNetCore().EnableTokenEndpointPassthrough().DisableTransportSecurityRequirement();
				});

			using var provider = services.BuildServiceProvider();
			var serverOptions = provider.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;

			serverOptions.EncryptionCredentials.Should().HaveCount(2);
			serverOptions.SigningCredentials.Should().HaveCount(2);
		}

		[Test]
		public void AddConfiguredCertificates_WhenPreviousCertificatesAreBlank_RegistersOnlyPrimaryCertificates()
		{
			var now = DateTimeOffset.UtcNow;
			OidcConfig.EncryptionCert = CreateSelfSignedPfxBase64("CN=Primary Encryption Cert", X509KeyUsageFlags.KeyEncipherment,
				now.AddDays(-1), now.AddYears(5), password: null);
			OidcConfig.PreviousEncryptionCert = "";
			OidcConfig.SigningCert = CreateSelfSignedPfxBase64("CN=Primary Signing Cert", X509KeyUsageFlags.DigitalSignature,
				now.AddDays(-1), now.AddYears(5), password: "");
			OidcConfig.PreviousSigningCert = "   ";

			var services = new ServiceCollection();
			services.AddLogging();
			services.AddOpenIddict()
				.AddServer(options =>
				{
					options.SetTokenEndpointUris("/api/v4/connect/token");
					options.AllowClientCredentialsFlow();
					options.EnableDegradedMode();
					options.AddEventHandler<OpenIddictServerEvents.ValidateTokenRequestContext>(h => h.UseInlineHandler(_ => default));
					options.AddConfiguredCertificates();
					options.UseAspNetCore().EnableTokenEndpointPassthrough().DisableTransportSecurityRequirement();
				});

			using var provider = services.BuildServiceProvider();
			var serverOptions = provider.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;

			serverOptions.EncryptionCredentials.Should().HaveCount(1);
			serverOptions.SigningCredentials.Should().HaveCount(1);
		}

		[Test]
		public void AddConfiguredCertificates_WhenPreviousMatchesPrimary_DoesNotRegisterDuplicateCertificates()
		{
			var now = DateTimeOffset.UtcNow;
			var enc = CreateSelfSignedPfxBase64("CN=Primary Encryption Cert", X509KeyUsageFlags.KeyEncipherment,
				now.AddDays(-1), now.AddYears(5));
			var sign = CreateSelfSignedPfxBase64("CN=Primary Signing Cert", X509KeyUsageFlags.DigitalSignature,
				now.AddDays(-1), now.AddYears(5));

			OidcConfig.EncryptionCert = enc;
			OidcConfig.PreviousEncryptionCert = "  " + enc + "  ";
			OidcConfig.SigningCert = sign;
			OidcConfig.PreviousSigningCert = sign;

			var services = new ServiceCollection();
			services.AddLogging();
			services.AddOpenIddict()
				.AddServer(options =>
				{
					options.SetTokenEndpointUris("/api/v4/connect/token");
					options.AllowClientCredentialsFlow();
					options.EnableDegradedMode();
					options.AddEventHandler<OpenIddictServerEvents.ValidateTokenRequestContext>(h => h.UseInlineHandler(_ => default));
					options.AddConfiguredCertificates();
					options.UseAspNetCore().EnableTokenEndpointPassthrough().DisableTransportSecurityRequirement();
				});

			using var provider = services.BuildServiceProvider();
			var serverOptions = provider.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;

			serverOptions.EncryptionCredentials.Should().HaveCount(1);
			serverOptions.SigningCredentials.Should().HaveCount(1);
		}

		[Test]
		public void AddConfiguredCertificates_WhenAllEncryptionCertificatesAreExpired_StillThrowsOpenIddictInvalidOperationException()
		{
			var now = DateTimeOffset.UtcNow;
			OidcConfig.EncryptionCert = CreateSelfSignedPfxBase64("CN=Expired Encryption Cert", X509KeyUsageFlags.KeyEncipherment,
				now.AddYears(-6), now.AddMonths(-3));
			OidcConfig.PreviousEncryptionCert = "";
			OidcConfig.SigningCert = CreateSelfSignedPfxBase64("CN=Valid Signing Cert", X509KeyUsageFlags.DigitalSignature,
				now.AddDays(-1), now.AddYears(5));
			OidcConfig.PreviousSigningCert = "";

			var services = new ServiceCollection();
			services.AddLogging();
			services.AddOpenIddict()
				.AddServer(options =>
				{
					options.SetTokenEndpointUris("/api/v4/connect/token");
					options.AllowClientCredentialsFlow();
					options.EnableDegradedMode();
					options.AddEventHandler<OpenIddictServerEvents.ValidateTokenRequestContext>(h => h.UseInlineHandler(_ => default));
					options.AddConfiguredCertificates();
					options.UseAspNetCore().EnableTokenEndpointPassthrough().DisableTransportSecurityRequirement();
				});

			using var provider = services.BuildServiceProvider();
			Action resolve = () => _ = provider.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;

			resolve.Should().Throw<InvalidOperationException>()
				.WithMessage("*X.509 encryption credentials*");
		}

		[Test]
		public async Task AddConfiguredCertificates_DuringKeyRollover_ValidatesBothPreviousAndNewTokensAndDropsOldAfterRolloverCompletes()
		{
			var now = DateTimeOffset.UtcNow;
			var oldEnc = CreateSelfSignedPfxBase64("CN=Old Encryption Cert", X509KeyUsageFlags.KeyEncipherment,
				now.AddYears(-4), now.AddHours(2));
			var oldSign = CreateSelfSignedPfxBase64("CN=Old Signing Cert", X509KeyUsageFlags.DigitalSignature,
				now.AddYears(-4), now.AddHours(2));
			var newEnc = CreateSelfSignedPfxBase64("CN=New Encryption Cert", X509KeyUsageFlags.KeyEncipherment,
				now.AddDays(-1), now.AddYears(5));
			var newSign = CreateSelfSignedPfxBase64("CN=New Signing Cert", X509KeyUsageFlags.DigitalSignature,
				now.AddDays(-1), now.AddYears(5));

			// Phase 1: Issue a self-contained encrypted+signed access token with the old certificate pair.
			OidcConfig.EncryptionCert = oldEnc;
			OidcConfig.PreviousEncryptionCert = "";
			OidcConfig.SigningCert = oldSign;
			OidcConfig.PreviousSigningCert = "";

			string oldToken;
			await using (var phase1 = await StartTokenAndValidationHostAsync())
			{
				oldToken = await MintTokenAsync(phase1.BaseAddress, "user-before-rollover");
				(await CallProtectedAsync(phase1.BaseAddress, oldToken)).Should().Be((HttpStatusCode.OK, "user-before-rollover"));
			}

			// Phase 2: Rotate to new certs while keeping old certs in Previous* for zero-downtime rollover.
			OidcConfig.EncryptionCert = newEnc;
			OidcConfig.PreviousEncryptionCert = oldEnc;
			OidcConfig.SigningCert = newSign;
			OidcConfig.PreviousSigningCert = oldSign;

			string newToken;
			await using (var phase2 = await StartTokenAndValidationHostAsync())
			{
				(await CallProtectedAsync(phase2.BaseAddress, oldToken)).Should().Be((HttpStatusCode.OK, "user-before-rollover"),
					"tokens minted before rotation must remain valid while Previous* certs are configured");

				newToken = await MintTokenAsync(phase2.BaseAddress, "user-after-rollover");
				(await CallProtectedAsync(phase2.BaseAddress, newToken)).Should().Be((HttpStatusCode.OK, "user-after-rollover"));
			}

			// Phase 3: Remove Previous* certs after rollover window; new token still works, old token is rejected.
			OidcConfig.EncryptionCert = newEnc;
			OidcConfig.PreviousEncryptionCert = "";
			OidcConfig.SigningCert = newSign;
			OidcConfig.PreviousSigningCert = "";

			await using (var phase3 = await StartTokenAndValidationHostAsync())
			{
				(await CallProtectedAsync(phase3.BaseAddress, newToken)).Should().Be((HttpStatusCode.OK, "user-after-rollover"),
					"OpenIddict must sign and encrypt new tokens with the newer certificate (furthest NotAfter)");

				var (oldStatus, _) = await CallProtectedAsync(phase3.BaseAddress, oldToken);
				oldStatus.Should().Be(HttpStatusCode.Unauthorized,
					"once Previous* certs are removed, tokens encrypted/signed with the retired certs must no longer validate");
			}
		}

		private static string CreateSelfSignedPfxBase64(string subjectName, X509KeyUsageFlags usage,
			DateTimeOffset notBefore, DateTimeOffset notAfter, string password = "")
		{
			using var rsa = RSA.Create(2048);
			var request = new CertificateRequest(new X500DistinguishedName(subjectName), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
			using var cert = request.CreateSelfSigned(notBefore, notAfter);
			var bytes = password == null
				? cert.Export(X509ContentType.Pfx)
				: cert.Export(X509ContentType.Pfx, password);
			return Convert.ToBase64String(bytes);
		}

		private static async Task<RunningHost> StartTokenAndValidationHostAsync()
		{
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
			builder.Logging.ClearProviders();
			builder.WebHost.UseUrls("http://127.0.0.1:0");

			builder.Services.AddOpenIddict()
				.AddServer(options =>
				{
					options.SetIssuer(new Uri("https://api.resgrid.test/"));
					options.SetTokenEndpointUris("/api/v4/connect/token");
					options.AllowClientCredentialsFlow();
					options.AcceptAnonymousClients();
					options.EnableDegradedMode();
					options.AddEventHandler<OpenIddictServerEvents.ValidateTokenRequestContext>(h => h.UseInlineHandler(_ => default));
					options.AddConfiguredCertificates();
					options.UseAspNetCore().EnableTokenEndpointPassthrough().DisableTransportSecurityRequirement();
				})
				.AddValidation(options =>
				{
					options.UseLocalServer();
					options.UseAspNetCore();
				});

			builder.Services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
			builder.Services.AddAuthorization();

			var app = builder.Build();
			app.UseAuthentication();
			app.UseRouting();
			app.UseAuthorization();

			app.MapPost("/api/v4/connect/token", async (HttpRequest request) =>
			{
				var form = await request.ReadFormAsync();
				var sub = form["subject"].ToString();
				var identity = new ClaimsIdentity(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
				identity.AddClaim(new Claim(OpenIddictConstants.Claims.Subject, sub)
					.SetDestinations(OpenIddictConstants.Destinations.AccessToken));
				return Results.SignIn(new ClaimsPrincipal(identity), authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
			});

			app.MapGet("/protected", (HttpContext ctx) => Results.Text(ctx.User.FindFirst(OpenIddictConstants.Claims.Subject)?.Value ?? ""))
				.RequireAuthorization();

			await app.StartAsync();
			return new RunningHost(app, new Uri(app.Urls.First()));
		}

		private static async Task<string> MintTokenAsync(Uri baseAddress, string subject)
		{
			using var client = new HttpClient { BaseAddress = baseAddress };
			using var form = new FormUrlEncodedContent(new Dictionary<string, string>
			{
				["grant_type"] = "client_credentials",
				["client_id"] = "test-client",
				["client_secret"] = "test-secret",
				["subject"] = subject
			});
			var response = await client.PostAsync("/api/v4/connect/token", form);
			var json = await response.Content.ReadAsStringAsync();
			response.StatusCode.Should().Be(HttpStatusCode.OK, json);
			using var doc = JsonDocument.Parse(json);
			return doc.RootElement.GetProperty("access_token").GetString();
		}

		private static async Task<(HttpStatusCode Status, string Body)> CallProtectedAsync(Uri baseAddress, string token)
		{
			using var client = new HttpClient { BaseAddress = baseAddress };
			using var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
			var response = await client.SendAsync(request);
			return (response.StatusCode, await response.Content.ReadAsStringAsync());
		}

		private sealed class RunningHost : IAsyncDisposable
		{
			private readonly WebApplication _app;
			public RunningHost(WebApplication app, Uri baseAddress) { _app = app; BaseAddress = baseAddress; }
			public Uri BaseAddress { get; }
			public async ValueTask DisposeAsync()
			{
				try { await _app.StopAsync(); } catch { }
				await _app.DisposeAsync();
			}
		}
	}
}
