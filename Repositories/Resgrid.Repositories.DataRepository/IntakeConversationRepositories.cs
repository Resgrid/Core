using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Intake SMS conversations (M0325). ParticipantAddress and AssignedUserId are citext on PostgreSQL and are compared
	/// case-insensitively on both providers; the ids are varchar and compared exactly. Every state change is one conditional statement.
	/// </summary>
	public class IntakeConversationsRepository : RmsRepositoryBase<IntakeConversation>, IIntakeConversationsRepository
	{
		private const string Table = "IntakeConversations";
		private const int Open = (int)IntakeConversationStates.Open;

		private static readonly string[] InsertColumns =
		{
			"IntakeConversationId", "DepartmentId", "IntakeChannelId", "CallId", "ChannelType", "ParticipantAddress", "ParticipantName", "InboundAddress",
			"ReplyFromAddress", "State", "Handler", "AssignedUserId", "AssignedOn", "AssistantTurns", "OptedOut", "DeskItemId", "FirstOfferLanguage", "IsPrivateDispatchIntake", "StartedOn", "LastInboundOn",
			"LastActivityOn", "ClosedOn", "CloseReason", "ExplicitSmsReply"
		};

		public IntakeConversationsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<bool> TryInsertOpenAsync(IntakeConversation conversation, CancellationToken cancellationToken = default)
		{
			if (conversation == null)
				throw new ArgumentNullException(nameof(conversation));

			Utf8WriteGuard.Sanitize(conversation);
			var values = string.Join(", ", Array.ConvertAll(InsertColumns, c => P + c));

			if (conversation.ExplicitSmsReply && (conversation.ChannelType != (int)IntakeChannelTypes.Sms || conversation.CallId is not > 0))
				throw new ArgumentException("An explicitly addressed SMS thread requires a call.", nameof(conversation));
			var condition = conversation.ExplicitSmsReply
				? $"{Col("ExplicitSmsReply")} = {(IsPostgres ? "true" : "1")}"
				: $"{Col("State")} = {Open} AND {Col("ExplicitSmsReply")} = {(IsPostgres ? "false" : "0")}";
			var match = conversation.ExplicitSmsReply ? $"{Col("CallId")} = {P}CallId"
				: $"{Col("ChannelType")} = {P}ChannelType AND {Col("ParticipantAddress")} = {P}ParticipantAddress";
			var sql = IsPostgres
				? $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) VALUES ({values}) ON CONFLICT DO NOTHING"
				: $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) SELECT {values} " +
				  $"WHERE NOT EXISTS (SELECT 1 FROM {Tbl(Table)} WITH (UPDLOCK, HOLDLOCK) WHERE {Col("IntakeConversationId")} = {P}IntakeConversationId) " +
				  $"AND NOT EXISTS (SELECT 1 FROM {Tbl(Table)} WITH (UPDLOCK, HOLDLOCK) WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				  $"AND {match} AND {condition})";

			var inserted = await ExecuteAsync(sql, new
			{
				conversation.IntakeConversationId,
				conversation.DepartmentId,
				conversation.IntakeChannelId,
				conversation.CallId,
				conversation.ChannelType,
				conversation.ParticipantAddress,
				conversation.ParticipantName,
				conversation.InboundAddress,
				conversation.ReplyFromAddress,
				conversation.State,
				conversation.Handler,
				conversation.AssignedUserId,
				AssignedOn = Stamp(conversation.AssignedOn),
				conversation.AssistantTurns,
				conversation.OptedOut,
				conversation.DeskItemId,
				conversation.FirstOfferLanguage,
				conversation.IsPrivateDispatchIntake,
				conversation.ExplicitSmsReply,
				StartedOn = DatabaseTimestamp(conversation.StartedOn),
				LastInboundOn = Stamp(conversation.LastInboundOn),
				LastActivityOn = DatabaseTimestamp(conversation.LastActivityOn),
				ClosedOn = Stamp(conversation.ClosedOn),
				conversation.CloseReason
			}, cancellationToken);

			return inserted == 1;
		}

		public Task<IntakeConversation> GetOpenForParticipantAsync(int departmentId, int channelType, string participantAddress)
		{
			return QueryFirstOrDefaultAsync<IntakeConversation>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ChannelType")} = {P}ChannelType " +
				$"AND {Col("ParticipantAddress")} = {CaseInsensitive("Participant")} AND {Col("State")} = {Open} AND {Col("ExplicitSmsReply")} = {P}Explicit",
				new { DepartmentId = departmentId, ChannelType = channelType, Participant = participantAddress, Explicit = false });
		}

		public Task<IntakeConversation> GetOpenForReplyAsync(int channelType, string participantAddress, DateTime activeSince)
		{
			var where = $"WHERE {Col("ChannelType")} = {P}ChannelType AND {Col("ParticipantAddress")} = {CaseInsensitive("Participant")} " +
				$"AND {Col("State")} = {Open} AND {Col("LastActivityOn")} >= {P}Since AND {Col("ExplicitSmsReply")} = {P}Explicit ORDER BY {Col("LastActivityOn")} DESC";
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl(Table)} {where} LIMIT 1"
				: $"SELECT TOP (1) * FROM {Tbl(Table)} {where}";

			return QueryFirstOrDefaultAsync<IntakeConversation>(sql,
				new { ChannelType = channelType, Participant = participantAddress, Since = DatabaseTimestamp(activeSince), Explicit = false });
		}

		public async Task<List<IntakeConversation>> GetSmsReplyCandidatesAsync(string participantAddress, string replyFrom, DateTime activeSince, bool optOut)
		{
			var activity = optOut ? $"{Col("State")} = {Open}" :
				$"({Col("LastActivityOn")} >= {P}Since OR ({Col("ExplicitSmsReply")} = {P}Explicit AND {Col("State")} = {Open}))";
			var sql = $"""
				SELECT * FROM {Tbl(Table)}
				WHERE {Col("ChannelType")} = {P}Sms AND {Col("ParticipantAddress")} = {CaseInsensitive("Participant")}
					AND {Col("ReplyFromAddress")} = {P}ReplyFrom AND {activity}
				""";
			return (await QueryAsync<IntakeConversation>(sql, new
			{
				Sms = (int)IntakeChannelTypes.Sms, Participant = participantAddress, ReplyFrom = replyFrom, Since = DatabaseTimestamp(activeSince), Explicit = true
			})).ToList();
		}

		public async Task<List<IntakeConversation>> GetSmsThreadsOnPrivateLineAsync(int departmentId, string participantAddress, string inboundAddress,
			DateTime activeSince, bool optOut)
		{
			var activity = optOut ? $"{Col("State")} = {Open}" :
				$"({Col("LastActivityOn")} >= {P}Since OR ({Col("ExplicitSmsReply")} = {P}Explicit AND {Col("State")} = {Open}))";
			return (await QueryAsync<IntakeConversation>($"""
				SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ChannelType")} = {P}Sms
					AND {Col("ParticipantAddress")} = {CaseInsensitive("Participant")} AND {Col("InboundAddress")} = {P}Inbound AND {activity}
				""", new { DepartmentId = departmentId, Sms = (int)IntakeChannelTypes.Sms, Participant = participantAddress,
					Inbound = inboundAddress, Since = DatabaseTimestamp(activeSince), Explicit = true })).ToList();
		}

		public Task<IntakeConversation> GetLatestForCallAsync(int departmentId, int callId)
		{
			var where = $"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId ORDER BY {Col("State")} ASC, {Col("StartedOn")} DESC";
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl(Table)} {where} LIMIT 1"
				: $"SELECT TOP (1) * FROM {Tbl(Table)} {where}";

			return QueryFirstOrDefaultAsync<IntakeConversation>(sql, new { DepartmentId = departmentId, CallId = callId });
		}

		public async Task<IReadOnlyList<IntakeConversation>> GetOpenSmsForCallAsync(int departmentId, int callId, CancellationToken token) =>
			(await QueryAsync<IntakeConversation>($"""
				SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId
					AND {Col("ChannelType")} = {P}Sms AND {Col("State")} = {Open}
				ORDER BY {Col("StartedOn")} DESC, {Col("IntakeConversationId")}
				""", new { DepartmentId = departmentId, CallId = callId, Sms = (int)IntakeChannelTypes.Sms }, token)).ToList();

		public async Task<IReadOnlyList<IntakeConversation>> GetByIdsAsync(int departmentId, IReadOnlyList<string> conversationIds, CancellationToken token)
		{
			var matches = new List<IntakeConversation>();
			var ids = conversationIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.ToLowerInvariant()).Distinct();
			foreach (var batch in ids.Chunk(250))
			{
				var filter = IsPostgres ? $"= ANY({P}Ids)" : $"IN {P}Ids";
				var rows = await QueryAsync<IntakeConversation>(
					$"SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}Department AND LOWER({Col("IntakeConversationId")}) {filter}",
					new { Department = departmentId, Ids = batch }, token);
				matches.AddRange(rows);
			}
			return matches;
		}

		public async Task<IReadOnlyList<IntakeConversation>> GetAllForCallAsync(int departmentId, int callId, int take, CancellationToken token)
		{
			var paging = IsPostgres ? $"LIMIT {P}Take" : $"OFFSET 0 ROWS FETCH NEXT {P}Take ROWS ONLY";
			return (await QueryAsync<IntakeConversation>($"""
				SELECT * FROM {Tbl(Table)} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("CallId")} = {P}CallId
				ORDER BY {Col("IntakeConversationId")} {paging}
				""", new { DepartmentId = departmentId, CallId = callId, Take = Math.Clamp(take, 1, 128) }, token)).ToList();
		}

		public async Task<bool> HasUniqueSmsReplyRouteAsync(IntakeConversation thread, DateTime activeSince, CancellationToken cancellationToken)
		{
			var sql = $"""
				SELECT CASE WHEN COUNT(*) = 1 AND MAX(CASE WHEN {Col("IntakeConversationId")} = {P}ThreadId AND {Col("DepartmentId")} = {P}DepartmentId
					AND {Col("State")} = {Open} AND {Col("OptedOut")} = {P}OptedOut AND {Col("ExplicitSmsReply")} = {P}OptedOut
					THEN 1 ELSE 0 END) = 1 THEN 1 ELSE 0 END FROM {Tbl(Table)}
				WHERE {Col("ChannelType")} = {P}Sms AND {Col("ParticipantAddress")} = {CaseInsensitive("Participant")}
					AND {Col("ReplyFromAddress")} = {P}ReplyFrom AND
					({Col("LastActivityOn")} >= {P}Since OR ({Col("ExplicitSmsReply")} = {P}Explicit AND {Col("State")} = {Open}))
				""";
			return await ScalarAsync<int>(sql, new { ThreadId = thread.IntakeConversationId, thread.DepartmentId,
				Sms = (int)IntakeChannelTypes.Sms, Participant = thread.ParticipantAddress, ReplyFrom = thread.ReplyFromAddress, OptedOut = false,
				Since = DatabaseTimestamp(activeSince), Explicit = true }, cancellationToken) == 1;
		}

		public async Task<List<IntakeConversation>> GetOpenIdleAsync(DateTime idleBefore, int take)
		{
			take = Math.Clamp(take, 1, 1000);
			var where = $"WHERE {Col("State")} = {Open} AND {Col("LastActivityOn")} < {P}Before ORDER BY {Col("LastActivityOn")} ASC";
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl(Table)} {where} LIMIT {take}"
				: $"SELECT TOP ({take}) * FROM {Tbl(Table)} {where}";

			var rows = await QueryAsync<IntakeConversation>(sql, new { Before = DatabaseTimestamp(idleBefore) });
			return rows?.ToList() ?? new List<IntakeConversation>();
		}

		public async Task<List<IntakeConversation>> GetOpenWithEndedCallAsync(int[] openCallStates, int take)
		{
			take = Math.Clamp(take, 1, 1000);
			var parameters = new DynamicParameters();
			parameters.Add("OpenStates", InListValue(openCallStates != null && openCallStates.Length > 0 ? openCallStates : new[] { (int)CallStates.Active }));
			parameters.Add("Deleted", true);

			// No foreign key (M0325): a call purged with its department or by hand simply has no row.
			var from = $"FROM {Tbl(Table)} c LEFT JOIN {Tbl("Calls")} k ON k.{Col("CallId")} = c.{Col("CallId")} AND k.{Col("DepartmentId")} = c.{Col("DepartmentId")} " +
				$"WHERE c.{Col("State")} = {Open} AND c.{Col("CallId")} IS NOT NULL AND (k.{Col("CallId")} IS NULL OR k.{Col("IsDeleted")} = {P}Deleted " +
				$"OR NOT ({InList("State", "OpenStates", "k")})) ORDER BY c.{Col("LastActivityOn")} ASC";
			var sql = IsPostgres
				? $"SELECT c.* {from} LIMIT {take}"
				: $"SELECT TOP ({take}) c.* {from}";

			var rows = await QueryAsync<IntakeConversation>(sql, parameters);
			return rows?.ToList() ?? new List<IntakeConversation>();
		}

		public async Task<bool> TryConnectAsync(string conversationId, int departmentId, string userId, string expectedAssignedUserId, DateTime assignedOn,
			CancellationToken cancellationToken = default)
		{
			var expected = string.IsNullOrWhiteSpace(expectedAssignedUserId)
				? $"{Col("AssignedUserId")} IS NULL"
				: $"{Col("AssignedUserId")} = {CaseInsensitive("Expected")}";

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("Handler")} = {P}Handler, {Col("AssignedUserId")} = {P}UserId, {Col("AssignedOn")} = {P}AssignedOn, " +
				$"{Col("LastActivityOn")} = {P}AssignedOn WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("State")} = {Open} AND {Col("OptedOut")} = {P}NotOptedOut AND {expected}",
				new
				{
					Id = conversationId, DepartmentId = departmentId, UserId = userId, Expected = expectedAssignedUserId, NotOptedOut = false,
					Handler = (int)IntakeConversationHandlers.Dispatcher, AssignedOn = DatabaseTimestamp(assignedOn)
				},
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TryReleaseAsync(string conversationId, int departmentId, string userId, int handler, CancellationToken cancellationToken = default)
		{
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("Handler")} = {P}Handler, {Col("AssignedUserId")} = NULL, {Col("AssignedOn")} = NULL " +
				$"WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {Open} " +
				$"AND {Col("AssignedUserId")} = {CaseInsensitive("UserId")}",
				new { Id = conversationId, DepartmentId = departmentId, UserId = userId, Handler = handler },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TrySetHandlerAsync(string conversationId, int departmentId, int expectedHandler, int handler, bool exhaustAssistantTurns, int maxAssistantTurns,
			CancellationToken cancellationToken = default)
		{
			var turns = exhaustAssistantTurns
				? $", {Col("AssistantTurns")} = CASE WHEN {Col("AssistantTurns")} < {P}MaxTurns THEN {P}MaxTurns ELSE {Col("AssistantTurns")} END"
				: string.Empty;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("Handler")} = {P}Handler{turns} WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("State")} = {Open} AND {Col("Handler")} = {P}Expected",
				new { Id = conversationId, DepartmentId = departmentId, Expected = expectedHandler, Handler = handler, MaxTurns = Math.Max(0, maxAssistantTurns) },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TryClaimAssistantTurnAsync(string conversationId, int departmentId, int expectedTurns, CancellationToken cancellationToken = default)
		{
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("AssistantTurns")} = {Col("AssistantTurns")} + 1 WHERE {Col("IntakeConversationId")} = {P}Id " +
				$"AND {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {Open} AND {Col("Handler")} = {P}Assistant AND {Col("AssistantTurns")} = {P}Expected",
				new { Id = conversationId, DepartmentId = departmentId, Expected = expectedTurns, Assistant = (int)IntakeConversationHandlers.Assistant },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TryCloseAsync(string conversationId, int departmentId, string reason, bool optedOut, DateTime closedOn, CancellationToken cancellationToken = default)
		{
			var optOut = optedOut ? $", {Col("OptedOut")} = {P}OptedOut" : string.Empty;
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("State")} = {P}Closed, {Col("ClosedOn")} = {P}ClosedOn, {Col("CloseReason")} = {P}Reason{optOut} " +
				$"WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {Open}",
				new
				{
					Id = conversationId, DepartmentId = departmentId, Closed = (int)IntakeConversationStates.Closed, ClosedOn = DatabaseTimestamp(closedOn),
					Reason = reason == null ? null : reason.Length <= 200 ? reason : reason.Substring(0, 200), OptedOut = true
				},
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> MarkOptedOutAsync(string conversationId, int departmentId, CancellationToken cancellationToken = default)
		{
			// No state condition: the row counts as updated whether or not it was already opted out, so true = it exists and is opted out.
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("OptedOut")} = {P}OptedOut WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId",
				new { Id = conversationId, DepartmentId = departmentId, OptedOut = true },
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TryCloseIdleAsync(string conversationId, int departmentId, string reason, DateTime idleBefore, DateTime closedOn,
			CancellationToken cancellationToken = default)
		{
			// A reply is recorded (its message row) before the handler touches the thread's activity: a message row from after the cutoff keeps the
			// thread open even while LastActivityOn is still the old value.
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("State")} = {P}Closed, {Col("ClosedOn")} = {P}ClosedOn, {Col("CloseReason")} = {P}Reason " +
				$"WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {Open} " +
				$"AND {Col("LastActivityOn")} < {P}IdleBefore " +
				$"AND NOT EXISTS (SELECT 1 FROM {Tbl("IntakeConversationMessages")} m WHERE m.{Col("IntakeConversationId")} = {P}Id " +
				$"AND m.{Col("Direction")} = {P}Inbound AND m.{Col("CreatedOn")} >= {P}IdleBefore)",
				new
				{
					Id = conversationId, DepartmentId = departmentId, Closed = (int)IntakeConversationStates.Closed, ClosedOn = DatabaseTimestamp(closedOn),
					Reason = reason == null ? null : reason.Length <= 200 ? reason : reason.Substring(0, 200), IdleBefore = DatabaseTimestamp(idleBefore),
					Inbound = (int)IntakeConversationMessageDirections.Inbound
				},
				cancellationToken);

			return updated == 1;
		}

		public Task TouchAsync(string conversationId, int departmentId, DateTime lastActivityOn, DateTime? lastInboundOn, CancellationToken cancellationToken = default)
		{
			var inbound = lastInboundOn.HasValue
				? $", {Col("LastInboundOn")} = CASE WHEN {Col("LastInboundOn")} IS NULL OR {Col("LastInboundOn")} < {P}Inbound THEN {P}Inbound ELSE {Col("LastInboundOn")} END"
				: string.Empty;

			return ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("LastActivityOn")} = CASE WHEN {Col("LastActivityOn")} < {P}Activity THEN {P}Activity ELSE {Col("LastActivityOn")} END{inbound} " +
				$"WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId",
				new { Id = conversationId, DepartmentId = departmentId, Activity = DatabaseTimestamp(lastActivityOn), Inbound = Stamp(lastInboundOn) },
				cancellationToken);
		}

		public async Task<bool> SetDeskItemAsync(string conversationId, int departmentId, string deskItemId, CancellationToken cancellationToken = default)
		{
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("DeskItemId")} = {P}DeskItemId WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId",
				new { Id = conversationId, DepartmentId = departmentId, DeskItemId = deskItemId },
				cancellationToken);

			return updated == 1;
		}

		private static DateTime? Stamp(DateTime? value) => value.HasValue ? DatabaseTimestamp(value.Value) : (DateTime?)null;
	}

	/// <summary>Intake conversation delivery log (M0325): an inbound provider retry is one row (conditional insert, never raises).</summary>
	public class IntakeConversationMessagesRepository : RmsRepositoryBase<IntakeConversationMessage>, IIntakeConversationMessagesRepository
	{
		private const string Table = "IntakeConversationMessages";

		private static readonly string[] InsertColumns =
		{
			"IntakeConversationMessageId", "IntakeConversationId", "DepartmentId", "Direction", "Author", "AuthorUserId", "CallNoteId", "ProviderMessageId",
			"Status", "Error", "CreatedOn", "SentOn"
		};

		public IntakeConversationMessagesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<bool> TryInsertInboundAsync(IntakeConversationMessage message, CancellationToken cancellationToken = default)
		{
			if (message == null)
				throw new ArgumentNullException(nameof(message));

			if (string.IsNullOrWhiteSpace(message.ProviderMessageId))
			{
				await InsertMessageAsync(message, cancellationToken);
				return true;
			}

			Utf8WriteGuard.Sanitize(message);
			var values = string.Join(", ", Array.ConvertAll(InsertColumns, c => P + c));
			var inbound = (int)IntakeConversationMessageDirections.Inbound;
			var sql = IsPostgres
				? $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) VALUES ({values}) ON CONFLICT ({Col("IntakeConversationId")}, {Col("ProviderMessageId")}) " +
				  $"WHERE {Col("ProviderMessageId")} IS NOT NULL AND {Col("Direction")} = {inbound} DO NOTHING"
				: $"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) SELECT {values} " +
				  $"WHERE NOT EXISTS (SELECT 1 FROM {Tbl(Table)} WITH (UPDLOCK, HOLDLOCK) WHERE {Col("IntakeConversationId")} = {P}IntakeConversationId " +
				  $"AND {Col("ProviderMessageId")} = {P}ProviderMessageId AND {Col("Direction")} = {inbound})";

			return await ExecuteAsync(sql, Parameters(message), cancellationToken) == 1;
		}

		public async Task InsertMessageAsync(IntakeConversationMessage message, CancellationToken cancellationToken = default)
		{
			if (message == null)
				throw new ArgumentNullException(nameof(message));

			Utf8WriteGuard.Sanitize(message);
			var values = string.Join(", ", Array.ConvertAll(InsertColumns, c => P + c));
			await ExecuteAsync($"INSERT INTO {Tbl(Table)} ({Cols(InsertColumns)}) VALUES ({values})", Parameters(message), cancellationToken);
		}

		public async Task<List<IntakeConversationMessage>> GetForConversationAsync(int departmentId, string conversationId)
		{
			var rows = await QueryAsync<IntakeConversationMessage>(
				$"SELECT * FROM {Tbl(Table)} WHERE {Col("IntakeConversationId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId " +
				$"ORDER BY {Col("CreatedOn")} ASC, {Col("IntakeConversationMessageId")} ASC",
				new { Id = conversationId, DepartmentId = departmentId });

			return rows?.ToList() ?? new List<IntakeConversationMessage>();
		}

		public async Task<string[]> ClaimStopTargetsAsync(string receiptId, string[] threadIds, CancellationToken token)
		{
			var table = Tbl("IntakeSmsStopReceipts");
			var id = Col("ReceiptId");
			var targets = Col("ThreadIds");
			var sql = IsPostgres
				? $"INSERT INTO {table} ({id}, {targets}) VALUES ({P}Id, {P}Targets) ON CONFLICT ({id}) DO NOTHING"
				: $"INSERT INTO {table} ({id}, {targets}) SELECT {P}Id, {P}Targets WHERE NOT EXISTS " +
					$"(SELECT 1 FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE {id} = {P}Id)";
			await ExecuteAsync(sql, new { Id = receiptId, Targets = JsonSerializer.Serialize(threadIds) }, token);
			var saved = await ScalarAsync<string>($"SELECT {targets} FROM {table} WHERE {id} = {P}Id", new { Id = receiptId }, token);
			return JsonSerializer.Deserialize<string[]>(saved);
		}

		public async Task<IReadOnlyList<IntakeConversation>> GetThreadsForInboundProviderIdAsync(int channelType, string participantAddress, string providerMessageId)
		{
			if (string.IsNullOrWhiteSpace(participantAddress) || string.IsNullOrWhiteSpace(providerMessageId))
				return [];

			var rows = await QueryAsync<IntakeConversation>(
				$"SELECT c.* FROM {Tbl("IntakeConversations")} c INNER JOIN {Tbl(Table)} m ON c.{Col("IntakeConversationId")} = m.{Col("IntakeConversationId")} " +
				$"WHERE c.{Col("ChannelType")} = {P}ChannelType AND c.{Col("ParticipantAddress")} = {CaseInsensitive("Participant")} " +
				$"AND m.{Col("ProviderMessageId")} = {P}ProviderId AND m.{Col("Direction")} = {P}Inbound",
				new
				{
					ChannelType = channelType, Participant = participantAddress, ProviderId = Cap(providerMessageId.Trim(), 256),
					Inbound = (int)IntakeConversationMessageDirections.Inbound
				});
			return rows?.ToList() ?? [];
		}

		public Task<IntakeConversationMessage> GetInboundByProviderIdAsync(int channelType, string participantAddress, string providerMessageId)
		{
			if (string.IsNullOrWhiteSpace(participantAddress) || string.IsNullOrWhiteSpace(providerMessageId))
				return Task.FromResult<IntakeConversationMessage>(null);

			// The participant's threads (IX_IntakeConversations_Participant), then the provider id on each (UX_IntakeConversationMessages_Provider).
			var where = $"WHERE c.{Col("ChannelType")} = {P}ChannelType AND c.{Col("ParticipantAddress")} = {CaseInsensitive("Participant")} " +
				$"AND m.{Col("ProviderMessageId")} = {P}ProviderId AND m.{Col("Direction")} = {P}Inbound ORDER BY m.{Col("CreatedOn")} ASC";
			var from = $"FROM {Tbl(Table)} m INNER JOIN {Tbl("IntakeConversations")} c ON c.{Col("IntakeConversationId")} = m.{Col("IntakeConversationId")} {where}";
			var sql = IsPostgres
				? $"SELECT m.* {from} LIMIT 1"
				: $"SELECT TOP (1) m.* {from}";

			return QueryFirstOrDefaultAsync<IntakeConversationMessage>(sql, new
			{
				ChannelType = channelType, Participant = participantAddress, ProviderId = Cap(providerMessageId.Trim(), 256),
				Inbound = (int)IntakeConversationMessageDirections.Inbound
			});
		}

		public async Task<bool> UpdateDeliveryAsync(string messageId, int departmentId, int status, string providerMessageId, string error, DateTime? sentOn,
			CancellationToken cancellationToken = default)
		{
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("Status")} = {P}Status, {Col("ProviderMessageId")} = {P}ProviderId, {Col("Error")} = {P}Error, {Col("SentOn")} = {P}SentOn " +
				$"WHERE {Col("IntakeConversationMessageId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId",
				new
				{
					Id = messageId, DepartmentId = departmentId, Status = status, ProviderId = Cap(providerMessageId, 256), Error = Cap(error, 1000),
					SentOn = sentOn.HasValue ? DatabaseTimestamp(sentOn.Value) : (DateTime?)null
				},
				cancellationToken);

			return updated == 1;
		}

		public async Task<bool> SetCallNoteAsync(string messageId, int departmentId, int callNoteId, CancellationToken cancellationToken = default)
		{
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl(Table)} SET {Col("CallNoteId")} = {P}CallNoteId WHERE {Col("IntakeConversationMessageId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId",
				new { Id = messageId, DepartmentId = departmentId, CallNoteId = callNoteId },
				cancellationToken);

			return updated == 1;
		}

		private static object Parameters(IntakeConversationMessage message) => new
		{
			message.IntakeConversationMessageId,
			message.IntakeConversationId,
			message.DepartmentId,
			message.Direction,
			message.Author,
			message.AuthorUserId,
			message.CallNoteId,
			ProviderMessageId = Cap(message.ProviderMessageId, 256),
			message.Status,
			Error = Cap(message.Error, 1000),
			CreatedOn = DatabaseTimestamp(message.CreatedOn),
			SentOn = message.SentOn.HasValue ? DatabaseTimestamp(message.SentOn.Value) : (DateTime?)null
		};

		private static string Cap(string value, int max) => value == null ? null : value.Length <= max ? value : value.Substring(0, max);
	}
}
