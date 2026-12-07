using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Resgrid.Ai.FitCheck;
using Resgrid.Config;
using Resgrid.Framework;

namespace Resgrid.Web.Services.ApplicationCore.FitCheck
{
	/// <summary>
	/// Loads the capability catalog resgrid.com publishes for the fit check (<see cref="FitCheckConfig.CatalogUrl"/>) and keeps it
	/// in memory. A failed load is remembered for a minute so an outage of the site does not turn every visitor into a fetch.
	/// </summary>
	public class FitCheckCatalogProvider
	{
		/// <summary>The largest catalog body read, counted as it streams in.</summary>
		public const int MaxCatalogBytes = 512 * 1024;

		private const string CacheKey = "fitcheck:catalog";
		private const string FailureKey = "fitcheck:catalog:failed";
		private readonly IMemoryCache _cache;
		private readonly IHttpClientFactory _httpClientFactory;
		private readonly SemaphoreSlim _loadLock = new SemaphoreSlim(1, 1);

		/// <summary>Creates the provider over the process memory cache.</summary>
		public FitCheckCatalogProvider(IMemoryCache cache, IHttpClientFactory httpClientFactory)
		{
			_cache = cache;
			_httpClientFactory = httpClientFactory;
		}

		/// <summary>The catalog, or null when it cannot be loaded right now.</summary>
		public virtual async Task<FitCheckCatalog> GetAsync(CancellationToken cancellationToken)
		{
			if (_cache.TryGetValue(CacheKey, out FitCheckCatalog cached))
				return cached;
			if (_cache.TryGetValue(FailureKey, out _))
				return null;

			await _loadLock.WaitAsync(cancellationToken);
			try
			{
				if (_cache.TryGetValue(CacheKey, out cached))
					return cached;
				// A caller that waited here while another one failed to load must not repeat the slow fetch.
				if (_cache.TryGetValue(FailureKey, out _))
					return null;

				var catalog = await LoadAsync(cancellationToken);
				if (catalog == null)
				{
					_cache.Set(FailureKey, true, TimeSpan.FromMinutes(1));
					return null;
				}

				_cache.Set(CacheKey, catalog, TimeSpan.FromMinutes(Math.Max(1, FitCheckConfig.CatalogCacheMinutes)));
				return catalog;
			}
			finally
			{
				_loadLock.Release();
			}
		}

		/// <summary>
		/// The catalog URL when it is usable: absolute https, or http only to a loopback host (localhost, 127.0.0.0/8, ::1) for
		/// development. Anything else could let a network attacker rewrite the capabilities the AI may cite.
		/// </summary>
		public static Uri CatalogUri(string url)
		{
			if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri))
				return null;
			if (uri.Scheme == Uri.UriSchemeHttps)
				return uri;
			return uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback ? uri : null;
		}

		/// <summary>The error logged when a catalog leaves too little of the prompt for the visitor's description.</summary>
		public static string TooLargeMessage(FitCheckCatalog catalog, int roomTokens) =>
			$"The fit check catalog is too large for the prompt: {catalog.Capabilities.Count} capabilities and {catalog.Gaps.Count} known gaps " +
			$"leave {roomTokens} estimated tokens for the description, but a {FitCheckPrompt.MaxDescriptionLength}-character description needs " +
			$"{FitCheckPrompt.MinDescriptionTokens}. The fit check is unavailable until the published catalog is shortened (or " +
			"FitCheckPrompt's budget is revisited).";

		private async Task<FitCheckCatalog> LoadAsync(CancellationToken cancellationToken)
		{
			var uri = CatalogUri(FitCheckConfig.CatalogUrl);
			if (uri == null)
			{
				Logging.LogWarning("FitCheckConfig.CatalogUrl is not an absolute https URL (http is allowed only for localhost); the fit check is unavailable.");
				return null;
			}

			try
			{
				using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				timeout.CancelAfter(TimeSpan.FromSeconds(10));
				var client = _httpClientFactory.CreateClient();
				using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
				if (!response.IsSuccessStatusCode)
				{
					Logging.LogWarning($"The fit check catalog returned HTTP {(int)response.StatusCode}.");
					return null;
				}

				var json = await ReadBoundedAsync(response.Content, MaxCatalogBytes, timeout.Token);
				if (json == null)
				{
					Logging.LogWarning($"The fit check catalog is larger than {MaxCatalogBytes} bytes.");
					return null;
				}

				var catalog = FitCheckCatalog.Parse(json);
				var room = FitCheckPrompt.CatalogRoom(catalog);
				if (room < FitCheckPrompt.MinDescriptionTokens)
				{
					Logging.LogError(TooLargeMessage(catalog, room));
					return null;
				}

				return catalog;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogError(ex, "The fit check catalog could not be loaded.");
				return null;
			}
		}

		/// <summary>
		/// Reads the body as UTF-8, or null once it passes <paramref name="maxBytes"/>. The declared length is checked first, and
		/// the count is kept while streaming, so a chunked or mis-declared body is never buffered past the limit.
		/// </summary>
		public static async Task<string> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
		{
			if (content.Headers.ContentLength > maxBytes)
				return null;

			await using var source = await content.ReadAsStreamAsync(cancellationToken);
			using var body = new MemoryStream();
			var buffer = new byte[16 * 1024];
			int read;
			while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
			{
				if (body.Length + read > maxBytes)
					return null;
				body.Write(buffer, 0, read);
			}

			return new UTF8Encoding(false).GetString(body.GetBuffer(), 0, (int)body.Length).TrimStart('﻿');
		}
	}
}
