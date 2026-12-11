using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Config;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Services;

namespace Resgrid.Repositories.DataRepository;

/// <summary>Independent content-free usage writes. A retry can fill an unknown measure without replacing a known value.</summary>
public sealed class HostedDispatchUsage(IConnectionProvider connections, TimeProvider clock, IEncryptionService encryption = null) : IHostedDispatchUsage
{
	public async Task RecordAsync(int departmentId, HostedDispatchUsageKind kind, string requestId, int? units)
	{
		if (!IntakeConfig.PrivateDispatchUsageEnabled || departmentId <= 0 || !Enum.IsDefined(kind) ||
			requestId is not { Length: > 0 and <= 160 } || units is <= 0)
			return;
		using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
		var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)));
		var now = clock.GetUtcNow().UtcDateTime;
		try
		{
			var carrierReference = kind == HostedDispatchUsageKind.OutboundSms && units == null && Carrier(requestId)
				? encryption?.Encrypt(Context(departmentId, key) + requestId) : null;
			if (carrierReference?.StartsWith("enc2:", StringComparison.Ordinal) != true)
				carrierReference = null;
			await using var connection = connections.Create();
			var sql = DataConfig.DatabaseType == DatabaseTypes.Postgres ? """
				INSERT INTO privatedispatchusageevents (departmentid, kind, sourcekey, observedonutc, units, carrierreference, nextcarriercheckutc)
				VALUES (@DepartmentId, @Kind, @SourceKey, @ObservedOnUtc, @Units, @CarrierReference, @NextCheck)
				ON CONFLICT (departmentid, kind, sourcekey) DO UPDATE SET units = EXCLUDED.units, carrierreference = NULL, nextcarriercheckutc = NULL
				WHERE privatedispatchusageevents.units IS NULL AND EXCLUDED.units IS NOT NULL;
				""" : """
				INSERT INTO PrivateDispatchUsageEvents (DepartmentId, Kind, SourceKey, ObservedOnUtc, Units, CarrierReference, NextCarrierCheckUtc)
				SELECT @DepartmentId, @Kind, @SourceKey, @ObservedOnUtc, @Units, @CarrierReference, @NextCheck
				WHERE NOT EXISTS (SELECT 1 FROM PrivateDispatchUsageEvents WITH (UPDLOCK, HOLDLOCK)
					WHERE DepartmentId = @DepartmentId AND Kind = @Kind AND SourceKey = @SourceKey);
				UPDATE PrivateDispatchUsageEvents SET Units = @Units, CarrierReference = NULL, NextCarrierCheckUtc = NULL
				WHERE DepartmentId = @DepartmentId AND Kind = @Kind AND SourceKey = @SourceKey AND Units IS NULL AND @Units IS NOT NULL;
				""";
			await connection.ExecuteAsync(new CommandDefinition(sql, new { DepartmentId = departmentId, Kind = (int)kind, SourceKey = key,
				ObservedOnUtc = DbTime(now), Units = units, CarrierReference = carrierReference,
				NextCheck = carrierReference != null ? DbTime(now.AddMinutes(15)) : (DateTime?)null }, cancellationToken: timeout.Token));
		}
		catch (Exception ex)
		{
			Framework.Logging.LogException(ex, "Private dispatch usage could not be recorded.");
		}
	}

	public async Task<IReadOnlyList<HostedDispatchUsageCheck>> ClaimCarrierChecksAsync(DateTime nowUtc, CancellationToken token)
	{
		if (!IntakeConfig.PrivateDispatchUsageEnabled || encryption == null)
			return [];
		await using var connection = connections.Create();
		var arguments = new { Kind = (int)HostedDispatchUsageKind.OutboundSms, Now = DbTime(nowUtc), Cutoff = DbTime(nowUtc.AddDays(-3)) };
		await connection.ExecuteAsync(new CommandDefinition("""
			UPDATE PrivateDispatchUsageEvents SET CarrierReference = NULL, NextCarrierCheckUtc = NULL
			WHERE Kind = @Kind AND NextCarrierCheckUtc <= @Now AND ObservedOnUtc <= @Cutoff
			""", arguments, cancellationToken: token));
		var paging = DataConfig.DatabaseType == DatabaseTypes.Postgres ? "LIMIT 20" : "OFFSET 0 ROWS FETCH NEXT 20 ROWS ONLY";
		var rows = await connection.QueryAsync<CarrierCheck>(new CommandDefinition($"""
			SELECT DepartmentId, SourceKey, CarrierReference FROM PrivateDispatchUsageEvents
			WHERE Kind = @Kind AND Units IS NULL AND NextCarrierCheckUtc <= @Now AND ObservedOnUtc > @Cutoff
			ORDER BY NextCarrierCheckUtc, DepartmentId, SourceKey {paging}
			""", arguments, cancellationToken: token));
		var checks = new List<HostedDispatchUsageCheck>();
		foreach (var row in rows)
		{
			var claimed = await connection.ExecuteAsync(new CommandDefinition("""
				UPDATE PrivateDispatchUsageEvents SET NextCarrierCheckUtc = @NextCheck
				WHERE DepartmentId = @DepartmentId AND Kind = @Kind AND SourceKey = @SourceKey AND Units IS NULL AND NextCarrierCheckUtc <= @Now
				""", new { row.DepartmentId, row.SourceKey, arguments.Kind, arguments.Now, NextCheck = DbTime(nowUtc.AddMinutes(30)) }, cancellationToken: token));
			if (claimed != 1)
				continue;
			var context = Context(row.DepartmentId, row.SourceKey);
			var plaintext = row.CarrierReference?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.CarrierReference) : null;
			if (plaintext?.StartsWith(context, StringComparison.Ordinal) == true && Carrier(plaintext[context.Length..]))
			{
				var request = plaintext[context.Length..].Split('/');
				checks.Add(new(row.DepartmentId, request[0], request[1]));
			}
		}
		return checks;
	}

	private static string Context(int departmentId, string key) => $"private-dispatch-usage-v1|{departmentId}|{key}|";

	private static bool Carrier(string id) => id is { Length: 69 } && id.StartsWith("AC", StringComparison.Ordinal) && id[34] == '/' &&
		id.AsSpan(35, 2).SequenceEqual("SM") && id.AsSpan(2, 32).ToString().All(char.IsAsciiHexDigit) && id.AsSpan(37).ToString().All(char.IsAsciiHexDigit);

	public async Task<IReadOnlyList<HostedDispatchUsageTotal>> ReadMonthAsync(int departmentId, DateTime monthUtc, CancellationToken token)
	{
		if (departmentId <= 0)
			return [];
		var from = new DateTime(monthUtc.Year, monthUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
		await using var connection = connections.Create();
		var rows = await connection.QueryAsync<UsageTotal>(new CommandDefinition("""
			SELECT Kind, CAST(SUM(CAST(1 AS bigint)) AS bigint) Requests, CAST(SUM(CAST(COALESCE(Units, 0) AS bigint)) AS bigint) KnownUnits,
				CAST(SUM(CAST(CASE WHEN Units IS NULL THEN 1 ELSE 0 END AS bigint)) AS bigint) PendingUnits
			FROM PrivateDispatchUsageEvents WHERE DepartmentId = @DepartmentId AND ObservedOnUtc >= @From AND ObservedOnUtc < @To
			GROUP BY Kind ORDER BY Kind
			""", new { DepartmentId = departmentId, From = DbTime(from), To = DbTime(from.AddMonths(1)) }, cancellationToken: token));
		return rows.Select(row => new HostedDispatchUsageTotal((HostedDispatchUsageKind)row.Kind, row.Requests, row.KnownUnits, row.PendingUnits)).ToArray();
	}

	private static DateTime DbTime(DateTime value) => DataConfig.DatabaseType == DatabaseTypes.Postgres
		? DateTime.SpecifyKind(value, DateTimeKind.Unspecified) : value;

	private sealed record UsageTotal(int Kind, long Requests, long KnownUnits, long PendingUnits);
	private sealed record CarrierCheck(int DepartmentId, string SourceKey, string CarrierReference);
}
