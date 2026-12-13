using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lucene.Net.Analysis;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Store;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Providers;
using Resgrid.Model.Search;
using Directory = Lucene.Net.Store.Directory;

namespace Resgrid.Search
{
	/// <summary>
	/// The shared Lucene host, one process-wide instance per index (Unified Search plan section 3.4, R7). The worker
	/// process opens the single IndexWriter and reads near-real-time through it; every other process opens a
	/// read-only SearcherManager over the committed segments. The live directory is always local. When the object
	/// store is enabled the writer publishes every commit (immutable segment files first, then segments_N, then the
	/// manifest with a conditional PUT) and readers pull the manifest into their local cache; without a store the
	/// single shared directory and Lucene's own file locking coordinate the processes as before.
	/// </summary>
	public class LuceneIndexHost : IDisposable
	{
		private const string ManifestFileName = "manifest.json";
		private const string LockFileName = "write.lock";
		private static readonly TimeSpan OrphanedTempAge = TimeSpan.FromHours(1);
		private static readonly TimeSpan MaxPullBackoff = TimeSpan.FromMinutes(10);
		private static readonly TimeSpan PullFailureReportInterval = TimeSpan.FromHours(6);
		private static readonly TimeSpan OrphanSweepInterval = TimeSpan.FromHours(1);
		private static readonly TimeSpan MaxOrphanSweepBackoff = TimeSpan.FromHours(6);
		private static readonly TimeSpan OrphanSweepTimeout = TimeSpan.FromSeconds(15);
		private const int MaxSupersededPullRestarts = 3;

		private readonly object _sync = new object();
		private readonly object _writerSyncGate = new object();

		/// <summary>
		/// Serializes publishes and conflict resets on this host. Both run outside <c>_sync</c> while they upload or pull, and
		/// the publish lease admits its own owner, so two callers in one process got in together: they read the same manifest
		/// ETag and the loser took a 412 from itself, and its reset then disposed the writer, nulled the snapshot policy and
		/// wiped the segment files the other publish was still uploading (RESGRID-WEBJOBS NRE at the snapshot release).
		/// </summary>
		private readonly SemaphoreSlim _publishGate = new SemaphoreSlim(1, 1);
		private readonly bool _ownsDirectory;
		private readonly ISearchIndexStore _store;
		private readonly string _localPathOverride;
		private Directory _directory;
		private IndexWriter _writer;
		private SnapshotDeletionPolicy _snapshots;
		private SearcherManager _searcherManager;
		private bool _searcherIsNrt;
		private bool _writerSyncedFromStore;
		private bool _disposed;

		private string _appliedRevision;
		private long _appliedGeneration = -1;
		private string _manifestETag;
		private HashSet<string> _publishedFiles = new HashSet<string>(StringComparer.Ordinal);
		private HashSet<string> _pendingPruneFiles = new HashSet<string>(StringComparer.Ordinal);
		private DateTime _nextOrphanSweepUtc = DateTime.MinValue;
		private int _consecutiveOrphanSweepFailures;
		private DateTime _lastPullAttemptUtc = DateTime.MinValue;
		private int _consecutivePullFailures;
		private DateTime _lastPullFailureReportUtc = DateTime.MinValue;
		private Task _pullTask;

		/// <summary>Production constructor: the configured local path under SearchConfig.IndexPath.</summary>
		public LuceneIndexHost(string indexName, Analyzer analyzer, ISearchIndexStore store)
		{
			// Deliberately no I/O here. This type is a container singleton, so opening the configured path from the
			// constructor makes every process that merely composes its container depend on the local volume being
			// present and writable — a process with search disabled must still start. The directory opens on use.
			IndexName = indexName ?? throw new ArgumentNullException(nameof(indexName));
			Analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
			_store = store ?? NullSearchIndexStore.Instance;
			_ownsDirectory = true;
		}

		/// <summary>Test seam: host any directory (e.g. RAMDirectory or a temp FSDirectory) without touching the configured path.</summary>
		public LuceneIndexHost(string indexName, Analyzer analyzer, Directory directory, bool ownsDirectory = false, ISearchIndexStore store = null)
		{
			IndexName = indexName ?? throw new ArgumentNullException(nameof(indexName));
			Analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
			_directory = directory ?? throw new ArgumentNullException(nameof(directory));
			_ownsDirectory = ownsDirectory;
			_store = store ?? NullSearchIndexStore.Instance;
			if (directory is FSDirectory fs)
				_localPathOverride = fs.Directory.FullName;
		}

