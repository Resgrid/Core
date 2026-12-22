using System;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class ReleaseNotesRepository
{
	private static ReleaseNote Project(ReleaseNote note, string scope)
	{
		if (note.Status != ReleaseNoteStatus.Live || note.Archived)
			return null;
		if (scope == "restricted")
			return note with
			{
				Id = Guid.Empty, LockedOn = null, FirstLiveOn = null, InternalNotes = null, SourceNotes = null, BuildIds = [], Shipments = [], Deliveries = [],
				ChangeAliases = [], Dispositions = [], HistoricalImport = false, Sboms = FeedSboms(note, null),
				EditGeneration = 0, Items = note.Items.Select(i => i with { InternalReference = null, SourceBuildIds = [], SuggestionFingerprint = null }).ToArray()
			};

		// The public snapshot excludes item destinations and metadata intended for authenticated readers.
		var targets = note.Targets.Where(t => t.Available && t.AvailableFrom.GetValueOrDefault() <= DateTimeOffset.UtcNow)
			.Where(t => note.Items.Any(i => i.IsPublicFor(note.Variant, [t])))
			.Select(t => new ReleaseTarget(t.Platform, true, t.AvailableFrom, null)).ToArray();
		var items = note.Items.Where(i => i.IsPublicFor(note.Variant, targets)).ToArray();
		if (items.Length == 0 || (note.Product != ReleaseProduct.Core && targets.Length == 0))
			return null;

		return new ReleaseNote
		{
			Product = note.Product, Variant = note.Variant, Version = note.Version, Status = ReleaseNoteStatus.Live,
			Kind = note.Kind == ReleaseKind.Security && !items.Any(i => i.Category == ReleaseCategory.Security) ? ReleaseKind.Maintenance : note.Kind,
			PublishedOn = note.PublishedOn, Title = note.PublicTitle, Summary = note.PublicSummary, PublicTitle = note.PublicTitle, PublicSummary = note.PublicSummary,
			CoreBuild = note.CoreBuild, Targets = targets, Security = items.Any(i => i.Category == ReleaseCategory.Security),
			Sboms = FeedSboms(note, targets),
			Items = items.Select(i => i with
			{
				InternalReference = null, SourceBuildIds = [], SuggestionFingerprint = null, AppRoute = null,
				PagePath = null, LessonId = null, AltText = i.MediaUrl == null ? [] : i.AltText,
				Visibility = i.Visibility.Where(v => v.StartsWith("platform:", StringComparison.OrdinalIgnoreCase) ||
					v.StartsWith("variant:", StringComparison.OrdinalIgnoreCase)).ToArray()
			}).ToArray()
		};
	}

	/// <summary>
	/// The SBOM list a feed carries, without the private receipt ids. The public edition of an Omni release keeps only the
	/// SBOMs of its public platforms and its whole-build SBOMs.
	/// </summary>
	private static ReleaseSbom[] FeedSboms(ReleaseNote note, ReleaseTarget[] publicTargets) =>
		(note.Sboms ?? []).Where(s => s != null && (publicTargets == null || note.Product != ReleaseProduct.Omni ||
				string.IsNullOrEmpty(s.Platform) || publicTargets.Any(t => t.Platform == s.Platform)))
			.Select(s => s with { BuildId = Guid.Empty }).ToArray();

	private static async Task WriteProjectionsAsync(DbConnection db, DbTransaction tx, ReleaseNote note, ReleaseVersion version,
		long generation, CancellationToken ct)
	{
		var table = Name(db, "ReleaseNoteFeedEntries");
		foreach (var scope in new[] { "public", "restricted" })
		{
			var projection = Project(note, scope);
			var payload = projection == null ? null : JsonSerializer.Serialize(projection, Json);
			var args = new { Scope = scope, note.Product, note.Variant, version.Key, Revision = generation, Payload = payload };
			var match = " WHERE Scope=@Scope AND Product=@Product AND Variant=@Variant AND VersionKey=@Key";
			var previous = await db.QuerySingleOrDefaultAsync<FeedRow>(Command("SELECT Revision,Payload FROM " + table + match, args, ct, tx));
			if (previous?.Payload == payload)
				continue;
			if (previous == null)
			{
				await db.ExecuteAsync(Command($"INSERT INTO {table} (Scope,Product,Variant,VersionKey,Revision,Payload) VALUES (@Scope,@Product,@Variant,@Key,@Revision,@Payload)", args, ct, tx));
			}
			else
			{
				await db.ExecuteAsync(Command("UPDATE " + table + " SET Revision=@Revision,Payload=@Payload" + match, args, ct, tx));
			}
		}
	}

	public async Task<ReleaseFeed> ExportAsync(string scope, string source, long? since, CancellationToken ct)
	{
		await using var db = connections.Create();
		await db.OpenAsync(ct);
		await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
		var sync = Name(db, "ReleaseNoteSyncState");
		var lockSql = db is NpgsqlConnection
			? $"SELECT Generation FROM {sync} WHERE Scope=@Scope FOR SHARE"
			: $"SELECT Generation FROM {sync} WITH (HOLDLOCK, ROWLOCK) WHERE Scope=@Scope";
		await db.ExecuteScalarAsync<long>(Command(lockSql, new { Scope = Catalog }, ct, tx));
		var table = Name(db, "ReleaseNoteFeedEntries");
		var watermark = await db.ExecuteScalarAsync<long>(Command($"SELECT COALESCE(MAX(Revision),0) FROM {table} WHERE Scope=@Scope",
			new { Scope = scope }, ct, tx));
		if (since > watermark)
			throw new ReleaseNoteConflictException("The requested revision is ahead of the feed.");
		var filter = since.HasValue ? " AND Revision>@Since" : " AND Payload IS NOT NULL";
		var rows = (await db.QueryAsync<FeedRow>(Command($"""
			SELECT Product,Variant,VersionKey,Revision,Payload FROM {table}
			WHERE Scope=@Scope AND Revision<=@Through{filter} ORDER BY Revision,Product,Variant,VersionKey
			""", new { Scope = scope, Since = since, Through = watermark }, ct, tx))).ToArray();
		await tx.CommitAsync(ct);

		return new(1, scope, source, !since.HasValue, watermark, rows.Select(r =>
		{
			var v = new ReleaseVersion(r.VersionKey / 10000, r.VersionKey / 100 % 100, r.VersionKey % 100);
			return new ReleaseFeedEntry(r.Revision, r.Product, r.Variant, v.ToString(), r.Payload == null ? "delete" : "upsert",
				r.Payload == null ? null : JsonSerializer.Deserialize<ReleaseNote>(r.Payload, Json));
		}).ToArray());
	}

	public async Task<ReleaseFeedCheckpoint> GetCheckpointAsync(CancellationToken ct)
	{
		await using var db = connections.Create();
		var row = await db.QuerySingleAsync<SyncRow>(Command(
			$"SELECT Source,FeedScope,Revision,LastCheckedTicks,LastImportedTicks,LastError FROM {Name(db, "ReleaseNoteSyncState")} WHERE Scope=@Scope",
			new { Scope = Catalog }, ct));
		return new(row.Source, row.FeedScope, row.Revision,
			row.LastCheckedTicks.HasValue ? new DateTimeOffset(row.LastCheckedTicks.Value, TimeSpan.Zero) : null,
			row.LastImportedTicks.HasValue ? new DateTimeOffset(row.LastImportedTicks.Value, TimeSpan.Zero) : null,
			row.LastError);
	}

	public async Task RecordSyncStatusAsync(DateTimeOffset checkedUtc, string error, CancellationToken ct)
	{
		await using var db = connections.Create();
		var trimmed = string.IsNullOrWhiteSpace(error) ? null : error.Length > 2000 ? error[..2000] : error;
		await db.ExecuteAsync(Command(
			$"UPDATE {Name(db, "ReleaseNoteSyncState")} SET LastCheckedTicks=@Checked,LastError=@Error WHERE Scope=@Scope",
			new { Checked = checkedUtc.UtcTicks, Error = trimmed, Scope = Catalog }, ct));
	}

	public async Task ApplyAsync(ReleaseFeed feed, ReleaseFeedCheckpoint expected, CancellationToken ct)
	{
		await using var db = connections.Create();
		await db.OpenAsync(ct);
		await using var tx = await db.BeginTransactionAsync(ct);
		var sync = Name(db, "ReleaseNoteSyncState");
		var notes = Name(db, "ReleaseNotes");
		var items = Name(db, "ReleaseNoteItems");
		Task<int> Execute(string sql, object args = null) => db.ExecuteAsync(Command(sql, args, ct, tx));
		await Execute($"UPDATE {sync} SET Generation=Generation+1 WHERE Scope=@Scope", new { Scope = Catalog });
		var row = await db.QuerySingleAsync<SyncRow>(Command($"SELECT Source,FeedScope,Revision FROM {sync} WHERE Scope=@Scope",
			new { Scope = Catalog }, ct, tx));
		if (row.Source != expected.Source || row.FeedScope != expected.Scope || row.Revision != expected.Revision)
			throw new ReleaseNoteConflictException("Another sync already changed the catalog.");
		if (!feed.Full && (row.Source != feed.Source || row.FeedScope != feed.Scope) ||
			row.Source == feed.Source && row.FeedScope == feed.Scope && feed.Through < row.Revision)
			throw new ReleaseNoteConflictException("A full snapshot from the expected source is required.");

		if (feed.Full)
		{
			await Execute($"DELETE FROM {items}");
			await Execute($"DELETE FROM {notes}");
		}

		foreach (var entry in feed.Entries)
		{
			ReleaseVersion.TryParse(entry.Version, out var version);
			var key = new { entry.Product, Variant = entry.VariantKey, version.Key };
			const string Match = " WHERE Product=@Product AND Variant=@Variant AND VersionKey=@Key";
			await Execute($"DELETE FROM {items} WHERE ReleaseId IN (SELECT Id FROM {notes}{Match})", key);
			await Execute($"DELETE FROM {notes}{Match}", key);
			if (entry.Op == "delete")
				continue;

			var r = entry.Release with { Id = Guid.NewGuid() };
			await Execute($"INSERT INTO {notes} (Id, Product, Variant, VersionKey, Status, Generation, Payload) VALUES (@Id,@Product,@Variant,@Key,@Status,@Generation,@Payload)",
				new { r.Id, r.Product, r.Variant, version.Key, r.Status, Generation = entry.Revision, Payload = JsonSerializer.Serialize(r with { Items = [] }, Json) });
			for (var i = 0; i < r.Items.Length; i++)
				await Execute($"INSERT INTO {items} (ReleaseId,SortOrder,Payload) VALUES (@Id,@Position,@Payload)",
					new { r.Id, Position = i, Payload = JsonSerializer.Serialize(r.Items[i], Json) });
		}

		var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
		await Execute($"UPDATE {sync} SET Source=@Source,FeedScope=@FeedScope,Revision=@Through,LastCheckedTicks=@Now,LastImportedTicks=@Now,LastError=NULL WHERE Scope=@Scope",
			new { feed.Source, FeedScope = feed.Scope, feed.Through, Now = nowTicks, Scope = Catalog });
		await tx.CommitAsync(ct);
	}

	private sealed class FeedRow
	{
		public ReleaseProduct Product { get; set; }
		public string Variant { get; set; }
		public int VersionKey { get; set; }
		public long Revision { get; set; }
		public string Payload { get; set; }
	}

	private sealed class SyncRow
	{
		public string Source { get; set; }
		public string FeedScope { get; set; }
		public long Revision { get; set; }
		public long? LastCheckedTicks { get; set; }
		public long? LastImportedTicks { get; set; }
		public string LastError { get; set; }
	}
}
