using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.Providers;
using Resgrid.Web.Services.Health;
using Resgrid.Web.Services.Twilio;
using Resgrid.Web.Tts.Configuration;
using Resgrid.Web.Tts.Health;
using Resgrid.Web.Tts.Services;

namespace Resgrid.Tests.Web.Services
{
	[TestFixture, NonParallelizable]
	public class HostedDispatchHealthCheckTests
	{
		[TestCase(true, false, false, "eastus2", "", HealthStatus.Degraded)]
		[TestCase(true, false, false, "unsupported", "synthetic-key", HealthStatus.Degraded)]
		[TestCase(true, false, false, "East US 2", "synthetic-key", HealthStatus.Healthy)]
		[TestCase(false, true, false, "eastus2", "", HealthStatus.Degraded)]
		[TestCase(false, false, true, "", "", HealthStatus.Healthy)]
		public async Task Checks_speech_for_guided_readback_and_spoken_replies(bool guided, bool replies, bool captions,
			string speechRegion, string speechKey, HealthStatus expectedStatus)
		{
			var previous = (HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.Draining,
				HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled, HostedDispatchLanguageConfig.SpokenRepliesEnabled,
				HostedDispatchLanguageConfig.LiveCaptionsEnabled, HostedDispatchLanguageConfig.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechKey,
				HostedDispatchLanguageConfig.AzureTranslatorRegion, HostedDispatchLanguageConfig.AzureTranslatorKey,
				HostedDispatchLanguageConfig.DeepgramRegion, HostedDispatchLanguageConfig.DeepgramKey, SystemBehaviorConfig.ResgridApiBaseUrl);
			try
			{
				(HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.Draining,
					HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled, HostedDispatchLanguageConfig.SpokenRepliesEnabled,
					HostedDispatchLanguageConfig.LiveCaptionsEnabled, HostedDispatchLanguageConfig.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechKey,
					HostedDispatchLanguageConfig.AzureTranslatorRegion, HostedDispatchLanguageConfig.AzureTranslatorKey,
					HostedDispatchLanguageConfig.DeepgramRegion, HostedDispatchLanguageConfig.DeepgramKey, SystemBehaviorConfig.ResgridApiBaseUrl) =
					(true, false, guided, replies, captions, speechRegion, speechKey, "eastus2", "synthetic-key", "us", "synthetic-key", "https://app.example");
				var health = new HostedDispatchHealthCheck(new HostedDispatchProviderCapacity(TimeProvider.System));

				var result = await health.CheckHealthAsync(new HealthCheckContext());

				result.Status.Should().Be(expectedStatus);
				if (expectedStatus == HealthStatus.Degraded)
					result.Description.Should().Be("Review hosted dispatch configuration for Azure Speech.");
			}
			finally
			{
				(HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.Draining,
					HostedDispatchLanguageConfig.GuidedVoiceAssistanceEnabled, HostedDispatchLanguageConfig.SpokenRepliesEnabled,
					HostedDispatchLanguageConfig.LiveCaptionsEnabled, HostedDispatchLanguageConfig.AzureSpeechRegion, HostedDispatchLanguageConfig.AzureSpeechKey,
					HostedDispatchLanguageConfig.AzureTranslatorRegion, HostedDispatchLanguageConfig.AzureTranslatorKey,
					HostedDispatchLanguageConfig.DeepgramRegion, HostedDispatchLanguageConfig.DeepgramKey, SystemBehaviorConfig.ResgridApiBaseUrl) = previous;
			}
		}
	}

	[TestFixture]
	public class TtsFullHealthCheckTests
	{
		private static TtsFullHealthCheck CreateCheck(
			Mock<IDistributedCache> distributedCache,
			Mock<IStorageService> storageService,
			Mock<IAudioProcessingService> audioProcessingService)
		{
			return new TtsFullHealthCheck(
				distributedCache.Object,
				storageService.Object,
				audioProcessingService.Object,
				Options.Create(new TtsOptions()));
		}

		private static (Mock<IDistributedCache> Cache, Mock<IStorageService> Storage, Mock<IAudioProcessingService> Audio) CreateHealthyMocks()
		{
			var distributedCache = new Mock<IDistributedCache>();
			distributedCache
				.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new byte[] { 1 });

