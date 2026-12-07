using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;

namespace Resgrid.Services
{
	/// <summary>
	/// GET requests the server makes to map providers (Mapbox, MapTiler, TileServer GL) on the website's behalf: static map
	/// images, style previews, style JSON and TileJSON. The public tokens these use are normally URL-restricted to the
	/// Resgrid site, and the provider enforces that on the Referer, so a server-side request without one is refused (Mapbox
	/// answers 403) and the Mapping Settings previews fell back to an empty grey image. Each request carries the website's
	/// origin, the same Referer a member's browser sends for these URLs.
	/// </summary>
	public static class MapProviderRequests
	{
		/// <summary>A GET for the URL with the website's Referer (none when SystemBehaviorConfig.ResgridBaseUrl is not a URL).</summary>
		public static HttpRequestMessage Get(string url)
		{
			var request = new HttpRequestMessage(HttpMethod.Get, url);

			var referer = WebsiteReferer();
			if (referer != null)
				request.Headers.Referrer = referer;

			return request;
		}

		/// <summary>The origin of SystemBehaviorConfig.ResgridBaseUrl ending in "/", e.g. https://app.resgrid.com/; null when unset or not http(s).</summary>
		public static Uri WebsiteReferer()
		{
			var baseUrl = SystemBehaviorConfig.ResgridBaseUrl?.Trim();
			if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
			    (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
				return null;

			return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
		}

		/// <summary>HttpClient.GetStringAsync with the website's Referer; throws HttpRequestException on a non-success status.</summary>
		public static async Task<string> GetStringAsync(HttpClient client, string url, CancellationToken cancellationToken)
		{
			using var request = Get(url);
			using var response = await client.SendAsync(request, cancellationToken);
			response.EnsureSuccessStatusCode();

			return await response.Content.ReadAsStringAsync(cancellationToken);
		}
	}
}