		public string IndexName { get; }

		public Analyzer Analyzer { get; }

		public string IndexPath => _localPathOverride ?? Path.Combine(SearchConfig.IndexPath ?? string.Empty, IndexName);

		public bool Enabled => SearchConfig.Enabled;

		/// <summary>True when an object store is configured and this host has a real local path to sync into.</summary>
		public bool StoreEnabled => _store.Enabled && (_localPathOverride != null || _directory == null || _directory is FSDirectory);

		public string LastSyncedRevision => _appliedRevision;

		public DateTime? LastSyncedOnUtc { get; private set; }

		/// <summary>True while this process holds the writer (worker); false in reader processes.</summary>
		public bool IsWriter { get { lock (_sync) { return _writer != null; } } }

		/// <summary>The backing store, opening the configured path on first use.</summary>
		private Directory Store
		{
			get
			{
				if (_directory != null)
					return _directory;

				lock (_sync)
					return _directory ??= OpenConfiguredDirectory();
			}
		}

		/// <summary>
		/// Whether a committed index is present locally. In a reader process with the object store enabled this also
		/// schedules a manifest poll when one is due: the search services gate every query on IsAvailable, which lands
		/// here, so without the poll a fresh reader (empty local cache) never pulled and reported the index unavailable
		/// for as long as it ran.
		/// </summary>
		public bool IndexExists
		{
			get
			{
				try
				{
					lock (_sync)
					{
						if (!_disposed && _writer == null && StoreEnabled)
							StartBackgroundPullIfDue();
					}
					return DirectoryReader.IndexExists(Store);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Search index '{IndexName}' existence check failed.");
					return false;
				}
			}
		}

		/// <summary>
		/// Opens (once) the single IndexWriter. Only the worker process should ever call this. With the object store
		/// enabled the latest published revision is pulled first, so a fresh pod never starts from an empty directory
		/// and diverges from what readers already hold (plan R7 writer sequence step 1).
		/// </summary>
		public IndexWriter GetWriter()
		{
			EnsureWriterSyncedFromStore();
			lock (_sync)
			{
				ThrowIfDisposed();
				if (_writer != null)
					return _writer;

				_snapshots = new SnapshotDeletionPolicy(new KeepOnlyLastCommitDeletionPolicy());
				var config = new IndexWriterConfig(LuceneIndexVersion.Version, Analyzer)
				{
					OpenMode = OpenMode.CREATE_OR_APPEND,
					MergePolicy = new TieredMergePolicy { ForceMergeDeletesPctAllowed = 0 },
					RAMBufferSizeMB = Math.Max(1, SearchConfig.RamBufferSizeMb),
					IndexDeletionPolicy = _snapshots
				};
				_writer = new IndexWriter(Store, config);

				// A reader opened before the writer existed keeps working; from here on prefer the NRT view.
				if (_searcherManager != null && !_searcherIsNrt)
				{
					_searcherManager.Dispose();
					_searcherManager = null;
				}

				return _writer;
			}
		}

		/// <summary>The reader for this process, or null when no index exists locally yet (reader processes: until the first pull completes).</summary>
		public SearcherManager GetSearcherManager()
		{
			lock (_sync)
			{
				ThrowIfDisposed();
				if (_searcherManager != null)
					return _searcherManager;

				if (_writer != null)
				{
					_searcherManager = new SearcherManager(_writer, true, null);
					_searcherIsNrt = true;
					return _searcherManager;
				}

				if (StoreEnabled)
					StartBackgroundPullIfDue();

				if (!DirectoryReader.IndexExists(Store))
					return null;

				_searcherManager = new SearcherManager(Store, null);
				_searcherIsNrt = false;
				return _searcherManager;
			}
		}

		/// <summary>Refreshes the reader; in a reader process with the store enabled also schedules a manifest poll when one is due.</summary>
		public void MaybeRefresh()
		{
			SearcherManager manager;
			lock (_sync)
			{
				manager = _searcherManager;
				if (_writer == null && StoreEnabled)
					StartBackgroundPullIfDue();
			}

			try { manager?.MaybeRefresh(); }
			catch (Exception ex) { Logging.LogException(ex, $"Search index '{IndexName}' reader refresh failed."); }
		}

