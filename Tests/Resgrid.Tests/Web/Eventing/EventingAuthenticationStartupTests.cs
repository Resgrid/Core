extern alias Eventing;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using Resgrid.Config;
using AuthorizationDbContext = Resgrid.Web.Services.Models.AuthorizationDbContext;
using EventingStartup = Eventing::Resgrid.Web.Eventing.Startup;

namespace Resgrid.Tests.Web.Eventing
{
	/// <summary>
	/// Regression tests for Sentry issue #3382 (resgrid-webevents): Eventing is a SignalR resource server that
	/// validates tokens via remote introspection against the API, not an OIDC authorization server. Running
	/// OpenIddict Server in Eventing caused every HTTP request to fail in AuthenticationMiddleware once
	/// OidcConfig.EncryptionCert expired (or at startup if OIDC server certificates were not supplied).
	/// </summary>
	[TestFixture, NonParallelizable]
	public class EventingAuthenticationStartupTests
	{
		private string _savedEncryptionCert;
		private string _savedSigningCert;
		private string _savedApiBaseUrl;
		private string _savedEventsClientId;
		private string _savedEventsClientSecret;
		private ErrorLoggerTypes _savedErrorLoggerType;
		private string _savedEventingSentryUrl;
		private bool _savedBypassSslChecks;

		[SetUp]
		public void SetUp()
		{
			_savedEncryptionCert = OidcConfig.EncryptionCert;
			_savedSigningCert = OidcConfig.SigningCert;
			_savedApiBaseUrl = SystemBehaviorConfig.ResgridApiBaseUrl;
			_savedEventsClientId = JwtConfig.EventsClientId;
			_savedEventsClientSecret = JwtConfig.EventsClientSecret;
			_savedErrorLoggerType = SystemBehaviorConfig.ErrorLoggerType;
			_savedEventingSentryUrl = ExternalErrorConfig.ExternalErrorServiceUrlForEventing;
			_savedBypassSslChecks = ApiConfig.BypassSslChecks;

			SystemBehaviorConfig.ErrorLoggerType = ErrorLoggerTypes.Console;
			ExternalErrorConfig.ExternalErrorServiceUrlForEventing = "";
			ApiConfig.BypassSslChecks = false;
			SystemBehaviorConfig.ResgridApiBaseUrl = "https://api.resgrid.invalid";
			JwtConfig.EventsClientId = "RGEvents";
			JwtConfig.EventsClientSecret = "test-events-secret";
		}

		[TearDown]
		public void TearDown()
		{
			OidcConfig.EncryptionCert = _savedEncryptionCert;
			OidcConfig.SigningCert = _savedSigningCert;
			SystemBehaviorConfig.ResgridApiBaseUrl = _savedApiBaseUrl;
			JwtConfig.EventsClientId = _savedEventsClientId;
			JwtConfig.EventsClientSecret = _savedEventsClientSecret;
			SystemBehaviorConfig.ErrorLoggerType = _savedErrorLoggerType;
			ExternalErrorConfig.ExternalErrorServiceUrlForEventing = _savedEventingSentryUrl;
			ApiConfig.BypassSslChecks = _savedBypassSslChecks;
		}

		[Test]
		public async Task ConfigureServices_WithExpiredOidcCertificates_DoesNotFailOnHttpRequest()
		{
			OidcConfig.EncryptionCert = CreateSelfSignedPfxBase64("CN=Expired Encryption Cert", X509KeyUsageFlags.KeyEncipherment,
				DateTimeOffset.UtcNow.AddYears(-6), DateTimeOffset.UtcNow.AddMonths(-3));
			OidcConfig.SigningCert = CreateSelfSignedPfxBase64("CN=Expired Signing Cert", X509KeyUsageFlags.DigitalSignature,
				DateTimeOffset.UtcNow.AddYears(-6), DateTimeOffset.UtcNow.AddMonths(-3));

			await using var host = await StartEventingHostAsync();
			using var client = new HttpClient { BaseAddress = host.BaseAddress };

			var response = await client.GetAsync("/ping");

			response.StatusCode.Should().Be(HttpStatusCode.OK,
				"Eventing validates tokens via remote introspection and must not run OpenIddictServerConfiguration.PostConfigure on incoming requests");
		}

