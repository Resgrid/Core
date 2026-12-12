using System;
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
				removed += await db.ExecuteAsync(new CommandDefinition($"DELETE FROM {buildsTable} WHERE Id=@Id", new { candidate.Id }, cancellationToken: ct));
		}
		return removed;
	}

	private static ReleaseBuildRecord Map(BuildRow row) => new(row.Id, row.Producer, row.PayloadHash, new DateTimeOffset(row.ReceivedTicks, TimeSpan.Zero),
		JsonSerializer.Deserialize<ReleaseBuildSubmission>(row.Payload));

	private sealed class BuildRow
	{
		public Guid Id { get; set; }
		public string Producer { get; set; }
		public long ReceivedTicks { get; set; }
		public string PayloadHash { get; set; }
		public string Payload { get; set; }
	}
}
