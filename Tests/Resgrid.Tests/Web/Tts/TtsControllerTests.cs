using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Resgrid.Web.Tts.Configuration;
using Resgrid.Web.Tts.Controllers;
using Resgrid.Web.Tts.Models;
using Resgrid.Web.Tts.Services;

namespace Resgrid.Tests.Web.Tts
{
	[TestFixture]
	public class TtsControllerTests
	{
		private Mock<ITtsService> _ttsService;
		private Mock<ICacheService> _cacheService;
		private Mock<ITtsPlaybackUrlService> _ttsPlaybackUrlService;
		private TtsController _controller;

		[SetUp]
		public void SetUp()
		{
			_ttsService = new Mock<ITtsService>(MockBehavior.Strict);
			_cacheService = new Mock<ICacheService>(MockBehavior.Strict);
			_ttsPlaybackUrlService = new Mock<ITtsPlaybackUrlService>(MockBehavior.Strict);

			_controller = new TtsController(
				_ttsService.Object,
				_cacheService.Object,
				_ttsPlaybackUrlService.Object,
				Options.Create(new TtsOptions
				{
					PlaybackCacheControlSeconds = 7200
				}),
				new TtsBatchLimiter(Options.Create(new RateLimitOptions { PermitLimit = 5, MaxBatchItems = 3, WindowSeconds = 3600 })))
			{
				ControllerContext = new ControllerContext
				{
					HttpContext = new DefaultHttpContext()
				}
			};
		}

		[Test]
		public async Task generate_async_should_return_playback_api_url()
		{
			var serviceResponse = new TtsResponse
			{
				Hash = new string('a', 64),
				ObjectKey = "tts/audio.wav",
				Url = "https://s3.example.com/tts/audio.wav",
				Voice = "en-us",
				Speed = 175
			};

			_ttsService
				.Setup(x => x.GenerateAsync(It.IsAny<TtsRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(serviceResponse);
			_ttsPlaybackUrlService
				.Setup(x => x.CreatePlaybackUrl(It.IsAny<HttpRequest>(), serviceResponse.Hash))
				.Returns(new Uri($"https://tts.example.com/tts/audio/{serviceResponse.Hash}.wav"));

			var result = await _controller.GenerateAsync(new TtsRequest { Text = "Hello" }, CancellationToken.None);

			var okResult = result.Result.Should().BeOfType<OkObjectResult>().Subject;
			var response = okResult.Value.Should().BeOfType<TtsResponse>().Subject;
			response.Url.Should().Be($"https://tts.example.com/tts/audio/{serviceResponse.Hash}.wav");
		}

		[Test]
		public async Task get_audio_async_should_return_cached_audio_with_cache_headers()
		{
			var hash = new string('b', 64);
			var audio = new TtsAudioContent(
				new byte[] { 1, 2, 3 },
				"audio/wav",
				"\"etag-123\"",
				new DateTimeOffset(2026, 4, 22, 12, 0, 0, TimeSpan.Zero));

			_cacheService
				.Setup(x => x.TryGetAudioAsync(hash, It.IsAny<CancellationToken>()))
				.ReturnsAsync(audio);

			var result = await _controller.GetAudioAsync(hash, CancellationToken.None);

			var fileResult = result.Should().BeOfType<FileContentResult>().Subject;
			fileResult.FileContents.Should().Equal(audio.AudioBytes);
			fileResult.ContentType.Should().Be("audio/wav");
			fileResult.EnableRangeProcessing.Should().BeTrue();
			fileResult.EntityTag.Should().NotBeNull();
			fileResult.EntityTag!.ToString().Should().Be("\"etag-123\"");
			fileResult.LastModified.Should().Be(audio.LastModified);
			_controller.Response.Headers["Cache-Control"].ToString().Should().Be("public,max-age=7200,immutable");
		}

		private static List<TtsRequest> Texts(int count)
		{
			var texts = new List<TtsRequest>();
			for (var i = 0; i < count; i++)
				texts.Add(new TtsRequest { Text = "Text " + i });
			return texts;
		}

		[Test]
		public async Task a_batch_is_capped_and_charged_for_every_text()
		{
			_ttsService
				.Setup(x => x.GenerateBatchAsync(It.IsAny<IEnumerable<TtsRequest>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<TtsResponse>());

			(await _controller.GenerateBatchAsync(Texts(4), CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>("three is the most a batch may hold");
			(await _controller.GenerateBatchAsync(Texts(3), CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
			(await _controller.GenerateBatchAsync(Texts(3), CancellationToken.None)).Result.Should().BeOfType<ObjectResult>("only two of the five are left")
				.Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
			(await _controller.GenerateBatchAsync(Texts(2), CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
			_ttsService.Verify(x => x.GenerateBatchAsync(It.IsAny<IEnumerable<TtsRequest>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
		}

		[TestCase("", null, true)]
		[TestCase("shared", null, false)]
		[TestCase("shared", "wrong", false)]
		[TestCase("shared", "shared", true)]
		public void generating_speech_needs_the_shared_key_once_one_is_set(string configured, string sent, bool allowed)
		{
			var original = Resgrid.Config.TtsConfig.ServiceKey;
			try
			{
				Resgrid.Config.TtsConfig.ServiceKey = configured;
				var http = new DefaultHttpContext();
				if (sent != null)
					http.Request.Headers[RequireTtsServiceKeyAttribute.HeaderName] = sent;
				var context = new Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext(
					new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()),
					new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>());

				new RequireTtsServiceKeyAttribute().OnAuthorization(context);

				(context.Result == null).Should().Be(allowed);
			}
			finally
			{
				Resgrid.Config.TtsConfig.ServiceKey = original;
			}
		}

		[TestCase(nameof(TtsController.GenerateAsync), true)]
		[TestCase(nameof(TtsController.GenerateBatchAsync), true)]
		[TestCase(nameof(TtsController.GetAudioAsync), false)]
		public void only_generation_is_keyed_and_playback_stays_public(string action, bool keyed)
		{
			Attribute.IsDefined(typeof(TtsController).GetMethod(action), typeof(RequireTtsServiceKeyAttribute)).Should().Be(keyed);
		}

		[Test]
		public async Task get_audio_async_should_return_not_found_when_audio_missing()
		{
			var hash = new string('c', 64);

			_cacheService
				.Setup(x => x.TryGetAudioAsync(hash, It.IsAny<CancellationToken>()))
				.ReturnsAsync((TtsAudioContent)null);

			var result = await _controller.GetAudioAsync(hash, CancellationToken.None);

			result.Should().BeOfType<NotFoundResult>();
		}
	}
}