			var storageService = new Mock<IStorageService>();
			storageService
				.Setup(x => x.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(false);

			var audioProcessingService = new Mock<IAudioProcessingService>();
			audioProcessingService
				.Setup(x => x.GenerateNormalizedWavAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new byte[] { 82, 73, 70, 70 });

			return (distributedCache, storageService, audioProcessingService);
		}

		[Test]
		public async Task check_health_should_report_healthy_when_all_probes_pass()
		{
			var (cache, storage, audio) = CreateHealthyMocks();
			var check = CreateCheck(cache, storage, audio);

			var result = await check.CheckHealthAsync(new HealthCheckContext());

			result.Status.Should().Be(HealthStatus.Healthy);
			result.Data.Keys.Should().Contain(new[] { "redis", "s3", "synthesis" });
		}

		[Test]
		public async Task check_health_should_report_unhealthy_when_synthesis_fails()
		{
			var (cache, storage, audio) = CreateHealthyMocks();
			audio
				.Setup(x => x.GenerateNormalizedWavAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("Piper exited with code 1."));

			var check = CreateCheck(cache, storage, audio);

			var result = await check.CheckHealthAsync(new HealthCheckContext());

			result.Status.Should().Be(HealthStatus.Unhealthy);
			result.Description.Should().Contain("synthesis");
		}

		[Test]
		public async Task check_health_should_report_unhealthy_when_redis_round_trip_returns_nothing()
		{
			var (cache, storage, audio) = CreateHealthyMocks();
			cache
				.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((byte[])null);

			var check = CreateCheck(cache, storage, audio);

			var result = await check.CheckHealthAsync(new HealthCheckContext());

			result.Status.Should().Be(HealthStatus.Unhealthy);
			result.Description.Should().Contain("redis");
		}

		[Test]
		public async Task check_health_should_memoize_the_result_between_close_polls()
		{
			var (cache, storage, audio) = CreateHealthyMocks();
			var check = CreateCheck(cache, storage, audio);

			await check.CheckHealthAsync(new HealthCheckContext());
			await check.CheckHealthAsync(new HealthCheckContext());

			audio.Verify(
				x => x.GenerateNormalizedWavAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
				Times.Once);
		}
	}

	[TestFixture]
	public class RedisHealthCheckTests
	{
		[Test]
		public async Task check_health_should_report_healthy_when_round_trip_succeeds()
		{
			var cacheProvider = new Mock<ICacheProvider>();
			cacheProvider.Setup(x => x.SetStringAsync(It.IsAny<string>(), "ok", It.IsAny<TimeSpan>())).ReturnsAsync(true);
			cacheProvider.Setup(x => x.GetStringAsync(It.IsAny<string>())).ReturnsAsync("ok");

			var check = new RedisHealthCheck(cacheProvider.Object);

			var result = await check.CheckHealthAsync(new HealthCheckContext());

			result.Status.Should().Be(HealthStatus.Healthy);
		}

		[Test]
		public async Task check_health_should_report_unhealthy_when_write_fails()
		{
			var cacheProvider = new Mock<ICacheProvider>();
			cacheProvider.Setup(x => x.SetStringAsync(It.IsAny<string>(), "ok", It.IsAny<TimeSpan>())).ReturnsAsync(false);

			var check = new RedisHealthCheck(cacheProvider.Object);

			var result = await check.CheckHealthAsync(new HealthCheckContext());

			result.Status.Should().Be(HealthStatus.Unhealthy);
		}
	}

	[TestFixture]
	public class FullHealthCheckAccessTests
	{
		private string _originalKey;

		[SetUp]
		public void SetUp()
		{
			_originalKey = Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey;
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = _originalKey;
		}

		private static HttpRequest CreateRequest(string headerValue = null)
		{
			var context = new DefaultHttpContext();

			if (headerValue != null)
				context.Request.Headers[FullHealthCheckAccess.HeaderName] = headerValue;

			return context.Request;
		}

		[Test]
		public void is_authorized_should_fail_closed_when_no_key_is_configured()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = "";

			FullHealthCheckAccess.IsAuthorized(CreateRequest("anything")).Should().BeFalse();
		}

		[Test]
		public void is_authorized_should_reject_missing_header()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = "monitor-key";

