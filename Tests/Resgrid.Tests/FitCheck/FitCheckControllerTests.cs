using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Ai.FitCheck;
using Resgrid.Config;
using Resgrid.Llm;
using Microsoft.Extensions.Caching.Memory;
using Resgrid.Model.Providers;
using Resgrid.Web.Services.ApplicationCore.FitCheck;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.FitCheck;

namespace Resgrid.Tests.FitCheck
{
	[TestFixture]
	[NonParallelizable]
	public class FitCheckControllerTests
	{
		private static readonly string Description = new string('a', 80) + " We are a volunteer fire department with 30 members and need dispatch, " +
			"rig checks and push-to-talk because radio coverage is poor in our valley.";

		private Mock<FitCheckService> _service;
		private Mock<ICacheProvider> _cache;
		private FitCheckController _controller;
		private (int Min, int Max, int Ip, int Minute, int Daily, int Concurrent) _saved;

		[SetUp]
		public void SetUp()
		{
			_saved = (FitCheckConfig.MinTextLength, FitCheckConfig.MaxTextLength, FitCheckConfig.IpRequestsPerHour, FitCheckConfig.GlobalRequestsPerMinute,
				FitCheckConfig.DailyRequestLimit, FitCheckConfig.MaxConcurrentRequests);
			FitCheckConfig.MinTextLength = 200;
			FitCheckConfig.MaxTextLength = 4000;
			FitCheckConfig.IpRequestsPerHour = 6;
			FitCheckConfig.GlobalRequestsPerMinute = 20;
			FitCheckConfig.DailyRequestLimit = 500;
			FitCheckConfig.MaxConcurrentRequests = 4;

			_service = new Mock<FitCheckService>(null, null);
			_service.Setup(s => s.IsAvailable()).Returns(true);
			_service.Setup(s => s.PrecheckAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync((FitCheckOutcome?)null);
			_service.Setup(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new FitCheckServiceResult
				{
					Outcome = FitCheckOutcome.Answered,
					Answer = new FitCheckAnswer("Good fit with Push-To-Talk.",
						new[] { new FitCheckMatch("dispatch-cad", "dispatch"), new FitCheckMatch("push-to-talk", "radios") },
						new[] { new FitCheckGap("ePCR", "Not provided.") }, new[] { "How many stations?" }, 30, null, "northAmerica")
				});
			// The real limiter over a mocked shared cache that is down (answers 0), so limits run on the in-memory fallback.
			_cache = new Mock<ICacheProvider>();
			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(0);
			_controller = Controller("203.0.113.7", NewLimiter());
		}

		[TearDown]
		public void TearDown()
		{
			(FitCheckConfig.MinTextLength, FitCheckConfig.MaxTextLength, FitCheckConfig.IpRequestsPerHour, FitCheckConfig.GlobalRequestsPerMinute,
				FitCheckConfig.DailyRequestLimit, FitCheckConfig.MaxConcurrentRequests) = _saved;
		}

		private FitCheckRateLimiter NewLimiter() => new FitCheckRateLimiter(_cache.Object, new MemoryCache(new MemoryCacheOptions()));

		private FitCheckController Controller(string ip, FitCheckRateLimiter limiter)
		{
			var controller = new FitCheckController(_service.Object, limiter);
			var http = new DefaultHttpContext();
			if (ip != null)
				http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			return controller;
		}

		private static FitCheckInput Input(string text = null) =>
			new FitCheckInput { Text = text ?? Description, Language = "de", Region = "europe", Personnel = 30, Units = -2 };

		[Test]
		public async Task Returns_not_found_when_the_fit_check_is_off()
		{
			_service.Setup(s => s.IsAvailable()).Returns(false);

			var result = await _controller.Analyze(Input());

			result.Result.Should().BeOfType<NotFoundResult>();
			_service.Verify(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[TestCase("too short")]
		[TestCase("")]
		public async Task Rejects_descriptions_shorter_than_a_paragraph_without_counting_them(string text)
		{
			var result = await _controller.Analyze(Input(text));

			result.Result.Should().BeOfType<BadRequestResult>();
			_cache.Verify(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
		}

		[Test]
		public async Task Rejects_descriptions_longer_than_the_limit()
		{
			var result = await _controller.Analyze(Input(new string('x', 4001)));

			result.Result.Should().BeOfType<BadRequestResult>();
		}

		[Test]
		public async Task Rejects_a_missing_body()
		{
			var result = await _controller.Analyze(null);

			result.Result.Should().BeOfType<BadRequestResult>();
		}

		[Test]
		public async Task Returns_429_with_retry_after_once_the_address_uses_its_allowance_even_with_the_cache_down()
		{
			for (var i = 0; i < FitCheckConfig.IpRequestsPerHour; i++)
				(await _controller.Analyze(Input())).Result.Should().BeOfType<OkObjectResult>();

			var result = await _controller.Analyze(Input());

			result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
			int.Parse(_controller.Response.Headers.RetryAfter.ToString()).Should().BeInRange(1, 3600);
			_service.Verify(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(FitCheckConfig.IpRequestsPerHour));
		}

		[Test]
		public async Task Returns_429_without_calling_the_model_when_a_global_cap_is_spent()
		{
			FitCheckConfig.DailyRequestLimit = 1;
			var limiter = NewLimiter();
			(await Controller("198.51.100.1", limiter).Analyze(Input())).Result.Should().BeOfType<OkObjectResult>();

			var result = await Controller("198.51.100.2", limiter).Analyze(Input());

			result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
			_service.Verify(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Returns_429_when_the_caller_address_is_unknown()
		{
			var result = await Controller(null, NewLimiter()).Analyze(Input());

			result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
			_service.Verify(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Holds_a_model_slot_only_while_the_model_is_answering()
		{
			FitCheckConfig.MaxConcurrentRequests = 1;
			var limiter = NewLimiter();
			var release = new TaskCompletionSource<FitCheckServiceResult>();
			_service.Setup(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>())).Returns(release.Task);

			var waiting = Controller("198.51.100.1", limiter).Analyze(Input());
			var crowded = await Controller("198.51.100.2", limiter).Analyze(Input());
			crowded.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);

			release.SetResult(new FitCheckServiceResult { Outcome = FitCheckOutcome.Unavailable });
			(await waiting).Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

			// The finished request gave its slot back.
			_service.Setup(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new FitCheckServiceResult { Outcome = FitCheckOutcome.Unavailable });
			var next = await Controller("198.51.100.3", limiter).Analyze(Input());
			next.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
		}

		[Test]
		public async Task Returns_503_when_the_model_or_catalog_cannot_answer()
		{
			_service.Setup(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new FitCheckServiceResult { Outcome = FitCheckOutcome.Unavailable });

			var result = await _controller.Analyze(Input());

			result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
		}

		[Test]
		public async Task Returns_413_without_counting_when_the_description_does_not_fit()
		{
			_service.Setup(s => s.PrecheckAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(FitCheckOutcome.DescriptionTooLong);

			var result = await _controller.Analyze(Input());

			result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
			_cache.Verify(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
			_service.Verify(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Returns_503_without_counting_when_the_catalog_is_unavailable()
		{
			_service.Setup(s => s.PrecheckAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(FitCheckOutcome.Unavailable);

			var result = await _controller.Analyze(Input());

			result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
			_cache.Verify(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>()), Times.Never);
			_service.Verify(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Returns_413_when_the_description_stops_fitting_after_the_precheck()
		{
			// The catalog can be reloaded between the precheck and the model call.
			_service.Setup(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new FitCheckServiceResult { Outcome = FitCheckOutcome.DescriptionTooLong });

			var result = await _controller.Analyze(Input());

			result.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
		}

		[Test]
		public async Task Returns_the_answer_and_passes_only_sanitized_inputs_to_the_service()
		{
			FitCheckRequest sent = null;
			_service.Setup(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()))
				.Callback((FitCheckRequest r, CancellationToken _) => sent = r)
				.ReturnsAsync(new FitCheckServiceResult
				{
					Outcome = FitCheckOutcome.Answered,
					Answer = new FitCheckAnswer("Good fit.", new[] { new FitCheckMatch("push-to-talk", "radios") },
						Array.Empty<FitCheckGap>(), Array.Empty<string>(), 30, null, null)
				});

			var result = await _controller.Analyze(new FitCheckInput { Text = "  " + Description + "  ", Language = "klingon", Region = "mars", Personnel = 30, Units = -2 });

			var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
			var body = ok.Value.Should().BeOfType<FitCheckResult>().Subject;
			body.Status.Should().Be("success");
			body.Data.Summary.Should().Be("Good fit.");
			body.Data.Matches.Select(m => m.Id).Should().Equal("push-to-talk");
			body.Data.Personnel.Should().Be(30);
			sent.Text.Should().Be(Description);
			sent.Language.Should().Be("en");
			sent.Region.Should().BeNull();
			sent.Personnel.Should().Be(30);
			sent.Units.Should().BeNull();
		}

		// PR #598: the model only fills in what the visitor left out; it never replaces a region or count they chose.
		[TestCase("europe", 30, 5, "europe", 30, 5, TestName = "Visitor's values win over the model's")]
		[TestCase(null, null, null, "northAmerica", null, 12, TestName = "Model fills what the visitor left out")]
		public async Task Keeps_the_visitors_selections_and_infers_only_the_missing_ones(string region, int? personnel, int? units,
			string expectedRegion, int? expectedPersonnel, int? expectedUnits)
		{
			_service.Setup(s => s.AnalyzeAsync(It.IsAny<FitCheckRequest>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new FitCheckServiceResult
				{
					Outcome = FitCheckOutcome.Answered,
					Answer = new FitCheckAnswer("Good fit.", new[] { new FitCheckMatch("push-to-talk", "radios") },
						Array.Empty<FitCheckGap>(), Array.Empty<string>(), null, 12, "northAmerica")
				});

			var result = await _controller.Analyze(new FitCheckInput { Text = Description, Language = "en", Region = region, Personnel = personnel, Units = units });

			var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<FitCheckResult>().Subject;
			body.Data.Region.Should().Be(expectedRegion);
			body.Data.Personnel.Should().Be(expectedPersonnel);
			body.Data.Units.Should().Be(expectedUnits);
		}
	}

	[TestFixture]
	public class FitCheckServiceTests
	{
		private Mock<FitCheckCatalogProvider> _catalog;
		private Mock<ILlmClient> _llm;
		private FitCheckService _service;
		private static readonly FitCheckRequest Request = new FitCheckRequest(new string('a', 250), "en", null, null, null);

		[SetUp]
		public void SetUp()
		{
			_catalog = new Mock<FitCheckCatalogProvider>(null, null);
			_catalog.Setup(c => c.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(FitCheckCatalog.Parse(FitCheckPromptTests.CatalogJson));
			_llm = new Mock<ILlmClient>();
			_service = new FitCheckService(_catalog.Object, new Lazy<ILlmClient>(() => _llm.Object));
		}

		[Test]
		public async Task Answers_from_the_model_tool_call()
		{
			LlmRequest sent = null;
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
				.Callback((LlmRequest r, CancellationToken _) => sent = r)
				.ReturnsAsync(new LlmResult(null, new[] { new LlmToolCall("c1", FitCheckPrompt.ToolName,
					JsonSerializer.Serialize(new { summary = "Fits.", matches = new[] { new { id = "checklists", need = "truck checks", how = "Scheduled." } } })) }, 10, 10, "tool_calls"));

			var result = await _service.AnalyzeAsync(Request, CancellationToken.None);

			result.Outcome.Should().Be(FitCheckOutcome.Answered);
			result.Answer.Matches.Should().ContainSingle().Which.Id.Should().Be("checklists");
			sent.Tools.Should().ContainSingle().Which.Name.Should().Be(FitCheckPrompt.ToolName);
			sent.MaxOutputTokens.Should().BeInRange(256, 2048);
		}

		[Test]
		public async Task Is_unavailable_without_a_catalog()
		{
			_catalog.Setup(c => c.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync((FitCheckCatalog)null);

			var result = await _service.AnalyzeAsync(Request, CancellationToken.None);

			result.Outcome.Should().Be(FitCheckOutcome.Unavailable);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Is_unavailable_when_the_model_fails_or_answers_badly()
		{
			_llm.SetupSequence(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new LlmUnavailableException())
				.ReturnsAsync(new LlmResult("no idea", Array.Empty<LlmToolCall>(), 1, 1, "stop"));

			(await _service.AnalyzeAsync(Request, CancellationToken.None)).Outcome.Should().Be(FitCheckOutcome.Unavailable);
			(await _service.AnalyzeAsync(Request, CancellationToken.None)).Outcome.Should().Be(FitCheckOutcome.Unavailable);
		}

		[Test]
		public async Task Sends_the_whole_description_with_the_site_catalog()
		{
			_catalog.Setup(c => c.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(FitCheckCatalogs.Public());
			var text = string.Join(" ", Enumerable.Repeat("We run three stations and need dispatch, rosters and rig checks.", 70))[..4000];
			LlmRequest sent = null;
			_llm.Setup(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()))
				.Callback((LlmRequest r, CancellationToken _) => sent = r)
				.ReturnsAsync(new LlmResult(null, new[] { new LlmToolCall("c1", FitCheckPrompt.ToolName,
					JsonSerializer.Serialize(new { summary = "Fits.", matches = new[] { new { id = "dispatch-cad", need = "dispatch" } } })) }, 10, 10, "tool_calls"));
			var request = new FitCheckRequest(text, "en", null, null, null);

			(await _service.PrecheckAsync(request, CancellationToken.None)).Should().BeNull();
			(await _service.AnalyzeAsync(request, CancellationToken.None)).Outcome.Should().Be(FitCheckOutcome.Answered);
			sent.Messages[1].Content.Should().Contain(text);
		}

		[Test]
		public async Task Refuses_a_description_that_does_not_fit_without_calling_the_model()
		{
			_catalog.Setup(c => c.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(FitCheckCatalogs.PublicShaped(100));
			var greek = new FitCheckRequest(string.Join(" ", Enumerable.Repeat("Χρειαζόμαστε αποστολή κλήσεων και βάρδιες.", 120))[..4000], "el", null, null, null);

			(await _service.PrecheckAsync(greek, CancellationToken.None)).Should().Be(FitCheckOutcome.DescriptionTooLong);
			(await _service.AnalyzeAsync(greek, CancellationToken.None)).Outcome.Should().Be(FitCheckOutcome.DescriptionTooLong);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Is_unavailable_without_calling_the_model_when_the_catalog_is_too_large()
		{
			var items = Enumerable.Range(0, 120).Select(i => new
			{
				id = $"capability-{i:000}-" + new string('x', 49),
				name = "Capability",
				summary = string.Join(" ", Enumerable.Repeat("summary", 80))
			});
			_catalog.Setup(c => c.GetAsync(It.IsAny<CancellationToken>()))
				.ReturnsAsync(FitCheckCatalog.Parse(JsonSerializer.Serialize(new { capabilities = items })));

			(await _service.PrecheckAsync(Request, CancellationToken.None)).Should().Be(FitCheckOutcome.Unavailable);
			(await _service.AnalyzeAsync(Request, CancellationToken.None)).Outcome.Should().Be(FitCheckOutcome.Unavailable);
			_llm.Verify(l => l.CompleteAsync(It.IsAny<LlmRequest>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Precheck_is_unavailable_without_a_catalog()
		{
			_catalog.Setup(c => c.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync((FitCheckCatalog)null);

			(await _service.PrecheckAsync(Request, CancellationToken.None)).Should().Be(FitCheckOutcome.Unavailable);
		}
	}
}
