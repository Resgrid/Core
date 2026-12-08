using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Academy;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Reads the Academy's published video list (<c>{AcademyUrl}site-manifest.json</c>) and keeps it in the process for an hour. The Academy
	/// Pages site serves no video files: each one is a content-addressed GitHub Release asset that the site manifest maps from its relative
	/// media path. A stale list is returned at once while a fresh copy is fetched in the background, so only a process's first call waits.
	/// A bundled media pack (<c>AcademyMediaUrl</c>) is laid out by path and needs no list. An Academy without a site manifest (404) also
	/// serves its files by path; any other failure leaves the list unknown (null) until it can be read, and is retried after five minutes.
	/// </summary>
	public class AcademyMediaService : IAcademyMediaService
	{
		private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);
		private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);
		private const long MaxManifestBytes = 4 * 1024 * 1024;
		private static readonly TimeSpan BodyReadTimeout = TimeSpan.FromSeconds(10);

		private static readonly Lazy<HttpClient> Client = new Lazy<HttpClient>(() =>
		{
			var client = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15), AutomaticDecompression = DecompressionMethods.All })
			{
				Timeout = TimeSpan.FromSeconds(10)
			};
			client.DefaultRequestHeaders.UserAgent.ParseAdd("Resgrid/1.0 (+https://resgrid.com)");
			return client;
		});

		private static readonly SemaphoreSlim FetchLock = new SemaphoreSlim(1, 1);
		private static Snapshot _snapshot;
		private static int _refreshing;

		private sealed class Snapshot
		{
			public string Site { get; init; }
			public IReadOnlyDictionary<string, string> Videos { get; init; }
			public DateTime ExpiresOn { get; init; }
		}

		public async Task<IReadOnlyDictionary<string, string>> GetPublishedVideosAsync(CancellationToken cancellationToken = default)
		{
			if (!string.IsNullOrWhiteSpace(Config.SystemBehaviorConfig.AcademyMediaUrl))
				return new Dictionary<string, string>();
			var site = AcademyCatalog.HomeUrl(Config.SystemBehaviorConfig.AcademyUrl);
			if (site == null)
				return new Dictionary<string, string>();

			var current = _snapshot;
			if (current != null && current.Site == site)
			{
				if (current.ExpiresOn <= DateTime.UtcNow && Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0)
				{
					// Stale: answer with what was read and refresh without holding up the caller (no request state is used).
					_ = Task.Run(async () =>
					{
						try
						{
							await RefreshAsync(site, CancellationToken.None);
						}
						finally
						{
							Interlocked.Exchange(ref _refreshing, 0);
						}
					});
				}
				return current.Videos;
			}

			// The first read in this process (or after the Academy moved): concurrent callers wait for the one fetch.
			return await RefreshAsync(site, cancellationToken);
		}

		private static async Task<IReadOnlyDictionary<string, string>> RefreshAsync(string site, CancellationToken cancellationToken)
		{
			await FetchLock.WaitAsync(cancellationToken);
			try
			{
				var previous = _snapshot != null && _snapshot.Site == site ? _snapshot : null;
				if (previous != null && previous.ExpiresOn > DateTime.UtcNow)
					return previous.Videos;

				IReadOnlyDictionary<string, string> videos;
				var expires = DateTime.UtcNow.Add(Fresh);
				try
				{
					videos = await FetchAsync(site, cancellationToken);
				}
				catch (Exception ex) when ((ex is HttpRequestException || ex is IOException || ex is OperationCanceledException || ex is InvalidOperationException)
					&& !cancellationToken.IsCancellationRequested)
				{
					// A caller that gave up is not an outage: its cancellation propagates and the list is not marked for the retry interval.
					// IOException covers a connection reset while the body streams in (HttpIOException derives from it).
					// Unreachable for now: keep the list read before (or stay unknown) and try again shortly.
					Framework.Logging.LogInfo($"Reading the Academy media list from {site}{AcademyManifests.SiteManifestFile} failed: {ex.Message}");
					videos = previous?.Videos;
					expires = DateTime.UtcNow.Add(RetryAfterFailure);
				}

				_snapshot = new Snapshot { Site = site, Videos = videos, ExpiresOn = expires };
				return videos;
			}
			finally
			{
				FetchLock.Release();
			}
		}

		private static async Task<IReadOnlyDictionary<string, string>> FetchAsync(string site, CancellationToken cancellationToken)
		{
			using var response = await Client.Value.GetAsync(site + AcademyManifests.SiteManifestFile, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
			// No site manifest: an Academy (or a mirror) that serves its media at the manifests' relative paths.
			if (response.StatusCode == HttpStatusCode.NotFound)
				return new Dictionary<string, string>();
			response.EnsureSuccessStatusCode();
			if (response.Content.Headers.ContentLength > MaxManifestBytes)
				throw new InvalidOperationException("The Academy site manifest is larger than expected.");

			// HttpClient.Timeout ends once the headers arrive (ResponseHeadersRead), so the body gets its own deadline: a stalled body must
			// not hold FetchLock for callers that passed no token (the background refresh passes none).
			using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			bodyDeadline.CancelAfter(BodyReadTimeout);
			var json = await ReadBoundedAsync(response.Content, bodyDeadline.Token);

			// A 200 that is not a site manifest (an error or login page) keeps the list read before instead of replacing it.
			if (!AcademyManifests.TryParsePublishedVideos(json, site, out var videos))
				throw new InvalidOperationException("The Academy answered with something that is not a site manifest.");
			return videos;
		}

		/// <summary>The body as UTF-8 text, refusing it once it passes <see cref="MaxManifestBytes"/> bytes (a missing Content-Length included).</summary>
		private static async Task<string> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
		{
			await using var stream = await content.ReadAsStreamAsync(cancellationToken);
			using var buffer = new MemoryStream();
			var chunk = new byte[81920];
			int read;
			while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken)) > 0)
			{
				if (buffer.Length + read > MaxManifestBytes)
					throw new InvalidOperationException("The Academy site manifest is larger than expected.");
				buffer.Write(chunk, 0, read);
			}
			return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
		}
	}
}
