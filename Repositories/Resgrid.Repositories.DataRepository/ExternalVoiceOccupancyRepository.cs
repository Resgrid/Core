using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using CommandDefinition = Dapper.CommandDefinition;

namespace Resgrid.Repositories.DataRepository;

public sealed class ExternalVoiceOccupancyRepository(IConnectionProvider connections) : IExternalVoiceOccupancyRepository
{
	private static bool Postgres => DataConfig.DatabaseType == DatabaseTypes.Postgres;

	public async Task RecordAsync(ExternalVoiceLeg leg, CancellationToken token)
	{
		var sql = Postgres ? """
			INSERT INTO externalvoicelegs (departmentid, bindingid, legkey, eventsequence, occurredonutc, busyuntilutc, retainuntilutc)
			VALUES (@DepartmentId, @BindingId, @LegKey, @Sequence, @OccurredOnUtc, @BusyUntilUtc, @RetainUntilUtc)
			ON CONFLICT (departmentid, bindingid, legkey) DO UPDATE SET
				eventsequence = EXCLUDED.eventsequence, occurredonutc = EXCLUDED.occurredonutc,
				busyuntilutc = EXCLUDED.busyuntilutc, retainuntilutc = EXCLUDED.retainuntilutc
			WHERE externalvoicelegs.busyuntilutc IS NOT NULL AND externalvoicelegs.eventsequence < EXCLUDED.eventsequence
				AND externalvoicelegs.occurredonutc <= EXCLUDED.occurredonutc;
			""" : """
			MERGE ExternalVoiceLegs WITH (HOLDLOCK) AS target
			USING (SELECT @DepartmentId AS DepartmentId, @BindingId AS BindingId, @LegKey AS LegKey) AS source
			ON target.DepartmentId = source.DepartmentId AND target.BindingId = source.BindingId AND target.LegKey = source.LegKey
			WHEN MATCHED AND target.BusyUntilUtc IS NOT NULL AND target.EventSequence < @Sequence AND target.OccurredOnUtc <= @OccurredOnUtc
				THEN UPDATE SET EventSequence = @Sequence, OccurredOnUtc = @OccurredOnUtc, BusyUntilUtc = @BusyUntilUtc, RetainUntilUtc = @RetainUntilUtc
			WHEN NOT MATCHED THEN INSERT (DepartmentId, BindingId, LegKey, EventSequence, OccurredOnUtc, BusyUntilUtc, RetainUntilUtc)
				VALUES (@DepartmentId, @BindingId, @LegKey, @Sequence, @OccurredOnUtc, @BusyUntilUtc, @RetainUntilUtc);
			""";
		await using var connection = connections.Create();
		await connection.ExecuteAsync(new CommandDefinition(sql, new
		{
			leg.DepartmentId, leg.BindingId, leg.LegKey, leg.Sequence,
			OccurredOnUtc = DbTime(leg.OccurredOnUtc), BusyUntilUtc = leg.BusyUntilUtc.HasValue ? DbTime(leg.BusyUntilUtc.Value) : (DateTime?)null,
			RetainUntilUtc = DbTime(leg.RetainUntilUtc)
		}, commandTimeout: 2, cancellationToken: token));
	}

	public async Task<IReadOnlyList<string>> GetBusyBindingsAsync(int departmentId, string[] bindingIds, DateTime utcNow, CancellationToken token)
	{
		if (bindingIds.Length == 0)
			return [];
		var filter = Postgres ? "= ANY(@Bindings)" : "IN @Bindings";
		await using var connection = connections.Create();
		var rows = await connection.QueryAsync<string>(new CommandDefinition($"""
			SELECT DISTINCT BindingId FROM ExternalVoiceLegs
			WHERE DepartmentId = @DepartmentId AND BindingId {filter} AND BusyUntilUtc > @Now;
			""", new { DepartmentId = departmentId, Bindings = bindingIds, Now = DbTime(utcNow) }, commandTimeout: 1, cancellationToken: token));
		return rows.ToArray();
	}

	public async Task<int> PurgeAsync(DateTime utcNow, CancellationToken token)
	{
		var sql = Postgres ? """
			WITH expired AS (
				SELECT departmentid, bindingid, legkey FROM externalvoicelegs WHERE retainuntilutc <= @Now
				ORDER BY retainuntilutc LIMIT 1000 FOR UPDATE SKIP LOCKED
			)
			DELETE FROM externalvoicelegs AS entry USING expired
			WHERE entry.departmentid = expired.departmentid AND entry.bindingid = expired.bindingid AND entry.legkey = expired.legkey;
			""" : """
			WITH expired AS (
				SELECT TOP (1000) * FROM ExternalVoiceLegs WHERE RetainUntilUtc <= @Now ORDER BY RetainUntilUtc
			)
			DELETE FROM expired;
			""";
		await using var connection = connections.Create();
		return await connection.ExecuteAsync(new CommandDefinition(sql, new { Now = DbTime(utcNow) }, commandTimeout: 3, cancellationToken: token));
	}

	private static DateTime DbTime(DateTime value) => Postgres ? DateTime.SpecifyKind(value, DateTimeKind.Unspecified) : value;
}
