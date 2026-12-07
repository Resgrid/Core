using System;
using System.Collections.Generic;
using System.Linq;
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
	/// <summary>Shifts SM4 time-off types. Every read starts at the department.</summary>
	public class TimeOffTypesRepository : RmsRepositoryBase<TimeOffType>, ITimeOffTypesRepository
	{
		public TimeOffTypesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<TimeOffType>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<TimeOffType>($"SELECT * FROM {Tbl("TimeOffTypes")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("SortOrder")}, {Col("Name")}",
				new { DepartmentId = departmentId })).ToList();
	}

	/// <summary>Shifts SM4 time-off policies (department default and per group).</summary>
	public class TimeOffPoliciesRepository : RmsRepositoryBase<TimeOffPolicy>, ITimeOffPoliciesRepository
	{
		public TimeOffPoliciesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<TimeOffPolicy>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<TimeOffPolicy>($"SELECT * FROM {Tbl("TimeOffPolicies")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("TimeOffPolicyId")}",
				new { DepartmentId = departmentId })).ToList();

		public async Task<bool> DeleteForDepartmentAsync(int departmentId, int timeOffPolicyId, CancellationToken cancellationToken = default) =>
			await ExecuteAsync($"DELETE FROM {Tbl("TimeOffPolicies")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffPolicyId")} = {P}Id",
				new { DepartmentId = departmentId, Id = timeOffPolicyId }, cancellationToken) == 1;
	}

	/// <summary>Shifts SM4 blackout dates.</summary>
	public class TimeOffBlackoutsRepository : RmsRepositoryBase<TimeOffBlackout>, ITimeOffBlackoutsRepository
	{
		public TimeOffBlackoutsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<TimeOffBlackout>> GetForDepartmentAsync(int departmentId) =>
			(await QueryAsync<TimeOffBlackout>($"SELECT * FROM {Tbl("TimeOffBlackouts")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("StartDate")}",
				new { DepartmentId = departmentId })).ToList();

		public async Task<bool> DeleteForDepartmentAsync(int departmentId, int timeOffBlackoutId, CancellationToken cancellationToken = default) =>
			await ExecuteAsync($"DELETE FROM {Tbl("TimeOffBlackouts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffBlackoutId")} = {P}Id",
				new { DepartmentId = departmentId, Id = timeOffBlackoutId }, cancellationToken) == 1;

		public Task<int> DeleteForPolicyAsync(int departmentId, int timeOffPolicyId, CancellationToken cancellationToken = default) =>
			ExecuteAsync($"DELETE FROM {Tbl("TimeOffBlackouts")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffPolicyId")} = {P}Id",
				new { DepartmentId = departmentId, Id = timeOffPolicyId }, cancellationToken);
	}

	/// <summary>Shifts SM4 time-off requests.</summary>
	public class TimeOffRequestsRepository : RmsRepositoryBase<TimeOffRequest>, ITimeOffRequestsRepository
	{
		public TimeOffRequestsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<TimeOffRequest> GetForDepartmentAsync(int departmentId, int timeOffRequestId) =>
			await QueryFirstOrDefaultAsync<TimeOffRequest>($"SELECT * FROM {Tbl("TimeOffRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}Id",
				new { DepartmentId = departmentId, Id = timeOffRequestId });

		public async Task<List<TimeOffRequest>> GetForMemberAsync(int departmentId, string userId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = Window(departmentId, fromUtc, toUtc);
			parameters.Add("UserId", userId);
			return (await QueryAsync<TimeOffRequest>(
				$"SELECT * FROM {Tbl("TimeOffRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"AND {Col("StartsOnUtc")} < {P}ToUtc AND {Col("EndsOnUtc")} > {P}FromUtc ORDER BY {Col("StartsOnUtc")} DESC", parameters)).ToList();
		}

		public async Task<List<TimeOffRequest>> GetOverlappingAsync(int departmentId, DateTime fromUtc, DateTime toUtc, IReadOnlyCollection<int> states, string userId = null)
		{
			if (states == null || states.Count == 0)
				return new List<TimeOffRequest>();

			var parameters = Window(departmentId, fromUtc, toUtc);
			parameters.Add("States", InListValue(states));
			var member = string.Empty;
			if (!string.IsNullOrWhiteSpace(userId))
			{
				parameters.Add("UserId", userId);
				member = $" AND {Col("UserId")} = {CaseInsensitive("UserId")}";
			}

			return (await QueryAsync<TimeOffRequest>(
				$"SELECT * FROM {Tbl("TimeOffRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("State", "States")}{member} " +
				$"AND {Col("StartsOnUtc")} < {P}ToUtc AND {Col("EndsOnUtc")} > {P}FromUtc ORDER BY {Col("StartsOnUtc")}", parameters)).ToList();
		}

		public async Task<List<TimeOffRequest>> GetPendingAsync(int departmentId) =>
			(await QueryAsync<TimeOffRequest>(
				$"SELECT * FROM {Tbl("TimeOffRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("State")} = {P}State ORDER BY {Col("SubmittedOn")}",
				new { DepartmentId = departmentId, State = (int)TimeOffRequestStates.Pending })).ToList();

		public async Task<TimeOffRequest> GetForApprovalRequestAsync(int departmentId, int approvalRequestId) =>
			await QueryFirstOrDefaultAsync<TimeOffRequest>(
				$"SELECT * FROM {Tbl("TimeOffRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ApprovalRequestId")} = {P}ApprovalRequestId",
				new { DepartmentId = departmentId, ApprovalRequestId = approvalRequestId });

		public async Task<List<TimeOffRequest>> GetSweepCandidatesAsync(DateTime nowUtc, TimeSpan lookback, int take)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			parameters.Add("Since", DatabaseTimestamp(nowUtc - lookback), System.Data.DbType.DateTime2);
			parameters.Add("Approved", (int)TimeOffRequestStates.Approved);
			parameters.Add("Pending", (int)TimeOffRequestStates.Pending);
			parameters.Add("Supervisors", (int)TimeOffApprovalModes.Supervisors);
			parameters.Add("Take", Math.Max(1, take));

			var where =
				$"(({Col("State")} = {P}Approved AND {Col("StartsOnUtc")} <= {P}Now AND {Col("EndsOnUtc")} > {P}Since AND {Col("LeaveStaffingAppliedOn")} IS NULL) " +
				$"OR ({Col("State")} = {P}Approved AND {Col("EndsOnUtc")} <= {P}Now AND {Col("EndsOnUtc")} > {P}Since AND {Col("LeaveStaffingAppliedOn")} IS NOT NULL AND {Col("ReturnStaffingAppliedOn")} IS NULL) " +
				$"OR ({Col("State")} = {P}Pending AND {Col("ApprovalMode")} = {P}Supervisors AND {Col("EscalatedOn")} IS NULL AND {Col("EndsOnUtc")} > {P}Since))";
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl("TimeOffRequests")} WHERE {where} ORDER BY {Col("TimeOffRequestId")} LIMIT {P}Take"
				: $"SELECT TOP ({P}Take) * FROM {Tbl("TimeOffRequests")} WHERE {where} ORDER BY {Col("TimeOffRequestId")}";
			return (await QueryAsync<TimeOffRequest>(sql, parameters)).ToList();
		}

		public async Task<bool> TryMoveStateAsync(int departmentId, int timeOffRequestId, int fromState, int toState, string actorUserId, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			var set = $"{Col("State")} = {P}To";
			switch ((TimeOffRequestStates)toState)
			{
				case TimeOffRequestStates.Approved:
				case TimeOffRequestStates.Denied:
					set += $", {Col("DecidedOn")} = {P}Now, {Col("DecidedByUserId")} = {P}Actor, {Col("AwaitingStep")} = NULL";
					break;
				case TimeOffRequestStates.Cancelled:
				case TimeOffRequestStates.Withdrawn:
					set += $", {Col("CancelledOn")} = {P}Now, {Col("CancelledByUserId")} = {P}Actor, {Col("AwaitingStep")} = NULL";
					break;
				case TimeOffRequestStates.Pending:
					set += $", {Col("DecidedOn")} = NULL, {Col("DecidedByUserId")} = NULL";
					break;
			}

			var parameters = new DynamicParameters(new { DepartmentId = departmentId, Id = timeOffRequestId, From = fromState, To = toState, Actor = actorUserId });
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			return await ExecuteAsync(
				$"UPDATE {Tbl("TimeOffRequests")} SET {set}, {Col("UpdatedOn")} = {P}Now " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}Id AND {Col("State")} = {P}From", parameters, cancellationToken) == 1;
		}

		public Task<bool> SetApprovalRoutingAsync(int departmentId, int timeOffRequestId, int approvalMode, int? approvalRequestId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			SetAsync(departmentId, timeOffRequestId, $"{Col("ApprovalMode")} = {P}Mode, {Col("ApprovalRequestId")} = {P}ApprovalRequestId", null,
				p => { p.Add("Mode", approvalMode); p.Add("ApprovalRequestId", approvalRequestId, System.Data.DbType.Int32); }, nowUtc, cancellationToken);

		public Task<bool> MarkEscalatedAsync(int departmentId, int timeOffRequestId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			SetAsync(departmentId, timeOffRequestId, $"{Col("EscalatedOn")} = {P}Now", $"{Col("State")} = {P}Pending AND {Col("EscalatedOn")} IS NULL",
				p => p.Add("Pending", (int)TimeOffRequestStates.Pending), nowUtc, cancellationToken);

		public Task<bool> MarkLeaveStaffingAsync(int departmentId, int timeOffRequestId, DateTime appliedOnUtc, int? userStateId, bool alsoReturn, CancellationToken cancellationToken = default) =>
			SetAsync(departmentId, timeOffRequestId,
				$"{Col("LeaveStaffingAppliedOn")} = {P}Applied, {Col("LeaveStaffingUserStateId")} = {P}UserStateId" + (alsoReturn ? $", {Col("ReturnStaffingAppliedOn")} = {P}Applied" : string.Empty),
				$"{Col("LeaveStaffingAppliedOn")} IS NULL",
				p => { p.Add("Applied", DatabaseTimestamp(appliedOnUtc), System.Data.DbType.DateTime2); p.Add("UserStateId", userStateId, System.Data.DbType.Int32); }, appliedOnUtc, cancellationToken);

		public Task<bool> MarkReturnStaffingAsync(int departmentId, int timeOffRequestId, DateTime appliedOnUtc, CancellationToken cancellationToken = default) =>
			SetAsync(departmentId, timeOffRequestId, $"{Col("ReturnStaffingAppliedOn")} = {P}Applied", $"{Col("ReturnStaffingAppliedOn")} IS NULL",
				p => p.Add("Applied", DatabaseTimestamp(appliedOnUtc), System.Data.DbType.DateTime2), appliedOnUtc, cancellationToken);

		public Task<bool> SetHasDocumentAsync(int departmentId, int timeOffRequestId, bool hasDocument, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			SetAsync(departmentId, timeOffRequestId, $"{Col("HasDocument")} = {P}HasDocument", null, p => p.Add("HasDocument", hasDocument), nowUtc, cancellationToken);

		public Task<bool> SetApprovedEndAsync(int departmentId, int timeOffRequestId, DateTime endsOnUtc, decimal hours, int shiftDays, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			SetAsync(departmentId, timeOffRequestId, $"{Col("EndsOnUtc")} = {P}EndsOn, {Col("Hours")} = {P}Hours, {Col("ShiftDays")} = {P}ShiftDays",
				$"{Col("State")} = {P}Approved AND {Col("StartsOnUtc")} < {P}EndsOn",
				p =>
				{
					p.Add("EndsOn", DatabaseTimestamp(endsOnUtc), System.Data.DbType.DateTime2);
					p.Add("Hours", hours);
					p.Add("ShiftDays", shiftDays);
					p.Add("Approved", (int)TimeOffRequestStates.Approved);
				}, nowUtc, cancellationToken);

		private async Task<bool> SetAsync(int departmentId, int timeOffRequestId, string set, string extraWhere, Action<DynamicParameters> add, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId, Id = timeOffRequestId });
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			add?.Invoke(parameters);
			var where = $"{Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}Id" + (string.IsNullOrEmpty(extraWhere) ? string.Empty : " AND " + extraWhere);
			return await ExecuteAsync($"UPDATE {Tbl("TimeOffRequests")} SET {set}, {Col("UpdatedOn")} = {P}Now WHERE {where}", parameters, cancellationToken) == 1;
		}

		private DynamicParameters Window(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("FromUtc", DatabaseTimestamp(fromUtc), System.Data.DbType.DateTime2);
			parameters.Add("ToUtc", DatabaseTimestamp(toUtc), System.Data.DbType.DateTime2);
			return parameters;
		}
	}

	/// <summary>Shifts SM4 append-only decision history.</summary>
	public class TimeOffDecisionsRepository : RmsRepositoryBase<TimeOffDecision>, ITimeOffDecisionsRepository
	{
		public TimeOffDecisionsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<TimeOffDecision>> GetForRequestAsync(int departmentId, int timeOffRequestId) =>
			(await QueryAsync<TimeOffDecision>(
				$"SELECT * FROM {Tbl("TimeOffDecisions")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}Id ORDER BY {Col("OccurredOn")}, {Col("TimeOffDecisionId")}",
				new { DepartmentId = departmentId, Id = timeOffRequestId })).ToList();
	}

	/// <summary>Shifts SM4 attached documents.</summary>
	public class TimeOffRequestFilesRepository : RmsRepositoryBase<TimeOffRequestFile>, ITimeOffRequestFilesRepository
	{
		public TimeOffRequestFilesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<TimeOffRequestFile>> GetHeadersForRequestAsync(int departmentId, int timeOffRequestId) =>
			(await QueryAsync<TimeOffRequestFile>(
				$"SELECT {Cols("TimeOffRequestFileId", "DepartmentId", "TimeOffRequestId", "FileName", "ContentType", "Size", "IsProtected", "ProtectedCatalogVersion", "UploadedByUserId", "UploadedOn")} " +
				$"FROM {Tbl("TimeOffRequestFiles")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}Id ORDER BY {Col("UploadedOn")}",
				new { DepartmentId = departmentId, Id = timeOffRequestId })).ToList();

		public async Task<TimeOffRequestFile> GetForDepartmentAsync(int departmentId, int timeOffRequestFileId) =>
			await QueryFirstOrDefaultAsync<TimeOffRequestFile>(
				$"SELECT * FROM {Tbl("TimeOffRequestFiles")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestFileId")} = {P}Id",
				new { DepartmentId = departmentId, Id = timeOffRequestFileId });

		public async Task<bool> DeleteForDepartmentAsync(int departmentId, int timeOffRequestFileId, CancellationToken cancellationToken = default) =>
			await ExecuteAsync($"DELETE FROM {Tbl("TimeOffRequestFiles")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestFileId")} = {P}Id",
				new { DepartmentId = departmentId, Id = timeOffRequestFileId }, cancellationToken) == 1;
	}

	/// <summary>Shifts SM4 slot claims: one row per counted place; the unique (department, scope, date, slot) key settles races.</summary>
	public class TimeOffSlotClaimsRepository : RmsRepositoryBase<TimeOffSlotClaim>, ITimeOffSlotClaimsRepository
	{
		public TimeOffSlotClaimsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<Dictionary<DateTime, int>> CountAsync(int departmentId, string scopeKey, DateTime fromLocalDate, DateTime toLocalDate)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId, ScopeKey = scopeKey });
			parameters.Add("From", DatabaseTimestamp(fromLocalDate.Date), System.Data.DbType.DateTime2);
			parameters.Add("To", DatabaseTimestamp(toLocalDate.Date), System.Data.DbType.DateTime2);
			var rows = await QueryAsync<(DateTime SlotDate, int Taken)>(
				$"SELECT {Col("SlotDate")} AS SlotDate, CAST(COUNT(*) AS int) AS Taken FROM {Tbl("TimeOffSlotClaims")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ScopeKey")} = {P}ScopeKey " +
				$"AND {Col("SlotDate")} >= {P}From AND {Col("SlotDate")} <= {P}To GROUP BY {Col("SlotDate")}", parameters);
			return rows.ToDictionary(r => r.SlotDate.Date, r => r.Taken);
		}

		public async Task<bool> TryClaimAsync(int departmentId, int timeOffRequestId, string scopeKey, DateTime localDate, int limit, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			if (limit <= 0)
				return false;

			var key = new DynamicParameters(new { DepartmentId = departmentId, ScopeKey = scopeKey, RequestId = timeOffRequestId });
			key.Add("SlotDate", DatabaseTimestamp(localDate.Date), System.Data.DbType.DateTime2);
			var taken = (await QueryAsync<(int SlotNumber, int TimeOffRequestId)>(
				$"SELECT {Col("SlotNumber")} AS SlotNumber, {Col("TimeOffRequestId")} AS TimeOffRequestId FROM {Tbl("TimeOffSlotClaims")} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ScopeKey")} = {P}ScopeKey AND {Col("SlotDate")} = {P}SlotDate", key, cancellationToken)).ToList();
			if (taken.Any(t => t.TimeOffRequestId == timeOffRequestId))
				return true;

			var onConflict = IsPostgres ? " ON CONFLICT DO NOTHING" : string.Empty;
			var used = taken.Select(t => t.SlotNumber).ToHashSet();
			for (var slot = 1; slot <= limit; slot++)
			{
				if (used.Contains(slot))
					continue;

				var parameters = new DynamicParameters(new { DepartmentId = departmentId, ScopeKey = scopeKey, RequestId = timeOffRequestId, Slot = slot });
				parameters.Add("SlotDate", DatabaseTimestamp(localDate.Date), System.Data.DbType.DateTime2);
				parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
				try
				{
					if (await ExecuteAsync(
							$"INSERT INTO {Tbl("TimeOffSlotClaims")} ({Cols("DepartmentId", "TimeOffRequestId", "ScopeKey", "SlotDate", "SlotNumber", "CreatedOn")}) " +
							$"VALUES ({P}DepartmentId, {P}RequestId, {P}ScopeKey, {P}SlotDate, {P}Slot, {P}Now){onConflict}", parameters, cancellationToken) == 1)
						return true;
				}
				catch (Exception ex) when (IsUniqueViolation(ex))
				{
					// Another approval took this place between the read and the insert; try the next one.
				}
			}

			return false;
		}

		public Task<int> ReleaseAsync(int departmentId, int timeOffRequestId, DateTime? fromLocalDate, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId, RequestId = timeOffRequestId });
			var from = string.Empty;
			if (fromLocalDate.HasValue)
			{
				parameters.Add("From", DatabaseTimestamp(fromLocalDate.Value.Date), System.Data.DbType.DateTime2);
				from = $" AND {Col("SlotDate")} >= {P}From";
			}

			return ExecuteAsync($"DELETE FROM {Tbl("TimeOffSlotClaims")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}RequestId{from}",
				parameters, cancellationToken);
		}
	}
}