		/// <summary>
		/// Writer startup pull (plan R7 writer sequence step 1), taken on a separate gate so the pull's own refresh of the
		/// reader can take <c>_sync</c>: holding <c>_sync</c> while waiting on the pull thread would deadlock.
		/// </summary>
		private void EnsureWriterSyncedFromStore()
		{
			if (!StoreEnabled || _writerSyncedFromStore)
				return;

			lock (_writerSyncGate)
			{
				if (_writerSyncedFromStore)
					return;
				try
				{
					// No SynchronizationContext in the worker; the blocking wait cannot deadlock now that _sync is free.
					Task.Run(() => PullCoreAsync(CancellationToken.None)).GetAwaiter().GetResult();
				}
				catch (Exception ex)
				{
					// A store outage must not stop the writer from working locally; publish will fail loudly later.
					Logging.LogException(ex, $"Search index '{IndexName}' could not be pulled from the object store before opening the writer; continuing with the local directory.");
				}
				_writerSyncedFromStore = true;
			}
		}

		/// <summary>Serializes mutations with the committed-segment erasure pass.</summary>
		public int Write(Func<IndexWriter, int> mutation)
		{
			EnsureWriterSyncedFromStore();
			lock (_sync) { ThrowIfDisposed(); return mutation(GetWriter()); }
		}

		/// <summary>Commits the writer. Publishing is a separate step so the caller can hold the database lease around it.</summary>
		public void Commit()
		{
			EnsureWriterSyncedFromStore();
			lock (_sync)
			{
				ThrowIfDisposed();
				GetWriter().Commit();
				_searcherManager?.MaybeRefresh();
			}
		}

		/// <summary>Force-merges deletes and commits; throws if deleted documents remain in the committed index (erasure proof).</summary>
		public void ExpungeDeletes()
		{
			EnsureWriterSyncedFromStore();
			lock (_sync)
			{
				ThrowIfDisposed();
				var writer = GetWriter();
				writer.ForceMergeDeletes(true);
				writer.Commit();
				_searcherManager?.MaybeRefreshBlocking();
				writer.DeleteUnusedFiles();
				using var committed = DirectoryReader.Open(Store);
				if (committed.HasDeletions) throw new InvalidOperationException("Deleted documents remain in the committed index; erasure cannot be acknowledged.");
			}
		}

		/// <summary>
		/// Publishes the latest commit to the object store (plan R7 writer sequence steps 4–6): verify the manifest ETag
		/// first when unknown, upload immutable files not in the published manifest, then segments_N, then the manifest
		/// under a conditional PUT, then deterministically prune superseded files from the prior manifest (and periodically
		/// sweep any crash-orphaned objects best-effort). No-op without a store.
		/// Throws <see cref="SearchIndexManifestConflictException"/> when another writer has published meanwhile.
		/// Publishes on one host run one at a time, so the second sees the first's manifest ETag.
		/// </summary>
		public async Task<SearchIndexManifest> PublishAsync(string publishedBy, CancellationToken cancellationToken = default)
		{
			if (!StoreEnabled)
				return null;

			// Taken here and in ResetFromStoreAsync, never by a caller around both: the coordinator resets from inside the
			// catch of a failed publish, after this has released.
			await _publishGate.WaitAsync(cancellationToken);
			try
			{
				return await PublishCoreAsync(publishedBy, cancellationToken);
			}
			finally
			{
				_publishGate.Release();
			}
		}

