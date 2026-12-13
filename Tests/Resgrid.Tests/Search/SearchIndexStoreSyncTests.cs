using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using FluentAssertions;
using Lucene.Net.Store;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.Providers;
using Resgrid.Model.Search;
using Resgrid.Model.Services;
using Resgrid.Search;

namespace Resgrid.Tests.Search
{
	/// <summary>
	/// The object-store publish/pull cycle (Unified Search plan R7) against an in-memory store with S3 conditional-PUT
	/// semantics: a writer publishes after commit, a reader in another directory pulls and serves, superseded objects
	/// are pruned, a new writer pulls before it opens, and a manifest published elsewhere makes the next publish fail.
	/// </summary>
	[TestFixture]
	public class SearchIndexStoreSyncTests
	{
		private readonly List<string> _dirs = new List<string>();
		private readonly List<IDisposable> _hosts = new List<IDisposable>();

		[SetUp]
		public void SetUp()
		{
			SearchConfig.Enabled = true;
		}

		[TearDown]
		public void TearDown()
		{
			foreach (var host in _hosts) { try { host.Dispose(); } catch { } }
			_hosts.Clear();
			foreach (var dir in _dirs) { try { System.IO.Directory.Delete(dir, true); } catch { } }
			_dirs.Clear();
			SearchConfig.Enabled = false;
		}

		private string TempDir()
		{
			var dir = Path.Combine(Path.GetTempPath(), "rg-search-" + Guid.NewGuid().ToString("N"));
			System.IO.Directory.CreateDirectory(dir);
			_dirs.Add(dir);
			return dir;
		}

		private LuceneGlobalIndexHost Host(string dir, ISearchIndexStore store)
		{
			var host = new LuceneGlobalIndexHost(FSDirectory.Open(dir), true, store);
			_hosts.Add(host);
			return host;
		}

