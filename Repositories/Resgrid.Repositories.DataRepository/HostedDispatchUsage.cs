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
public sealed class HostedDispatchUsage(IConnectionProvider connections, TimeProvider clock, IEncryptionService encryption = null,
	Resgrid.Model.Repositories.IHostedDispatchLanguageEvidenceRepository evidence = null) : IHostedDispatchUsage
{
	public Task RecordAsync(int departmentId, HostedDispatchUsageKind kind, string requestId, int? units) =>
		RecordAtAsync(departmentId, kind, requestId, units, clock.GetUtcNow().UtcDateTime);

	public async Task RecordAtAsync(int departmentId, HostedDispatchUsageKind kind, string requestId, int? units, DateTime observedOnUtc)
	{
		if (!IntakeConfig.PrivateDispatchUsageEnabled || departmentId < 0 ||
			(departmentId == 0) != (kind == HostedDispatchUsageKind.UnattributedInboundSms) || !Enum.IsDefined(kind) ||
			requestId is not { Length: > 0 and <= 160 } || units is <= 0)
			return;
		var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)));
		var now = observedOnUtc;
		var revision = HostedDispatchLanguageConfig.UsageRateRevision?.Trim();
		var rate = revision is { Length: > 0 and <= 40 } && revision.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
			? revision : null;
		try
		{
			var carrierReference = kind == HostedDispatchUsageKind.OutboundSms && units == null && Carrier(requestId)
				? encryption?.Encrypt(Context(departmentId, key) + requestId) : null;
			if (carrierReference?.StartsWith("enc2:", StringComparison.Ordinal) != true)
				carrierReference = null;
			using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
			await using var connection = connections.Create();
			var sql = DataConfig.DatabaseType == DatabaseTypes.Postgres ? """
				INSERT INTO privatedispatchusageevents (departmentid, kind, sourcekey, observedonutc, units, carrierreference, nextcarriercheckutc, raterevision)
				VALUES (@DepartmentId, @Kind, @SourceKey, @ObservedOnUtc, @Units, @CarrierReference, @NextCheck, @RateRevision)
				ON CONFLICT (departmentid, kind, sourcekey) DO UPDATE SET units = EXCLUDED.units, carrierreference = NULL, nextcarriercheckutc = NULL
				WHERE privatedispatchusageevents.units IS NULL AND EXCLUDED.units IS NOT NULL;
				""" : """
				INSERT INTO PrivateDispatchUsageEvents (DepartmentId, Kind, SourceKey, ObservedOnUtc, Units, CarrierReference, NextCarrierCheckUtc, RateRevision)
				SELECT @DepartmentId, @Kind, @SourceKey, @ObservedOnUtc, @Units, @CarrierReference, @NextCheck, @RateRevision
				WHERE NOT EXISTS (SELECT 1 FROM PrivateDispatchUsageEvents WITH (UPDLOCK, HOLDLOCK)
					WHERE DepartmentId = @DepartmentId AND Kind = @Kind AND SourceKey = @SourceKey);
				UPDATE PrivateDispatchUsageEvents SET Units = @Units, CarrierReference = NULL, NextCarrierCheckUtc = NULL
				WHERE DepartmentId = @DepartmentId AND Kind = @Kind AND SourceKey = @SourceKey AND Units IS NULL AND @Units IS NOT NULL;
				""";
			await connection.ExecuteAsync(new CommandDefinition(sql, new { DepartmentId = departmentId, Kind = (int)kind, SourceKey = key,
				ObservedOnUtc = DbTime(now), Units = units, CarrierReference = carrierReference, RateRevision = rate,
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
			if (row.CarrierReference?.StartsWith("enc2:", StringComparison.Ordinal) != true)
				continue;
			string plaintext;
			try
			{
				plaintext = encryption.Decrypt(row.CarrierReference);
			}
			catch (Exception error) when (error is CryptographicException or FormatException)
			{
				Framework.Logging.LogWarning($"A private dispatch usage reference for department {row.DepartmentId} could not be read ({error.GetType().Name}).");
				continue;
			}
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

	public async Task<IReadOnlyList<HostedDispatchRatedUsage>> ReadRatedMonthAsync(int departmentId, DateTime monthUtc, CancellationToken token)
	{
		var from = new DateTime(monthUtc.Year, monthUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
		await using var connection = connections.Create();
		return (await connection.QueryAsync<HostedDispatchRatedUsage>(new CommandDefinition("""
			SELECT Kind AS Purpose, RateRevision, CAST(COUNT(*) AS bigint) AS Requests,
				CAST(SUM(CAST(COALESCE(Units, 0) AS bigint)) AS bigint) AS KnownUnits,
				CAST(SUM(CAST(CASE WHEN Units IS NULL THEN 1 ELSE 0 END AS bigint)) AS bigint) AS UnknownUnits
			FROM PrivateDispatchUsageEvents WHERE DepartmentId = @DepartmentId AND ObservedOnUtc >= @From AND ObservedOnUtc < @To
			GROUP BY Kind, RateRevision ORDER BY Kind, RateRevision
			""", new { DepartmentId = departmentId, From = DbTime(from), To = DbTime(from.AddMonths(1)) }, cancellationToken: token))).ToArray();
	}

	public async Task<HostedDispatchOperations> ReadOperationsAsync(int departmentId, DateTime monthUtc, CancellationToken token)
	{
		var from = new DateTime(monthUtc.Year, monthUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
		var duration = DataConfig.DatabaseType == DatabaseTypes.Postgres
			? "CAST(EXTRACT(EPOCH FROM (h.FirstHumanOn - q.CreatedOn)) AS bigint)"
			: "DATEDIFF_BIG(second, q.CreatedOn, h.FirstHumanOn)";
		var unresolved = DataConfig.DatabaseType == DatabaseTypes.Postgres
			? "CAST(EXTRACT(EPOCH FROM (@Now - MIN(DeskReviewStartedOnUtc))) AS bigint)"
			: "DATEDIFF_BIG(second, MIN(DeskReviewStartedOnUtc), @Now)";
		await using var connection = connections.Create();
		var items = await connection.QuerySingleAsync<HostedDispatchOperations>(new CommandDefinition($"""
			WITH FirstHuman AS (
				SELECT e.DispatcherQueueItemId, MIN(e.OccurredOn) AS FirstHumanOn
				FROM DispatcherQueueEvents e JOIN DispatcherQueueItems q ON q.DispatcherQueueItemId = e.DispatcherQueueItemId
					AND q.DepartmentId = e.DepartmentId
				WHERE e.DepartmentId = @DepartmentId
					AND (e.EventType = 14 OR (e.EventType = 5 AND q.Kind <> @VoiceKind))
				GROUP BY e.DispatcherQueueItemId
			), LanguageOffers AS (
				SELECT CAST(COUNT(CASE WHEN Detail = 'Direct language match' THEN 1 END) AS int) AS Matched,
					CAST(COUNT(CASE WHEN Detail = 'Language fallback' THEN 1 END) AS int) AS Fallback,
					CAST(COUNT(CASE WHEN EventType = 7 AND Detail = 'The dispatcher confirmed the live language handoff.' THEN 1 END) AS int) AS Confirmed,
					CAST(COUNT(CASE WHEN EventType = 15 AND Detail = 'The handoff invitation ended. The dispatcher remains connected.' THEN 1 END) AS int) AS Ended
				FROM DispatcherQueueEvents WHERE DepartmentId = @DepartmentId AND OccurredOn >= @From AND OccurredOn < @To
			)
			SELECT (SELECT CAST(COUNT(*) AS int) FROM PrivateDispatchSmsReports WHERE DepartmentId = @DepartmentId AND ReceivedOnUtc >= @From AND ReceivedOnUtc < @To) AS SmsReports,
				o.Matched AS LanguageMatchedOffers, o.Fallback AS LanguageFallbackOffers,
				(SELECT CAST(COUNT(*) AS int) FROM DispatcherQueueItems q JOIN FirstHuman h ON h.DispatcherQueueItemId = q.DispatcherQueueItemId
					WHERE q.DepartmentId = @DepartmentId AND q.ReporterLanguage IS NOT NULL AND q.CreatedOn >= @From AND q.CreatedOn < @To) AS ConnectedReports,
				(SELECT CAST(COALESCE(SUM({duration}), 0) AS bigint) FROM DispatcherQueueItems q JOIN FirstHuman h
					ON h.DispatcherQueueItemId = q.DispatcherQueueItemId WHERE q.DepartmentId = @DepartmentId AND q.ReporterLanguage IS NOT NULL
					AND q.CreatedOn >= @From AND q.CreatedOn < @To) AS SecondsToFirstHuman,
				o.Confirmed AS HandoffsConfirmed, o.Ended AS HandoffsEnded,
				(SELECT CAST(COUNT(*) AS int) FROM IntakeMessages WHERE DepartmentId = @DepartmentId AND NextDeskRecoveryOnUtc IS NOT NULL AND DeskReviewedOnUtc IS NULL) AS ReportsAwaitingReview,
				(SELECT COALESCE({unresolved}, 0) FROM IntakeMessages WHERE DepartmentId = @DepartmentId AND NextDeskRecoveryOnUtc IS NOT NULL
					AND DeskReviewedOnUtc IS NULL) AS OldestUnresolvedSeconds,
				(SELECT MIN(StartedOnUtc) FROM PrivateDispatchSmsReportCoverage) AS SmsCoverageStartedOnUtc
			FROM LanguageOffers o
			""", new { DepartmentId = departmentId, From = DbTime(from), To = DbTime(from.AddMonths(1)), Now = DbTime(clock.GetUtcNow().UtcDateTime),
				VoiceKind = (int)Resgrid.Model.DispatcherQueueItemKinds.Voice }, cancellationToken: token));
		return items;
	}

	public async Task<IReadOnlyList<HostedDispatchPilotThresholdMetric>> CheckPilotThresholdsAsync(int departmentId, DateTime nowUtc, CancellationToken token)
	{
		if (departmentId <= 0 || !IntakeConfig.PrivateDispatchUsageEnabled)
			return [];

		var totals = await ReadMonthAsync(departmentId, nowUtc, token);
		var summary = HostedDispatchUsageThresholds.Evaluate(nowUtc, nowUtc, totals,
			HostedDispatchLanguageConfig.PilotGuidedRecognitionMinutesThreshold,
			HostedDispatchLanguageConfig.PilotLiveRecognitionMinutesThreshold,
			HostedDispatchLanguageConfig.PilotTranslationCharactersThreshold,
			HostedDispatchLanguageConfig.PilotSynthesisCharactersThreshold);

		var alerted = new List<HostedDispatchPilotThresholdMetric>();
		foreach (var metric in summary.Thresholds)
		{
			if (metric.Status is not ("Warning80" or "Exceeded100"))
				continue;

			var subjectKey = $"usageAlert/{summary.MonthUtc}/{metric.Metric}/{metric.Status}";
			var recorded = false;
			if (evidence != null)
			{
				try
				{
					var payload = $"usage-threshold-v1|{departmentId}|{summary.MonthUtc}|{metric.Metric}|{metric.Status}|{metric.UsedUnits}/{metric.ThresholdUnits}";
					var sealedPayload = encryption?.Encrypt(payload);
					if (sealedPayload?.StartsWith("enc2:", StringComparison.Ordinal) == true)
						recorded = await evidence.TryAppendAsync(new(departmentId, subjectKey, 1, sealedPayload) { RecordedOnUtc = nowUtc }, null, token);
					else
						recorded = await evidence.LatestAsync(departmentId, subjectKey, token) == null;
				}
				catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
				{
					Framework.Logging.LogWarning($"Could not deduplicate pilot usage threshold alert {subjectKey} for department {departmentId} ({ex.GetType().Name}).");
				}
			}
			else
			{
				recorded = true;
			}

			if (recorded)
			{
				Framework.Logging.LogWarning($"Pilot monitoring threshold {metric.Status} reached for department {departmentId} ({summary.MonthUtc}): {metric.Metric} = {metric.UsedUnits}/{metric.ThresholdUnits} ({metric.PercentUsed:0.0}%, projected {metric.ProjectedMonthEndUnits}).");
				alerted.Add(metric);
			}
		}

		return alerted;
	}

	private static DateTime DbTime(DateTime value) => DataConfig.DatabaseType == DatabaseTypes.Postgres
		? DateTime.SpecifyKind(value, DateTimeKind.Unspecified) : value;

	private sealed record UsageTotal(int Kind, long Requests, long KnownUnits, long PendingUnits);
	private sealed record CarrierCheck(int DepartmentId, string SourceKey, string CarrierReference);
}