		private async Task<SearchIndexManifest> PublishCoreAsync(string publishedBy, CancellationToken cancellationToken)
		{
			EnsureWriterSyncedFromStore();
			IndexCommit commit;
			IndexWriter writer;
			SnapshotDeletionPolicy snapshots;
			lock (_sync)
			{
				ThrowIfDisposed();
				writer = GetWriter();
				if (!DirectoryReader.IndexExists(Store))
					return null;
				snapshots = _snapshots;
				commit = snapshots.Snapshot();
			}

			try
			{
				var localFiles = commit.FileNames.Where(f => !string.Equals(f, LockFileName, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
				var segmentsFile = commit.SegmentsFileName;

				var expected = _manifestETag;
				var previousPublished = _publishedFiles;
				if (expected == null)
				{
					// Fresh process that never read the manifest (or whose startup pull failed): check before uploading any
					// segment files so a conflict never overwrites a live segments_N or leaks orphaned objects into the store.
					var current = await _store.GetManifestAsync(IndexName, cancellationToken);
					if (current != null)
					{
						if (!_writerSyncedFromStore || !string.Equals(current.Revision, _appliedRevision, StringComparison.Ordinal))
							throw new SearchIndexManifestConflictException(IndexName, $"Search index '{IndexName}' has a published manifest (revision {current.Revision}) this writer did not start from; refusing to overwrite it.");
						expected = current.ETag;
						previousPublished = ManifestFileNames(current);
					}
					else
					{
						previousPublished = new HashSet<string>(StringComparer.Ordinal);
					}
				}

				// Segment files are immutable within a non-decreasing generation chain: anything listed in the manifest whose
				// ETag guards our conditional PUT is already in the store, so steady-state publishes skip them without calling
				// ListObjectsV2 (which can hit RustFS walkdir/metacache timeouts on slow storage).
				var canReusePublished = _appliedGeneration >= 0 && commit.Generation >= _appliedGeneration;
				foreach (var file in localFiles.Where(f => !string.Equals(f, segmentsFile, StringComparison.Ordinal)))
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (canReusePublished && previousPublished.Contains(file))
						continue;
					await _store.UploadFileAsync(IndexName, file, Path.Combine(IndexPath, file), cancellationToken);
				}

				await _store.UploadFileAsync(IndexName, segmentsFile, Path.Combine(IndexPath, segmentsFile), cancellationToken);

				var manifest = new SearchIndexManifest
				{
					IndexName = IndexName,
					Revision = Guid.NewGuid().ToString("N"),
					SegmentsGeneration = commit.Generation,
					SchemaVersion = 1,
					PublishedOnUtc = DateTime.UtcNow,
					PublishedBy = publishedBy,
					Files = localFiles.Select(f => new SearchIndexManifestFile { Name = f, Length = SafeLength(Path.Combine(IndexPath, f)) }).ToList()
				};

				var stored = await _store.PutManifestAsync(IndexName, manifest, expected, cancellationToken);
				var keep = new HashSet<string>(localFiles, StringComparer.Ordinal);
				_manifestETag = stored?.ETag;
				_appliedRevision = manifest.Revision;
				_appliedGeneration = manifest.SegmentsGeneration;
				_publishedFiles = keep;
				LastSyncedOnUtc = DateTime.UtcNow;

				// Deterministically prune every file superseded from the prior published manifest (plus any prior failed prune)
				// without calling ListObjectsV2: erasure depends on these superseded segments being removed before returning.
				foreach (var file in previousPublished)
				{
					if (!keep.Contains(file))
						_pendingPruneFiles.Add(file);
				}
				_pendingPruneFiles.RemoveWhere(keep.Contains);

				if (_pendingPruneFiles.Count > 0)
				{
					var superseded = _pendingPruneFiles.ToList();
					await _store.DeleteFilesAsync(IndexName, superseded, cancellationToken);
					_pendingPruneFiles.ExceptWith(superseded);
				}

				await TryPruneOrphansAsync(keep, cancellationToken);

				return manifest;
			}
			finally
			{
				lock (_sync)
				{
					// Release on the policy that took the snapshot, and only touch the writer that is still live: a conflict
					// reset (ResetFromStoreAsync) in an overlapping publish disposes the writer and nulls or replaces
					// _snapshots, which threw NullReferenceException, "commit gen=N is not currently snapshotted" and
					// ObjectDisposedException here.
					try { snapshots.Release(commit); } catch (Exception ex) { Logging.LogException(ex); }
					if (!_disposed && ReferenceEquals(_writer, writer))
					{
						try { writer.DeleteUnusedFiles(); } catch (Exception ex) { Logging.LogException(ex); }
					}
				}
			}
		}

		/// <summary>Pulls the latest published revision into the local directory (reader processes; writer at startup). Returns true when files changed.</summary>
		public Task<bool> PullAsync(CancellationToken cancellationToken = default)
		{
			if (!StoreEnabled)
				return Task.FromResult(false);
			return PullCoreAsync(cancellationToken);
		}

		/// <summary>
		/// Writer recovery after a manifest conflict: drop the local writer and directory, pull the published revision and
		/// let the maintenance sweep re-index from the projection tables (its checkpoint only advances after a publish).
		/// Waits for an in-flight publish on this host to finish first.
		/// </summary>
		public async Task ResetFromStoreAsync(CancellationToken cancellationToken = default)
		{
			await _publishGate.WaitAsync(cancellationToken);
			try
			{
				await ResetFromStoreCoreAsync(cancellationToken);
			}
			finally
			{
				_publishGate.Release();
			}
		}

		private async Task ResetFromStoreCoreAsync(CancellationToken cancellationToken)
		{
			lock (_sync)
			{
				ThrowIfDisposed();
				try { _searcherManager?.Dispose(); } catch (Exception ex) { Logging.LogException(ex); }
				try { _writer?.Dispose(); } catch (Exception ex) { Logging.LogException(ex); }
				_searcherManager = null;
				_writer = null;
				_snapshots = null;
				WipeLocalFiles();
				_appliedRevision = null;
				_appliedGeneration = -1;
				_manifestETag = null;
				_publishedFiles = new HashSet<string>(StringComparer.Ordinal);
				_pendingPruneFiles = new HashSet<string>(StringComparer.Ordinal);
				_writerSyncedFromStore = false;
			}

			if (StoreEnabled)
				await PullCoreAsync(cancellationToken);
		}

		private void StartBackgroundPullIfDue()
		{
			// Called under _sync. Always throttled, including before the first revision is applied: the anonymous health
			// endpoint lands here, so an unthrottled retry turns a store that keeps failing (bad credentials, outage) into an
			// object-store request and a logged exception per probe. The first call is always due (_lastPullAttemptUtc is
			// MinValue), so a fresh reader still pulls immediately.
			if (_pullTask != null && !_pullTask.IsCompleted)
				return;
			if (DateTime.UtcNow - _lastPullAttemptUtc < PullInterval())
				return;
			_lastPullAttemptUtc = DateTime.UtcNow;
			_pullTask = Task.Run(async () =>
			{
				try
				{
					await PullCoreAsync(CancellationToken.None);
					_consecutivePullFailures = 0;
				}
				catch (Exception ex)
				{
					// Only one background pull runs at a time, so the counter has a single writer. Error, not Fatal: the reader
					// keeps serving its last local revision and the next attempt backs off. The backoff runs from the failure,
					// not from the attempt: a request that hangs until the client timeout would otherwise have used it all up.
					var failures = ++_consecutivePullFailures;
					_lastPullAttemptUtc = DateTime.UtcNow;
					var message = $"Search index '{IndexName}' pull from the object store failed ({failures} in a row); next attempt in {PullInterval().TotalSeconds:0}s at the earliest.";
					// The first failure of a run always reaches Sentry; a run that persists (a misconfigured store fails every
					// attempt, on every pod, for every index) reports again at most every PullFailureReportInterval, and the
					// attempts in between become breadcrumbs. Reporting every attempt sent ~144 events a day per pod per index.
					if (failures == 1 || DateTime.UtcNow - _lastPullFailureReportUtc >= PullFailureReportInterval)
					{
						_lastPullFailureReportUtc = DateTime.UtcNow;
						Logging.LogError(ex, message);
					}
					else
					{
						Logging.LogWarning($"{message} {ex.GetType().Name}: {ex.Message}");
					}
				}
			});
		}

		/// <summary>ReaderPullSeconds, doubled per consecutive failed background pull up to <see cref="MaxPullBackoff"/>.</summary>
		private TimeSpan PullInterval()
		{
			var interval = TimeSpan.FromSeconds(Math.Max(5, SearchConfig.ReaderPullSeconds));
			if (_consecutivePullFailures == 0 || interval >= MaxPullBackoff)
				return interval;
			var backoffSeconds = interval.TotalSeconds * Math.Pow(2, Math.Min(_consecutivePullFailures, 10));
			return TimeSpan.FromSeconds(Math.Min(backoffSeconds, MaxPullBackoff.TotalSeconds));
		}

		private async Task<bool> PullCoreAsync(CancellationToken cancellationToken)
		{
			_lastPullAttemptUtc = DateTime.UtcNow;
			var manifest = await _store.GetManifestAsync(IndexName, cancellationToken);
			var localPath = IndexPath;
			var highestGeneration = _appliedGeneration;
			Dictionary<string, long> wanted;
			for (var restarts = 0; ; restarts++)
			{
				if (manifest == null)
					return false;
				if (string.Equals(manifest.Revision, _appliedRevision, StringComparison.Ordinal))
				{
					_manifestETag = manifest.ETag ?? _manifestETag;
					_publishedFiles = ManifestFileNames(manifest);
					return false;
				}

				System.IO.Directory.CreateDirectory(localPath);

				// A generation that went backwards means the writer was rebuilt from scratch: file names will be reused
				// with different content, so start from an empty directory rather than trusting name+length matches.
				// Compared against an abandoned attempt's generation too, since its files are already on disk.
				if (highestGeneration >= 0 && manifest.SegmentsGeneration < highestGeneration)
				{
					lock (_sync) { WipeLocalFiles(keepOpenHandles: true); }
				}

				wanted = new Dictionary<string, long>(StringComparer.Ordinal);
				foreach (var f in manifest.Files ?? new List<SearchIndexManifestFile>())
					wanted[f.Name] = f.Length;

				try
				{
					string segmentsFile = wanted.Keys.FirstOrDefault(n => n.StartsWith("segments_", StringComparison.Ordinal));
					foreach (var pair in wanted.Where(p => !string.Equals(p.Key, segmentsFile, StringComparison.Ordinal)))
						await DownloadIfNeededAsync(localPath, pair.Key, pair.Value, cancellationToken);
					if (segmentsFile != null)
						await DownloadIfNeededAsync(localPath, segmentsFile, wanted[segmentsFile], cancellationToken);
					break;
				}
				catch (SearchIndexObjectNotFoundException) when (restarts < MaxSupersededPullRestarts)
				{
					// The writer prunes superseded objects as soon as its next manifest is in place (erasure needs them
					// gone), so a pull still working through the older manifest can find a file already deleted. The
					// segments file is downloaded last, so the local commit is still the previous one: start over against
					// the newer manifest. A missing object under an unchanged manifest is a broken publish, not a race.
					var latest = await _store.GetManifestAsync(IndexName, cancellationToken);
					if (latest == null || string.Equals(latest.Revision, manifest.Revision, StringComparison.Ordinal))
						throw;
					highestGeneration = Math.Max(highestGeneration, manifest.SegmentsGeneration);
					manifest = latest;
				}
			}

			foreach (var existing in System.IO.Directory.EnumerateFiles(localPath))
			{
				var name = Path.GetFileName(existing);
				if (wanted.ContainsKey(name) || string.Equals(name, LockFileName, StringComparison.OrdinalIgnoreCase))
					continue;
				// A .tmp still being written belongs to a concurrent pull; one left behind by a crashed process is garbage.
				if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && DateTime.UtcNow - SafeLastWriteUtc(existing) < OrphanedTempAge)
					continue;
				try { File.Delete(existing); }
				catch (Exception ex) { Logging.LogException(ex, $"Search index '{IndexName}': stale local file {name} could not be removed yet."); }
			}

			_appliedRevision = manifest.Revision;
			_appliedGeneration = manifest.SegmentsGeneration;
			_manifestETag = manifest.ETag;
			_publishedFiles = new HashSet<string>(wanted.Keys, StringComparer.Ordinal);
			LastSyncedOnUtc = DateTime.UtcNow;

			lock (_sync)
			{
				if (_disposed)
					return true;
				if (_searcherManager != null && !_searcherIsNrt)
				{
					try { _searcherManager.MaybeRefreshBlocking(); }
					catch (Exception ex) { Logging.LogException(ex, $"Search index '{IndexName}' reader refresh after pull failed."); }
				}
			}

			return true;
		}

