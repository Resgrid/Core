using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Services;

namespace Resgrid.Tests.Services.Mapping
{
	/// <summary>
	/// Server-side map provider requests carry the website's Referer: the public Mapbox token is URL-restricted to the
	/// site, and without it Mapbox Static Images answered 403, leaving the Mapping Settings previews as grey boxes.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class MapProviderRequestsTests
	{
		private string _baseUrl;

		[SetUp]
		public void SetUp()
		{
			_baseUrl = SystemBehaviorConfig.ResgridBaseUrl;
		}

		[TearDown]
		public void TearDown()
		{
			SystemBehaviorConfig.ResgridBaseUrl = _baseUrl;
		}

		[TestCase("https://app.resgrid.com", "https://app.resgrid.com/")]
		[TestCase("https://app.resgrid.com/", "https://app.resgrid.com/")]
		[TestCase(" https://app-eu-central.resgrid.com/User/Home ", "https://app-eu-central.resgrid.com/")]
		[TestCase("http://localhost:5151", "http://localhost:5151/")]
		public void the_referer_is_the_website_origin(string baseUrl, string expected)
		{
			SystemBehaviorConfig.ResgridBaseUrl = baseUrl;

			using var request = MapProviderRequests.Get("https://api.mapbox.com/styles/v1/mapbox/streets-v12/static/0,0,1,0/32x32?access_token=pk.test");

			request.Method.Should().Be(HttpMethod.Get);
			request.Headers.Referrer.Should().Be(new Uri(expected));
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("app.resgrid.com")]
		[TestCase("ftp://app.resgrid.com")]
		public void no_referer_without_a_usable_website_url(string baseUrl)
		{
			SystemBehaviorConfig.ResgridBaseUrl = baseUrl;

			using var request = MapProviderRequests.Get("https://tiles.example.org/1/0/0.png");

			request.Headers.Referrer.Should().BeNull();
		}

		[Test]
		public async Task get_string_sends_the_referer_and_returns_the_body()
		{
			SystemBehaviorConfig.ResgridBaseUrl = "https://app.resgrid.com";
			var handler = new CapturingHandler(HttpStatusCode.OK, "{\"version\":8}");
			using var client = new HttpClient(handler);

			var body = await MapProviderRequests.GetStringAsync(client, "https://api.mapbox.com/styles/v1/mapbox/streets-v12?access_token=pk.test", CancellationToken.None);

			body.Should().Be("{\"version\":8}");
			handler.Referer.Should().Be(new Uri("https://app.resgrid.com/"));
		}

		[Test]
		public async Task get_string_throws_on_a_refused_request_like_GetStringAsync()
		{
			SystemBehaviorConfig.ResgridBaseUrl = "https://app.resgrid.com";
			using var client = new HttpClient(new CapturingHandler(HttpStatusCode.Forbidden, "{\"message\":\"Forbidden\"}"));

			Func<Task> act = () => MapProviderRequests.GetStringAsync(client, "https://api.mapbox.com/styles/v1/mapbox/streets-v12?access_token=pk.test", CancellationToken.None);

			await act.Should().ThrowAsync<HttpRequestException>();
		}

		private sealed class CapturingHandler : HttpMessageHandler
		{
			private readonly HttpStatusCode _status;
			private readonly string _body;

			public CapturingHandler(HttpStatusCode status, string body)
			{
				_status = status;
				_body = body;
			}

			public Uri Referer { get; private set; }

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Referer = request.Headers.Referrer;
				return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body) });
			}
		}
	}
}
