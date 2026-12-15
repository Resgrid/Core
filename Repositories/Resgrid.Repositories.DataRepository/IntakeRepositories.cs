using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>Intake channels (M0323). Address is citext on PostgreSQL, compared case-insensitively on both providers.</summary>
	public class IntakeChannelsRepository : RmsRepositoryBase<IntakeChannel>, IIntakeChannelsRepository
	{
		private const string Table = "IntakeChannels";

		public IntakeChannelsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<IntakeChannel>> GetLiveForDepartmentAsync(int departmentId)
		{
			var rows = await QueryAsync<IntakeChannel>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IsDeleted")} = {False}",
				new { DepartmentId = departmentId });

			return rows?.ToList() ?? new List<IntakeChannel>();
		}

		public Task<IntakeChannel> GetLiveByAddressAsync(int channelType, string address)
		{
			return QueryFirstOrDefaultAsync<IntakeChannel>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("ChannelType")} = {P}ChannelType AND {Col("Address")} = {CaseInsensitive("Address")} AND {Col("IsDeleted")} = {False}",
				new { ChannelType = channelType, Address = address });
		}

		private static string False => IsPostgres ? "false" : "0";
	}

	/// <summary>Intake messages (M0323): the claim insert is one conditional statement so a redelivery never throws.</summary>
	public class IntakeMessagesRepository : RmsRepositoryBase<IntakeMessage>, IIntakeMessagesRepository
	{
		private const string Table = "IntakeMessages";

		private static readonly string[] InsertColumns =
			{ "IntakeMessageId", "DepartmentId", "IntakeChannelId", "ChannelType", "ProviderMessageId", "Sender", "State", "CallId", "Reason", "ReceivedOn", "CompletedOn" };

		public IntakeMessagesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<bool> TryClaimAsync(IntakeMessage message, CancellationToken cancellationToken = default)
		{
			if (message == null)
				throw new ArgumentNullException(nameof(message));

			Utf8WriteGuard.Sanitize(message);
			var values = string.Join(", ", Array.ConvertAll(InsertColumns, c => P + c));

			// Same shape as InboundEmailReceipts: ON CONFLICT on the partial unique index (PostgreSQL), a key-range lock on SQL
			// Server, so the twin of a concurrent redelivery waits and then inserts nothing.
			var sql = IsPostgres
				? $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) VALUES ({values}) ON CONFLICT ({Col("IntakeChannelId")}, {Col("ProviderMessageId")}) " +
				  $"WHERE {Col("IntakeChannelId")} IS NOT NULL AND {Col("ProviderMessageId")} IS NOT NULL DO NOTHING"
				: $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) SELECT {values} " +
				  $"WHERE NOT EXISTS (SELECT 1 FROM {Tbl(Table)} WITH (UPDLOCK, HOLDLOCK) WHERE {Col("IntakeChannelId")} = {P}IntakeChannelId " +
				  $"AND {Col("ProviderMessageId")} = {P}ProviderMessageId)";

			var inserted = await ExecuteAsync(sql, new
			{
				message.IntakeMessageId,
				message.DepartmentId,
				message.IntakeChannelId,
				message.ChannelType,
				message.ProviderMessageId,
				message.Sender,
				message.State,
				message.CallId,
				message.Reason,
				ReceivedOn = DatabaseTimestamp(message.ReceivedOn),
				CompletedOn = message.CompletedOn.HasValue ? DatabaseTimestamp(message.CompletedOn.Value) : (DateTime?)null
			}, cancellationToken);

			return inserted == 1;
		}

		public Task<IntakeMessage> GetByProviderMessageIdAsync(string intakeChannelId, string providerMessageId)
		{
			return QueryFirstOrDefaultAsync<IntakeMessage>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("IntakeChannelId")} = {P}ChannelId AND {Col("ProviderMessageId")} = {CaseInsensitive("ProviderId")}",
				new { ChannelId = intakeChannelId, ProviderId = providerMessageId });
		}

		public Task ScheduleDeskRecoveryAsync(IntakeMessage message, IntakeDeskRecoveryKinds kind, string language, DateTime due, CancellationToken token) =>
			ExecuteAsync($"""
				UPDATE {Tbl(Table)} SET {Col("DeskRecoveryKind")} = COALESCE({Col("DeskRecoveryKind")}, {P}Kind),
					{Col("DeskRecoveryLanguage")} = CASE WHEN {Col("DeskRecoveryKind")} IS NULL THEN {P}Language ELSE {Col("DeskRecoveryLanguage")} END,
					{Col("DeskReviewStartedOnUtc")} = COALESCE({Col("DeskReviewStartedOnUtc")}, {Col("ReceivedOn")}), {Col("NextDeskRecoveryOnUtc")} = {P}Due
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IntakeMessageId")} = {P}IntakeMessageId
					AND {Col("State")} = {(int)IntakeMessageStates.Received}
					AND ({Col("DeskRecoveryKind")} IS NULL OR ({Col("NextDeskRecoveryOnUtc")} IS NULL
						AND {Col("DeskReviewedOnUtc")} IS NOT NULL AND {Col("CallId")} IS NULL))
				""", new { message.DepartmentId, message.IntakeMessageId, Kind = (int)kind, Language = language, Due = DatabaseTimestamp(due) }, token);

		public async Task<IReadOnlyList<IntakeMessage>> ListDueDeskRecoveryAsync(DateTime now, int limit, CancellationToken token)
		{
			var pagination = IsPostgres ? $"LIMIT {P}Take" : $"OFFSET 0 ROWS FETCH NEXT {P}Take ROWS ONLY";
			return (await QueryAsync<IntakeMessage>($"""
				SELECT * FROM {Tbl(Table)} WHERE {Col("NextDeskRecoveryOnUtc")} <= {P}Now
					AND {Col("State")} IN ({(int)IntakeMessageStates.Received}, {(int)IntakeMessageStates.Failed}, {(int)IntakeMessageStates.CallCreated})
				ORDER BY {Col("NextDeskRecoveryOnUtc")}, {Col("IntakeMessageId")} {pagination}
				""", new { Now = DatabaseTimestamp(now), Take = Math.Clamp(limit, 1, 100) }, token)).ToList();
		}

		public async Task<bool> TryMoveDeskRecoveryAsync(IntakeMessage message, DateTime? due, DateTime? escalatedOn, CancellationToken token) =>
			await ExecuteAsync($"""
				UPDATE {Tbl(Table)} SET {Col("NextDeskRecoveryOnUtc")} = {P}Due,
					{Col("DeskEscalatedOnUtc")} = COALESCE({Col("DeskEscalatedOnUtc")}, {P}Escalated)
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IntakeMessageId")} = {P}IntakeMessageId
					AND {Col("NextDeskRecoveryOnUtc")} = {P}ExpectedDue
				""", new
				{
					message.DepartmentId, message.IntakeMessageId,
					Due = due.HasValue ? DatabaseTimestamp(due.Value) : (DateTime?)null,
					Escalated = escalatedOn.HasValue ? DatabaseTimestamp(escalatedOn.Value) : (DateTime?)null,
					ExpectedDue = message.NextDeskRecoveryOnUtc.HasValue ? DatabaseTimestamp(message.NextDeskRecoveryOnUtc.Value) : (DateTime?)null
				}, token) == 1;

		public async Task<IReadOnlyList<int>> GetDeskRecoveryCallIdsAsync(int departmentId, IEnumerable<int> callIds, CancellationToken token)
		{
			var ids = new List<int>();
			foreach (var batch in callIds.Distinct().Chunk(250))
				ids.AddRange(await QueryAsync<int>($"""
					SELECT DISTINCT {Col("CallId")} FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId
						AND {Col("NextDeskRecoveryOnUtc")} IS NOT NULL AND {InList("CallId", "Calls")}
					""", new { DepartmentId = departmentId, Calls = InListValue(batch) }, token));
			return ids;
		}

		public async Task<int?> GetCallIdByIntakeClaimAsync(int departmentId, string intakeClaimId, CancellationToken token) =>
			(await QueryAsync<int?>($"""
				SELECT {Col("CallId")} FROM {Tbl("Calls")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IntakeClaimId")} = {P}IntakeClaimId
				""", new { DepartmentId = departmentId, IntakeClaimId = intakeClaimId }, token)).SingleOrDefault();

		public async Task<IntakeMessage> GetDeskRecoveryAsync(int departmentId, string intakeMessageId, CancellationToken token) =>
			(await QueryAsync<IntakeMessage>($"""
				SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IntakeMessageId")} = {P}IntakeMessageId
					AND {Col("DeskRecoveryKind")} IS NOT NULL
				""", new { DepartmentId = departmentId, IntakeMessageId = intakeMessageId }, token)).SingleOrDefault();

		public async Task<bool> TryReviewMissingIntakeAsync(IntakeMessage message, string userId, DateTime reviewedOn, DateTime abandonedBefore, CancellationToken token) =>
			await ExecuteAsync($"""
				UPDATE {Tbl(Table)} SET {Col("NextDeskRecoveryOnUtc")} = NULL, {Col("DeskReviewedOnUtc")} = {P}ReviewedOn,
					{Col("DeskReviewedByUserId")} = {P}UserId
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("IntakeMessageId")} = {P}IntakeMessageId
					AND {Col("DeskEscalatedOnUtc")} IS NOT NULL AND {Col("NextDeskRecoveryOnUtc")} = {P}ExpectedDue
					AND {Col("CallId")} IS NULL AND {Col("ReceivedOn")} = {P}ReceivedOn
					AND ({Col("State")} = {(int)IntakeMessageStates.Failed} OR
						({Col("State")} = {(int)IntakeMessageStates.Received} AND {Col("ReceivedOn")} <= {P}AbandonedBefore))
					AND NOT EXISTS (SELECT 1 FROM {Tbl("Calls")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId
						AND c.{Col("IntakeClaimId")} = {P}IntakeMessageId)
				""", new
				{
					message.DepartmentId, message.IntakeMessageId, UserId = userId, ReviewedOn = DatabaseTimestamp(reviewedOn),
					ExpectedDue = message.NextDeskRecoveryOnUtc is { } due ? DatabaseTimestamp(due) : (DateTime?)null,
					ReceivedOn = DatabaseTimestamp(message.ReceivedOn), AbandonedBefore = DatabaseTimestamp(abandonedBefore)
				}, token) == 1;

		public async Task<bool> TryReclaimAsync(string intakeMessageId, int expectedState, DateTime now, DateTime abandonedBefore, CancellationToken cancellationToken = default)
		{
			// A Failed claim changes state on takeover, so a second taker no longer matches it. A Received (abandoned) one keeps its
			// state, so the age is part of the predicate and ReceivedOn moves to now: the second taker's row is no longer old enough.
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("State")} = {P}Received, {Col("Reason")} = {P}Reason, {Col("ReceivedOn")} = {P}Now " +
				$"WHERE {Col("IntakeMessageId")} = {P}Id AND {Col("State")} = {P}Expected AND {Col("CallId")} IS NULL " +
				$"AND ({Col("State")} <> {P}Received OR {Col("ReceivedOn")} < {P}AbandonedBefore)",
				new
				{
					Id = intakeMessageId,
					Expected = expectedState,
					Received = (int)IntakeMessageStates.Received,
					Reason = "Retried",
					Now = DatabaseTimestamp(now),
					AbandonedBefore = DatabaseTimestamp(abandonedBefore)
				},
				cancellationToken);

			return updated == 1;
		}

		public async Task<int?> GetUnclaimedIntakeCallIdAsync(int departmentId, string sourceIdentifier, int[] callSources, DateTime loggedSince,
			CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(sourceIdentifier) || callSources == null || callSources.Length == 0)
				return null;

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("SourceIdentifier", sourceIdentifier);
			parameters.Add("Sources", InListValue(callSources));
			parameters.Add("LoggedSince", DatabaseTimestamp(loggedSince));
			var top = IsPostgres ? string.Empty : "TOP 1 ";
			var limit = IsPostgres ? " LIMIT 1" : string.Empty;
			var ids = await QueryAsync<int>(
				$"SELECT {top}c.{Col("CallId")} FROM {Tbl("Calls")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId " +
				$"AND c.{Col("SourceIdentifier")} = {CaseInsensitive("SourceIdentifier")} AND {InList("CallSource", "Sources", "c")} " +
				$"AND c.{Col("LoggedOn")} >= {P}LoggedSince AND c.{Col("IsDeleted")} = {False} " +
				$"AND NOT EXISTS (SELECT 1 FROM {Tbl(Table)} m WHERE m.{Col("CallId")} = c.{Col("CallId")}) " +
				$"ORDER BY c.{Col("CallId")} DESC{limit}",
				parameters, cancellationToken);

			var id = ids?.FirstOrDefault() ?? 0;
			return id > 0 ? id : (int?)null;
		}

		private static string False => IsPostgres ? "false" : "0";

		public async Task<bool> CompleteAsync(string intakeMessageId, int state, int? callId, string reason, DateTime completedOn, CancellationToken cancellationToken = default)
		{
			// A call recorded on the claim is never cleared or replaced: a late completion from an attempt that lost its claim (it ran past
			// the abandonment window while a retry took over) must not unlink the call the new owner recorded.
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("State")} = {P}State, {Col("CallId")} = {P}CallId, {Col("Reason")} = {P}Reason, {Col("CompletedOn")} = {P}CompletedOn, " +
				$"{Col("NextDeskRecoveryOnUtc")} = CASE WHEN {Col("DeskReviewedOnUtc")} IS NOT NULL AND {Col("CallId")} IS NULL " +
				$"AND {P}State = {(int)IntakeMessageStates.CallCreated} AND {P}CallId IS NOT NULL THEN COALESCE({Col("NextDeskRecoveryOnUtc")}, {P}CompletedOn) ELSE {Col("NextDeskRecoveryOnUtc")} END " +
				$"WHERE {Col("IntakeMessageId")} = {P}Id AND ({Col("CallId")} IS NULL OR {Col("CallId")} = {P}CallId)",
				new { Id = intakeMessageId, State = state, CallId = callId, Reason = reason, CompletedOn = DatabaseTimestamp(completedOn) },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> ReleaseReclaimAsync(string intakeMessageId, DateTime claimedOn, DateTime receivedOn, CancellationToken cancellationToken = default)
		{
			// Only this caller's takeover still in progress (Received, no call, ReceivedOn still the stamp its takeover wrote) moves back,
			// and only to an earlier time: the row reads as abandoned again, so the next delivery takes it over at once and repeats the
			// saved-call lookup. A newer owner's takeover restamped ReceivedOn, so a stalled attempt's release matches nothing.
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("ReceivedOn")} = {P}ReceivedOn, {Col("Reason")} = {P}Reason " +
				$"WHERE {Col("IntakeMessageId")} = {P}Id AND {Col("State")} = {P}Received AND {Col("CallId")} IS NULL " +
				$"AND {Col("ReceivedOn")} = {P}ClaimedOn AND {Col("ReceivedOn")} > {P}ReceivedOn",
				new
				{
					Id = intakeMessageId,
					Received = (int)IntakeMessageStates.Received,
					Reason = "RetryReleased",
					ClaimedOn = DatabaseTimestamp(claimedOn),
					ReceivedOn = DatabaseTimestamp(receivedOn)
				},
				cancellationToken);

			return updated == 1;
		}

		public async Task<int> CountCreatedSmsReportsAsync(int departmentId, DateTime from, DateTime before)
		{
			const string reports = "PrivateDispatchSmsReports";
			return await ScalarAsync<int>($"""
				SELECT COUNT(*) FROM {Tbl(reports)} WHERE {Col("DepartmentId")} = {P}DepartmentId
					AND {Col("ReceivedOnUtc")} >= {P}From AND {Col("ReceivedOnUtc")} < {P}Before
				""", new { DepartmentId = departmentId, From = DatabaseTimestamp(from), Before = DatabaseTimestamp(before) }, CancellationToken.None);
		}

		public async Task<int> CountAsync(int departmentId, int channelType, DateTime from, DateTime before, int[] excludedStates)
		{
			var parameters = Window(departmentId, from, before, excludedStates);
			parameters.Add("ChannelType", channelType);
			return await ScalarAsync<int>(
				$"SELECT COUNT(*) FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ChannelType")} = {P}ChannelType " +
				$"AND {Col("ReceivedOn")} >= {P}FromOn AND {Col("ReceivedOn")} < {P}BeforeOn AND NOT ({InList("State", "Excluded")})",
				parameters);
		}

		public async Task<Dictionary<int, int>> CountByTypeAsync(int departmentId, DateTime from, DateTime before, int[] excludedStates)
		{
			var rows = await QueryAsync<KeyCount<int>>(
				$"SELECT {Col("ChannelType")} AS {Col("Key")}, COUNT(*) AS {Col("Count")} FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("ReceivedOn")} >= {P}FromOn AND {Col("ReceivedOn")} < {P}BeforeOn AND NOT ({InList("State", "Excluded")}) GROUP BY {Col("ChannelType")}",
				Window(departmentId, from, before, excludedStates));

			return (rows ?? Enumerable.Empty<KeyCount<int>>()).ToDictionary(r => r.Key, r => r.Count);
		}

		public async Task<Dictionary<string, int>> CountByChannelAsync(int departmentId, DateTime from, DateTime before, int[] excludedStates)
		{
			var rows = await QueryAsync<KeyCount<string>>(
				$"SELECT {Col("IntakeChannelId")} AS {Col("Key")}, COUNT(*) AS {Col("Count")} FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("IntakeChannelId")} IS NOT NULL AND {Col("ReceivedOn")} >= {P}FromOn AND {Col("ReceivedOn")} < {P}BeforeOn " +
				$"AND NOT ({InList("State", "Excluded")}) GROUP BY {Col("IntakeChannelId")}",
				Window(departmentId, from, before, excludedStates));

			return (rows ?? Enumerable.Empty<KeyCount<string>>()).Where(r => r.Key != null)
				.ToDictionary(r => r.Key, r => r.Count, StringComparer.OrdinalIgnoreCase);
		}

		public async Task<List<IntakeMessage>> GetByCallIdsAsync(int departmentId, IEnumerable<int> callIds)
		{
			var ids = InListValue(callIds?.Distinct());
			if (ids.Length == 0)
				return new List<IntakeMessage>();

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("CallIds", ids);
			parameters.Add("Created", (int)IntakeMessageStates.CallCreated);
			var rows = await QueryAsync<IntakeMessage>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {P}Created AND {InList("CallId", "CallIds")}",
				parameters);

			return rows?.ToList() ?? new List<IntakeMessage>();
		}

		public async Task<List<IntakeMessage>> GetCallsCreatedBySenderSinceAsync(int departmentId, string sender, DateTime since, int[] channelTypes)
		{
			if (string.IsNullOrWhiteSpace(sender) || channelTypes == null || channelTypes.Length == 0)
				return new List<IntakeMessage>();

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Sender", sender);
			parameters.Add("Created", (int)IntakeMessageStates.CallCreated);
			parameters.Add("Since", DatabaseTimestamp(since));
			parameters.Add("ChannelTypes", InListValue(channelTypes));
			var rows = await QueryAsync<IntakeMessage>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sender")} = {CaseInsensitive("Sender")} " +
				$"AND {InList("ChannelType", "ChannelTypes")} AND {Col("State")} = {P}Created AND {Col("CallId")} IS NOT NULL AND {Col("ReceivedOn")} >= {P}Since " +
				$"ORDER BY {Col("ReceivedOn")} DESC",
				parameters);

			return rows?.ToList() ?? new List<IntakeMessage>();
		}

		public async Task<bool> SetScreeningAsync(int departmentId, int callId, int screening, int[] replaceable, string userId, DateTime screenedOn,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("CallId", callId);
			parameters.Add("Created", (int)IntakeMessageStates.CallCreated);
			parameters.Add("Screening", screening);
			parameters.Add("UserId", userId);
			parameters.Add("ScreenedOn", DatabaseTimestamp(screenedOn));
			// An empty IN list is invalid SQL Server; -1 is never an IntakeScreenings value.
			parameters.Add("Replaceable", InListValue(replaceable != null && replaceable.Length > 0 ? replaceable : new[] { -1 }));

			// Unscreened rows (NULL, from before M0326 or never screened) read as None, so "replace None" covers both.
			var current = $"COALESCE({Col("Screening")}, 0)";
			var replaceableMatch = IsPostgres ? $"{current} = ANY({P}Replaceable)" : $"{current} IN {P}Replaceable";
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("Screening")} = {P}Screening, {Col("ScreenedOn")} = {P}ScreenedOn, {Col("ScreenedByUserId")} = {P}UserId " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId AND {Col("State")} = {P}Created " +
				$"AND {replaceableMatch} AND {current} <> {P}Screening",
				parameters, cancellationToken);

			return updated > 0;
		}

		public Task<int> PurgeReceivedBeforeAsync(DateTime before, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync($"""
				DELETE FROM {Tbl(Table)} WHERE {Col("ReceivedOn")} < {P}Before AND {Col("NextDeskRecoveryOnUtc")} IS NULL
					AND ({Col("DeskReviewedOnUtc")} IS NULL OR {Col("DeskReviewedOnUtc")} < {P}Before)
				""", new { Before = DatabaseTimestamp(before) }, cancellationToken);
		}

		private static DynamicParameters Window(int departmentId, DateTime from, DateTime before, int[] excludedStates)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("FromOn", DatabaseTimestamp(from));
			parameters.Add("BeforeOn", DatabaseTimestamp(before));
			// An empty IN list is invalid SQL Server; 0 is never an IntakeMessageStates value.
			parameters.Add("Excluded", InListValue(excludedStates != null && excludedStates.Length > 0 ? excludedStates : new[] { 0 }));
			return parameters;
		}

		private sealed class KeyCount<TKey>
		{
			public TKey Key { get; set; }

			public int Count { get; set; }
		}
	}

	/// <summary>
	/// Blocked intake senders (M0326). One standing (not lifted) row per department and sender, enforced by a filtered unique index and
	/// a conditional insert, so two dispatchers dismissing the same sender at once leave one row. Sender is citext on PostgreSQL.
	/// </summary>
	public class IntakeBlockedSendersRepository : RmsRepositoryBase<IntakeBlockedSender>, IIntakeBlockedSendersRepository
	{
		private const string Table = "IntakeBlockedSenders";

		private static readonly string[] InsertColumns =
		{
			"IntakeBlockedSenderId", "DepartmentId", "Sender", "ChannelType", "Reason", "CallId", "BlockedByUserId", "BlockedOn", "ExpiresOn",
			"RemovedByUserId", "RemovedOn"
		};

		public IntakeBlockedSendersRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<IntakeBlockedSender> GetInForceAsync(int departmentId, string sender, DateTime nowUtc)
		{
			return QueryFirstOrDefaultAsync<IntakeBlockedSender>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sender")} = {CaseInsensitive("Sender")} " +
				$"AND {Col("RemovedOn")} IS NULL AND ({Col("ExpiresOn")} IS NULL OR {Col("ExpiresOn")} > {P}Now)",
				new { DepartmentId = departmentId, Sender = sender, Now = DatabaseTimestamp(nowUtc) });
		}

		public Task<IntakeBlockedSender> GetCurrentAsync(int departmentId, string sender)
		{
			return QueryFirstOrDefaultAsync<IntakeBlockedSender>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sender")} = {CaseInsensitive("Sender")} AND {Col("RemovedOn")} IS NULL",
				new { DepartmentId = departmentId, Sender = sender });
		}

		public async Task<List<IntakeBlockedSender>> GetCurrentForDepartmentAsync(int departmentId)
		{
			var rows = await QueryAsync<IntakeBlockedSender>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RemovedOn")} IS NULL ORDER BY {Col("BlockedOn")} DESC",
				new { DepartmentId = departmentId });

			return rows?.ToList() ?? new List<IntakeBlockedSender>();
		}

		public async Task<bool> TryInsertAsync(IntakeBlockedSender block, CancellationToken cancellationToken = default)
		{
			if (block == null)
				throw new ArgumentNullException(nameof(block));

			Utf8WriteGuard.Sanitize(block);
			var values = string.Join(", ", Array.ConvertAll(InsertColumns, c => P + c));
			var sql = IsPostgres
				? $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) VALUES ({values}) ON CONFLICT ({Col("DepartmentId")}, {Col("Sender")}) " +
				  $"WHERE {Col("RemovedOn")} IS NULL DO NOTHING"
				: $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) SELECT {values} " +
				  $"WHERE NOT EXISTS (SELECT 1 FROM {Tbl(Table)} WITH (UPDLOCK, HOLDLOCK) WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				  $"AND {Col("Sender")} = {P}Sender AND {Col("RemovedOn")} IS NULL)";

			var inserted = await ExecuteAsync(sql, new
			{
				block.IntakeBlockedSenderId,
				block.DepartmentId,
				block.Sender,
				block.ChannelType,
				block.Reason,
				block.CallId,
				block.BlockedByUserId,
				BlockedOn = DatabaseTimestamp(block.BlockedOn),
				ExpiresOn = block.ExpiresOn.HasValue ? DatabaseTimestamp(block.ExpiresOn.Value) : (DateTime?)null,
				block.RemovedByUserId,
				RemovedOn = block.RemovedOn.HasValue ? DatabaseTimestamp(block.RemovedOn.Value) : (DateTime?)null
			}, cancellationToken);

			return inserted == 1;
		}

		public async Task<bool> RenewAsync(IntakeBlockedSender block, CancellationToken cancellationToken = default)
		{
			if (block == null)
				throw new ArgumentNullException(nameof(block));

			Utf8WriteGuard.Sanitize(block);
			// The expiry only ever moves later, decided against the stored row in the same statement: a renewal that read the row before
			// another one committed cannot shorten it, and a block that never expires stays so (a null expiry asked for makes it permanent).
			// A permanent renewal is written as NULL outright: PostgreSQL cannot type a parameter that is only tested with IS NULL.
			var expires = Col("ExpiresOn");
			var expiry = block.ExpiresOn.HasValue
				? $"CASE WHEN {expires} IS NULL THEN NULL WHEN {expires} > {P}ExpiresOn THEN {expires} ELSE {P}ExpiresOn END"
				: "NULL";
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("ChannelType")} = {P}ChannelType, {Col("Reason")} = {P}Reason, {Col("CallId")} = {P}CallId, " +
				$"{Col("BlockedByUserId")} = {P}BlockedByUserId, {Col("BlockedOn")} = {P}BlockedOn, " +
				$"{expires} = {expiry} " +
				$"WHERE {Col("IntakeBlockedSenderId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {Col("RemovedOn")} IS NULL",
				new
				{
					Id = block.IntakeBlockedSenderId,
					block.DepartmentId,
					block.ChannelType,
					block.Reason,
					block.CallId,
					block.BlockedByUserId,
					BlockedOn = DatabaseTimestamp(block.BlockedOn),
					ExpiresOn = block.ExpiresOn.HasValue ? DatabaseTimestamp(block.ExpiresOn.Value) : (DateTime?)null
				}, cancellationToken);

			return updated == 1;
		}

		public async Task<bool> RemoveAsync(int departmentId, string intakeBlockedSenderId, string userId, DateTime removedOn, CancellationToken cancellationToken = default)
		{
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RemovedOn")} = {P}RemovedOn, {Col("RemovedByUserId")} = {P}UserId " +
				$"WHERE {Col("IntakeBlockedSenderId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {Col("RemovedOn")} IS NULL",
				new { Id = intakeBlockedSenderId, DepartmentId = departmentId, UserId = userId, RemovedOn = DatabaseTimestamp(removedOn) },
				cancellationToken);

			return updated == 1;
		}

		public Task<int> PurgeEndedBeforeAsync(DateTime before, CancellationToken cancellationToken = default)
		{
			return ExecuteAsync(
				$"DELETE FROM {Tbl(Table)} WHERE ({Col("RemovedOn")} IS NOT NULL AND {Col("RemovedOn")} < {P}Before) " +
				$"OR ({Col("RemovedOn")} IS NULL AND {Col("ExpiresOn")} IS NOT NULL AND {Col("ExpiresOn")} < {P}Before)",
				new { Before = DatabaseTimestamp(before) }, cancellationToken);
		}
	}

	/// <summary>Voice intake sessions (M0323), keyed by the carrier's call id.</summary>
	public class VoiceIntakeSessionsRepository : RmsRepositoryBase<VoiceIntakeSession>, IVoiceIntakeSessionsRepository
	{
		private const string Table = "VoiceIntakeSessions";
		private const string StartsTable = "VoiceIntakeStarts";

		private static readonly string[] InsertColumns =
			{ "VoiceIntakeSessionId", "DepartmentId", "ProviderCallId", "FromNumber", "ToNumber", "Step", "AnswersJson", "Retries", "CallId", "StartedOn", "CompletedOn" };

		public VoiceIntakeSessionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<VoiceIntakeSession> GetByProviderCallIdAsync(string providerCallId)
		{
			return QueryFirstOrDefaultAsync<VoiceIntakeSession>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("ProviderCallId")} = {CaseInsensitive("CallSid")}",
				new { CallSid = providerCallId });
		}

		public async Task<bool> RestoreCompletedCallAsync(VoiceIntakeSession session, int callId, DateTime completedOn, CancellationToken token) =>
			await ExecuteAsync($"""
				UPDATE {Tbl(Table)} SET {Col("CallId")} = {P}CallId, {Col("Step")} = {(int)VoiceIntakeSteps.Completed},
					{Col("CompletedOn")} = {P}Completed, {Col("AnswersJson")} = NULL
				WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VoiceIntakeSessionId")} = {P}VoiceIntakeSessionId
					AND {Col("ProviderCallId")} = {P}ProviderCallId AND {Col("CallId")} IS NULL
				""", new { session.DepartmentId, session.VoiceIntakeSessionId, session.ProviderCallId, CallId = callId, Completed = DatabaseTimestamp(completedOn) }, token) == 1;

		public Task<bool> TryInsertAsync(VoiceIntakeSession session, CancellationToken cancellationToken = default, int? monthlyLimit = null)
		{
			ArgumentNullException.ThrowIfNull(session);
			Utf8WriteGuard.Sanitize(session);
			return TryAdmitAsync(session.DepartmentId, session.ProviderCallId, session.StartedOn, monthlyLimit, session, cancellationToken);
		}

		public Task<bool> TryReserveHostedStartAsync(int departmentId, string providerCallId, DateTime startedOn, int limit, CancellationToken cancellationToken) =>
			TryAdmitAsync(departmentId, providerCallId, startedOn, limit, null, cancellationToken);

		private async Task<bool> TryAdmitAsync(int departmentId, string providerCallId, DateTime startedOn, int? monthlyLimit,
			VoiceIntakeSession session, CancellationToken cancellationToken)
		{
			if (UnitOfWork.Transaction != null)
				throw new InvalidOperationException("Voice intake admission requires its own transaction.");

			var callKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerCallId.ToUpperInvariant())));
			await using var connection = ConnectionProvider.Create();
			await connection.OpenAsync(cancellationToken);
			await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
			Dapper.CommandDefinition Command(string statement, object parameters) =>
				new Dapper.CommandDefinition(statement, parameters, transaction, cancellationToken: cancellationToken);

			// Serialize the count and the insert for the department across application instances.
			if (IsPostgres)
			{
				await connection.ExecuteAsync(Command("SELECT pg_advisory_xact_lock(475, @DepartmentId)", new { DepartmentId = departmentId }));
			}
			else
			{
				const string lockSql = """
					DECLARE @Result int;
					EXEC @Result = sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 3000;
					SELECT @Result;
					""";
				if (await connection.ExecuteScalarAsync<int>(Command(lockSql, new { Resource = $"VoiceIntakeStarts:{departmentId}" })) < 0)
					throw new TimeoutException("Could not reserve a voice intake start.");
			}

			if (session == null)
			{
				var priorDepartment = await connection.QueryFirstOrDefaultAsync<int?>(Command(
					$"SELECT {Col("DepartmentId")} FROM {Tbl(StartsTable)} WHERE {Col("CallKey")} = {P}CallKey", new { CallKey = callKey }));
				if (priorDepartment.HasValue)
					return priorDepartment.Value == departmentId;
			}

			var monthStart = new DateTime(startedOn.Year, startedOn.Month, 1, 0, 0, 0, DateTimeKind.Utc);
			if (monthlyLimit is int limit && (limit <= 0 || await connection.ExecuteScalarAsync<int>(
				Command(CountStartsSql(), CountParameters(departmentId, monthStart, monthStart.AddMonths(1)))) >= limit))
				return false;

			var recordStart = IsPostgres
				? $"INSERT INTO {Tbl(StartsTable)} ({Cols("CallKey", "DepartmentId", "StartedOn")}) " +
				  $"VALUES ({P}CallKey, {P}DepartmentId, {P}StartedOn) ON CONFLICT ({Col("CallKey")}) DO NOTHING"
				: $"INSERT INTO {Tbl(StartsTable)} ({Cols("CallKey", "DepartmentId", "StartedOn")}) " +
				  $"SELECT {P}CallKey, {P}DepartmentId, {P}StartedOn WHERE NOT EXISTS " +
				  $"(SELECT 1 FROM {Tbl(StartsTable)} WITH (UPDLOCK, HOLDLOCK) WHERE {Col("CallKey")} = {P}CallKey)";

			if (await connection.ExecuteAsync(Command(recordStart, new
				{ CallKey = callKey, DepartmentId = departmentId, StartedOn = DatabaseTimestamp(startedOn) })) != 1)
				return false;

			if (session == null)
			{
				await transaction.CommitAsync(cancellationToken);
				return true;
			}

			var values = string.Join(", ", Array.ConvertAll(InsertColumns, c => P + c));
			var sql = IsPostgres
				? $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) VALUES ({values}) ON CONFLICT ({Col("ProviderCallId")}) DO NOTHING"
				: $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) SELECT {values} " +
				  $"WHERE NOT EXISTS (SELECT 1 FROM {Tbl(Table)} WITH (UPDLOCK, HOLDLOCK) WHERE {Col("ProviderCallId")} = {P}ProviderCallId)";

			var inserted = await connection.ExecuteAsync(Command(sql, new
			{
				session.VoiceIntakeSessionId,
				session.DepartmentId,
				session.ProviderCallId,
				session.FromNumber,
				session.ToNumber,
				session.Step,
				session.AnswersJson,
				session.Retries,
				session.CallId,
				StartedOn = DatabaseTimestamp(session.StartedOn),
				CompletedOn = session.CompletedOn.HasValue ? DatabaseTimestamp(session.CompletedOn.Value) : (DateTime?)null
			}));

			if (inserted != 1)
				return false;

			await transaction.CommitAsync(cancellationToken);
			return true;
		}

		public async Task<bool> UpdateProgressAsync(VoiceIntakeSession session, int expectedStep, int expectedRetries, CancellationToken cancellationToken = default)
		{
			if (session == null)
				throw new ArgumentNullException(nameof(session));

			// Conditional on the state the caller read, so an overlapping callback's older snapshot never rewinds the session or clears a
			// completed one's call and completion.
			Utf8WriteGuard.Sanitize(session);
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("Step")} = {P}Step, {Col("AnswersJson")} = {P}AnswersJson, {Col("Retries")} = {P}Retries, " +
				$"{Col("CallId")} = {P}CallId, {Col("CompletedOn")} = {P}CompletedOn WHERE {Col("VoiceIntakeSessionId")} = {P}Id " +
				$"AND {Col("Step")} = {P}ExpectedStep AND {Col("Retries")} = {P}ExpectedRetries AND {Col("CompletedOn")} IS NULL",
				new
				{
					Id = session.VoiceIntakeSessionId,
					session.Step,
					session.AnswersJson,
					session.Retries,
					session.CallId,
					CompletedOn = session.CompletedOn.HasValue ? DatabaseTimestamp(session.CompletedOn.Value) : (DateTime?)null,
					ExpectedStep = expectedStep,
					ExpectedRetries = expectedRetries
				},
				cancellationToken);

			return updated == 1;
		}

		public Task<int> CountStartedAsync(int departmentId, DateTime from, DateTime before) =>
			ScalarAsync<int>(CountStartsSql(), CountParameters(departmentId, from, before));

		private string CountStartsSql() =>
			$"SELECT COUNT(*) FROM {Tbl(StartsTable)} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
			$"AND {Col("StartedOn")} >= {P}FromOn AND {Col("StartedOn")} < {P}BeforeOn";

		private static object CountParameters(int departmentId, DateTime from, DateTime before) =>
			new { DepartmentId = departmentId, FromOn = DatabaseTimestamp(from), BeforeOn = DatabaseTimestamp(before) };

		public async Task<int> PurgeStartedBeforeAsync(DateTime before, bool keepCarrierCleanup, CancellationToken cancellationToken = default)
		{
			if (HostedDispatchLanguageConfig.EvidenceRestoreInProgress)
				return 0;

			var cutoff = DatabaseTimestamp(before);
			var old = $"""
				{Col("StartedOn")} < {P}Before AND NOT EXISTS (SELECT 1 FROM {Tbl("IntakeMessages")} m
					WHERE m.{Col("DepartmentId")} = {Col(Table)}.{Col("DepartmentId")} AND m.{Col("ProviderMessageId")} = {Col(Table)}.{Col("ProviderCallId")}
						AND m.{Col("DeskRecoveryKind")} = {(int)IntakeDeskRecoveryKinds.Voice} AND m.{Col("NextDeskRecoveryOnUtc")} IS NOT NULL)
				""";
			if (!await RetentionControlsInstalledAsync(cancellationToken))
				return await PurgeSessionsAsync(old, new { Before = cutoff }, keepCarrierCleanup, cancellationToken);

			var departments = await QueryAsync<int>($"SELECT DISTINCT {Col("DepartmentId")} FROM {Tbl(Table)} WHERE {old} ORDER BY {Col("DepartmentId")}",
				new { Before = cutoff }, cancellationToken);
			var unheld = $"{old} AND {Col("DepartmentId")} = {P}DepartmentId AND NOT EXISTS ({CurrentHoldQuery()})";
			var backfill = IntakeConfig.GetRestrictedRecordingBackfillDepartments().ToHashSet();
			var classifiedFiles = await HasTableAsync(HostedDispatchLanguageEvidenceRepository.Closures, cancellationToken);
			var purged = 0;
			foreach (var departmentId in departments)
			{
				var ownsTransaction = UnitOfWork.Transaction == null;
				try
				{
					if (ownsTransaction)
						await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
					await LockRecordsDepartmentAsync(departmentId, cancellationToken, requireExisting: false);
					var parameters = new { Before = cutoff, DepartmentId = departmentId, MaxBytes = IHostedDispatchLegacyRecordingArchive.MaximumAudioBytes };
					var filter = unheld;
					var backfillEnabled = backfill.Contains(departmentId);
					if (classifiedFiles || backfillEnabled)
					{
						// Keep the restricted evidence pointer while its file survives and expire the ordinary answers.
						var session = Col(Table);
						var candidates = new List<string>(2);
						if (classifiedFiles)
							candidates.Add($"(a.{Col("IsPrivateVoiceRecording")} = {(IsPostgres ? "TRUE" : "1")} AND {session}.{Col("RecordingSid")} IS NOT NULL)");
						if (backfillEnabled)
							candidates.Add($"({LegacyArchiveCandidate(session, IsPostgres, Tbl, P)})");
						var eligible = string.Join(" OR ", candidates);
						var hasAttachment = $"""
							EXISTS (SELECT 1 FROM {Tbl("CallAttachments")} a
								INNER JOIN {Tbl("Calls")} c ON c.{Col("CallId")} = a.{Col("CallId")} AND c.{Col("DepartmentId")} = {session}.{Col("DepartmentId")}
								WHERE a.{Col("CallAttachmentId")} = {session}.{Col("RecordingCallAttachmentId")}
									AND a.{Col("CallId")} = {session}.{Col("CallId")} AND ({eligible}))
							""";
						await ExecuteAsync($"UPDATE {Tbl(Table)} SET {Col("AnswersJson")} = NULL WHERE {unheld} AND {hasAttachment} AND {Col("AnswersJson")} IS NOT NULL",
							parameters, cancellationToken);
						filter += $" AND NOT {hasAttachment}";
					}
					purged += await PurgeSessionsAsync(filter, parameters, keepCarrierCleanup, cancellationToken);
					if (ownsTransaction)
						await UnitOfWork.CommitChangesAsync(cancellationToken);
				}
				finally
				{
					if (ownsTransaction && UnitOfWork.Transaction != null)
						UnitOfWork.DiscardChanges();
				}
			}
			return purged;
		}

		internal static string LegacyArchiveCandidate(string session, bool postgres, Func<string, string> table, string parameter)
		{
			var off = postgres ? "FALSE" : "0";
			var data = $"a.{Col("Data")}";
			var length = postgres ? $"octet_length({data})" : $"DATALENGTH({data})";
			var prefix = Convert.ToHexString(System.Text.Encoding.ASCII.GetBytes(ProtectedDataEnvelope.BinaryPrefix));
			var prefixLength = ProtectedDataEnvelope.BinaryPrefix.Length;
			var plaintext = postgres
				? $"substring({data} from 1 for {prefixLength}) <> decode('{prefix}', 'hex')"
				: $"SUBSTRING({data}, 1, {prefixLength}) <> 0x{prefix}";
			return $"""
				{session}.{Col("RecordingState")} = {(int)VoiceIntakeRecordingStates.Attached} AND {session}.{Col("RecordingSid")} IS NOT NULL
				AND a.{Col("CallAttachmentType")} = {(int)CallAttachmentTypes.File} AND COALESCE(a.{Col("IsProtected")}, {off}) = {off}
				AND COALESCE(a.{Col("IsDeleted")}, {off}) = {off} AND COALESCE(c.{Col("IsDeleted")}, {off}) = {off}
				AND {length} BETWEEN 1 AND {parameter}MaxBytes AND {plaintext}
				AND NOT EXISTS (SELECT 1 FROM {table("DepartmentDataProtectionPolicies")} p
					WHERE p.{Col("DepartmentId")} = {session}.{Col("DepartmentId")} AND p.{Col("State")} <> {(int)DepartmentDataProtectionState.Disabled})
				AND NOT EXISTS (SELECT 1 FROM {table("HostedDispatchEvidenceControls")} h
					WHERE h.{Col("DepartmentId")} = {session}.{Col("DepartmentId")} AND h.{Col("CallId")} = {session}.{Col("CallId")}
						AND h.{Col("State")} <> {(int)HostedDispatchEvidenceCaseState.Released}
						AND h.{Col("Revision")} = (SELECT MAX(r.{Col("Revision")}) FROM {table("HostedDispatchEvidenceControls")} r
							WHERE r.{Col("DepartmentId")} = h.{Col("DepartmentId")} AND r.{Col("CallId")} = h.{Col("CallId")}))
				""";
		}

		private async Task<int> PurgeSessionsAsync(string filter, object parameters, bool keepCarrierCleanup, CancellationToken token)
		{
			if (!keepCarrierCleanup)
				return await ExecuteAsync($"DELETE FROM {Tbl(Table)} WHERE {filter}", parameters, token);

			// Legacy rows without a durable manifest still carry the only copy of this reference.
			var carrierCopyLeft = $"({Col("RecordingSid")} IS NOT NULL AND {Col("RecordingCarrierDeletedOn")} IS NULL)";
			if (await HasTableAsync("VoiceCarrierRecordings", token))
			{
				var session = Col(Table);
				carrierCopyLeft = $"""
					({carrierCopyLeft} AND NOT EXISTS (
						SELECT 1 FROM {Tbl("VoiceCarrierRecordings")} r INNER JOIN {Tbl("VoiceCarrierRecordingLegs")} l
							ON l.{Col("AccountSid")} = r.{Col("AccountSid")} AND l.{Col("CallSid")} = r.{Col("CallSid")}
							AND l.{Col("DepartmentId")} = r.{Col("DepartmentId")}
						WHERE l.{Col("DepartmentId")} = {session}.{Col("DepartmentId")} AND l.{Col("SessionId")} = {session}.{Col("VoiceIntakeSessionId")}
							AND l.{Col("CallSid")} = {session}.{Col("ProviderCallId")} AND r.{Col("RecordingSid")} = {session}.{Col("RecordingSid")}
							AND ({session}.{Col("CallId")} IS NULL OR l.{Col("CallId")} = {session}.{Col("CallId")})))
					""";
			}
			await ExecuteAsync($"UPDATE {Tbl(Table)} SET {Col("AnswersJson")} = NULL WHERE {filter} AND {carrierCopyLeft} AND {Col("AnswersJson")} IS NOT NULL",
				parameters, token);
			return await ExecuteAsync($"DELETE FROM {Tbl(Table)} WHERE {filter} AND NOT {carrierCopyLeft}", parameters, token);
		}

		private async Task<bool> RetentionControlsInstalledAsync(CancellationToken token) => await ScalarAsync<int>(IsPostgres
			? "SELECT CASE WHEN to_regclass('public.hosteddispatchevidencecontrols') IS NULL THEN 0 ELSE 1 END"
			: "SELECT CASE WHEN OBJECT_ID('dbo.HostedDispatchEvidenceControls','U') IS NULL THEN 0 ELSE 1 END", null, token) == 1;

		private string CurrentHoldQuery()
		{
			var controls = Tbl("HostedDispatchEvidenceControls");
			return $"""
				SELECT 1 FROM {controls} h WHERE h.{Col("DepartmentId")} = {Col(Table)}.{Col("DepartmentId")}
					AND h.{Col("CallId")} = {Col(Table)}.{Col("CallId")} AND h.{Col("State")} = {(int)HostedDispatchEvidenceCaseState.Held}
					AND h.{Col("Revision")} = (SELECT MAX(r.{Col("Revision")}) FROM {controls} r
						WHERE r.{Col("DepartmentId")} = h.{Col("DepartmentId")} AND r.{Col("CallId")} = h.{Col("CallId")})
				""";
		}

		/// <summary>
		/// An attach lease stamp, whole seconds: the lease is compared for equality, and a sub-second DateTime sent as a SQL Server datetime
		/// parameter is rounded to 1/300 s on the way in, then compared with the datetime2 column at full precision (never equal).
		/// </summary>
		private static DateTime LeaseStamp(DateTime value) => DatabaseTimestamp(new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, value.Kind));

		public async Task<bool> TryBeginRecordingAsync(string providerCallId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(providerCallId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingState")} = {P}Requested WHERE {Col("ProviderCallId")} = {CaseInsensitive("CallSid")} " +
				$"AND {Col("RecordingState")} = {P}None",
				new { CallSid = providerCallId.Trim(), Requested = (int)VoiceIntakeRecordingStates.Requested, None = (int)VoiceIntakeRecordingStates.None },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> SetRecordingSidAsync(string providerCallId, string recordingSid, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(providerCallId) || string.IsNullOrWhiteSpace(recordingSid))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingSid")} = {P}RecordingSid WHERE {Col("ProviderCallId")} = {CaseInsensitive("CallSid")} AND {Col("RecordingSid")} IS NULL",
				new { CallSid = providerCallId.Trim(), RecordingSid = recordingSid.Trim() },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> CompleteRecordingAsync(string providerCallId, string recordingSid, int? durationSeconds, int state, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(providerCallId))
				return false;

			// The sid the callback names wins over none; a stored one (from the start answer) is kept.
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingState")} = {P}State, {Col("RecordingDurationSeconds")} = {P}Duration, " +
				$"{Col("RecordingSid")} = COALESCE({Col("RecordingSid")}, {P}RecordingSid) " +
				$"WHERE {Col("ProviderCallId")} = {CaseInsensitive("CallSid")} AND {Col("RecordingState")} = {P}Requested",
				new
				{
					CallSid = providerCallId.Trim(),
					RecordingSid = string.IsNullOrWhiteSpace(recordingSid) ? null : recordingSid.Trim(),
					Duration = durationSeconds,
					State = state,
					Requested = (int)VoiceIntakeRecordingStates.Requested
				},
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TryClaimRecordingAsync(string voiceIntakeSessionId, int expectedState, DateTime claimedOn, DateTime staleBefore,
			CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(voiceIntakeSessionId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingClaimedOn")} = {P}ClaimedOn, {Col("RecordingAttempts")} = {Col("RecordingAttempts")} + 1 " +
				$"WHERE {Col("VoiceIntakeSessionId")} = {P}Id AND {Col("RecordingState")} = {P}Expected " +
				$"AND ({Col("RecordingClaimedOn")} IS NULL OR {Col("RecordingClaimedOn")} < {P}StaleBefore)",
				new { Id = voiceIntakeSessionId, Expected = expectedState, ClaimedOn = LeaseStamp(claimedOn), StaleBefore = DatabaseTimestamp(staleBefore) },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> SetRecordingStateAsync(string voiceIntakeSessionId, int state, int? callAttachmentId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(voiceIntakeSessionId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingState")} = {P}State, {Col("RecordingClaimedOn")} = NULL, " +
				$"{Col("RecordingCallAttachmentId")} = COALESCE({P}AttachmentId, {Col("RecordingCallAttachmentId")}) WHERE {Col("VoiceIntakeSessionId")} = {P}Id",
				new { Id = voiceIntakeSessionId, State = state, AttachmentId = callAttachmentId },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> SetClaimedRecordingStateAsync(string voiceIntakeSessionId, DateTime claimedOn, int state, int? callAttachmentId,
			CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(voiceIntakeSessionId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingState")} = {P}State, {Col("RecordingClaimedOn")} = NULL, " +
				$"{Col("RecordingCallAttachmentId")} = COALESCE({P}AttachmentId, {Col("RecordingCallAttachmentId")}) " +
				$"WHERE {Col("VoiceIntakeSessionId")} = {P}Id AND {Col("RecordingClaimedOn")} = {P}ClaimedOn",
				new { Id = voiceIntakeSessionId, State = state, AttachmentId = callAttachmentId, ClaimedOn = LeaseStamp(claimedOn) },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> RenewRecordingClaimAsync(string voiceIntakeSessionId, DateTime claimedOn, DateTime renewedOn, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(voiceIntakeSessionId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingClaimedOn")} = {P}RenewedOn " +
				$"WHERE {Col("VoiceIntakeSessionId")} = {P}Id AND {Col("RecordingClaimedOn")} = {P}ClaimedOn AND {Col("RecordingState")} = {P}Completed",
				new
				{
					Id = voiceIntakeSessionId,
					ClaimedOn = LeaseStamp(claimedOn),
					RenewedOn = LeaseStamp(renewedOn),
					Completed = (int)VoiceIntakeRecordingStates.Completed
				},
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TryDiscardUnconfirmedRecordingAsync(string voiceIntakeSessionId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(voiceIntakeSessionId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingState")} = {P}Discarded, {Col("RecordingClaimedOn")} = NULL " +
				$"WHERE {Col("VoiceIntakeSessionId")} = {P}Id AND {Col("RecordingState")} = {P}Requested AND {Col("RecordingSid")} IS NULL",
				new { Id = voiceIntakeSessionId, Discarded = (int)VoiceIntakeRecordingStates.Discarded, Requested = (int)VoiceIntakeRecordingStates.Requested },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TryDiscardWithoutCallAsync(string voiceIntakeSessionId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(voiceIntakeSessionId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingState")} = {P}Discarded, {Col("RecordingClaimedOn")} = NULL " +
				$"WHERE {Col("VoiceIntakeSessionId")} = {P}Id AND {Col("RecordingState")} = {P}Completed AND {Col("CallId")} IS NULL",
				new { Id = voiceIntakeSessionId, Discarded = (int)VoiceIntakeRecordingStates.Discarded, Completed = (int)VoiceIntakeRecordingStates.Completed },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> MarkRecordingCarrierDeletedAsync(string voiceIntakeSessionId, DateTime deletedOn, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(voiceIntakeSessionId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("RecordingCarrierDeletedOn")} = {P}DeletedOn WHERE {Col("VoiceIntakeSessionId")} = {P}Id AND {Col("RecordingCarrierDeletedOn")} IS NULL",
				new { Id = voiceIntakeSessionId, DeletedOn = DatabaseTimestamp(deletedOn) },
				cancellationToken);

			return updated == 1;
		}

		public async Task<List<VoiceIntakeSession>> GetRecordingWorkAsync(DateTime purgeBefore, bool includeCarrierCopies, int max, CancellationToken cancellationToken = default)
		{
			var take = Math.Clamp(max, 1, 1000);
			var top = IsPostgres ? string.Empty : $"TOP ({take}) ";
			var limit = IsPostgres ? $" LIMIT {take}" : string.Empty;
			var carrierCopies = includeCarrierCopies
				? $" OR ({Col("RecordingSid")} IS NOT NULL AND {Col("RecordingCarrierDeletedOn")} IS NULL AND " +
				  $"({Col("RecordingState")} IN ({P}Attached, {P}Discarded) OR ({Col("RecordingState")} = {P}Failed AND {Col("StartedOn")} < {P}PurgeBefore)))"
				: string.Empty;

			var ready = $"{Col("RecordingState")} IN ({P}Requested, {P}Completed)";
			if (await RetentionControlsInstalledAsync(cancellationToken))
			{
				var deleted = IsPostgres ? "TRUE" : "1";
				ready += $"""
					 AND NOT (EXISTS ({CurrentHoldQuery()}) AND EXISTS (
						SELECT 1 FROM {Tbl("Calls")} c WHERE c.{Col("CallId")} = {Col(Table)}.{Col("CallId")}
							AND c.{Col("DepartmentId")} = {Col(Table)}.{Col("DepartmentId")} AND c.{Col("IsDeleted")} = {deleted}))
					""";
			}

			// Recording columns plus what the attach needs; never the answers (transcripts). Recordings still to attach come first: carrier
			// copies whose deletes keep failing are kept (the purge holds their sessions) and must never fill every batch ahead of them.
			var attachFirst = $"CASE WHEN {Col("RecordingState")} IN ({(int)VoiceIntakeRecordingStates.Requested}, {(int)VoiceIntakeRecordingStates.Completed}) THEN 0 ELSE 1 END";
			var rows = await QueryAsync<VoiceIntakeSession>(
				$"SELECT {top}{Cols("VoiceIntakeSessionId", "DepartmentId", "ProviderCallId", "FromNumber", "ToNumber", "Step", "CallId", "StartedOn", "CompletedOn", "RecordingState", "RecordingSid", "RecordingDurationSeconds", "RecordingAttempts", "RecordingClaimedOn", "RecordingCallAttachmentId", "RecordingCarrierDeletedOn")} " +
				$"FROM {Tbl(Table)} WHERE ({ready}){carrierCopies} " +
				$"ORDER BY {attachFirst}, {Col("StartedOn")}{limit}",
				new
				{
					Requested = (int)VoiceIntakeRecordingStates.Requested,
					Completed = (int)VoiceIntakeRecordingStates.Completed,
					Attached = (int)VoiceIntakeRecordingStates.Attached,
					Discarded = (int)VoiceIntakeRecordingStates.Discarded,
					Failed = (int)VoiceIntakeRecordingStates.Failed,
					PurgeBefore = DatabaseTimestamp(purgeBefore)
				},
				cancellationToken);

			return rows?.ToList() ?? new List<VoiceIntakeSession>();
		}
	}
}