			FullHealthCheckAccess.IsAuthorized(CreateRequest()).Should().BeFalse();
		}

		[Test]
		public void is_authorized_should_reject_wrong_key()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = "monitor-key";

			FullHealthCheckAccess.IsAuthorized(CreateRequest("wrong-key")).Should().BeFalse();
		}

		[Test]
		public void is_authorized_should_accept_matching_key()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = "monitor-key";

			FullHealthCheckAccess.IsAuthorized(CreateRequest("monitor-key")).Should().BeTrue();
		}
	}

	[TestFixture]
	public class TtsHealthCheckAccessTests
	{
		private string _originalKey;

		[SetUp]
		public void SetUp()
		{
			_originalKey = Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey;
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = _originalKey;
		}

		private static HttpRequest CreateRequest(string headerValue = null)
		{
			var context = new DefaultHttpContext();

			if (headerValue != null)
				context.Request.Headers[TtsHealthCheckAccess.HeaderName] = headerValue;

			return context.Request;
		}

		[Test]
		public void is_authorized_should_fail_closed_when_no_key_is_configured()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = "";

			TtsHealthCheckAccess.IsAuthorized(CreateRequest("anything")).Should().BeFalse();
		}

		[Test]
		public void is_authorized_should_reject_missing_or_wrong_key()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = "monitor-key";

			TtsHealthCheckAccess.IsAuthorized(CreateRequest()).Should().BeFalse();
			TtsHealthCheckAccess.IsAuthorized(CreateRequest("wrong-key")).Should().BeFalse();
		}

		[Test]
		public void is_authorized_should_accept_matching_key()
		{
			Resgrid.Config.SystemBehaviorConfig.FullHealthCheckKey = "monitor-key";

			TtsHealthCheckAccess.IsAuthorized(CreateRequest("monitor-key")).Should().BeTrue();
		}

		[Test]
		public void header_name_should_match_the_api_gate_so_one_monitoring_key_works_for_both()
		{
			TtsHealthCheckAccess.HeaderName.Should().Be(FullHealthCheckAccess.HeaderName);
		}
	}

	[TestFixture]
	public class TtsServiceHealthCheckTests
	{
		private string _originalServiceBaseUrl;

		[SetUp]
		public void SetUp()
		{
			_originalServiceBaseUrl = Resgrid.Config.TtsConfig.ServiceBaseUrl;
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Config.TtsConfig.ServiceBaseUrl = _originalServiceBaseUrl;
		}

		[Test]
		public async Task check_health_should_report_degraded_when_tts_is_not_configured()
		{
			Resgrid.Config.TtsConfig.ServiceBaseUrl = "";

			var check = new TtsServiceHealthCheck(new StubHttpClientFactory(_ => throw new InvalidOperationException("Should not be called.")));

			var result = await check.CheckHealthAsync(new HealthCheckContext());

			result.Status.Should().Be(HealthStatus.Degraded);
		}

		[Test]
		public async Task check_health_should_report_healthy_when_tts_health_endpoint_returns_success()
		{
			Resgrid.Config.TtsConfig.ServiceBaseUrl = "https://tts.example.com";

			string requestedUrl = null;
			var check = new TtsServiceHealthCheck(new StubHttpClientFactory(request =>
			{
				requestedUrl = request.RequestUri.ToString();
				return new HttpResponseMessage(HttpStatusCode.OK);
			}));

			var result = await check.CheckHealthAsync(new HealthCheckContext());

			result.Status.Should().Be(HealthStatus.Healthy);
			requestedUrl.Should().Be("https://tts.example.com/health");
		}

		[Test]
		public async Task check_health_should_report_unhealthy_when_tts_health_endpoint_errors()
		{
			Resgrid.Config.TtsConfig.ServiceBaseUrl = "https://tts.example.com";

			var check = new TtsServiceHealthCheck(new StubHttpClientFactory(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));

			var result = await check.CheckHealthAsync(new HealthCheckContext());

			result.Status.Should().Be(HealthStatus.Unhealthy);
			result.Description.Should().Contain("500");
		}

		private sealed class StubHttpClientFactory : IHttpClientFactory
		{
			private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

			public StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> responder)
			{
				_responder = responder;
			}

			public HttpClient CreateClient(string name)
			{
				return new HttpClient(new StubHandler(_responder));
			}

			private sealed class StubHandler : HttpMessageHandler
			{
				private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

				public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
				{
					_responder = responder;
				}

				protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
				{
					return Task.FromResult(_responder(request));
				}
			}
		}
	}
}