		private async Task DownloadIfNeededAsync(string localPath, string name, long length, CancellationToken cancellationToken)
		{
			var target = Path.Combine(localPath, name);
			if (File.Exists(target) && new FileInfo(target).Length == length && !name.StartsWith("segments_", StringComparison.Ordinal))
				return;

			// PullAsync, the writer startup pull and the background pull share no gate, so two pulls can reach the same
			// target: a per-download temp name keeps them from truncating each other's partial file, and the overwriting
			// move publishes whichever finished last atomically.
			var tmp = $"{target}.{Guid.NewGuid():N}.tmp";
			try
			{
				await _store.DownloadFileAsync(IndexName, name, tmp, cancellationToken);
				File.Move(tmp, target, overwrite: true);
			}
			catch
			{
				try { if (File.Exists(tmp)) File.Delete(tmp); }
				catch (Exception cleanup) { Logging.LogException(cleanup, $"Search index '{IndexName}': partial download {Path.GetFileName(tmp)} could not be removed."); }
				throw;
			}
		}

		private void WipeLocalFiles(bool keepOpenHandles = false)
		{
			// Called under _sync.
			try
			{
				if (!System.IO.Directory.Exists(IndexPath))
					return;
				foreach (var file in System.IO.Directory.EnumerateFiles(IndexPath))
				{
					var name = Path.GetFileName(file);
					if (string.Equals(name, LockFileName, StringComparison.OrdinalIgnoreCase))
						continue;
					try { File.Delete(file); }
					catch (Exception ex) { if (!keepOpenHandles) Logging.LogException(ex); }
				}
			}
			catch (Exception ex) { Logging.LogException(ex); }
		}

