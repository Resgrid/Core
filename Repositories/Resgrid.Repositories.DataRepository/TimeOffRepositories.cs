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

		public async Task<List<TimeOffType>> InsertDefaultsIfEmptyAsync(int departmentId, IReadOnlyList<TimeOffType> defaults, CancellationToken cancellationToken = default)
		{
			var inserted = new List<TimeOffType>();
			if (departmentId <= 0 || defaults == null || defaults.Count == 0)
				return inserted;

			var owns = UnitOfWork.Transaction == null;
			await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				// The department's row lock serializes two first visits; the count is read under it, so only one of them seeds.
				await LockRecordsDepartmentAsync(departmentId, cancellationToken);
				var existing = await ScalarAsync<int>($"SELECT CAST(COUNT(*) AS int) FROM {Tbl("TimeOffTypes")} WHERE {Col("DepartmentId")} = {P}DepartmentId",
					new { DepartmentId = departmentId }, cancellationToken);
				if (existing == 0)
				{
					foreach (var type in defaults)
					{
						type.DepartmentId = departmentId;
						inserted.Add(await InsertAsync(type, cancellationToken));
					}
				}

				if (owns)
					UnitOfWork.CommitChanges();
				return inserted;
			}
			catch
			{
				if (owns)
					UnitOfWork.DiscardChanges();
				throw;
			}
		}

		/// <summary>The fields the type form edits; IsArchived, PayCodeId and AccrualBankTypeId are written only by their own operations.</summary>
		private static readonly string[] EditableFields =
		{
			"Code", "Name", "Color", "Category", "IsPaid", "CountsAsHoursWorked", "RequiresApproval", "MinNoticeHours", "RequiresDocumentation", "RequiresReason",
			"PausesTraining", "ExemptFromLimits", "AllowPartialDay", "StaffingLevel", "ReturnStaffingLevel", "SortOrder"
		};

		public async Task<bool> UpdateEditableAsync(TimeOffType type, CancellationToken cancellationToken = default)
		{
			if (type == null)
				return false;
			var parameters = new DynamicParameters(new
			{
				type.DepartmentId, Id = type.TimeOffTypeId, type.Code, type.Name, type.Color, type.Category, type.IsPaid, type.CountsAsHoursWorked, type.RequiresApproval,
				type.MinNoticeHours, type.RequiresDocumentation, type.RequiresReason, type.PausesTraining, type.ExemptFromLimits, type.AllowPartialDay, type.StaffingLevel,
				type.ReturnStaffingLevel, type.SortOrder, type.UpdatedByUserId
			});
			parameters.Add("UpdatedOn", DatabaseTimestamp(type.UpdatedOn ?? DateTime.UtcNow), System.Data.DbType.DateTime2);
			var set = string.Join(", ", EditableFields.Select(f => $"{Col(f)} = {P}{f}"));
			return await ExecuteAsync(
				$"UPDATE {Tbl("TimeOffTypes")} SET {set}, {Col("UpdatedOn")} = {P}UpdatedOn, {Col("UpdatedByUserId")} = {P}UpdatedByUserId " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffTypeId")} = {P}Id", parameters, cancellationToken) == 1;
		}

		public async Task<bool> SetArchivedAsync(int departmentId, int timeOffTypeId, bool archived, string userId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId, Id = timeOffTypeId, Archived = archived, UserId = userId });
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			return await ExecuteAsync(
				$"UPDATE {Tbl("TimeOffTypes")} SET {Col("IsArchived")} = {P}Archived, {Col("UpdatedOn")} = {P}Now, {Col("UpdatedByUserId")} = {P}UserId " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffTypeId")} = {P}Id", parameters, cancellationToken) == 1;
		}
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

		public async Task<TimeOffRequest> GetBySourceKeyAsync(int departmentId, string sourceKey) =>
			string.IsNullOrWhiteSpace(sourceKey)
				? null
				: await QueryFirstOrDefaultAsync<TimeOffRequest>(
					$"SELECT * FROM {Tbl("TimeOffRequests")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SourceKey")} = {P}SourceKey",
					new { DepartmentId = departmentId, SourceKey = sourceKey });

		public async Task<List<TimeOffRequest>> GetSweepCandidatesAsync(DateTime nowUtc, TimeSpan lookback, int take, int afterTimeOffRequestId = 0,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			parameters.Add("Since", DatabaseTimestamp(nowUtc - lookback), System.Data.DbType.DateTime2);
			parameters.Add("Approved", (int)TimeOffRequestStates.Approved);
			parameters.Add("Pending", (int)TimeOffRequestStates.Pending);
			parameters.Add("Supervisors", (int)TimeOffApprovalModes.Supervisors);
			parameters.Add("Chain", (int)TimeOffApprovalModes.ApprovalChain);
			parameters.Add("ChainApproved", (int)Resgrid.Model.Approvals.ApprovalRequestStatuses.Approved);
			parameters.Add("ChainRejected", (int)Resgrid.Model.Approvals.ApprovalRequestStatuses.Rejected);
			parameters.Add("After", Math.Max(0, afterTimeOffRequestId));
			parameters.Add("Take", Math.Max(1, take));
			var builtInHours = TimeOffPolicy.BuiltIn(0).EscalateAfterHours ?? 0;
			parameters.Add("BuiltInSubmittedBy", DatabaseTimestamp(nowUtc - TimeSpan.FromHours(Math.Max(0, builtInHours))), System.Data.DbType.DateTime2);

			// Escalation needs hours that have passed since the request was submitted under a policy that could govern it: a saved policy of the
			// department with escalation hours, or - when the department has no default policy row, so a member whose group has no policy of its
			// own falls back to TimeOffPolicy.BuiltIn - the built-in hours. A request no such policy would escalate yet is not a candidate. This is
			// a superset; the sweep checks the member's own effective policy.
			var due = IsPostgres
				? $"t.{Col("SubmittedOn")} + (p.{Col("EscalateAfterHours")} * INTERVAL '1 hour') <= {P}Now"
				: $"DATEADD(hour, p.{Col("EscalateAfterHours")}, t.{Col("SubmittedOn")}) <= {P}Now";
			var builtInDue = builtInHours > 0
				? $" OR (NOT EXISTS (SELECT 1 FROM {Tbl("TimeOffPolicies")} d WHERE d.{Col("DepartmentId")} = t.{Col("DepartmentId")} AND d.{Col("DepartmentGroupId")} IS NULL) " +
				  $"AND t.{Col("SubmittedOn")} <= {P}BuiltInSubmittedBy)"
				: string.Empty;
			var escalates = $"(EXISTS (SELECT 1 FROM {Tbl("TimeOffPolicies")} p WHERE p.{Col("DepartmentId")} = t.{Col("DepartmentId")} AND p.{Col("EscalateAfterHours")} > 0 AND {due}){builtInDue})";
			// The chain decided but its callback could not apply the decision to the request (it is still pending): the sweep applies it again.
			var chainDecided = $"EXISTS (SELECT 1 FROM {Tbl("ApprovalRequests")} a WHERE a.{Col("DepartmentId")} = t.{Col("DepartmentId")} " +
				$"AND a.{Col("ApprovalRequestId")} = t.{Col("ApprovalRequestId")} AND (a.{Col("Status")} = {P}ChainApproved OR a.{Col("Status")} = {P}ChainRejected))";
			var where =
				$"t.{Col("TimeOffRequestId")} > {P}After AND (" +
				$"(t.{Col("State")} = {P}Approved AND t.{Col("StartsOnUtc")} <= {P}Now AND t.{Col("EndsOnUtc")} > {P}Since AND t.{Col("LeaveStaffingAppliedOn")} IS NULL) " +
				$"OR (t.{Col("State")} = {P}Approved AND t.{Col("EndsOnUtc")} <= {P}Now AND t.{Col("EndsOnUtc")} > {P}Since AND t.{Col("LeaveStaffingAppliedOn")} IS NOT NULL AND t.{Col("ReturnStaffingAppliedOn")} IS NULL) " +
				$"OR (t.{Col("State")} = {P}Pending AND t.{Col("ApprovalMode")} = {P}Supervisors AND t.{Col("EscalatedOn")} IS NULL AND t.{Col("EndsOnUtc")} > {P}Since AND {escalates}) " +
				$"OR (t.{Col("State")} = {P}Pending AND t.{Col("ApprovalMode")} = {P}Chain AND t.{Col("ApprovalRequestId")} IS NOT NULL AND t.{Col("EndsOnUtc")} > {P}Since AND {chainDecided}))";
			var sql = IsPostgres
				? $"SELECT t.* FROM {Tbl("TimeOffRequests")} t WHERE {where} ORDER BY t.{Col("TimeOffRequestId")} LIMIT {P}Take"
				: $"SELECT TOP ({P}Take) t.* FROM {Tbl("TimeOffRequests")} t WHERE {where} ORDER BY t.{Col("TimeOffRequestId")}";
			return (await QueryAsync<TimeOffRequest>(sql, parameters, cancellationToken)).ToList();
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

		public Task<bool> ClearEscalatedAsync(int departmentId, int timeOffRequestId, DateTime escalatedOnUtc, CancellationToken cancellationToken = default) =>
			SetAsync(departmentId, timeOffRequestId, $"{Col("EscalatedOn")} = NULL", $"{Col("EscalatedOn")} = {P}EscalatedOn",
				p => p.Add("EscalatedOn", DatabaseTimestamp(escalatedOnUtc), System.Data.DbType.DateTime2), DateTime.UtcNow, cancellationToken);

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

		public async Task<bool> LockPendingAsync(int departmentId, int timeOffRequestId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters(new { DepartmentId = departmentId, Id = timeOffRequestId, Pending = (int)TimeOffRequestStates.Pending });
			parameters.Add("Now", DatabaseTimestamp(nowUtc), System.Data.DbType.DateTime2);
			return await ExecuteAsync(
				$"UPDATE {Tbl("TimeOffRequests")} SET {Col("UpdatedOn")} = {P}Now WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}Id " +
				$"AND {Col("State")} = {P}Pending", parameters, cancellationToken) == 1;
		}

		public Task<bool> RefreshHasDocumentAsync(int departmentId, int timeOffRequestId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			// Only a completed file counts: an upload in flight has its row (no content yet) before its content is sealed and stored.
			var files = $"EXISTS (SELECT 1 FROM {Tbl("TimeOffRequestFiles")} f WHERE f.{Col("DepartmentId")} = {P}DepartmentId AND f.{Col("TimeOffRequestId")} = {P}Id " +
				$"AND f.{Col("Content")} IS NOT NULL)";
			return SetAsync(departmentId, timeOffRequestId, $"{Col("HasDocument")} = " + (IsPostgres ? files : $"CASE WHEN {files} THEN 1 ELSE 0 END"), null, null, nowUtc,
				cancellationToken);
		}

		public Task<bool> SetApprovedEndAsync(int departmentId, int timeOffRequestId, DateTime endsOnUtc, decimal hours, int shiftDays, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			SetAsync(departmentId, timeOffRequestId, $"{Col("EndsOnUtc")} = {P}EndsOn, {Col("Hours")} = {P}Hours, {Col("ShiftDays")} = {P}ShiftDays",
				$"{Col("State")} = {P}Approved AND {Col("StartsOnUtc")} < {P}EndsOn AND {Col("EndsOnUtc")} > {P}EndsOn",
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

		public async Task<bool> HasCompletedFileAsync(int departmentId, int timeOffRequestId, CancellationToken cancellationToken = default) =>
			await ScalarAsync<int>(
				$"SELECT CAST(COUNT(*) AS int) FROM {Tbl("TimeOffRequestFiles")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}Id " +
				$"AND {Col("Content")} IS NOT NULL", new { DepartmentId = departmentId, Id = timeOffRequestId }, cancellationToken) > 0;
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
					// Taken between the read and the insert; checked below.
				}

				// The place went to someone else, or to this request through a concurrent call: this request holds at most one place a date.
				if (await HoldsAsync(key, cancellationToken))
					return true;
			}

			return false;
		}

		public async Task<List<TimeOffSlotClaim>> GetForRequestAsync(int departmentId, int timeOffRequestId) =>
			(await QueryAsync<TimeOffSlotClaim>(
				$"SELECT * FROM {Tbl("TimeOffSlotClaims")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}RequestId " +
				$"ORDER BY {Col("SlotDate")}, {Col("TimeOffSlotClaimId")}", new { DepartmentId = departmentId, RequestId = timeOffRequestId })).ToList();

		private async Task<bool> HoldsAsync(DynamicParameters key, CancellationToken cancellationToken) =>
			await ScalarAsync<int>(
				$"SELECT CAST(COUNT(*) AS int) FROM {Tbl("TimeOffSlotClaims")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("ScopeKey")} = {P}ScopeKey " +
				$"AND {Col("SlotDate")} = {P}SlotDate AND {Col("TimeOffRequestId")} = {P}RequestId", key, cancellationToken) > 0;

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

		public async Task<int> ReleaseShiftDaysAsync(int departmentId, int timeOffRequestId, IReadOnlyCollection<int> shiftDayIds, CancellationToken cancellationToken = default)
		{
			var ids = (shiftDayIds ?? Array.Empty<int>()).Where(id => id > 0).Distinct().ToList();
			if (ids.Count == 0)
				return 0;

			var parameters = new DynamicParameters(new { DepartmentId = departmentId, RequestId = timeOffRequestId });
			var scopes = new List<string>();
			for (var i = 0; i < ids.Count; i++)
			{
				// The prefix holds digits and colons only: no LIKE wildcard to escape.
				parameters.Add("Scope" + i, TimeOffRules.ShiftDayScopePrefix(ids[i]) + "%");
				scopes.Add($"{Col("ScopeKey")} LIKE {P}Scope{i}");
			}

			return await ExecuteAsync($"DELETE FROM {Tbl("TimeOffSlotClaims")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TimeOffRequestId")} = {P}RequestId " +
				$"AND ({string.Join(" OR ", scopes)})", parameters, cancellationToken);
		}
	}
}