		[Test]
		public async Task ConfigureServices_WithBlankOidcCertificates_StartsAndServesAnonymousRequests()
		{
			OidcConfig.EncryptionCert = "";
			OidcConfig.SigningCert = "";

			await using var host = await StartEventingHostAsync();
			using var client = new HttpClient { BaseAddress = host.BaseAddress };

			var response = await client.GetAsync("/ping");

			response.StatusCode.Should().Be(HttpStatusCode.OK,
				"Eventing does not mint or locally decrypt/sign OIDC tokens and must not require OidcConfig.EncryptionCert or OidcConfig.SigningCert");
		}

		[Test]
		public async Task ConfigureServices_AuthenticatesQueryStringAccessTokenViaIntrospectionAsDefaultScheme()
		{
			OidcConfig.EncryptionCert = "";
			OidcConfig.SigningCert = "";

			await using var apiServer = await StartRealOpenIddictIntrospectionServerAsync();
			SystemBehaviorConfig.ResgridApiBaseUrl = apiServer.BaseAddress.ToString().TrimEnd('/');

			string accessToken;
			using (var apiClient = new HttpClient { BaseAddress = apiServer.BaseAddress })
			{
				using var tokenRequest = new FormUrlEncodedContent(new Dictionary<string, string>
				{
					["grant_type"] = "client_credentials",
					["client_id"] = "test-client",
					["client_secret"] = "test-client-secret"
				});
				var tokenResponse = await apiClient.PostAsync("/api/v4/connect/token", tokenRequest);
				var tokenJson = await tokenResponse.Content.ReadAsStringAsync();
				tokenResponse.StatusCode.Should().Be(HttpStatusCode.OK, tokenJson);
				using var doc = JsonDocument.Parse(tokenJson);
				accessToken = doc.RootElement.GetProperty("access_token").GetString();
				accessToken.Should().NotBeNullOrWhiteSpace();
			}

			bool? wasAuthenticatedInMiddleware = null;
			await using var host = await StartEventingHostAsync(
				afterUseAuthentication: app =>
				{
					app.Use(async (ctx, next) =>
					{
						if (ctx.Request.Path.StartsWithSegments("/hub-probe"))
							wasAuthenticatedInMiddleware = ctx.User?.Identity?.IsAuthenticated;
						await next();
					});
				});

			using var client = new HttpClient { BaseAddress = host.BaseAddress };
			var response = await client.GetAsync($"/hub-probe?access_token={Uri.EscapeDataString(accessToken)}");
			var body = await response.Content.ReadAsStringAsync();

			host.UnhandledException.Should().BeNull();
			response.StatusCode.Should().Be(HttpStatusCode.OK,
				$"headers: {response.Headers}; body: {body}");
			wasAuthenticatedInMiddleware.Should().BeTrue(
				"OpenIddict validation must be the default authentication scheme so SessionValidationMiddleware sees the authenticated principal");
			body.Should().Be("user-42");
		}

