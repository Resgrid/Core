using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class ReleaseNotesRepository
{
	public async Task EnqueueCompositionAsync(ReleaseCompositionJob job, CancellationToken ct)
	{
		await using var db = connections.Create();
		await db.OpenAsync(ct);
		await using var tx = await db.BeginTransactionAsync(ct);
		var table = Name(db, "ReleaseCompositions");
		var sync = Name(db, "ReleaseNoteSyncState");
		await db.ExecuteAsync(Command($"UPDATE {sync} SET Generation=Generation WHERE Scope=@Scope", new { Scope = Catalog }, ct, tx));
		var count = await db.ExecuteScalarAsync<int>(Command($"SELECT COUNT(*) FROM {table} WHERE Actor=@Actor AND Status IN (0,1)",
			new { job.Actor }, ct, tx));
		if (count >= 3)
			throw new InvalidOperationException("Finish or cancel a queued draft before submitting another.");

		await db.ExecuteAsync(Command($"""
			INSERT INTO {table} (Id,Actor,Status,CreatedTicks,Payload) VALUES (@Id,@Actor,@Status,@CreatedTicks,@Payload)
			""", new { job.Id, job.Actor, job.Status, CreatedTicks = DateTime.UtcNow.Ticks, Payload = JsonSerializer.Serialize(job, Json) }, ct, tx));
		await tx.CommitAsync(ct);
	}

	public async Task<ReleaseCompositionJob> GetCompositionAsync(Guid id, string actor, CancellationToken ct)
	{
		await using var db = connections.Create();
		var row = await db.QuerySingleOrDefaultAsync<CompositionRow>(Command(
			$"SELECT Id,Status,Payload FROM {Name(db, "ReleaseCompositions")} WHERE Id=@Id AND Actor=@Actor",
			new { Id = id, Actor = actor }, ct));
		if (row == null)
			return null;
		var usage = await db.QuerySingleAsync<ReleaseDraftUsage>(Command($"""
			SELECT CAST(COALESCE(SUM(CAST(InputTokens AS BIGINT)),0) AS BIGINT) AS InputTokens,
				CAST(COALESCE(SUM(CAST(OutputTokens AS BIGINT)),0) AS BIGINT) AS OutputTokens,
				CAST(COALESCE(SUM(CAST(ChargedTokens AS BIGINT)),0) AS BIGINT) AS ChargedTokens
			FROM {Name(db, "ReleaseCompositionUsage")} WHERE JobId=@Id
			""", new { Id = id }, ct));
		return JsonSerializer.Deserialize<ReleaseCompositionJob>(row.Payload, Json) with { Status = row.Status, Usage = usage };
	}

	public async Task<ReleaseCompositionLease> ClaimCompositionAsync(CancellationToken ct)
	{
		await using var db = connections.Create();
		await db.OpenAsync(ct);
		await using var tx = await db.BeginTransactionAsync(ct);
		var table = Name(db, "ReleaseCompositions");
		var sync = Name(db, "ReleaseNoteSyncState");
		var pg = db is NpgsqlConnection;
		await db.ExecuteAsync(Command($"UPDATE {sync} SET Generation=Generation WHERE Scope=@Scope", new { Scope = Catalog }, ct, tx));
		var now = DateTime.UtcNow;
		var row = await db.QuerySingleOrDefaultAsync<CompositionRow>(Command($"""
			SELECT {(pg ? "" : "TOP (1) ")}Id,Status,Payload FROM {table}
			WHERE Status=0 OR (Status=1 AND LeaseUntil < @Now)
			ORDER BY CreatedTicks,Id{(pg ? " LIMIT 1" : "")}
			""", new { Now = now.Ticks }, ct, tx));
		if (row == null)
			return null;
		var lease = Guid.NewGuid();
		var claimed = await db.ExecuteAsync(Command($"""
			UPDATE {table} SET Status=1, Lease=@Lease, LeaseUntil=@LeaseUntil
			WHERE Id=@Id AND (Status=0 OR (Status=1 AND LeaseUntil < @Now))
			""", new { row.Id, Lease = lease, LeaseUntil = now.AddMinutes(15).Ticks, Now = now.Ticks }, ct, tx));
		if (claimed != 1)
			return null;
		await tx.CommitAsync(ct);
		return new(JsonSerializer.Deserialize<ReleaseCompositionJob>(row.Payload, Json) with { Status = ReleaseCompositionStatus.Running }, lease);
	}

	public async Task<Guid?> ReserveInferenceAsync(Guid id, Guid lease, string model, int tokens, int dailyBudget, CancellationToken ct)
	{
		if (tokens <= 0 || dailyBudget < tokens)
			return null;
		await using var db = connections.Create();
		await db.OpenAsync(ct);
		await using var tx = await db.BeginTransactionAsync(ct);
		var sync = Name(db, "ReleaseNoteSyncState");
		var usage = Name(db, "ReleaseCompositionUsage");
		await db.ExecuteAsync(Command($"UPDATE {sync} SET Generation=Generation WHERE Scope=@Scope", new { Scope = Catalog }, ct, tx));
		var now = DateTime.UtcNow;
		var active = await db.ExecuteScalarAsync<int>(Command($"""
			SELECT COUNT(*) FROM {Name(db, "ReleaseCompositions")}
			WHERE Id=@Id AND Lease=@Lease AND Status=1 AND LeaseUntil >= @Now
			""", new { Id = id, Lease = lease, Now = now.Ticks }, ct, tx));
		if (active != 1)
			return null;
		var day = now.Date.Ticks;
		var spent = await db.ExecuteScalarAsync<long>(Command($"""
			SELECT COALESCE(SUM(CAST(ChargedTokens AS BIGINT)),0) FROM {usage} WHERE DayTicks=@Day
			""", new { Day = day }, ct, tx));
		if (spent + tokens > dailyBudget)
			return null;

		var reservation = Guid.NewGuid();
		await db.ExecuteAsync(Command($"""
			INSERT INTO {usage} (Id,JobId,DayTicks,Model,ChargedTokens) VALUES (@Id,@JobId,@Day,@Model,@Tokens)
			""", new { Id = reservation, JobId = id, Day = day, Model = model, Tokens = tokens }, ct, tx));
		await tx.CommitAsync(ct);
		return reservation;
	}

	public async Task RecordInferenceAsync(Guid reservationId, int inputTokens, int outputTokens, CancellationToken ct)
	{
		await using var db = connections.Create();
		await db.ExecuteAsync(Command($"""
			UPDATE {Name(db, "ReleaseCompositionUsage")}
			SET InputTokens=@Input,OutputTokens=@Output,ChargedTokens=@Total
			WHERE Id=@Id AND InputTokens IS NULL AND ChargedTokens>=@Total
			""", new { Id = reservationId, Input = inputTokens, Output = outputTokens, Total = checked(inputTokens + outputTokens) }, ct));
	}

	public async Task FinishCompositionAsync(Guid id, Guid lease, ReleaseDraftSuggestion suggestion, string error, string model, CancellationToken ct)
	{
		await using var db = connections.Create();
		var table = Name(db, "ReleaseCompositions");
		var args = new { Id = id, Lease = lease };
		var row = await db.QuerySingleOrDefaultAsync<string>(Command($"SELECT Payload FROM {table} WHERE Id=@Id AND Lease=@Lease AND Status=1", args, ct));
		if (row == null)
			return;

		var job = JsonSerializer.Deserialize<ReleaseCompositionJob>(row, Json) with
		{
			Status = error == null ? ReleaseCompositionStatus.Complete : ReleaseCompositionStatus.Failed, Suggestion = suggestion, Error = error,
			Model = model, Sources = []
		};
		await db.ExecuteAsync(Command($"UPDATE {table} SET Status=@Status,Payload=@Payload,Lease=NULL,LeaseUntil=NULL WHERE Id=@Id AND Lease=@Lease AND Status=1",
			new { Id = id, Lease = lease, job.Status, Payload = JsonSerializer.Serialize(job, Json) }, ct));
	}

	public async Task CancelCompositionAsync(Guid id, string actor, CancellationToken ct)
	{
		await using var db = connections.Create();
		var table = Name(db, "ReleaseCompositions");
		var args = new { Id = id, Actor = actor };
		var payload = await db.QuerySingleOrDefaultAsync<string>(Command($"SELECT Payload FROM {table} WHERE Id=@Id AND Actor=@Actor AND Status IN (0,1)", args, ct));
		if (payload == null)
			return;
		var redacted = JsonSerializer.Deserialize<ReleaseCompositionJob>(payload, Json) with { Status = ReleaseCompositionStatus.Cancelled, Sources = [] };
		await db.ExecuteAsync(Command($"UPDATE {table} SET Status=4,Payload=@Payload,Lease=NULL,LeaseUntil=NULL WHERE Id=@Id AND Actor=@Actor AND Status IN (0,1)",
			new { Id = id, Actor = actor, Payload = JsonSerializer.Serialize(redacted, Json) }, ct));
	}

	private sealed class CompositionRow
	{
		public Guid Id { get; set; }
		public ReleaseCompositionStatus Status { get; set; }
		public string Payload { get; set; }
	}
}
