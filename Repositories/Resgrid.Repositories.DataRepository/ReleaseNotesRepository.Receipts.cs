using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Npgsql;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Repositories.DataRepository;

public sealed partial class ReleaseNotesRepository
{
	public async Task SaveReceiptsAsync(int departmentId, string userId, IReadOnlyCollection<string> keys, long generation, CancellationToken ct)
	{
		if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || keys == null ||
			keys.Any(k => k.Length > 100 || (!k.StartsWith("releases:", StringComparison.Ordinal) && k != "whatsnew:2026.12")))
			throw new ArgumentException("Invalid release read receipt.");

		await using var db = connections.Create();
		await db.OpenAsync(ct);
		await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
		var sync = Name(db, "ReleaseNoteSyncState");
		var pg = db is NpgsqlConnection;
		var generationSql = pg ? $"SELECT Generation FROM {sync} WHERE Scope=@Scope FOR SHARE"
			: $"SELECT Generation FROM {sync} WITH (HOLDLOCK, ROWLOCK) WHERE Scope=@Scope";
		var current = await db.QuerySingleAsync<long>(Command(generationSql, new { Scope = Catalog }, ct, tx));
		if (current != generation)
			throw new ReleaseNoteConflictException("Release history changed. Refresh and try again.");

		var table = Name(db, "AcademyGuidanceStates");
		var now = DateTime.UtcNow;
		if (pg)
			now = DateTime.SpecifyKind(now, DateTimeKind.Unspecified);
		foreach (var key in keys.Distinct().Order(StringComparer.Ordinal))
		{
			var args = new { DepartmentId = departmentId, UserId = userId, GuidanceKey = key, UpdatedOn = now };
			var columns = "(DepartmentId,UserId,GuidanceKey,State,Revision,TasksDone,UpdatedOn)";
			const string Values = "@DepartmentId,@UserId,@GuidanceKey,1,1,'',@UpdatedOn";
			var sql = pg ? $"""
				INSERT INTO {table} {columns} VALUES ({Values})
				ON CONFLICT (departmentid,userid,guidancekey) DO UPDATE SET state=1, updatedon=EXCLUDED.updatedon
				WHERE {table}.state=0
				""" : $"""
				UPDATE {table} WITH (UPDLOCK,HOLDLOCK) SET State=1,UpdatedOn=@UpdatedOn
				WHERE DepartmentId=@DepartmentId AND UserId=@UserId AND GuidanceKey=@GuidanceKey AND State=0;
				INSERT INTO {table} {columns} SELECT {Values} WHERE NOT EXISTS
				(SELECT 1 FROM {table} WITH (UPDLOCK,HOLDLOCK) WHERE DepartmentId=@DepartmentId AND UserId=@UserId AND GuidanceKey=@GuidanceKey);
				""";
			await db.ExecuteAsync(Command(sql, args, ct, tx));
		}
		await tx.CommitAsync(ct);
	}
}