		private async Task TryPruneOrphansAsync(HashSet<string> keep, CancellationToken cancellationToken)
		{
			// Superseded objects from the prior manifest are already deleted deterministically above. Listing the prefix
			// only sweeps unreferenced objects left behind by an interrupted upload before a manifest PUT, so it runs
			// periodically, bounded by OrphanSweepTimeout, and never fails the publish if ListObjectsV2 times out.
			if (DateTime.UtcNow < _nextOrphanSweepUtc)
				return;

			using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutCts.CancelAfter(OrphanSweepTimeout);
			try
			{
				var remote = await _store.ListFilesAsync(IndexName, timeoutCts.Token) ?? new HashSet<string>(StringComparer.Ordinal);
				var orphans = remote.Where(r => !keep.Contains(r)).ToList();
				if (orphans.Count > 0)
					await _store.DeleteFilesAsync(IndexName, orphans, timeoutCts.Token);

				_consecutiveOrphanSweepFailures = 0;
				_nextOrphanSweepUtc = DateTime.UtcNow + OrphanSweepInterval;
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				var failures = ++_consecutiveOrphanSweepFailures;
				var backoffSeconds = Math.Min(
					OrphanSweepInterval.TotalSeconds * Math.Pow(2, Math.Min(failures - 1, 4)),
					MaxOrphanSweepBackoff.TotalSeconds);
				var delay = TimeSpan.FromSeconds(backoffSeconds);
				_nextOrphanSweepUtc = DateTime.UtcNow + delay;
				Logging.LogWarning($"Search index '{IndexName}' orphan object sweep failed ({failures} in a row); published manifest and superseded-file pruning are unaffected. Next sweep in {delay.TotalMinutes:0}m. {ex.GetType().Name}: {ex.Message}");
			}
		}

