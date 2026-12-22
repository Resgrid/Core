using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;
using Npgsql;
using Resgrid.Model.ReleaseNotes;
using Resgrid.Model.Repositories.Connection;

namespace Resgrid.Repositories.DataRepository;

public sealed class ReleaseBuildRepository(IConnectionProvider connections) : IReleaseBuildRepository
{
	private static bool Duplicate(Exception ex) => ex is PostgresException { SqlState: "23505" } or SqlException { Number: 2601 or 2627 };

	public async Task<ReleaseBuildReceipt> SubmitAsync(string producer, ReleaseBuildSubmission input, CancellationToken ct)
	{
		await using var db = connections.Create();
		var table = db is NpgsqlConnection ? "releasebuilds" : "ReleaseBuilds";
		var receiptKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
			new { producer, input.Project, input.Pipeline, input.Run, input.Attempt, input.Job })));
		var payload = JsonSerializer.SerializeToUtf8Bytes(input);
		var hash = Convert.ToHexString(SHA256.HashData(payload));
		var id = Guid.NewGuid();

		if (input.Supersedes is { } previous && !await db.ExecuteScalarAsync<bool>(new CommandDefinition(
			$"SELECT CASE WHEN COUNT(*) > 0 THEN {(db is NpgsqlConnection ? "TRUE" : "1")} ELSE {(db is NpgsqlConnection ? "FALSE" : "0")} END FROM {table} WHERE Id=@Id AND Producer=@Producer AND Product=@Product",
			new { Id = previous, Producer = producer, input.Product }, cancellationToken: ct)))
			throw new ArgumentException("The superseded submission does not belong to this producer.");

		try
		{
			await db.ExecuteAsync(new CommandDefinition($"""
				INSERT INTO {table} (Id,ReceiptKey,Producer,Product,Project,CommitHash,ReceivedTicks,PayloadHash,Payload)
				VALUES (@Id,@ReceiptKey,@Producer,@Product,@Project,@Commit,@ReceivedTicks,@PayloadHash,@Payload)
				""", new { Id = id, ReceiptKey = receiptKey, Producer = producer, input.Product,
					input.Project, input.Commit, ReceivedTicks = DateTime.UtcNow.Ticks, PayloadHash = hash,
					Payload = System.Text.Encoding.UTF8.GetString(payload) }, cancellationToken: ct));
			return new(id, false);
		}
		catch (Exception ex) when (Duplicate(ex))
		{
			var row = await db.QuerySingleAsync<BuildRow>(new CommandDefinition(
				$"SELECT Id,PayloadHash FROM {table} WHERE ReceiptKey=@ReceiptKey", new { ReceiptKey = receiptKey }, cancellationToken: ct));
			if (row.PayloadHash != hash)
				throw new ReleaseNoteConflictException("This build attempt already has a different submission.");
			return new(row.Id, true);
		}
	}

	public async Task<ReleaseBuildRecord[]> ListAsync(string product, int take, CancellationToken ct)
	{
		await using var db = connections.Create();
		var pg = db is NpgsqlConnection;
		var filter = product == null ? "" : " WHERE Product=@Product";
		var table = pg ? "releasebuilds" : "ReleaseBuilds";
		var limit = pg ? " LIMIT @Take" : "";
		var head = pg ? "" : "TOP (@Take) ";
		var rows = await db.QueryAsync<BuildRow>(new CommandDefinition($"""
			SELECT {head}Id,Producer,ReceivedTicks,PayloadHash,Payload FROM {table}{filter}
			ORDER BY ReceivedTicks DESC, Id DESC{limit}
			""", new { Product = product, Take = Math.Clamp(take, 1, 200) }, cancellationToken: ct));
		return rows.Select(Map).ToArray();
	}

	public async Task<ReleaseBuildRecord[]> FindCommitAsync(string product, string project, string commit, CancellationToken ct)
	{
		await using var db = connections.Create();
		var table = db is NpgsqlConnection ? "releasebuilds" : "ReleaseBuilds";
		var rows = await db.QueryAsync<BuildRow>(new CommandDefinition($"""
			SELECT Id,Producer,ReceivedTicks,PayloadHash,Payload FROM {table}
			WHERE Product=@Product AND Project=@Project AND CommitHash=@Commit
			ORDER BY ReceivedTicks,Id
			""", new { Product = product, Project = project, Commit = commit }, cancellationToken: ct));
		return rows.Select(Map).ToArray();
	}

	public async Task<ReleaseBuildRecord> GetAsync(Guid id, CancellationToken ct)
	{
		await using var db = connections.Create();
		var table = db is NpgsqlConnection ? "releasebuilds" : "ReleaseBuilds";
		var row = await db.QuerySingleOrDefaultAsync<BuildRow>(new CommandDefinition(
			$"SELECT Id,Producer,ReceivedTicks,PayloadHash,Payload FROM {table} WHERE Id=@Id", new { Id = id }, cancellationToken: ct));
		return row == null ? null : Map(row);
	}

	public async Task<int> PruneUnlinkedFailedAsync(DateTimeOffset olderThanUtc, CancellationToken ct)
	{
		await using var db = connections.Create();
		var pg = db is NpgsqlConnection;
		var buildsTable = pg ? "releasebuilds" : "ReleaseBuilds";
		var notesTable = pg ? "releasenotes" : "ReleaseNotes";
		var referenced = (await db.QueryAsync<string>(new CommandDefinition($"SELECT Payload FROM {notesTable}", cancellationToken: ct)))
			.Select(p => JsonSerializer.Deserialize<ReleaseNote>(p))
			.Where(n => n != null)
			.SelectMany(n => (n.BuildIds ?? []).Concat((n.Shipments ?? []).Select(s => s.ArtifactBuildId)).Concat((n.Deliveries ?? []).Select(d => d.BuildId)))
			.ToHashSet();
		var candidates = await db.QueryAsync<BuildRow>(new CommandDefinition(
			$"SELECT Id,Producer,ReceivedTicks,PayloadHash,Payload FROM {buildsTable} WHERE ReceivedTicks < @Cutoff",
			new { Cutoff = olderThanUtc.UtcTicks }, cancellationToken: ct));
		var removed = 0;
		foreach (var candidate in candidates)
		{
			if (referenced.Contains(candidate.Id))
				continue;
			var parsed = JsonSerializer.Deserialize<ReleaseBuildSubmission>(candidate.Payload);
			if (parsed?.Status is "failed" or "cancelled")
			{
				// SBOM links reference the build; the shared documents stay for other builds that use them.
				await db.ExecuteAsync(new CommandDefinition($"DELETE FROM {(pg ? "releasebuildsboms" : "ReleaseBuildSboms")} WHERE BuildId=@Id",
					new { candidate.Id }, cancellationToken: ct));
				removed += await db.ExecuteAsync(new CommandDefinition($"DELETE FROM {buildsTable} WHERE Id=@Id", new { candidate.Id }, cancellationToken: ct));
			}
		}
		return removed;
	}

	public async Task<ReleaseBuildSbomReceipt> AttachSbomAsync(ReleaseBuildSbom sbom, byte[] compressed, CancellationToken ct)
	{
		ArgumentNullException.ThrowIfNull(sbom);
		ArgumentNullException.ThrowIfNull(compressed);
		await using var db = connections.Create();
		var pg = db is NpgsqlConnection;
		var documents = pg ? "releasesbomdocuments" : "ReleaseSbomDocuments";
		var links = pg ? "releasebuildsboms" : "ReleaseBuildSboms";
		var key = new { sbom.BuildId, Subject = sbom.Subject ?? "", Variant = sbom.Variant ?? "", Platform = sbom.Platform ?? "",
			Architecture = sbom.Architecture ?? "" };
		var match = "BuildId=@BuildId AND Subject=@Subject AND Variant=@Variant AND Platform=@Platform AND Architecture=@Architecture";

		async Task<ReleaseBuildSbomReceipt> existing()
		{
			var row = await db.QuerySingleOrDefaultAsync<SbomLinkRow>(new CommandDefinition(
				$"SELECT Id,Sha256 FROM {links} WHERE {match}", key, cancellationToken: ct));
			if (row == null)
				return null;
			if (!string.Equals(row.Sha256, sbom.Sha256, StringComparison.Ordinal))
				throw new ReleaseNoteConflictException("This build already has a different SBOM for the same artifact.");
			return new(row.Id, true);
		}

		if (await existing() is { } first)
			return first;
		try
		{
			await db.ExecuteAsync(new CommandDefinition($"""
				INSERT INTO {documents} (Sha256,Format,SpecVersion,Bytes,Components,StoredTicks,Content)
				VALUES (@Sha256,@Format,@SpecVersion,@Bytes,@Components,@StoredTicks,@Content)
				""", new { sbom.Sha256, sbom.Format, sbom.SpecVersion, sbom.Bytes, sbom.Components, StoredTicks = DateTime.UtcNow.Ticks,
					Content = compressed }, cancellationToken: ct));
		}
		catch (Exception ex) when (Duplicate(ex))
		{
			// Content-addressed: another build already stored the same document.
		}
		try
		{
			await db.ExecuteAsync(new CommandDefinition($"""
				INSERT INTO {links} (Id,BuildId,Subject,Variant,Platform,Architecture,ArtifactDigest,Sha256,ReceivedTicks)
				VALUES (@Id,@BuildId,@Subject,@Variant,@Platform,@Architecture,@ArtifactDigest,@Sha256,@ReceivedTicks)
				""", new { Id = sbom.Id == Guid.Empty ? Guid.NewGuid() : sbom.Id, key.BuildId, key.Subject, key.Variant, key.Platform,
					key.Architecture, sbom.ArtifactDigest, sbom.Sha256, ReceivedTicks = DateTime.UtcNow.Ticks }, cancellationToken: ct));
		}
		catch (Exception ex) when (Duplicate(ex))
		{
			return await existing() ?? throw new ReleaseNoteConflictException("The SBOM changed while it was being recorded.");
		}
		return await existing() is { } saved ? saved with { Duplicate = false } : throw new InvalidOperationException("The SBOM was not recorded.");
	}

	public async Task<ReleaseBuildSbom[]> ListSbomsAsync(IReadOnlyCollection<Guid> buildIds, CancellationToken ct)
	{
		if (buildIds == null || buildIds.Count == 0)
			return [];
		await using var db = connections.Create();
		var pg = db is NpgsqlConnection;
		var rows = await db.QueryAsync<SbomRow>(new CommandDefinition($"""
			SELECT l.Id,l.BuildId,l.Subject,l.Variant,l.Platform,l.Architecture,l.ArtifactDigest,l.Sha256,l.ReceivedTicks,
				d.Format,d.SpecVersion,d.Bytes,d.Components
			FROM {(pg ? "releasebuildsboms" : "ReleaseBuildSboms")} l
			INNER JOIN {(pg ? "releasesbomdocuments" : "ReleaseSbomDocuments")} d ON d.Sha256=l.Sha256
			WHERE l.BuildId {(pg ? "= ANY(@Ids)" : "IN @Ids")}
			""", new { Ids = buildIds.Distinct().ToArray() }, cancellationToken: ct));
		return rows.Select(r => new ReleaseBuildSbom(r.Id, r.BuildId, r.Subject, r.Variant, r.Platform, r.Architecture, r.ArtifactDigest,
			r.Format, r.SpecVersion, r.Sha256, r.Bytes, r.Components, new DateTimeOffset(r.ReceivedTicks, TimeSpan.Zero))).ToArray();
	}

	public async Task<ReleaseSbomDocument> GetSbomDocumentAsync(string sha256, CancellationToken ct)
	{
		await using var db = connections.Create();
		var table = db is NpgsqlConnection ? "releasesbomdocuments" : "ReleaseSbomDocuments";
		var row = await db.QuerySingleOrDefaultAsync<DocumentRow>(new CommandDefinition(
			$"SELECT Sha256,Format,SpecVersion,Bytes,Content FROM {table} WHERE Sha256=@Sha256", new { Sha256 = sha256 }, cancellationToken: ct));
		return row == null ? null : new(row.Sha256, row.Format, row.SpecVersion, row.Bytes, row.Content);
	}

	private static ReleaseBuildRecord Map(BuildRow row) => new(row.Id, row.Producer, row.PayloadHash, new DateTimeOffset(row.ReceivedTicks, TimeSpan.Zero),
		JsonSerializer.Deserialize<ReleaseBuildSubmission>(row.Payload));

	private sealed class SbomLinkRow
	{
		public Guid Id { get; set; }
		public string Sha256 { get; set; }
	}

	private sealed class SbomRow
	{
		public Guid Id { get; set; }
		public Guid BuildId { get; set; }
		public string Subject { get; set; }
		public string Variant { get; set; }
		public string Platform { get; set; }
		public string Architecture { get; set; }
		public string ArtifactDigest { get; set; }
		public string Sha256 { get; set; }
		public long ReceivedTicks { get; set; }
		public string Format { get; set; }
		public string SpecVersion { get; set; }
		public long Bytes { get; set; }
		public int Components { get; set; }
	}

	private sealed class DocumentRow
	{
		public string Sha256 { get; set; }
		public string Format { get; set; }
		public string SpecVersion { get; set; }
		public long Bytes { get; set; }
		public byte[] Content { get; set; }
	}

	private sealed class BuildRow
	{
		public Guid Id { get; set; }
		public string Producer { get; set; }
		public long ReceivedTicks { get; set; }
		public string PayloadHash { get; set; }
		public string Payload { get; set; }
	}
}
