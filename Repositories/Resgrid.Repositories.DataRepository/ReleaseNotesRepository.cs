using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Model.Repositories.Connection;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class ReleaseNotesRepository(IConnectionProvider connections) : IReleaseNotesRepository, IReleaseFeedRepository, IReleasePromotionRepository, IReleaseCompositionRepository
{
	private const string Catalog = "catalog";
	private static readonly JsonSerializerOptions Json = new() { MaxDepth = 24 };
	private static string Name(DbConnection connection, string value) =>
		connection is NpgsqlConnection ? value.ToLowerInvariant() : value;

	private static CommandDefinition Command(string sql, object parameters, CancellationToken ct, DbTransaction tx = null) =>
		new(sql, parameters, tx, cancellationToken: ct);

	public async Task<long> GetGenerationAsync(CancellationToken cancellationToken)
	{
		await using var db = connections.Create();
		return await db.QuerySingleAsync<long>(Command(
			$"SELECT Generation FROM {Name(db, "ReleaseNoteSyncState")} WHERE Scope=@Scope", new { Scope = Catalog }, cancellationToken));
	}

	public async Task<ReleaseNoteEdition> ReadAsync(bool includeDrafts, CancellationToken cancellationToken)
	{
		await using var db = connections.Create();
		await db.OpenAsync(cancellationToken);
		// Take a shared lock on the same row writers update before reading the catalog.
		await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
		var sync = Name(db, "ReleaseNoteSyncState");
		var generationSql = db is NpgsqlConnection
			? $"SELECT Generation FROM {sync} WHERE Scope=@Scope FOR SHARE"
			: $"SELECT Generation FROM {sync} WITH (HOLDLOCK, ROWLOCK) WHERE Scope=@Scope";
		var generation = await db.QuerySingleAsync<long>(Command(generationSql, new { Scope = Catalog }, cancellationToken, tx));
		var filter = includeDrafts ? "" : " WHERE r.Status IN (1, 2)";
		var tables = $"{Name(db, "ReleaseNotes")} r";
		var releases = (await db.QueryAsync<string>(Command($"SELECT r.Payload FROM {tables}{filter}", null, cancellationToken, tx)))
			.Select(x => JsonSerializer.Deserialize<ReleaseNote>(x, Json)).ToArray();
		var items = (await db.QueryAsync<ItemRow>(Command($"""
			SELECT i.ReleaseId, i.Payload FROM {Name(db, "ReleaseNoteItems")} i
			INNER JOIN {tables} ON r.Id=i.ReleaseId{filter} ORDER BY i.ReleaseId, i.SortOrder
			""", null, cancellationToken, tx))).ToLookup(x => x.ReleaseId);
		await tx.CommitAsync(cancellationToken);
		return new ReleaseNoteEdition(generation, releases.Select(r =>
		{
			var note = r with { Items = items[r.Id].Select(i => JsonSerializer.Deserialize<ReleaseNoteItem>(i.Payload, Json)).ToArray() };
			return includeDrafts ? note : note with
			{
				InternalNotes = null, SourceNotes = null, BuildIds = [], Shipments = [], Deliveries = [],
				ChangeAliases = [], Dispositions = [],
				Items = note.Items.Select(i => i with { InternalReference = null, SourceBuildIds = [], SuggestionFingerprint = null }).ToArray()
			};
		}).ToArray());
	}

	public async Task<ReleaseNote> SaveAsync(ReleaseNote note, ReleaseNoteWrite write, CancellationToken cancellationToken)
	{
		await using var db = connections.Create();
		await db.OpenAsync(cancellationToken);
		await using var tx = await db.BeginTransactionAsync(cancellationToken);
		var notes = Name(db, "ReleaseNotes");
		var items = Name(db, "ReleaseNoteItems");
		var sync = Name(db, "ReleaseNoteSyncState");
		var audit = Name(db, "ReleaseNoteAuditPending");
		Task<int> Execute(string sql, object args) => db.ExecuteAsync(Command(sql, args, cancellationToken, tx));
		await Execute($"UPDATE {sync} SET Generation=Generation+1 WHERE Scope=@Scope", new { Scope = Catalog });
		var repeated = await db.QuerySingleOrDefaultAsync<string>(Command(
			$"SELECT Payload FROM {audit} WHERE OperationId=@OperationId", new { write.OperationId }, cancellationToken, tx));
		if (repeated != null)
			throw new ReleaseNoteConflictException("This operation was already applied. Reload to see the saved release.");

		var previous = await db.QuerySingleOrDefaultAsync<string>(Command(
			$"SELECT Payload FROM {notes} WHERE Id=@Id", new { note.Id }, cancellationToken, tx));
		var stored = previous == null ? null : JsonSerializer.Deserialize<ReleaseNote>(previous, Json);
		if ((stored?.EditGeneration ?? 0) != note.EditGeneration)
			throw new ReleaseNoteConflictException("The release changed. Reload and apply your edits again.");
		if (!ReleaseVersion.TryParse(note.Version, out var version))
			throw new ArgumentException("Invalid release version.");
		if (await db.ExecuteScalarAsync<int>(Command($"""
			SELECT COUNT(*) FROM {notes} WHERE Product=@Product AND Variant=@Variant AND VersionKey=@Key AND Id<>@Id
			""", new { note.Product, note.Variant, version.Key, note.Id }, cancellationToken, tx)) != 0)
			throw new ReleaseNoteConflictException("This number is already reserved for the release line.");

		if (stored != null && stored.Version != note.Version)
		{
			ReleaseVersion.TryParse(stored.Version, out var oldVersion);
			var reservation = stored with { Id = Guid.NewGuid(), Archived = true, Status = ReleaseNoteStatus.Draft };
			// Move the original identity before reserving the old number under the unique key.
			await Execute($"UPDATE {notes} SET VersionKey=@Key WHERE Id=@Id", new { version.Key, note.Id });
			await Execute($"INSERT INTO {notes} (Id, Product, Variant, VersionKey, Status, Generation, Payload) VALUES (@Id,@Product,@Variant,@Key,@Status,@Generation,@Payload)",
				new { reservation.Id, reservation.Product, reservation.Variant, Key = oldVersion.Key,
					reservation.Status, Generation = reservation.EditGeneration, Payload = JsonSerializer.Serialize(reservation, Json) });
		}
		note = note with { EditGeneration = note.EditGeneration + 1 };
		var row = new { note.Id, note.Product, note.Variant, version.Key, note.Status,
			Generation = note.EditGeneration, Payload = JsonSerializer.Serialize(note with { Items = [] }, Json) };
		if (stored == null)
			await Execute($"INSERT INTO {notes} (Id, Product, Variant, VersionKey, Status, Generation, Payload) VALUES (@Id,@Product,@Variant,@Key,@Status,@Generation,@Payload)", row);
		else
			await Execute($"UPDATE {notes} SET VersionKey=@Key, Status=@Status, Generation=@Generation, Payload=@Payload WHERE Id=@Id", row);

		await Execute($"DELETE FROM {items} WHERE ReleaseId=@Id", new { note.Id });
		for (var i = 0; i < note.Items.Length; i++)
			await Execute($"INSERT INTO {items} (ReleaseId, SortOrder, Payload) VALUES (@Id,@SortOrder,@Payload)",
				new { note.Id, SortOrder = i, Payload = JsonSerializer.Serialize(note.Items[i], Json) });

		var action = stored == null ? "Created"
			: note.Archived ? "Deleted"
			: stored.Status != note.Status ? "StatusChanged"
			: "Changed";
		var entry = new ReleaseNoteAudit(write.OperationId, note.Id, write.ActorId, write.Reason, note.EditGeneration, DateTimeOffset.UtcNow, note.Status, action);
		var generation = await db.QuerySingleAsync<long>(Command($"SELECT Generation FROM {sync} WHERE Scope=@Scope", new { Scope = Catalog }, cancellationToken, tx));
		await Execute($"INSERT INTO {audit} (OperationId, Generation, Delivered, Payload) VALUES (@OperationId,@Generation,@Delivered,@Payload)",
			new { write.OperationId, Generation = generation, Delivered = false, Payload = JsonSerializer.Serialize(entry, Json) });
		if (note.Status == ReleaseNoteStatus.Live)
		{
			var snapshot = JsonSerializer.Serialize(note, Json);
			var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot)));
			await Execute($"INSERT INTO {Name(db, "ReleasePublicationRevisions")} (ReleaseId,Generation,Hash,Payload) VALUES (@Id,@Generation,@Hash,@Payload)",
				new { note.Id, Generation = note.EditGeneration, Hash = hash, Payload = snapshot });
		}
		await WriteProjectionsAsync(db, tx, note, version, generation, cancellationToken);
		await tx.CommitAsync(cancellationToken);
		return note;
	}

	public async Task<IReadOnlyList<ReleaseNoteAudit>> PendingAuditAsync(CancellationToken cancellationToken)
	{
		await using var db = connections.Create();
		var rows = await db.QueryAsync<string>(Command($"SELECT Payload FROM {Name(db, "ReleaseNoteAuditPending")} WHERE Delivered=@Delivered ORDER BY Generation",
			new { Delivered = false }, cancellationToken));
		return rows.Select(x => JsonSerializer.Deserialize<ReleaseNoteAudit>(x, Json)).Take(100).ToArray();
	}

	public async Task AcknowledgeAuditAsync(Guid operationId, CancellationToken cancellationToken)
	{
		await using var db = connections.Create();
		await db.ExecuteAsync(Command($"UPDATE {Name(db, "ReleaseNoteAuditPending")} SET Delivered=@Delivered WHERE OperationId=@Id",
			new { Id = operationId, Delivered = true }, cancellationToken));
	}

	private sealed record ItemRow
	{
		public Guid ReleaseId { get; init; }
		public string Payload { get; init; }
	}
}
