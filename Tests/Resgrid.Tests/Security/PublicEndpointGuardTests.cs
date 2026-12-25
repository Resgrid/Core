using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Mcp.Infrastructure;
using Resgrid.Web.Services.Controllers;
using Resgrid.Web.Services.Filters;
using Resgrid.Web.Services.Middleware;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// Endpoints anyone can reach, and the pipeline in front of them: the inbound email secret, the API version spellings, the internal
	/// token exchange, the published encryption key, the Stripe signing key, the caller address MCP forwards, and the static map budget.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class PublicEndpointGuardTests
	{
		private string _webhookSecret;
		private string _internalKey;
		private string _encryptionKey;
		private string _encryptionSalt;
		private string _stripeTestKey;
		private string _stripeProductionKey;
		private Mock<IPublicFormRateLimiter> _limits;

		[SetUp]
		public void SetUp()
		{
			_webhookSecret = InboundEmailConfig.WebhookSecret;
			_internalKey = ApiConfig.BackendInternalApikey;
			_encryptionKey = SecurityConfig.EncryptionKey;
			_encryptionSalt = SecurityConfig.EncryptionSaltValue;
			_stripeTestKey = PaymentProviderConfig.TestWebhookSigningKey;
			_stripeProductionKey = PaymentProviderConfig.ProductionWebhookSigningKey;
			_limits = new Mock<IPublicFormRateLimiter>();
		}

		[TearDown]
		public void TearDown()
		{
			InboundEmailConfig.WebhookSecret = _webhookSecret;
			ApiConfig.BackendInternalApikey = _internalKey;
			SecurityConfig.EncryptionKey = _encryptionKey;
			SecurityConfig.EncryptionSaltValue = _encryptionSalt;
			PaymentProviderConfig.TestWebhookSigningKey = _stripeTestKey;
			PaymentProviderConfig.ProductionWebhookSigningKey = _stripeProductionKey;
		}

		// ---- inbound email ----

		private static string Basic(string password) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("postmark:" + password));

		private async Task<(bool Ran, int? Status)> PostAsync(Action<HttpRequest> arrange)
		{
			var http = new DefaultHttpContext();
			arrange(http.Request);
			var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
			var context = new ResourceExecutingContext(action, new List<IFilterMetadata>(), new List<IValueProviderFactory>());
			var ran = false;

			await new InboundEmailWebhookFilter(_limits.Object).OnResourceExecutionAsync(context, () =>
			{
				ran = true;
				return Task.FromResult(new ResourceExecutedContext(action, new List<IFilterMetadata>()));
			});

			return (ran, (context.Result as StatusCodeResult)?.StatusCode);
		}

		[Test]
		public async Task Inbound_email_needs_the_secret_once_one_is_set()
		{
			InboundEmailConfig.WebhookSecret = "right";

			(await PostAsync(_ => { })).Should().Be((false, 401));
			(await PostAsync(r => r.Headers.Authorization = Basic("wrong"))).Should().Be((false, 401));
			(await PostAsync(r => r.Headers.Authorization = "Basic not-base64!")).Should().Be((false, 401));
			(await PostAsync(r => r.Headers.Authorization = Basic("right"))).Should().Be((true, null));
			(await PostAsync(r => r.Headers[InboundEmailWebhookFilter.SecretHeader] = "right")).Should().Be((true, null));
		}

		[Test]
		public async Task Inbound_email_keeps_arriving_while_no_secret_is_set()
		{
			InboundEmailConfig.WebhookSecret = "";

			(await PostAsync(_ => { })).Should().Be((true, null));
		}

		private async Task<IActionResult> AnswerAsync(IActionResult result)
		{
			var action = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
			var context = new ResultExecutingContext(action, new List<IFilterMetadata>(), result, new object());
			await new InboundEmailWebhookFilter(_limits.Object).OnResultExecutionAsync(context,
				() => Task.FromResult(new ResultExecutedContext(action, new List<IFilterMetadata>(), context.Result, new object())));
			return context.Result;
		}

		[Test]
		public async Task Inbound_email_answers_with_the_same_status_and_no_body()
		{
			InboundEmailConfig.WebhookSecret = "right";

			(await AnswerAsync(new ObjectResult(new { Nature = "secret" }) { StatusCode = 201 })).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(201);
			(await AnswerAsync(new StatusCodeResult(403))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);
		}

		[Test]
		public async Task An_open_webhook_stops_telling_addresses_apart_past_the_cap()
		{
			InboundEmailConfig.WebhookSecret = "";
			_limits.Setup(x => x.TryAcquireAsync(PublicFormLimit.InboundEmailRefused, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
			(await AnswerAsync(new StatusCodeResult(403))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(403);

			_limits.Setup(x => x.TryAcquireAsync(PublicFormLimit.InboundEmailRefused, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
			(await AnswerAsync(new StatusCodeResult(403))).Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(200);
		}

		// ---- rate rules ----

		[TestCase("/api/v4.0/Connect/Token", "/api/v4/Connect/Token")]
		[TestCase("/api/v04/Connect/Token", "/api/v4/Connect/Token")]
		[TestCase("/API/V4.00", "/api/v4")]
		[TestCase("/api/v4/Connect/Token", "/api/v4/Connect/Token")]
		[TestCase("/api/v40/Connect/Token", "/api/v40/Connect/Token")]
		[TestCase("/api/v3/Auth/Validate", "/api/v3/Auth/Validate")]
		[TestCase("/other/api/v4.0/x", "/other/api/v4.0/x")]
		public void Other_spellings_of_version_four_meet_the_same_rate_rules(string path, string expected)
		{
			ApiVersionPath.Normalize(path).Should().Be(expected);
		}

		private static HttpRequest TokenRequest(string path, string key)
		{
			var http = new DefaultHttpContext();
			http.Request.Path = path;
			if (key != null)
				http.Request.Headers[InternalCallerRateLimitExemption.InternalKeyHeader] = key;
			return http.Request;
		}

		[Test]
		public void Only_the_token_exchange_with_the_internal_key_skips_the_address_limits()
		{
			ApiConfig.BackendInternalApikey = "internal";

			InternalCallerRateLimitExemption.Applies(TokenRequest("/api/v4/connect/token", "internal")).Should().BeTrue();
			InternalCallerRateLimitExemption.Applies(TokenRequest("/api/v4/Connect/Token", "wrong")).Should().BeFalse();
			InternalCallerRateLimitExemption.Applies(TokenRequest("/api/v4/connect/token", null)).Should().BeFalse();
			InternalCallerRateLimitExemption.Applies(TokenRequest("/api/v4/Calls/GetActiveCalls", "internal")).Should().BeFalse();

			ApiConfig.BackendInternalApikey = "";
			InternalCallerRateLimitExemption.Applies(TokenRequest("/api/v4/connect/token", "")).Should().BeFalse("a blank key matches nobody");
		}

		// ---- keys ----

		[Test]
		public void The_published_or_a_blank_encryption_key_is_reported()
		{
			SecurityConfig.EncryptionKey = "9f2c6f0f5f3f4c0b8b6a4a4f0a7d1e22";
			SecurityConfig.EncryptionSaltValue = "own-salt";
			EncryptionReadinessReporter.UsesPublishedValues().Should().BeFalse();

			SecurityConfig.EncryptionSaltValue = "";
			EncryptionReadinessReporter.UsesPublishedValues().Should().BeTrue();

			SecurityConfig.EncryptionSaltValue = "own-salt";
			SecurityConfig.EncryptionKey = "CHANGEME_32CHAR_MASTER_KEY_HERE!";
			EncryptionReadinessReporter.UsesPublishedValues().Should().BeTrue();
		}

		[Test]
		public async Task A_Stripe_event_is_refused_unread_while_the_signing_key_is_blank()
		{
			PaymentProviderConfig.TestWebhookSigningKey = "";
			PaymentProviderConfig.ProductionWebhookSigningKey = "";
			var service = new Mock<IPaymentProviderService>();
			var body = new Mock<System.IO.Stream>(MockBehavior.Strict);
			var http = new DefaultHttpContext();
			http.Request.Body = body.Object;
			var controller = new StripeHandlerController(service.Object, Mock.Of<IPaymentProvider>()) { ControllerContext = new ControllerContext { HttpContext = http } };

			(await controller.Index()).Should().BeOfType<BadRequestResult>();
			body.Invocations.Should().BeEmpty();
			service.Verify(x => x.SaveEventAsync(It.IsAny<PaymentProviderEvent>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---- MCP ----

		private sealed class RecordingHandler : HttpMessageHandler
		{
			public HttpRequestMessage Request { get; private set; }

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Request = request;
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
			}
		}

		[Test]
		public async Task MCP_tells_the_API_the_callers_resolved_address_never_the_callers_own_header()
		{
			var http = new DefaultHttpContext();
			http.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.7");
			http.Request.Headers["X-Forwarded-For"] = "198.51.100.1";
			var inner = new RecordingHandler();
			using var client = new HttpClient(new CallerAddressHandler(new HttpContextAccessor { HttpContext = http }) { InnerHandler = inner });

			await client.GetAsync("https://api.example.test/api/v4/connect/token");

			inner.Request.Headers.GetValues("X-Forwarded-For").Should().Equal("203.0.113.7");
		}

		// ---- static maps ----

		[Test]
		public async Task A_static_map_past_the_departments_budget_is_not_rendered()
		{
			var styles = new Mock<IMapStyleService>();
			styles.Setup(x => x.ResolveAsync(10, It.IsAny<string>())).ReturnsAsync(new MapLibreStyleInfo { TileProvider = MappingConfig.MapboxMapProvider, DayStyleSource = "mapbox://styles/a/b" });
			var limiter = new Mock<IDepartmentAbuseLimiter>();

			(await new StaticMapService(styles.Object, limiter.Object).GetStaticMapAsync(10, "key", 47.6, -122.3, 15, 100, 100, 1, false, true)).Should().BeNull();
			limiter.Verify(x => x.TryAcquireStaticMapAsync(10, It.IsAny<CancellationToken>()), Times.Once);
		}
	}
}
