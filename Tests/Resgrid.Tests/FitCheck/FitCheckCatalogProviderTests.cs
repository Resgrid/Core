using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Web.Services.ApplicationCore.FitCheck;

namespace Resgrid.Tests.FitCheck
{
	[TestFixture]
	[NonParallelizable]
	public class FitCheckCatalogProviderTests
	{
		private string _savedUrl;
		private StubHandler _handler;

		[SetUp]
		public void SetUp()
		{
			_savedUrl = FitCheckConfig.CatalogUrl;
			FitCheckConfig.CatalogUrl = "https://resgrid.example/fit-check/catalog.json";
			_handler = new StubHandler(() => new StringContent(FitCheckCatalogs.PublicJson(), Encoding.UTF8, "application/json"));
		}

		[TearDown]
		public void TearDown()
		{
			FitCheckConfig.CatalogUrl = _savedUrl;
			_handler.Dispose();
		}

		private FitCheckCatalogProvider Provider()
		{
			var factory = new Mock<IHttpClientFactory>();
			factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
			return new FitCheckCatalogProvider(new MemoryCache(new MemoryCacheOptions()), factory.Object);
		}

		[TestCase("https://resgrid.com/fit-check/catalog.json", true)]
		[TestCase("http://localhost:4321/fit-check/catalog.json", true)]
		[TestCase("http://127.0.0.1:4321/fit-check/catalog.json", true)]
		[TestCase("http://[::1]:4321/fit-check/catalog.json", true)]
		[TestCase("http://resgrid.com/fit-check/catalog.json", false)]
		[TestCase("http://localhost.resgrid.example/catalog.json", false)]
		[TestCase("http://10.0.0.5/catalog.json", false)]
		[TestCase("ftp://resgrid.com/catalog.json", false)]
		[TestCase("file:///c:/catalog.json", false)]
		[TestCase("/fit-check/catalog.json", false)]
		[TestCase("", false)]
		[TestCase(null, false)]
		public void Catalog_url_must_be_https_except_for_localhost(string url, bool allowed)
		{
			(FitCheckCatalogProvider.CatalogUri(url) != null).Should().Be(allowed);
		}

		[Test]
		public async Task Loads_and_caches_the_published_catalog()
		{
			var provider = Provider();

			var first = await provider.GetAsync(CancellationToken.None);
			var second = await provider.GetAsync(CancellationToken.None);

			first.Capabilities.Should().HaveCount(66);
			second.Should().BeSameAs(first);
			_handler.Calls.Should().Be(1);
			_handler.LastUri.Should().Be(new Uri(FitCheckConfig.CatalogUrl));
		}

		[Test]
		public async Task Refuses_a_plain_http_catalog_without_fetching_it()
		{
			FitCheckConfig.CatalogUrl = "http://resgrid.example/fit-check/catalog.json";

			(await Provider().GetAsync(CancellationToken.None)).Should().BeNull();
			_handler.Calls.Should().Be(0);
		}

		[Test]
		public async Task Refuses_a_chunked_body_over_the_limit_and_remembers_the_failure()
		{
			var stream = new EndlessStream();
			_handler.Respond = () => new StreamContent(stream);
			var provider = Provider();

			(await provider.GetAsync(CancellationToken.None)).Should().BeNull();
			(await provider.GetAsync(CancellationToken.None)).Should().BeNull();

			stream.Served.Should().BeLessThanOrEqualTo(FitCheckCatalogProvider.MaxCatalogBytes + 64 * 1024);
			_handler.Calls.Should().Be(1);
		}

		[Test]
		public async Task Refuses_a_body_that_declares_a_length_over_the_limit_without_reading_it()
		{
			var stream = new EndlessStream();
			_handler.Respond = () =>
			{
				var content = new StreamContent(stream);
				content.Headers.ContentLength = FitCheckCatalogProvider.MaxCatalogBytes + 1;
				return content;
			};

			(await Provider().GetAsync(CancellationToken.None)).Should().BeNull();
			stream.Served.Should().Be(0);
		}

		[Test]
		public async Task Reads_a_chunked_body_up_to_the_limit()
		{
			var json = FitCheckCatalogs.PublicJson();
			using var content = new StreamContent(new NonSeekableStream(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(json)).ToArray()));

			content.Headers.ContentLength.Should().BeNull("a non-seekable body has no declared length, like a chunked response");
			(await FitCheckCatalogProvider.ReadBoundedAsync(content, FitCheckCatalogProvider.MaxCatalogBytes, CancellationToken.None)).Should().Be(json);
		}

		[Test]
		public async Task Refuses_a_catalog_too_large_for_the_prompt()
		{
			var items = Enumerable.Range(0, 120).Select(i => new
			{
				id = $"capability-{i:000}-" + new string('x', 49),
				name = "Capability",
				summary = string.Join(" ", Enumerable.Repeat("summary", 80))
			});
			_handler.Respond = () => new StringContent(JsonSerializer.Serialize(new { capabilities = items }), Encoding.UTF8, "application/json");

			(await Provider().GetAsync(CancellationToken.None)).Should().BeNull();
		}

		private sealed class StubHandler : HttpMessageHandler
		{
			public StubHandler(Func<HttpContent> respond) => Respond = respond;

			public Func<HttpContent> Respond { get; set; }
			public int Calls { get; private set; }
			public Uri LastUri { get; private set; }

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Calls++;
				LastUri = request.RequestUri;
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Respond() });
			}
		}

		/// <summary>A body with no declared length that never ends, standing in for a chunked response that keeps coming.</summary>
		private sealed class EndlessStream : Stream
		{
			public long Served { get; private set; }
			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => false;
			public override long Length => throw new NotSupportedException();
			public override long Position { get => Served; set => throw new NotSupportedException(); }
			public override void Flush() { }
			public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
			public override void SetLength(long value) => throw new NotSupportedException();
			public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

			public override int Read(byte[] buffer, int offset, int count)
			{
				Array.Fill(buffer, (byte)' ', offset, count);
				Served += count;
				return count;
			}
		}

		private sealed class NonSeekableStream : MemoryStream
		{
			public NonSeekableStream(byte[] bytes) : base(bytes) { }
			public override bool CanSeek => false;
		}
	}
}