		[Test]
		public async Task Writer_publishes_reader_pulls_and_superseded_objects_are_pruned()
		{
			var store = new InMemorySearchIndexStore();
			var writer = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(writer);

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Brush fire on Ridge Rd") }, "1.0.0");
			await indexer.CommitAsync();

			store.Manifests.Should().ContainKey(SearchIndexNames.Global);
			var first = store.Manifests[SearchIndexNames.Global];
			first.Files.Select(f => f.Name).Should().Contain(n => n.StartsWith("segments_"));
			store.Objects[SearchIndexNames.Global].Keys.Should().BeEquivalentTo(first.Files.Select(f => f.Name));

			var reader = Host(TempDir(), store);
			(await reader.PullAsync()).Should().BeTrue();
			var search = new LuceneGlobalSearchService(reader);
			(await search.SearchAsync(1, new GlobalSearchQuery { Text = "brush" })).Hits.Should().ContainSingle();
			reader.LastSyncedRevision.Should().Be(first.Revision);

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Unit, "2", "Brush 41") }, "1.0.0");
			await indexer.ExpungeDeletesAsync(); // force-merge + commit + publish + prune

			var second = store.Manifests[SearchIndexNames.Global];
			second.Revision.Should().NotBe(first.Revision);
			store.Objects[SearchIndexNames.Global].Keys.Should().BeEquivalentTo(second.Files.Select(f => f.Name), "objects no longer referenced by the manifest are deleted");

			(await reader.PullAsync()).Should().BeTrue();
			(await search.SearchAsync(1, new GlobalSearchQuery { Text = "brush" })).Hits.Should().HaveCount(2);
			(await reader.PullAsync()).Should().BeFalse("nothing new to pull");
			System.IO.Directory.EnumerateFiles(reader.IndexPath).Select(Path.GetFileName).Where(n => n != "write.lock").Should().BeEquivalentTo(second.Files.Select(f => f.Name), "stale local files are removed after a pull");
		}

		[Test]
		public async Task A_new_writer_pulls_the_published_index_before_opening()
		{
			var store = new InMemorySearchIndexStore();
			var first = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(first);
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Note, "9", "Hydrant flow test") }, "1.0.0");
			await indexer.CommitAsync();
			first.Dispose();

			var replacement = Host(TempDir(), store);
			var replacementIndexer = new LuceneGlobalSearchIndexer(replacement);
			await replacementIndexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Note, "10", "Hydrant map") }, "1.0.0");
			await replacementIndexer.CommitAsync();

			var search = new LuceneGlobalSearchService(replacement);
			(await search.SearchAsync(1, new GlobalSearchQuery { Text = "hydrant" })).Hits.Should().HaveCount(2, "the replacement writer started from the published revision, not an empty directory");
		}

		[Test]
		public async Task Publish_fails_when_another_writer_published_first()
		{
			var store = new InMemorySearchIndexStore();
			var writer = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(writer);
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "First") }, "1.0.0");
			await indexer.CommitAsync();

			// Another writer swaps the manifest underneath us.
			var current = store.Manifests[SearchIndexNames.Global];
			await store.PutManifestAsync(SearchIndexNames.Global, new SearchIndexManifest { IndexName = SearchIndexNames.Global, Revision = "elsewhere", SegmentsGeneration = current.SegmentsGeneration, Files = current.Files }, current.ETag);

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "2", "Second") }, "1.0.0");
			Func<Task> act = () => indexer.CommitAsync();
			await act.Should().ThrowAsync<SearchIndexManifestConflictException>();
			store.Manifests[SearchIndexNames.Global].Revision.Should().Be("elsewhere", "the losing writer never overwrites the other writer's manifest");
		}

		[Test]
		public async Task Two_publishes_on_one_host_run_in_turn_instead_of_conflicting_with_each_other()
		{
			// The publish lease admits its own owner (machine:pid), so overlapping sweeps in one worker both published. Both
			// read the same manifest ETag, the second PUT took a 412 from the first, and its reset wiped the index.
			var store = new InMemorySearchIndexStore();
			var holding = new HoldNextManifestPutStore(store);
			var writer = Host(TempDir(), holding);
			var indexer = new LuceneGlobalSearchIndexer(writer);
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Brush fire on Ridge Rd") }, "1.0.0");
			await indexer.CommitAsync();

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Unit, "2", "Brush 41") }, "1.0.0");
			writer.Commit();
			holding.Arm();
			var first = writer.PublishAsync("first");
			await holding.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));

			var second = writer.PublishAsync("second");
			await Task.Delay(100);
			second.IsCompleted.Should().BeFalse("the second publish waits for the first instead of reading the same ETag");

			holding.Release();
			(await first).Should().NotBeNull();
			var published = await second;

			published.Should().NotBeNull();
			store.Manifests[SearchIndexNames.Global].Revision.Should().Be(published.Revision);
			writer.LastSyncedRevision.Should().Be(published.Revision);
		}

		[Test]
		public async Task A_conflict_reset_waits_for_a_publish_still_in_flight_on_the_same_host()
		{
			// RESGRID-WEBJOBS (trace eb1ef3a0): one sweep's reset disposed the writer, nulled the snapshot policy and wiped the
			// local files while another sweep's publish was mid-flight; that publish then failed with FileNotFoundException,
			// "commit gen=N is not currently snapshotted", ObjectDisposedException or NullReferenceException at the release.
			var store = new InMemorySearchIndexStore();
			var holding = new HoldNextManifestPutStore(store);
			var writer = Host(TempDir(), holding);
			var indexer = new LuceneGlobalSearchIndexer(writer);
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Brush fire on Ridge Rd") }, "1.0.0");
			await indexer.CommitAsync();

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Unit, "2", "Brush 41") }, "1.0.0");
			writer.Commit();
			holding.Arm();
			var publish = writer.PublishAsync("in-flight");
			await holding.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));

			var reset = writer.ResetFromStoreAsync();
			await Task.Delay(100);
			reset.IsCompleted.Should().BeFalse("the reset must not dispose the writer or wipe the files under a running publish");

			holding.Release();
			var published = await publish;
			await reset;

			published.Should().NotBeNull();
			store.Manifests[SearchIndexNames.Global].Revision.Should().Be(published.Revision);
			writer.LastSyncedRevision.Should().Be(published.Revision, "the reset pulls what the in-flight publish put");
			var search = new LuceneGlobalSearchService(writer);
			(await search.SearchAsync(1, new GlobalSearchQuery { Text = "brush" })).Hits.Should().HaveCount(2);
		}

		[Test]
		public async Task A_fresh_reader_pulls_when_availability_is_checked()
		{
			// UnifiedSearchService checks IsAvailable before it ever calls SearchAsync, so a reader whose local cache starts
			// empty (a new web pod) never reached GetSearcherManager and never pulled: the index stayed unavailable for good.
			var store = new InMemorySearchIndexStore();
			var writer = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(writer);
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Brush fire on Ridge Rd") }, "1.0.0");
			await indexer.CommitAsync();

			var reader = Host(TempDir(), store);
			var search = new LuceneGlobalSearchService(reader);
			System.IO.Directory.EnumerateFiles(reader.IndexPath).Should().BeEmpty("the reader starts with an empty local cache");

			var deadline = DateTime.UtcNow.AddSeconds(10);
			while (!search.IsAvailable && DateTime.UtcNow < deadline)
				await Task.Delay(10);

			search.IsAvailable.Should().BeTrue("the availability check starts the first pull");
			reader.LastSyncedRevision.Should().Be(store.Manifests[SearchIndexNames.Global].Revision);
			(await search.SearchAsync(1, new GlobalSearchQuery { Text = "brush" })).Hits.Should().ContainSingle();
		}

		[Test]
		public async Task A_failing_store_is_not_polled_on_every_reader_call()
		{
			// The anonymous health endpoint calls GetSearcherManager on every probe; with no revision applied yet each call
			// used to force a pull, so a store rejecting every request (e.g. SignatureDoesNotMatch) was hit once per probe.
			var store = new FailingSearchIndexStore();
			var reader = Host(TempDir(), store);

			reader.GetSearcherManager().Should().BeNull("nothing has been pulled");
			var deadline = DateTime.UtcNow.AddSeconds(10);
			while (store.ManifestReads == 0 && DateTime.UtcNow < deadline)
				await Task.Delay(10);
			store.ManifestReads.Should().Be(1, "a fresh reader pulls on first use");
			await Task.Delay(100); // let the failed pull complete so the next call is not merely skipped as in-flight

			for (var i = 0; i < 25; i++)
			{
				reader.GetSearcherManager().Should().BeNull();
				reader.MaybeRefresh();
			}
			await Task.Delay(100);

			store.ManifestReads.Should().Be(1, "retries wait for ReaderPullSeconds (and back off) instead of firing on every call");
			reader.LastSyncedRevision.Should().BeNull();
		}

		[Test]
		public async Task A_pull_overtaken_by_a_publish_and_prune_restarts_on_the_newer_manifest()
		{
			// RESGRID-API-9S: the reader read manifest N, the writer published N+1 and pruned N's superseded objects,
			// and the reader's next download came back NoSuchKey.
			var store = new InMemorySearchIndexStore();
			var writer = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(writer);
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Brush fire on Ridge Rd") }, "1.0.0");
			await indexer.CommitAsync();
			var first = store.Manifests[SearchIndexNames.Global];

			var racing = new PublishBeforeFirstDownloadStore(store, async () =>
			{
				await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Unit, "2", "Brush 41") }, "1.0.0");
				await indexer.ExpungeDeletesAsync();
			});
			var reader = Host(TempDir(), racing);

			(await reader.PullAsync()).Should().BeTrue();

			var second = store.Manifests[SearchIndexNames.Global];
			second.Revision.Should().NotBe(first.Revision);
			first.Files.Select(f => f.Name).Except(second.Files.Select(f => f.Name)).Should().NotBeEmpty("the race needs an object the first manifest named to have been pruned");
			reader.LastSyncedRevision.Should().Be(second.Revision);
			var search = new LuceneGlobalSearchService(reader);
			(await search.SearchAsync(1, new GlobalSearchQuery { Text = "brush" })).Hits.Should().HaveCount(2);
			System.IO.Directory.EnumerateFiles(reader.IndexPath).Select(Path.GetFileName).Where(n => n != "write.lock").Should().BeEquivalentTo(second.Files.Select(f => f.Name), "files from the abandoned attempt are cleaned up");
		}

		[Test]
		public async Task A_missing_object_under_an_unchanged_manifest_still_fails_the_pull()
		{
			var store = new InMemorySearchIndexStore();
			var writer = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(writer);
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Brush fire on Ridge Rd") }, "1.0.0");
			await indexer.CommitAsync();

			var victim = store.Manifests[SearchIndexNames.Global].Files.First(f => !f.Name.StartsWith("segments_")).Name;
			await store.DeleteFilesAsync(SearchIndexNames.Global, new[] { victim });

			var reader = Host(TempDir(), store);
			Func<Task> act = () => reader.PullAsync();
			await act.Should().ThrowAsync<SearchIndexObjectNotFoundException>("a manifest naming an object that was never there is a broken publish, not a race");
			reader.LastSyncedRevision.Should().BeNull();
		}

		[Test]
		public async Task Without_a_store_commit_is_local_only()
		{
			var writer = Host(TempDir(), null);
			var indexer = new LuceneGlobalSearchIndexer(writer);
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Local only") }, "1.0.0");
			await indexer.CommitAsync();
			writer.StoreEnabled.Should().BeFalse();
			writer.LastSyncedRevision.Should().BeNull();
		}

		[Test]
		public async Task Publish_and_superseded_pruning_succeed_when_store_listing_times_out()
		{
			// QA RustFS returns 500 InternalError ("Io error: timeout") on ListObjectsV2 during PublishCoreAsync.
			// Publishing and pruning superseded manifest objects must not depend on ListFilesAsync.
			var inner = new InMemorySearchIndexStore();
			var store = new ObservedSearchIndexStore(inner)
			{
				FailListWith = () => new AmazonS3Exception("Io error: timeout")
				{
					StatusCode = HttpStatusCode.InternalServerError,
					ErrorCode = "InternalError"
				}
			};
			var writer = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(writer);

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Brush fire on Ridge Rd") }, "1.0.0");
			await indexer.CommitAsync();

			var first = inner.Manifests[SearchIndexNames.Global];
			first.Should().NotBeNull();
			store.ListCalls.Should().Be(1, "the periodic orphan sweep may attempt one bounded list");
			store.LastListTokenCanBeCanceled.Should().BeTrue("the best-effort orphan sweep must bound list duration with a timeout token");

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Unit, "2", "Brush 41") }, "1.0.0");
			await indexer.ExpungeDeletesAsync();

			var second = inner.Manifests[SearchIndexNames.Global];
			second.Revision.Should().NotBe(first.Revision);
			inner.Objects[SearchIndexNames.Global].Keys.Should().BeEquivalentTo(second.Files.Select(f => f.Name),
				"superseded files from the prior manifest must still be pruned without ListFilesAsync");
			store.ListCalls.Should().Be(1, "a failed orphan sweep backs off instead of retrying on every publish");

			var reader = Host(TempDir(), inner);
			(await reader.PullAsync()).Should().BeTrue();
			var search = new LuceneGlobalSearchService(reader);
			(await search.SearchAsync(1, new GlobalSearchQuery { Text = "brush" })).Hits.Should().HaveCount(2);
		}

		[Test]
		public async Task Publish_skips_already_published_immutable_segments_without_listing_the_bucket()
		{
			var inner = new InMemorySearchIndexStore();
			var store = new ObservedSearchIndexStore(inner);
			var writer = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(writer);

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Brush fire on Ridge Rd") }, "1.0.0");
			await indexer.CommitAsync();
			var firstImmutable = inner.Manifests[SearchIndexNames.Global].Files
				.Select(f => f.Name)
				.Where(n => !n.StartsWith("segments_", StringComparison.Ordinal))
				.ToHashSet(StringComparer.Ordinal);
			firstImmutable.Should().NotBeEmpty();

			store.UploadedFiles.Clear();
			var listCallsAfterFirst = store.ListCalls;

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Unit, "2", "Engine 7") }, "1.0.0");
			await indexer.CommitAsync();

			store.ListCalls.Should().Be(listCallsAfterFirst, "steady-state publishes do not list the bucket");
			store.UploadedFiles.Should().NotIntersectWith(firstImmutable, "immutable segments already referenced by the published manifest are not re-uploaded");
			var second = inner.Manifests[SearchIndexNames.Global];
			inner.Objects[SearchIndexNames.Global].Keys.Should().BeEquivalentTo(second.Files.Select(f => f.Name));
		}

		[Test]
		public async Task Manifest_conflict_on_an_unsynced_writer_refuses_before_uploading_orphan_segments()
		{
			var inner = new InMemorySearchIndexStore();
			var firstWriter = Host(TempDir(), inner);
			var firstIndexer = new LuceneGlobalSearchIndexer(firstWriter);
			await firstIndexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "First revision") }, "1.0.0");
			await firstIndexer.CommitAsync();
			var publishedBefore = inner.Objects[SearchIndexNames.Global].Keys.ToHashSet(StringComparer.Ordinal);

			// Replacement writer boots while the store is temporarily unreachable, so its startup pull fails.
			var observed = new ObservedSearchIndexStore(inner) { FailNextGetManifestCount = 1 };
			var replacement = Host(TempDir(), observed);
			var replacementIndexer = new LuceneGlobalSearchIndexer(replacement);
			await replacementIndexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "2", "Unrelated local write") }, "1.0.0");
			observed.UploadedFiles.Clear();

			Func<Task> act = () => replacementIndexer.CommitAsync();
			await act.Should().ThrowAsync<SearchIndexManifestConflictException>();
			observed.UploadedFiles.Should().BeEmpty("a conflict check runs before uploading segment files so rejected publishes do not leak orphans");
			inner.Objects[SearchIndexNames.Global].Keys.Should().BeEquivalentTo(publishedBefore);
		}

		[Test]
		public async Task Failed_superseded_delete_is_retried_on_the_next_publish_even_when_listing_fails()
		{
			var inner = new InMemorySearchIndexStore();
			var store = new ObservedSearchIndexStore(inner)
			{
				FailListWith = () => new AmazonS3Exception("Io error: timeout")
				{
					StatusCode = HttpStatusCode.InternalServerError,
					ErrorCode = "InternalError"
				}
			};
			var writer = Host(TempDir(), store);
			var indexer = new LuceneGlobalSearchIndexer(writer);

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Initial record") }, "1.0.0");
			await indexer.CommitAsync();
			var firstFiles = inner.Manifests[SearchIndexNames.Global].Files.Select(f => f.Name).ToList();

			// Fail DeleteFilesAsync once during the expunge publish; the exception must propagate so erasure is not acknowledged.
			store.FailNextDeleteCount = 1;
			await indexer.DeleteAsync(1, SearchEntityTypes.Call, "1");
			Func<Task> expunge = () => indexer.ExpungeDeletesAsync();
			await expunge.Should().ThrowAsync<InvalidOperationException>();
			inner.Objects[SearchIndexNames.Global].Keys.Should().Contain(firstFiles, "the failed delete left revision 1's superseded files behind");

			// Next publish succeeds and prunes both the previously failed superseded files and revision 2's superseded files.
			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "2", "Replacement record") }, "1.0.0");
			await indexer.ExpungeDeletesAsync();

			var third = inner.Manifests[SearchIndexNames.Global];
			inner.Objects[SearchIndexNames.Global].Keys.Should().BeEquivalentTo(third.Files.Select(f => f.Name),
				"pending deletes from the earlier failed prune are retried without requiring ListFilesAsync");
		}

		[Test]
		public async Task Periodic_orphan_sweep_cleans_unreferenced_objects_left_by_an_interrupted_upload()
		{
			var inner = new InMemorySearchIndexStore();
			inner.Objects[SearchIndexNames.Global] = new Dictionary<string, byte[]>
			{
				["_abandoned.cfs"] = new byte[] { 1, 2, 3 }
			};
			var writer = Host(TempDir(), inner);
			var indexer = new LuceneGlobalSearchIndexer(writer);

			await indexer.IndexAsync(new[] { GlobalSearchTests.Projection(1, SearchEntityTypes.Call, "1", "Clean publish") }, "1.0.0");
			await indexer.CommitAsync();

			var manifest = inner.Manifests[SearchIndexNames.Global];
			inner.Objects[SearchIndexNames.Global].Keys.Should().BeEquivalentTo(manifest.Files.Select(f => f.Name),
				"unreferenced orphan objects are still swept when ListFilesAsync succeeds");
		}
	}

	/// <summary>Wraps an in-memory store to count operations and inject targeted failures on list, manifest read, or delete.</summary>
	public sealed class ObservedSearchIndexStore : ISearchIndexStore
	{
		private readonly ISearchIndexStore _inner;

		public ObservedSearchIndexStore(ISearchIndexStore inner)
		{
			_inner = inner;
		}

		public Func<Exception> FailListWith { get; set; }
		public int FailNextGetManifestCount { get; set; }
		public int FailNextDeleteCount { get; set; }
		public int ListCalls { get; private set; }
		public bool LastListTokenCanBeCanceled { get; private set; }
		public List<string> UploadedFiles { get; } = new List<string>();

		public bool Enabled => _inner.Enabled;

		public Task<SearchIndexManifest> GetManifestAsync(string indexName, CancellationToken cancellationToken = default)
		{
			if (FailNextGetManifestCount > 0)
			{
				FailNextGetManifestCount--;
				return Task.FromException<SearchIndexManifest>(new InvalidOperationException("transient store outage"));
			}
			return _inner.GetManifestAsync(indexName, cancellationToken);
		}

		public Task<HashSet<string>> ListFilesAsync(string indexName, CancellationToken cancellationToken = default)
		{
			ListCalls++;
			LastListTokenCanBeCanceled = cancellationToken.CanBeCanceled;
			if (FailListWith != null)
				return Task.FromException<HashSet<string>>(FailListWith());
			return _inner.ListFilesAsync(indexName, cancellationToken);
		}

		public Task UploadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default)
		{
			UploadedFiles.Add(fileName);
			return _inner.UploadFileAsync(indexName, fileName, localPath, cancellationToken);
		}

		public Task DownloadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default) =>
			_inner.DownloadFileAsync(indexName, fileName, localPath, cancellationToken);

		public Task DeleteFilesAsync(string indexName, IEnumerable<string> fileNames, CancellationToken cancellationToken = default)
		{
			if (FailNextDeleteCount > 0)
			{
				FailNextDeleteCount--;
				return Task.FromException(new InvalidOperationException("transient delete outage"));
			}
			return _inner.DeleteFilesAsync(indexName, fileNames, cancellationToken);
		}

		public Task<SearchIndexManifest> PutManifestAsync(string indexName, SearchIndexManifest manifest, string expectedETag, CancellationToken cancellationToken = default) =>
			_inner.PutManifestAsync(indexName, manifest, expectedETag, cancellationToken);
	}

	/// <summary>A store that rejects every request, as one with a bad secret key does; counts manifest reads.</summary>
	public sealed class FailingSearchIndexStore : ISearchIndexStore
	{
		private int _manifestReads;

		public int ManifestReads => Volatile.Read(ref _manifestReads);

		public bool Enabled => true;

		public Task<SearchIndexManifest> GetManifestAsync(string indexName, CancellationToken cancellationToken = default)
		{
			Interlocked.Increment(ref _manifestReads);
			return Task.FromException<SearchIndexManifest>(new InvalidOperationException("SignatureDoesNotMatch"));
		}

		public Task<HashSet<string>> ListFilesAsync(string indexName, CancellationToken cancellationToken = default) => throw new InvalidOperationException("SignatureDoesNotMatch");

		public Task UploadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default) => throw new InvalidOperationException("SignatureDoesNotMatch");

		public Task DownloadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default) => throw new InvalidOperationException("SignatureDoesNotMatch");

		public Task DeleteFilesAsync(string indexName, IEnumerable<string> fileNames, CancellationToken cancellationToken = default) => throw new InvalidOperationException("SignatureDoesNotMatch");

		public Task<SearchIndexManifest> PutManifestAsync(string indexName, SearchIndexManifest manifest, string expectedETag, CancellationToken cancellationToken = default) => throw new InvalidOperationException("SignatureDoesNotMatch");
	}

	/// <summary>Runs a writer step once, after the reader has read the manifest but before its first download.</summary>
	public sealed class PublishBeforeFirstDownloadStore : ISearchIndexStore
	{
		private readonly ISearchIndexStore _inner;
		private readonly Func<Task> _beforeFirstDownload;
		private int _downloads;

		public PublishBeforeFirstDownloadStore(ISearchIndexStore inner, Func<Task> beforeFirstDownload)
		{
			_inner = inner;
			_beforeFirstDownload = beforeFirstDownload;
		}

		public bool Enabled => true;

		public Task<SearchIndexManifest> GetManifestAsync(string indexName, CancellationToken cancellationToken = default) => _inner.GetManifestAsync(indexName, cancellationToken);

		public Task<HashSet<string>> ListFilesAsync(string indexName, CancellationToken cancellationToken = default) => _inner.ListFilesAsync(indexName, cancellationToken);

		public Task UploadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default) => _inner.UploadFileAsync(indexName, fileName, localPath, cancellationToken);

		public async Task DownloadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default)
		{
			if (Interlocked.Increment(ref _downloads) == 1)
				await _beforeFirstDownload();
			await _inner.DownloadFileAsync(indexName, fileName, localPath, cancellationToken);
		}

		public Task DeleteFilesAsync(string indexName, IEnumerable<string> fileNames, CancellationToken cancellationToken = default) => _inner.DeleteFilesAsync(indexName, fileNames, cancellationToken);

		public Task<SearchIndexManifest> PutManifestAsync(string indexName, SearchIndexManifest manifest, string expectedETag, CancellationToken cancellationToken = default) => _inner.PutManifestAsync(indexName, manifest, expectedETag, cancellationToken);
	}

	/// <summary>After <see cref="Arm"/>, parks the next manifest PUT until <see cref="Release"/>: a publish that has already read its ETag.</summary>
	public sealed class HoldNextManifestPutStore : ISearchIndexStore
	{
		private readonly ISearchIndexStore _inner;
		private readonly TaskCompletionSource<bool> _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _armed;

		public HoldNextManifestPutStore(ISearchIndexStore inner)
		{
			_inner = inner;
		}

		public TaskCompletionSource<bool> Held { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

		public void Arm() => Volatile.Write(ref _armed, 1);

		public void Release() => _release.TrySetResult(true);

		public bool Enabled => true;

		public Task<SearchIndexManifest> GetManifestAsync(string indexName, CancellationToken cancellationToken = default) => _inner.GetManifestAsync(indexName, cancellationToken);

		public Task<HashSet<string>> ListFilesAsync(string indexName, CancellationToken cancellationToken = default) => _inner.ListFilesAsync(indexName, cancellationToken);

		public Task UploadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default) => _inner.UploadFileAsync(indexName, fileName, localPath, cancellationToken);

		public Task DownloadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default) => _inner.DownloadFileAsync(indexName, fileName, localPath, cancellationToken);

		public Task DeleteFilesAsync(string indexName, IEnumerable<string> fileNames, CancellationToken cancellationToken = default) => _inner.DeleteFilesAsync(indexName, fileNames, cancellationToken);

		public async Task<SearchIndexManifest> PutManifestAsync(string indexName, SearchIndexManifest manifest, string expectedETag, CancellationToken cancellationToken = default)
		{
			if (Interlocked.Exchange(ref _armed, 0) == 1)
			{
				Held.TrySetResult(true);
				await _release.Task;
			}
			return await _inner.PutManifestAsync(indexName, manifest, expectedETag, cancellationToken);
		}
	}

	/// <summary>S3 semantics in memory: immutable objects, one manifest per index, If-None-Match:* / If-Match on the manifest.</summary>
	public sealed class InMemorySearchIndexStore : ISearchIndexStore
	{
		private readonly object _sync = new object();
		private int _etag;

		public Dictionary<string, Dictionary<string, byte[]>> Objects { get; } = new Dictionary<string, Dictionary<string, byte[]>>();
		public Dictionary<string, SearchIndexManifest> Manifests { get; } = new Dictionary<string, SearchIndexManifest>();

		public bool Enabled => true;

		public Task<SearchIndexManifest> GetManifestAsync(string indexName, CancellationToken cancellationToken = default)
		{
			lock (_sync)
			{
				return Task.FromResult(Manifests.TryGetValue(indexName, out var m) ? Clone(m) : null);
			}
		}

		public Task<HashSet<string>> ListFilesAsync(string indexName, CancellationToken cancellationToken = default)
		{
			lock (_sync)
			{
				return Task.FromResult(Objects.TryGetValue(indexName, out var files) ? new HashSet<string>(files.Keys) : new HashSet<string>());
			}
		}

		public Task UploadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default)
		{
			var bytes = File.ReadAllBytes(localPath);
			lock (_sync)
			{
				if (!Objects.TryGetValue(indexName, out var files))
					Objects[indexName] = files = new Dictionary<string, byte[]>();
				files[fileName] = bytes;
			}
			return Task.CompletedTask;
		}

		public Task DownloadFileAsync(string indexName, string fileName, string localPath, CancellationToken cancellationToken = default)
		{
			byte[] bytes;
			lock (_sync)
			{
				if (!Objects.TryGetValue(indexName, out var files) || !files.TryGetValue(fileName, out bytes))
					throw new SearchIndexObjectNotFoundException(indexName, fileName, $"NoSuchKey: {fileName}");
			}
			File.WriteAllBytes(localPath, bytes);
			return Task.CompletedTask;
		}

		public Task DeleteFilesAsync(string indexName, IEnumerable<string> fileNames, CancellationToken cancellationToken = default)
		{
			lock (_sync)
			{
				if (Objects.TryGetValue(indexName, out var files))
					foreach (var name in fileNames) files.Remove(name);
			}
			return Task.CompletedTask;
		}

		public Task<SearchIndexManifest> PutManifestAsync(string indexName, SearchIndexManifest manifest, string expectedETag, CancellationToken cancellationToken = default)
		{
			lock (_sync)
			{
				Manifests.TryGetValue(indexName, out var current);
				if (expectedETag == null && current != null)
					throw new SearchIndexManifestConflictException(indexName, "manifest exists");
				if (expectedETag != null && (current == null || current.ETag != expectedETag))
					throw new SearchIndexManifestConflictException(indexName, "etag mismatch");
				var stored = Clone(manifest);
				stored.ETag = "\"" + (++_etag) + "\"";
				Manifests[indexName] = stored;
				manifest.ETag = stored.ETag;
				return Task.FromResult(manifest);
			}
		}

		private static SearchIndexManifest Clone(SearchIndexManifest m)
		{
			return new SearchIndexManifest
			{
				IndexName = m.IndexName,
				Revision = m.Revision,
				SegmentsGeneration = m.SegmentsGeneration,
				SchemaVersion = m.SchemaVersion,
				PublishedOnUtc = m.PublishedOnUtc,
				PublishedBy = m.PublishedBy,
				Files = (m.Files ?? new List<SearchIndexManifestFile>()).Select(f => new SearchIndexManifestFile { Name = f.Name, Length = f.Length }).ToList(),
				ETag = m.ETag
			};
		}
	}
}
