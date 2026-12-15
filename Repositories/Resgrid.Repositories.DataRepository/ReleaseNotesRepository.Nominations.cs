using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class ReleaseNotesRepository
{
	public async Task<ReleaseNomination> NominateAsync(ReleaseNomination entry, CancellationToken ct)
	{
		await using var db = connections.Create();
		await db.OpenAsync(ct);
		await using var tx = await db.BeginTransactionAsync(ct);
		var state = Name(db, "ReleaseNoteSyncState");
		var notes = Name(db, "ReleaseNotes");
		var table = Name(db, "ReleaseNominations");
		await db.ExecuteAsync(Command($"UPDATE {state} SET Generation=Generation WHERE Scope=@Scope", new { Scope = Catalog }, ct, tx));
		var status = await db.ExecuteScalarAsync<int>(Command($"SELECT COUNT(*) FROM {notes} WHERE Id=@ReleaseId AND Status=2 AND Generation=@ReleaseGeneration",
			entry, ct, tx));
		if (status != 1)
			throw new ReleaseNoteConflictException("The nominated release changed. Reload before nominating again.");
		var hash = await db.QuerySingleOrDefaultAsync<string>(Command($"""
			SELECT Hash FROM {Name(db, "ReleasePublicationRevisions")} WHERE ReleaseId=@ReleaseId AND Generation=@ReleaseGeneration
			""", entry, ct, tx));
		if (hash == null)
			throw new ReleaseNoteConflictException("The release is missing its immutable publication revision.");
		entry = entry with { ReleaseHash = hash };
		var previous = await db.QuerySingleOrDefaultAsync<string>(Command(
			$"SELECT Payload FROM {table} WHERE ReleaseId=@ReleaseId AND ReleaseGeneration=@ReleaseGeneration", entry, ct, tx));
		if (previous != null)
		{
			var existing = JsonSerializer.Deserialize<ReleaseNomination>(previous, Json);
			if (existing.RevokedOn.HasValue || existing.ArtifactSetHash != entry.ArtifactSetHash)
				throw new ReleaseNoteConflictException("The revision already has a different or revoked nomination.");
			return existing;
		}
		await db.ExecuteAsync(Command($"""
			INSERT INTO {table} (Id,ReleaseId,ReleaseGeneration,Revoked,Payload)
			VALUES (@Id,@ReleaseId,@ReleaseGeneration,@Revoked,@Payload)
			""", new { entry.Id, entry.ReleaseId, entry.ReleaseGeneration, Revoked = false, Payload = JsonSerializer.Serialize(entry, Json) }, ct, tx));
		await tx.CommitAsync(ct);
		return entry;
	}

	public async Task<ReleaseNomination[]> ListNominationsAsync(CancellationToken ct)
	{
		await using var db = connections.Create();
		var items = await db.QueryAsync<string>(Command($"SELECT Payload FROM {Name(db, "ReleaseNominations")}", null, ct));
		return items.Select(json => JsonSerializer.Deserialize<ReleaseNomination>(json, Json)).OrderByDescending(n => n.NominatedOn).ToArray();
	}

	public async Task RevokeAsync(Guid id, string actor, string reason, CancellationToken ct)
	{
		await using var db = connections.Create();
		await db.OpenAsync(ct);
		await using var tx = await db.BeginTransactionAsync(ct);
		var state = Name(db, "ReleaseNoteSyncState");
		var table = Name(db, "ReleaseNominations");
		await db.ExecuteAsync(Command($"UPDATE {state} SET Generation=Generation WHERE Scope=@Scope", new { Scope = Catalog }, ct, tx));
		var json = await db.QuerySingleOrDefaultAsync<string>(Command($"SELECT Payload FROM {table} WHERE Id=@Id", new { Id = id }, ct, tx));
		if (json == null)
			throw new ArgumentException("Unknown nomination.");
		var previous = JsonSerializer.Deserialize<ReleaseNomination>(json, Json);
		if (previous.RevokedOn == null)
		{
			var revoked = previous with { RevokedOn = DateTimeOffset.UtcNow, RevokedBy = actor, RevokedReason = reason };
			await db.ExecuteAsync(Command($"UPDATE {table} SET Revoked=@Revoked,Payload=@Payload WHERE Id=@Id",
				new { Id = id, Revoked = true, Payload = JsonSerializer.Serialize(revoked, Json) }, ct, tx));
		}
		await tx.CommitAsync(ct);
	}
}