		private static HashSet<string> ManifestFileNames(SearchIndexManifest manifest)
		{
			var names = new HashSet<string>(StringComparer.Ordinal);
			foreach (var file in manifest?.Files ?? new List<SearchIndexManifestFile>())
			{
				if (!string.IsNullOrWhiteSpace(file?.Name))
					names.Add(file.Name);
			}
			return names;
		}

		private static long SafeLength(string path)
		{
			try { return new FileInfo(path).Length; } catch { return 0; }
		}

		private static DateTime SafeLastWriteUtc(string path)
		{
			try { return File.GetLastWriteTimeUtc(path); } catch { return DateTime.UtcNow; }
		}

		private Directory OpenConfiguredDirectory()
		{
			var path = IndexPath;
			System.IO.Directory.CreateDirectory(path);
			return FSDirectory.Open(path);
		}

		private void ThrowIfDisposed()
		{
			if (_disposed)
				throw new ObjectDisposedException(GetType().Name);
		}

		public void Dispose()
		{
			lock (_sync)
			{
				if (_disposed)
					return;
				_disposed = true;

				try { _searcherManager?.Dispose(); } catch (Exception ex) { Logging.LogException(ex); }
				try { _writer?.Dispose(); } catch (Exception ex) { Logging.LogException(ex); }
				// _directory, never Store: a host that was disposed without ever indexing must not open the
				// configured path on its way out.
				if (_ownsDirectory && _directory != null)
				{
					try { _directory.Dispose(); } catch (Exception ex) { Logging.LogException(ex); }
				}
				try { Analyzer.Dispose(); } catch (Exception ex) { Logging.LogException(ex); }
			}
		}
	}

	/// <summary>Every host and every process must agree on the Lucene version.</summary>
	public static class LuceneIndexVersion
	{
		public const Lucene.Net.Util.LuceneVersion Version = Lucene.Net.Util.LuceneVersion.LUCENE_48;
	}
}