		private static string CreateSelfSignedPfxBase64(string subjectName, X509KeyUsageFlags usage, DateTimeOffset notBefore, DateTimeOffset notAfter)
		{
			using var rsa = RSA.Create(2048);
			var request = new CertificateRequest(new X500DistinguishedName(subjectName), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
			request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
			using var cert = request.CreateSelfSigned(notBefore, notAfter);
			return Convert.ToBase64String(cert.Export(X509ContentType.Pfx, string.Empty));
		}

		private static async Task<RunningHost> StartEventingHostAsync(Action<WebApplication> afterUseAuthentication = null)
		{
			var tempDir = Path.Combine(Path.GetTempPath(), "resgrid-eventing-test-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(tempDir);

			var env = new Mock<IHostingEnvironment>();
			env.SetupGet(e => e.ContentRootPath).Returns(tempDir);
			env.SetupGet(e => e.EnvironmentName).Returns("Testing");

			var builder = WebApplication.CreateBuilder(new WebApplicationOptions
			{
				ContentRootPath = tempDir,
				EnvironmentName = "Testing"
			});
			builder.Logging.ClearProviders();
			builder.WebHost.UseUrls("http://127.0.0.1:0");

			var startup = new EventingStartup(env.Object);
			startup.ConfigureServices(builder.Services);

			var app = builder.Build();
			Exception unhandled = null;
			app.Use(async (ctx, next) =>
			{
				try
				{
					await next();
				}
				catch (Exception ex)
				{
					unhandled = ex;
					throw;
				}
			});
			app.UseAuthentication();
			afterUseAuthentication?.Invoke(app);
			app.UseRouting();
			app.UseAuthorization();
			app.MapGet("/ping", () => Results.Text("pong"));
			app.MapGet("/hub-probe", (HttpContext ctx) => Results.Text(ctx.User.FindFirst("sub")?.Value ?? ""))
				.RequireAuthorization(policy => policy
					.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
					.RequireAuthenticatedUser());

			await app.StartAsync();
			var address = new Uri(app.Urls.Count > 0 ? new System.Collections.Generic.List<string>(app.Urls)[0] : throw new InvalidOperationException("No server URL bound."));
			return new RunningHost(app, address, tempDir, () => unhandled);
		}

		private static async Task<RunningHost> StartRealOpenIddictIntrospectionServerAsync()
		{
			var database = "eventing-introspect-" + Guid.NewGuid().ToString("N");
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
			builder.Logging.ClearProviders();
			builder.WebHost.UseUrls("http://127.0.0.1:0");

			builder.Services.AddDbContext<AuthorizationDbContext>(options =>
			{
				options.UseInMemoryDatabase(database);
				options.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));
				options.UseOpenIddict<Guid>();
			});

			builder.Services.AddOpenIddict()
				.AddCore(options => options.UseEntityFrameworkCore()
					.UseDbContext<AuthorizationDbContext>()
					.ReplaceDefaultEntities<Guid>())
				.AddServer(options =>
				{
					options.SetTokenEndpointUris("/api/v4/connect/token");
					options.SetIntrospectionEndpointUris("/api/v4/connect/introspect");
					options.AllowClientCredentialsFlow();
					options.UseReferenceAccessTokens();
					options.AddEphemeralEncryptionKey().AddEphemeralSigningKey();
					options.UseAspNetCore()
						.EnableTokenEndpointPassthrough()
						.DisableTransportSecurityRequirement();
				});

			var app = builder.Build();
			app.UseAuthentication();
			app.UseRouting();
			app.MapPost("/api/v4/connect/token", () =>
			{
				var identity = new ClaimsIdentity(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
				identity.AddClaim(new Claim(OpenIddictConstants.Claims.Subject, "user-42")
					.SetDestinations(OpenIddictConstants.Destinations.AccessToken));
				var principal = new ClaimsPrincipal(identity);
				principal.SetResources(JwtConfig.EventsClientId);
				return Results.SignIn(principal, authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
			});

			using (var scope = app.Services.CreateScope())
			{
				var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
				await manager.CreateAsync(new OpenIddictApplicationDescriptor
				{
					ClientId = JwtConfig.EventsClientId,
					ClientSecret = JwtConfig.EventsClientSecret,
					Permissions = { OpenIddictConstants.Permissions.Endpoints.Introspection }
				});
				await manager.CreateAsync(new OpenIddictApplicationDescriptor
				{
					ClientId = "test-client",
					ClientSecret = "test-client-secret",
					Permissions =
					{
						OpenIddictConstants.Permissions.Endpoints.Token,
						OpenIddictConstants.Permissions.GrantTypes.ClientCredentials
					}
				});
			}

			await app.StartAsync();
			var baseUri = new Uri(new List<string>(app.Urls)[0]);
			return new RunningHost(app, baseUri, null);
		}

		private sealed class RunningHost : IAsyncDisposable
		{
			private readonly WebApplication _app;
			private readonly string _tempDir;
			private readonly Func<Exception> _getUnhandled;

			public RunningHost(WebApplication app, Uri baseAddress, string tempDir, Func<Exception> getUnhandled = null)
			{
				_app = app;
				BaseAddress = baseAddress;
				_tempDir = tempDir;
				_getUnhandled = getUnhandled;
			}

			public Uri BaseAddress { get; }
			public Exception UnhandledException => _getUnhandled?.Invoke();

			public async ValueTask DisposeAsync()
			{
				try { await _app.StopAsync(); } catch { }
				await _app.DisposeAsync();
				if (_tempDir != null && Directory.Exists(_tempDir))
				{
					try { Directory.Delete(_tempDir, recursive: true); } catch { }
				}
			}
		}
	}
}
