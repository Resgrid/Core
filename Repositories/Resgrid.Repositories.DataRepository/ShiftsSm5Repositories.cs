using System;
using System.Collections.Generic;
using System.Data;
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
	// Shifts SM5 open shifts, offers, the hash-chained offer log, recall and deployment holds (shifts plan §4.10, SM5). No foreign keys; rows
	// go with the department (UnlinkedDepartmentCleanup). Status changes that decide a race (the fill, a wave claim, an offer answer, a campaign
	// end, a recall close) are conditional single-statement updates: the WHERE clause carries the expected state and the row count says who won.

	internal static class Sm5Sql
	{
		/// <summary>DateTime2 on SQL Server (Dapper's default datetime rounds to 3.33 ms), Unspecified kind on PostgreSQL.</summary>
		public static void Ts(DynamicParameters parameters, string name, DateTime? value)
		{
			if (!value.HasValue)
			{
				parameters.Add(name, null, DbType.DateTime2);
				return;
			}
			var stamp = IsPostgres ? DateTime.SpecifyKind(value.Value, DateTimeKind.Unspecified) : value.Value;
			parameters.Add(name, stamp, DbType.DateTime2);
		}

		private static bool IsPostgres => Resgrid.Config.DataConfig.DatabaseType == Resgrid.Config.DatabaseTypes.Postgres;
	}

	public class StaffingVacanciesRepository : RmsRepositoryBase<StaffingVacancy>, IStaffingVacanciesRepository
	{
		public StaffingVacanciesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<StaffingVacancy> GetByIdForDepartmentAsync(int departmentId, int staffingVacancyId) =>
			QueryFirstOrDefaultAsync<StaffingVacancy>(
				$"SELECT * FROM {Tbl("StaffingVacancies")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id",
				new { DepartmentId = departmentId, Id = staffingVacancyId });

		public async Task<List<StaffingVacancy>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc, bool openOnly)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			Sm5Sql.Ts(parameters, "From", fromUtc);
			Sm5Sql.Ts(parameters, "To", toUtc);
			parameters.Add("Open", (int)VacancyStatuses.Open);
			parameters.Add("Offering", (int)VacancyStatuses.Offering);
			var open = openOnly ? $"AND {Col("Status")} IN ({P}Open, {P}Offering) " : string.Empty;
			return (await QueryAsync<StaffingVacancy>(
				$"SELECT * FROM {Tbl("StaffingVacancies")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StartsOnUtc")} < {P}To " +
				$"AND {Col("EndsOnUtc")} > {P}From {open}ORDER BY {Col("StartsOnUtc")}, {Col("StaffingVacancyId")}",
				parameters)).ToList();
		}

		public async Task<List<StaffingVacancy>> GetForShiftDaysAsync(int departmentId, IEnumerable<int> shiftDayIds)
		{
			var ids = InListValue(shiftDayIds);
			if (ids.Length == 0)
				return new List<StaffingVacancy>();
			return (await QueryAsync<StaffingVacancy>(
				$"SELECT * FROM {Tbl("StaffingVacancies")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("ShiftDayId", "Ids")} " +
				$"ORDER BY {Col("StartsOnUtc")}, {Col("StaffingVacancyId")}",
				new { DepartmentId = departmentId, Ids = ids })).ToList();
		}

		public Task<StaffingVacancy> GetByDedupeKeyAsync(int departmentId, string dedupeKey) =>
			QueryFirstOrDefaultAsync<StaffingVacancy>(
				$"SELECT * FROM {Tbl("StaffingVacancies")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DedupeKey")} = {P}Key",
				new { DepartmentId = departmentId, Key = dedupeKey });

		public async Task<List<StaffingVacancy>> GetOpenStartingBeforeAsync(DateTime beforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			Sm5Sql.Ts(parameters, "Before", beforeUtc);
			parameters.Add("Open", (int)VacancyStatuses.Open);
			parameters.Add("Offering", (int)VacancyStatuses.Offering);
			return (await QueryAsync<StaffingVacancy>(
				$"SELECT * FROM {Tbl("StaffingVacancies")} WHERE {Col("Status")} IN ({P}Open, {P}Offering) AND {Col("StartsOnUtc")} < {P}Before " +
				$"ORDER BY {Col("DepartmentId")}, {Col("StartsOnUtc")}",
				parameters, cancellationToken)).ToList();
		}

		public async Task<bool> TryFillAsync(int departmentId, int staffingVacancyId, string userId, int filledVia, DateTime filledOnUtc, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", staffingVacancyId);
			parameters.Add("UserId", userId);
			parameters.Add("Via", filledVia);
			parameters.Add("Actor", actorUserId);
			parameters.Add("Filled", (int)VacancyStatuses.Filled);
			parameters.Add("Open", (int)VacancyStatuses.Open);
			parameters.Add("Offering", (int)VacancyStatuses.Offering);
			Sm5Sql.Ts(parameters, "Now", filledOnUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("StaffingVacancies")} SET {Col("Status")} = {P}Filled, {Col("FilledByUserId")} = {P}UserId, {Col("FilledVia")} = {P}Via, " +
				$"{Col("FilledOn")} = {P}Now, {Col("UpdatedOn")} = {P}Now, {Col("UpdatedByUserId")} = {P}Actor " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id AND {Col("Status")} IN ({P}Open, {P}Offering)",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<bool> TryTransitionAsync(int departmentId, int staffingVacancyId, int fromStatus, int toStatus, int? vacancyCampaignId, int? reasonCode,
			string actorUserId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", staffingVacancyId);
			parameters.Add("From", fromStatus);
			parameters.Add("To", toStatus);
			parameters.Add("Campaign", vacancyCampaignId);
			parameters.Add("Reason", reasonCode);
			parameters.Add("Actor", actorUserId);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			var campaign = vacancyCampaignId.HasValue ? $", {Col("VacancyCampaignId")} = {P}Campaign" : string.Empty;
			var reason = reasonCode.HasValue ? $", {Col("ReasonCode")} = {P}Reason" : string.Empty;
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("StaffingVacancies")} SET {Col("Status")} = {P}To, {Col("UpdatedOn")} = {P}Now, {Col("UpdatedByUserId")} = {P}Actor{campaign}{reason} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id AND {Col("Status")} = {P}From",
				parameters, cancellationToken);
			return rows == 1;
		}

		// ---- added by the SM5 vacancy service (agent sm5vac) ----

		public async Task<List<StaffingVacancy>> GetBySourceAsync(int departmentId, int source, string sourceId) =>
			(await QueryAsync<StaffingVacancy>(
				$"SELECT * FROM {Tbl("StaffingVacancies")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Source")} = {P}Source AND {Col("SourceId")} = {P}SourceId " +
				$"ORDER BY {Col("StaffingVacancyId")}",
				new { DepartmentId = departmentId, Source = source, SourceId = sourceId })).ToList();

		public async Task<List<StaffingVacancy>> GetOpenBySourceAsync(int departmentId, int source) =>
			(await QueryAsync<StaffingVacancy>(
				$"SELECT * FROM {Tbl("StaffingVacancies")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Source")} = {P}Source " +
				$"AND {Col("Status")} IN ({P}Open, {P}Offering) ORDER BY {Col("StartsOnUtc")}, {Col("StaffingVacancyId")}",
				new { DepartmentId = departmentId, Source = source, Open = (int)VacancyStatuses.Open, Offering = (int)VacancyStatuses.Offering })).ToList();

		public async Task<bool> TryMarkUnfilledNotifiedAsync(int departmentId, int staffingVacancyId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", staffingVacancyId);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("StaffingVacancies")} SET {Col("UnfilledNotifiedOn")} = {P}Now " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id AND {Col("UnfilledNotifiedOn")} IS NULL",
				parameters, cancellationToken);
			return rows == 1;
		}

		// ---- Workforce Pro SM6 (PR #602 review) ----

		public async Task<bool> TryFillForCampaignAsync(int departmentId, int staffingVacancyId, int vacancyCampaignId, int vacancyOfferId, string userId,
			int filledVia, DateTime filledOnUtc, string actorUserId, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", staffingVacancyId);
			parameters.Add("Campaign", vacancyCampaignId);
			parameters.Add("Offer", vacancyOfferId);
			parameters.Add("UserId", userId);
			parameters.Add("Via", filledVia);
			parameters.Add("Actor", actorUserId);
			parameters.Add("Filled", (int)VacancyStatuses.Filled);
			parameters.Add("Offering", (int)VacancyStatuses.Offering);
			parameters.Add("Running", (int)VacancyCampaignStatuses.Running);
			parameters.Add("Bid", (int)VacancyOfferStatuses.Bid);
			Sm5Sql.Ts(parameters, "Now", filledOnUtc);
			// One statement: the campaign still holds the seat and runs, and the winning bid still stands (a stop withdraws bids and reopens the seat).
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("StaffingVacancies")} SET {Col("Status")} = {P}Filled, {Col("FilledByUserId")} = {P}UserId, {Col("FilledVia")} = {P}Via, " +
				$"{Col("FilledOn")} = {P}Now, {Col("UpdatedOn")} = {P}Now, {Col("UpdatedByUserId")} = {P}Actor " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id AND {Col("Status")} = {P}Offering " +
				$"AND {Col("VacancyCampaignId")} = {P}Campaign " +
				$"AND EXISTS (SELECT 1 FROM {Tbl("VacancyCampaigns")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId AND c.{Col("VacancyCampaignId")} = {P}Campaign " +
				$"AND c.{Col("StaffingVacancyId")} = {P}Id AND c.{Col("Status")} = {P}Running) " +
				$"AND EXISTS (SELECT 1 FROM {Tbl("VacancyOffers")} o WHERE o.{Col("DepartmentId")} = {P}DepartmentId AND o.{Col("VacancyOfferId")} = {P}Offer " +
				$"AND o.{Col("VacancyCampaignId")} = {P}Campaign AND o.{Col("Status")} = {P}Bid)",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<bool> TryFillHoldoverAsync(int departmentId, int staffingVacancyId, string userId, int filledVia, DateTime filledOnUtc, string actorUserId,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", staffingVacancyId);
			parameters.Add("UserId", userId);
			parameters.Add("Via", filledVia);
			parameters.Add("Actor", actorUserId);
			parameters.Add("Filled", (int)VacancyStatuses.Filled);
			parameters.Add("Expired", (int)VacancyStatuses.Expired);
			Sm5Sql.Ts(parameters, "Now", filledOnUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("StaffingVacancies")} SET {Col("Status")} = {P}Filled, {Col("FilledByUserId")} = {P}UserId, {Col("FilledVia")} = {P}Via, " +
				$"{Col("FilledOn")} = {P}Now, {Col("UpdatedOn")} = {P}Now, {Col("UpdatedByUserId")} = {P}Actor " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id AND {Col("Status")} = {P}Expired " +
				$"AND {Col("EndsOnUtc")} > {P}Now",
				parameters, cancellationToken);
			return rows == 1;
		}
	}

	public class VacancyCampaignsRepository : RmsRepositoryBase<VacancyCampaign>, IVacancyCampaignsRepository
	{
		public VacancyCampaignsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<VacancyCampaign> GetByIdForDepartmentAsync(int departmentId, int vacancyCampaignId) =>
			QueryFirstOrDefaultAsync<VacancyCampaign>(
				$"SELECT * FROM {Tbl("VacancyCampaigns")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id",
				new { DepartmentId = departmentId, Id = vacancyCampaignId });

		public async Task<List<VacancyCampaign>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			(await QueryAsync<VacancyCampaign>(
				$"SELECT * FROM {Tbl("VacancyCampaigns")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id " +
				$"ORDER BY {Col("StartedOn")}, {Col("VacancyCampaignId")}",
				new { DepartmentId = departmentId, Id = staffingVacancyId })).ToList();

		public async Task<List<VacancyCampaign>> GetForBatchAsync(int departmentId, string batchKey)
		{
			if (string.IsNullOrWhiteSpace(batchKey))
				return new List<VacancyCampaign>();
			return (await QueryAsync<VacancyCampaign>(
				$"SELECT * FROM {Tbl("VacancyCampaigns")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("BatchKey")} = {P}BatchKey " +
				$"ORDER BY {Col("VacancyCampaignId")}",
				new { DepartmentId = departmentId, BatchKey = batchKey })).ToList();
		}

		public async Task<List<VacancyCampaign>> GetDueAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Running", (int)VacancyCampaignStatuses.Running);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			return (await QueryAsync<VacancyCampaign>(
				$"SELECT * FROM {Tbl("VacancyCampaigns")} WHERE {Col("Status")} = {P}Running AND {Col("NextWaveOnUtc")} IS NOT NULL " +
				$"AND {Col("NextWaveOnUtc")} <= {P}Now ORDER BY {Col("NextWaveOnUtc")}, {Col("VacancyCampaignId")}",
				parameters, cancellationToken)).ToList();
		}

		public async Task<List<VacancyCampaign>> GetRunningAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<VacancyCampaign>(
				$"SELECT * FROM {Tbl("VacancyCampaigns")} WHERE {Col("Status")} = {P}Running ORDER BY {Col("DepartmentId")}, {Col("VacancyCampaignId")}",
				new { Running = (int)VacancyCampaignStatuses.Running }, cancellationToken)).ToList();

		public async Task<bool> TryEndAsync(int departmentId, int vacancyCampaignId, int toStatus, string actorUserId, int? reasonCode, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", vacancyCampaignId);
			parameters.Add("To", toStatus);
			parameters.Add("Actor", actorUserId);
			parameters.Add("Reason", reasonCode);
			parameters.Add("Running", (int)VacancyCampaignStatuses.Running);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyCampaigns")} SET {Col("Status")} = {P}To, {Col("EndedOn")} = {P}Now, {Col("EndedByUserId")} = {P}Actor, " +
				$"{Col("ReasonCode")} = {P}Reason, {Col("NextWaveOnUtc")} = NULL " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id AND {Col("Status")} = {P}Running",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<bool> TryClaimWaveAsync(int departmentId, int vacancyCampaignId, int fromWave, int toWave, DateTime? nextWaveOnUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", vacancyCampaignId);
			parameters.Add("FromWave", fromWave);
			parameters.Add("ToWave", toWave);
			parameters.Add("Running", (int)VacancyCampaignStatuses.Running);
			Sm5Sql.Ts(parameters, "Next", nextWaveOnUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyCampaigns")} SET {Col("CurrentWave")} = {P}ToWave, {Col("NextWaveOnUtc")} = {P}Next " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id AND {Col("Status")} = {P}Running " +
				$"AND {Col("CurrentWave")} = {P}FromWave",
				parameters, cancellationToken);
			return rows == 1;
		}

		public Task AddCountsAsync(int departmentId, int vacancyCampaignId, int pushes, int sms, int voice, int emails, CancellationToken cancellationToken = default) =>
			ExecuteAsync(
				$"UPDATE {Tbl("VacancyCampaigns")} SET {Col("PushesSent")} = {Col("PushesSent")} + {P}Pushes, {Col("SmsSent")} = {Col("SmsSent")} + {P}Sms, " +
				$"{Col("VoiceCalls")} = {Col("VoiceCalls")} + {P}Voice, {Col("EmailsSent")} = {Col("EmailsSent")} + {P}Emails " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id",
				new { DepartmentId = departmentId, Id = vacancyCampaignId, Pushes = pushes, Sms = sms, Voice = voice, Emails = emails }, cancellationToken);

		public async Task<(int Sms, int Voice)> GetUsageSinceAsync(int departmentId, DateTime sinceUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			Sm5Sql.Ts(parameters, "Since", sinceUtc);
			var row = await QueryFirstOrDefaultAsync<UsageRow>(
				$"SELECT COALESCE(SUM({Col("SmsSent")}), 0) AS {Col("Sms")}, COALESCE(SUM({Col("VoiceCalls")}), 0) AS {Col("Voice")} " +
				$"FROM {Tbl("VacancyCampaigns")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StartedOn")} >= {P}Since",
				parameters);
			return (row?.Sms ?? 0, row?.Voice ?? 0);
		}

		// ---- Workforce Pro SM6 (PR #602 review) ----

		public async Task<bool> TryActivateAsync(int departmentId, int vacancyCampaignId, int? callbackListSnapshotId, DateTime nextWaveOnUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", vacancyCampaignId);
			parameters.Add("Snapshot", callbackListSnapshotId);
			parameters.Add("Running", (int)VacancyCampaignStatuses.Running);
			parameters.Add("Starting", (int)VacancyCampaignStatuses.Starting);
			Sm5Sql.Ts(parameters, "Next", nextWaveOnUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyCampaigns")} SET {Col("Status")} = {P}Running, {Col("CallbackListSnapshotId")} = {P}Snapshot, {Col("NextWaveOnUtc")} = {P}Next " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id AND {Col("Status")} = {P}Starting",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<bool> TryAbandonStartAsync(int departmentId, int vacancyCampaignId, string actorUserId, int? reasonCode, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", vacancyCampaignId);
			parameters.Add("Actor", actorUserId);
			parameters.Add("Reason", reasonCode);
			parameters.Add("Stopped", (int)VacancyCampaignStatuses.Stopped);
			parameters.Add("Starting", (int)VacancyCampaignStatuses.Starting);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyCampaigns")} SET {Col("Status")} = {P}Stopped, {Col("EndedOn")} = {P}Now, {Col("EndedByUserId")} = {P}Actor, " +
				$"{Col("ReasonCode")} = {P}Reason, {Col("NextWaveOnUtc")} = NULL " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id AND {Col("Status")} = {P}Starting",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<List<VacancyCampaign>> GetStartingBeforeAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Starting", (int)VacancyCampaignStatuses.Starting);
			Sm5Sql.Ts(parameters, "Before", startedBeforeUtc);
			return (await QueryAsync<VacancyCampaign>(
				$"SELECT * FROM {Tbl("VacancyCampaigns")} WHERE {Col("Status")} = {P}Starting AND {Col("StartedOn")} < {P}Before " +
				$"ORDER BY {Col("DepartmentId")}, {Col("VacancyCampaignId")}",
				parameters, cancellationToken)).ToList();
		}

		internal sealed class UsageRow
		{
			public int Sms { get; set; }
			public int Voice { get; set; }
		}
	}

	public class VacancyOffersRepository : RmsRepositoryBase<VacancyOffer>, IVacancyOffersRepository
	{
		public VacancyOffersRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<VacancyOffer>> GetForCampaignAsync(int departmentId, int vacancyCampaignId) =>
			(await QueryAsync<VacancyOffer>(
				$"SELECT * FROM {Tbl("VacancyOffers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id " +
				$"ORDER BY {Col("Wave")}, {Col("ListPosition")}, {Col("VacancyOfferId")}",
				new { DepartmentId = departmentId, Id = vacancyCampaignId })).ToList();

		public async Task<List<VacancyOffer>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			(await QueryAsync<VacancyOffer>(
				$"SELECT * FROM {Tbl("VacancyOffers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id " +
				$"ORDER BY {Col("VacancyCampaignId")}, {Col("Wave")}, {Col("ListPosition")}",
				new { DepartmentId = departmentId, Id = staffingVacancyId })).ToList();

		public Task<VacancyOffer> GetByTokenAsync(string token) =>
			string.IsNullOrWhiteSpace(token)
				? Task.FromResult<VacancyOffer>(null)
				: QueryFirstOrDefaultAsync<VacancyOffer>($"SELECT * FROM {Tbl("VacancyOffers")} WHERE {Col("Token")} = {P}Token", new { Token = token.Trim() });

		public async Task<List<VacancyOffer>> GetOpenForUserAsync(int departmentId, string userId, DateTime nowUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("UserId", userId);
			parameters.Add("Sent", (int)VacancyOfferStatuses.Sent);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			return (await QueryAsync<VacancyOffer>(
				$"SELECT * FROM {Tbl("VacancyOffers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"AND {Col("Status")} = {P}Sent AND ({Col("ExpiresOn")} IS NULL OR {Col("ExpiresOn")} > {P}Now) ORDER BY {Col("SentOn")}, {Col("VacancyOfferId")}",
				parameters)).ToList();
		}

		public async Task<List<VacancyOffer>> GetBidsForUserAsync(int departmentId, string userId) =>
			(await QueryAsync<VacancyOffer>(
				$"SELECT * FROM {Tbl("VacancyOffers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"AND {Col("Status")} = {P}Bid ORDER BY {Col("SentOn")}, {Col("VacancyOfferId")}",
				new { DepartmentId = departmentId, UserId = userId, Bid = (int)VacancyOfferStatuses.Bid })).ToList();

		public async Task<List<VacancyOffer>> GetSentExpiredAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Sent", (int)VacancyOfferStatuses.Sent);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			return (await QueryAsync<VacancyOffer>(
				$"SELECT * FROM {Tbl("VacancyOffers")} WHERE {Col("Status")} = {P}Sent AND {Col("ExpiresOn")} IS NOT NULL AND {Col("ExpiresOn")} <= {P}Now " +
				$"ORDER BY {Col("DepartmentId")}, {Col("VacancyOfferId")}",
				parameters, cancellationToken)).ToList();
		}

		public async Task<bool> TryMarkSentAsync(int departmentId, int vacancyOfferId, int channelsSent, DateTime sentOnUtc, DateTime expiresOnUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", vacancyOfferId);
			parameters.Add("Channels", channelsSent);
			parameters.Add("Queued", (int)VacancyOfferStatuses.Queued);
			parameters.Add("Sent", (int)VacancyOfferStatuses.Sent);
			Sm5Sql.Ts(parameters, "SentOn", sentOnUtc);
			Sm5Sql.Ts(parameters, "Expires", expiresOnUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyOffers")} SET {Col("Status")} = {P}Sent, {Col("ChannelsSent")} = {P}Channels, {Col("SentOn")} = {P}SentOn, " +
				$"{Col("ExpiresOn")} = {P}Expires WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyOfferId")} = {P}Id AND {Col("Status")} = {P}Queued",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<bool> TryTransitionAsync(int departmentId, int vacancyOfferId, int fromStatus, int toStatus, DateTime nowUtc, int? responseChannel,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", vacancyOfferId);
			parameters.Add("From", fromStatus);
			parameters.Add("To", toStatus);
			parameters.Add("Channel", responseChannel, DbType.Int32);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			var answered = toStatus == (int)VacancyOfferStatuses.Accepted || toStatus == (int)VacancyOfferStatuses.Declined ||
				toStatus == (int)VacancyOfferStatuses.TooLate;
			var answer = !answered ? string.Empty
				// An awarded (or refused) bid keeps the time and channel the member bid with; the award pass has neither.
				: fromStatus == (int)VacancyOfferStatuses.Bid
					? $", {Col("RespondedOn")} = COALESCE({Col("RespondedOn")}, {P}Now), {Col("ResponseChannel")} = COALESCE({Col("ResponseChannel")}, {P}Channel)"
					: $", {Col("RespondedOn")} = {P}Now, {Col("ResponseChannel")} = {P}Channel";
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyOffers")} SET {Col("Status")} = {P}To{answer} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyOfferId")} = {P}Id AND {Col("Status")} = {P}From",
				parameters, cancellationToken);
			return rows == 1;
		}

		public Task<int> WithdrawOpenAsync(int departmentId, int vacancyCampaignId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			ExecuteAsync(
				$"UPDATE {Tbl("VacancyOffers")} SET {Col("Status")} = {P}Withdrawn " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyCampaignId")} = {P}Id AND {Col("Status")} IN ({P}Queued, {P}Sent)",
				new { DepartmentId = departmentId, Id = vacancyCampaignId, Withdrawn = (int)VacancyOfferStatuses.Withdrawn,
					Queued = (int)VacancyOfferStatuses.Queued, Sent = (int)VacancyOfferStatuses.Sent }, cancellationToken);

		// ---- added by the SM5 vacancy service (agent sm5vac) ----

		public async Task<bool> SetChannelsSentAsync(int departmentId, int vacancyOfferId, int channelsSent, CancellationToken cancellationToken = default) =>
			await ExecuteAsync(
				$"UPDATE {Tbl("VacancyOffers")} SET {Col("ChannelsSent")} = {P}Channels WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyOfferId")} = {P}Id",
				new { DepartmentId = departmentId, Id = vacancyOfferId, Channels = channelsSent }, cancellationToken) == 1;

		public async Task<List<VacancyOffer>> GetSentSinceAsync(int departmentId, DateTime sinceUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			Sm5Sql.Ts(parameters, "Since", sinceUtc);
			return (await QueryAsync<VacancyOffer>(
				$"SELECT * FROM {Tbl("VacancyOffers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SentOn")} IS NOT NULL AND {Col("SentOn")} >= {P}Since " +
				$"ORDER BY {Col("SentOn")}, {Col("VacancyOfferId")}",
				parameters)).ToList();
		}

		// ---- Workforce Pro SM6 (PR #602 review) ----

		public async Task<List<VacancyOffer>> GetForBatchUserAsync(int departmentId, string batchKey, string userId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(batchKey) || string.IsNullOrWhiteSpace(userId))
				return new List<VacancyOffer>();
			// The batch's campaigns (at most MaxBatchVacancies, IX_VacancyCampaigns_Dept_Batch), then the member's offer on each.
			return (await QueryAsync<VacancyOffer>(
				$"SELECT o.* FROM {Tbl("VacancyOffers")} o INNER JOIN {Tbl("VacancyCampaigns")} c ON c.{Col("DepartmentId")} = o.{Col("DepartmentId")} " +
				$"AND c.{Col("VacancyCampaignId")} = o.{Col("VacancyCampaignId")} " +
				$"WHERE c.{Col("DepartmentId")} = {P}DepartmentId AND c.{Col("BatchKey")} = {P}BatchKey AND o.{Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"ORDER BY o.{Col("VacancyOfferId")}",
				new { DepartmentId = departmentId, BatchKey = batchKey, UserId = userId }, cancellationToken)).ToList();
		}

		public async Task<bool> TryClaimBatchRefusalAsync(int departmentId, int vacancyOfferId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", vacancyOfferId);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyOffers")} SET {Col("RefusalChargedOn")} = {P}Now " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyOfferId")} = {P}Id AND {Col("RefusalChargedOn")} IS NULL",
				parameters, cancellationToken);
			return rows == 1;
		}

		// ---- PR #602 review (fork BC2) ----

		public async Task<bool> TryBidAsync(int departmentId, int vacancyOfferId, int vacancyCampaignId, DateTime nowUtc, int? responseChannel,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", vacancyOfferId);
			parameters.Add("CampaignId", vacancyCampaignId);
			parameters.Add("Sent", (int)VacancyOfferStatuses.Sent);
			parameters.Add("Bid", (int)VacancyOfferStatuses.Bid);
			parameters.Add("Running", (int)VacancyCampaignStatuses.Running);
			parameters.Add("Channel", responseChannel, DbType.Int32);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			// The campaign condition rides the same statement: once the close passes (or the award ends the campaign) no bid lands.
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyOffers")} SET {Col("Status")} = {P}Bid, {Col("RespondedOn")} = {P}Now, {Col("ResponseChannel")} = {P}Channel " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyOfferId")} = {P}Id AND {Col("VacancyCampaignId")} = {P}CampaignId " +
				$"AND {Col("Status")} = {P}Sent AND ({Col("ExpiresOn")} IS NULL OR {Col("ExpiresOn")} > {P}Now) " +
				$"AND EXISTS (SELECT 1 FROM {Tbl("VacancyCampaigns")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId AND c.{Col("VacancyCampaignId")} = {P}CampaignId " +
				$"AND c.{Col("Status")} = {P}Running AND (c.{Col("PostingClosesOnUtc")} IS NULL OR c.{Col("PostingClosesOnUtc")} > {P}Now))",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<bool> TryClaimBatchSeatAsync(int departmentId, int vacancyOfferId, string claimKey, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(claimKey))
				return false;
			try
			{
				// Re-claiming the same offer with its own key is a no-op success; the unique index refuses the key on a second offer.
				return await ExecuteAsync(
					$"UPDATE {Tbl("VacancyOffers")} SET {Col("BatchClaimKey")} = {P}ClaimKey WHERE {Col("DepartmentId")} = {P}DepartmentId " +
					$"AND {Col("VacancyOfferId")} = {P}Id AND ({Col("BatchClaimKey")} IS NULL OR {Col("BatchClaimKey")} = {P}ClaimKey)",
					new { DepartmentId = departmentId, Id = vacancyOfferId, ClaimKey = claimKey }, cancellationToken) == 1;
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				return false;
			}
		}

		public async Task<bool> ReleaseBatchSeatAsync(int departmentId, int vacancyOfferId, CancellationToken cancellationToken = default) =>
			await ExecuteAsync(
				$"UPDATE {Tbl("VacancyOffers")} SET {Col("BatchClaimKey")} = NULL WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("VacancyOfferId")} = {P}Id " +
				$"AND {Col("BatchClaimKey")} IS NOT NULL",
				new { DepartmentId = departmentId, Id = vacancyOfferId }, cancellationToken) == 1;
	}

	/// <summary>
	/// The offer log: append only (§12.3 rule 4). Update and delete throw; the chain link and insert happen on a connection of their own so the
	/// evidence commits even when the caller's work rolls back (the AdpAuditRepository pattern).
	/// </summary>
	public class VacancyOfferEventsRepository : RmsRepositoryBase<VacancyOfferEvent>, IVacancyOfferEventsRepository
	{
		private readonly IConnectionProvider _connections;

		public VacancyOfferEventsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connections = connectionProvider;
		}

		public override Task<VacancyOfferEvent> UpdateAsync(VacancyOfferEvent entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("The vacancy offer log is append-only; a correction is a compensating row.");

		public override Task<bool> DeleteAsync(VacancyOfferEvent entity, CancellationToken cancellationToken)
			=> throw new InvalidOperationException("The vacancy offer log is append-only; rows go only with the department.");

		public override Task<VacancyOfferEvent> SaveOrUpdateAsync(VacancyOfferEvent entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("The vacancy offer log is append-only; use AppendAsync.");

		public override Task<VacancyOfferEvent> InsertAsync(VacancyOfferEvent entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
			=> throw new InvalidOperationException("The vacancy offer log is hash-chained; use AppendAsync.");

		private string TailSql => IsPostgres
			? $"SELECT * FROM {Tbl("VacancyOfferEvents")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("Sequence")} DESC LIMIT 1"
			: $"SELECT TOP 1 * FROM {Tbl("VacancyOfferEvents")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("Sequence")} DESC";

		public async Task<VacancyOfferEvent> AppendAsync(VacancyOfferEvent row, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(row);
			if (row.DepartmentId <= 0 || row.StaffingVacancyId <= 0)
				throw new ArgumentException("An offer log row needs a department and a vacancy.");
			if (row.OccurredUtc == default)
				row.OccurredUtc = DateTime.UtcNow;
			if (string.IsNullOrWhiteSpace(row.EventId))
				row.EventId = Guid.NewGuid().ToString("N");

			using var connection = _connections.Create();
			await connection.OpenAsync(cancellationToken);
			for (var attempt = 0; ; attempt++)
			{
				var tail = await connection.QuerySingleOrDefaultAsync<VacancyOfferEvent>(new Dapper.CommandDefinition(TailSql,
					new { row.DepartmentId }, cancellationToken: cancellationToken));
				VacancyOfferChain.Link(row, tail);
				try
				{
					var parameters = new DynamicParameters();
					parameters.Add("EventId", row.EventId);
					parameters.Add("DepartmentId", row.DepartmentId);
					parameters.Add("Sequence", row.Sequence);
					parameters.Add("StaffingVacancyId", row.StaffingVacancyId);
					parameters.Add("VacancyCampaignId", row.VacancyCampaignId);
					parameters.Add("VacancyOfferId", row.VacancyOfferId);
					parameters.Add("UserId", row.UserId);
					parameters.Add("Action", row.Action);
					parameters.Add("Channel", row.Channel);
					parameters.Add("Wave", row.Wave);
					parameters.Add("ListPosition", row.ListPosition);
					parameters.Add("ReasonCode", row.ReasonCode);
					parameters.Add("ActorUserId", row.ActorUserId);
					Sm5Sql.Ts(parameters, "OccurredUtc", row.OccurredUtc);
					parameters.Add("PreviousHash", row.PreviousHash);
					parameters.Add("Hash", row.Hash);
					var columns = new[] { "EventId", "DepartmentId", "Sequence", "StaffingVacancyId", "VacancyCampaignId", "VacancyOfferId", "UserId",
						"Action", "Channel", "Wave", "ListPosition", "ReasonCode", "ActorUserId", "OccurredUtc", "PreviousHash", "Hash" };
					var returning = IsPostgres ? $" RETURNING {Col("VacancyOfferEventId")}" : string.Empty;
					var output = IsPostgres ? string.Empty : $" OUTPUT INSERTED.{Col("VacancyOfferEventId")}";
					row.VacancyOfferEventId = await connection.ExecuteScalarAsync<int>(new Dapper.CommandDefinition(
						$"INSERT INTO {Tbl("VacancyOfferEvents")} ({Cols(columns)}){output} VALUES ({string.Join(", ", columns.Select(c => P + c))}){returning}",
						parameters, cancellationToken: cancellationToken));
					return row;
				}
				catch (Exception ex) when (IsUniqueViolation(ex) && attempt < 31)
				{
					// The unique department + sequence index serializes writers across hosts: a lost race re-reads the tail. Back off with
					// jitter so concurrent writers spread out.
					await Task.Delay(Random.Shared.Next(1, 4 << Math.Min(attempt, 5)), cancellationToken);
					row.EventId = Guid.NewGuid().ToString("N");
				}
			}
		}

		public async Task<List<VacancyOfferEvent>> ReadAsync(int departmentId, long afterSequence, int take, CancellationToken cancellationToken = default)
		{
			if (afterSequence < 0 || take < 1)
				throw new ArgumentOutOfRangeException(nameof(take), "Offer log pages start at a non-negative sequence and read at least one row.");
			var sql = IsPostgres
				? $"SELECT * FROM {Tbl("VacancyOfferEvents")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sequence")} > {P}After ORDER BY {Col("Sequence")} LIMIT {P}Take"
				: $"SELECT TOP ({P}Take) * FROM {Tbl("VacancyOfferEvents")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sequence")} > {P}After ORDER BY {Col("Sequence")}";
			return (await QueryAsync<VacancyOfferEvent>(sql, new { DepartmentId = departmentId, After = afterSequence, Take = take }, cancellationToken)).ToList();
		}

		public async Task<List<VacancyOfferEvent>> GetForVacancyAsync(int departmentId, int staffingVacancyId) =>
			(await QueryAsync<VacancyOfferEvent>(
				$"SELECT * FROM {Tbl("VacancyOfferEvents")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StaffingVacancyId")} = {P}Id ORDER BY {Col("Sequence")}",
				new { DepartmentId = departmentId, Id = staffingVacancyId })).ToList();

		public Task<VacancyOfferEvent> GetTailAsync(int departmentId) =>
			QueryFirstOrDefaultAsync<VacancyOfferEvent>(TailSql, new { DepartmentId = departmentId });

		public Task<VacancyOfferEvent> GetAtSequenceAsync(int departmentId, long sequence) =>
			QueryFirstOrDefaultAsync<VacancyOfferEvent>(
				$"SELECT * FROM {Tbl("VacancyOfferEvents")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Sequence")} = {P}Sequence",
				new { DepartmentId = departmentId, Sequence = sequence });

		public async Task<List<int>> GetDepartmentIdsAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<int>($"SELECT DISTINCT {Col("DepartmentId")} FROM {Tbl("VacancyOfferEvents")}", new { }, cancellationToken))
				.OrderBy(x => x).ToList();
	}

	public class VacancyOfferChainCheckpointsRepository : RmsRepositoryBase<VacancyOfferChainCheckpoint>, IVacancyOfferChainCheckpointsRepository
	{
		public VacancyOfferChainCheckpointsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<VacancyOfferChainCheckpoint> GetAsync(int departmentId) =>
			QueryFirstOrDefaultAsync<VacancyOfferChainCheckpoint>(
				$"SELECT * FROM {Tbl("VacancyOfferChainCheckpoints")} WHERE {Col("DepartmentId")} = {P}DepartmentId",
				new { DepartmentId = departmentId });

		public async Task UpsertAsync(VacancyOfferChainCheckpoint checkpoint, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull(checkpoint);
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", checkpoint.DepartmentId);
			parameters.Add("Sequence", checkpoint.Sequence);
			parameters.Add("Hash", checkpoint.Hash ?? VacancyOfferChain.Genesis);
			parameters.Add("IsBroken", checkpoint.IsBroken);
			Sm5Sql.Ts(parameters, "VerifiedOn", checkpoint.VerifiedOn == default ? DateTime.UtcNow : checkpoint.VerifiedOn);
			var updated = await ExecuteAsync(
				$"UPDATE {Tbl("VacancyOfferChainCheckpoints")} SET {Col("Sequence")} = {P}Sequence, {Col("Hash")} = {P}Hash, {Col("VerifiedOn")} = {P}VerifiedOn, " +
				$"{Col("IsBroken")} = {P}IsBroken WHERE {Col("DepartmentId")} = {P}DepartmentId",
				parameters, cancellationToken);
			if (updated > 0)
				return;
			try
			{
				await ExecuteAsync(
					$"INSERT INTO {Tbl("VacancyOfferChainCheckpoints")} ({Cols("DepartmentId", "Sequence", "Hash", "VerifiedOn", "IsBroken")}) " +
					$"VALUES ({P}DepartmentId, {P}Sequence, {P}Hash, {P}VerifiedOn, {P}IsBroken)",
					parameters, cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// Another verify inserted first: write ours over it.
				await ExecuteAsync(
					$"UPDATE {Tbl("VacancyOfferChainCheckpoints")} SET {Col("Sequence")} = {P}Sequence, {Col("Hash")} = {P}Hash, {Col("VerifiedOn")} = {P}VerifiedOn, " +
					$"{Col("IsBroken")} = {P}IsBroken WHERE {Col("DepartmentId")} = {P}DepartmentId",
					parameters, cancellationToken);
			}
		}
	}

	public class RecallsRepository : RmsRepositoryBase<Recall>, IRecallsRepository
	{
		public RecallsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<Recall> GetByIdForDepartmentAsync(int departmentId, int recallId) =>
			QueryFirstOrDefaultAsync<Recall>(
				$"SELECT * FROM {Tbl("Recalls")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallId")} = {P}Id",
				new { DepartmentId = departmentId, Id = recallId });

		public async Task<List<Recall>> GetForDepartmentAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			Sm5Sql.Ts(parameters, "From", fromUtc);
			Sm5Sql.Ts(parameters, "To", toUtc);
			return (await QueryAsync<Recall>(
				$"SELECT * FROM {Tbl("Recalls")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StartedOn")} >= {P}From AND {Col("StartedOn")} <= {P}To " +
				$"ORDER BY {Col("StartedOn")} DESC, {Col("RecallId")} DESC",
				parameters)).ToList();
		}

		public async Task<List<Recall>> GetOpenAsync(int departmentId) =>
			(await QueryAsync<Recall>(
				$"SELECT * FROM {Tbl("Recalls")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Status")} = {P}Open " +
				$"ORDER BY {Col("StartedOn")} DESC, {Col("RecallId")} DESC",
				new { DepartmentId = departmentId, Open = (int)RecallStatuses.Open })).ToList();

		public async Task<List<Recall>> GetOpenClosingBeforeAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Open", (int)RecallStatuses.Open);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			return (await QueryAsync<Recall>(
				$"SELECT * FROM {Tbl("Recalls")} WHERE {Col("Status")} = {P}Open AND {Col("ClosesOn")} IS NOT NULL AND {Col("ClosesOn")} <= {P}Now " +
				$"ORDER BY {Col("DepartmentId")}, {Col("RecallId")}",
				parameters, cancellationToken)).ToList();
		}

		public async Task<bool> TryCloseAsync(int departmentId, int recallId, string actorUserId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", recallId);
			parameters.Add("Actor", actorUserId);
			parameters.Add("Open", (int)RecallStatuses.Open);
			parameters.Add("Closed", (int)RecallStatuses.Closed);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("Recalls")} SET {Col("Status")} = {P}Closed, {Col("ClosedOn")} = {P}Now, {Col("ClosedByUserId")} = {P}Actor " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallId")} = {P}Id AND {Col("Status")} = {P}Open",
				parameters, cancellationToken);
			return rows == 1;
		}

		public Task AddCountsAsync(int departmentId, int recallId, int recipients, int sms, int voice, CancellationToken cancellationToken = default) =>
			ExecuteAsync(
				$"UPDATE {Tbl("Recalls")} SET {Col("Recipients")} = {Col("Recipients")} + {P}Recipients, {Col("SmsSent")} = {Col("SmsSent")} + {P}Sms, " +
				$"{Col("VoiceCalls")} = {Col("VoiceCalls")} + {P}Voice WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallId")} = {P}Id",
				new { DepartmentId = departmentId, Id = recallId, Recipients = recipients, Sms = sms, Voice = voice }, cancellationToken);

		public async Task<(int Sms, int Voice)> GetUsageSinceAsync(int departmentId, DateTime sinceUtc)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			Sm5Sql.Ts(parameters, "Since", sinceUtc);
			var row = await QueryFirstOrDefaultAsync<VacancyCampaignsRepository.UsageRow>(
				$"SELECT COALESCE(SUM({Col("SmsSent")}), 0) AS {Col("Sms")}, COALESCE(SUM({Col("VoiceCalls")}), 0) AS {Col("Voice")} " +
				$"FROM {Tbl("Recalls")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("StartedOn")} >= {P}Since",
				parameters);
			return (row?.Sms ?? 0, row?.Voice ?? 0);
		}
	}

	public class RecallResponsesRepository : RmsRepositoryBase<RecallResponse>, IRecallResponsesRepository
	{
		public RecallResponsesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<RecallResponse>> GetForRecallAsync(int departmentId, int recallId) =>
			(await QueryAsync<RecallResponse>(
				$"SELECT * FROM {Tbl("RecallResponses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallId")} = {P}Id ORDER BY {Col("RecallResponseId")}",
				new { DepartmentId = departmentId, Id = recallId })).ToList();

		public Task<RecallResponse> GetByTokenAsync(string token) =>
			string.IsNullOrWhiteSpace(token)
				? Task.FromResult<RecallResponse>(null)
				: QueryFirstOrDefaultAsync<RecallResponse>($"SELECT * FROM {Tbl("RecallResponses")} WHERE {Col("Token")} = {P}Token", new { Token = token.Trim() });

		public async Task<List<RecallResponse>> GetOpenForUserAsync(int departmentId, string userId) =>
			(await QueryAsync<RecallResponse>(
				$"SELECT r.* FROM {Tbl("RecallResponses")} r INNER JOIN {Tbl("Recalls")} c ON c.{Col("RecallId")} = r.{Col("RecallId")} " +
				$"WHERE r.{Col("DepartmentId")} = {P}DepartmentId AND r.{Col("UserId")} = {CaseInsensitive("UserId")} AND c.{Col("DepartmentId")} = {P}DepartmentId " +
				$"AND c.{Col("Status")} = {P}Open ORDER BY c.{Col("StartedOn")} DESC",
				new { DepartmentId = departmentId, UserId = userId, Open = (int)RecallStatuses.Open })).ToList();

		public async Task<bool> SetAnswerAsync(int departmentId, int recallResponseId, int answer, int? etaMinutes, int responseChannel, DateTime nowUtc,
			CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", recallResponseId);
			parameters.Add("Answer", answer);
			parameters.Add("Eta", etaMinutes);
			parameters.Add("Channel", responseChannel);
			parameters.Add("Open", (int)RecallStatuses.Open);
			parameters.Add("NoAnswer", (int)RecallAnswers.NoAnswer);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			// Only while the recall is open and before its close time, checked in this statement. NoAnswer is written only by the close, so
			// an answer racing the close never overwrites it.
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("RecallResponses")} SET {Col("Answer")} = {P}Answer, {Col("EtaMinutes")} = {P}Eta, {Col("ResponseChannel")} = {P}Channel, " +
				$"{Col("RespondedOn")} = {P}Now WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallResponseId")} = {P}Id " +
				$"AND {Col("Answer")} <> {P}NoAnswer AND {OpenRecall()}",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<bool> MarkSentAsync(int departmentId, int recallResponseId, int channelsSent, DateTime sentOnUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", recallResponseId);
			parameters.Add("Channels", channelsSent);
			parameters.Add("Pending", (int)RecallAnswers.Pending);
			parameters.Add("Bounced", (int)RecallAnswers.Bounced);
			parameters.Add("Delivered", channelsSent != 0);
			Sm5Sql.Ts(parameters, "Now", sentOnUtc);
			// Nothing delivered reads Bounced; an answer already in (a fast reply) is never overwritten.
			var answer = channelsSent == 0 ? $", {Col("Answer")} = CASE WHEN {Col("Answer")} = {P}Pending THEN {P}Bounced ELSE {Col("Answer")} END" : string.Empty;
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("RecallResponses")} SET {Col("ChannelsSent")} = {P}Channels, {Col("SentOn")} = {P}Now{answer} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallResponseId")} = {P}Id",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<Dictionary<int, int>> CountByAnswerAsync(int departmentId, int recallId) =>
			(await QueryAsync<AnswerCount>(
				$"SELECT {Col("Answer")} AS {Col("Answer")}, COUNT(1) AS {Col("Total")} FROM {Tbl("RecallResponses")} " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallId")} = {P}Id GROUP BY {Col("Answer")}",
				new { DepartmentId = departmentId, Id = recallId })).ToDictionary(x => x.Answer, x => x.Total);

		// Added by RecallService (SM5 recall, agent sm5rec).

		public Task<RecallResponse> GetForRecallAndUserAsync(int departmentId, int recallId, string userId) =>
			string.IsNullOrWhiteSpace(userId)
				? Task.FromResult<RecallResponse>(null)
				: QueryFirstOrDefaultAsync<RecallResponse>(
					$"SELECT * FROM {Tbl("RecallResponses")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallId")} = {P}Id " +
					$"AND {Col("UserId")} = {CaseInsensitive("UserId")}",
					new { DepartmentId = departmentId, Id = recallId, UserId = userId });

		public async Task<bool> TryClaimSendAsync(int departmentId, int recallResponseId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("Id", recallResponseId);
			ClaimParameters(parameters, nowUtc);
			// A send already under way finishes; a new claim never starts once the recall closed or its close time passed.
			var rows = await ExecuteAsync(
				$"UPDATE {Tbl("RecallResponses")} SET {Col("SentOn")} = {P}Now " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallResponseId")} = {P}Id AND {Claimable(string.Empty)} AND {OpenRecall()}",
				parameters, cancellationToken);
			return rows == 1;
		}

		public async Task<List<RecallResponse>> GetUnsentAsync(int afterRecallResponseId, int take, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("After", afterRecallResponseId);
			parameters.Add("Skip", 0);
			parameters.Add("Take", Math.Clamp(take, 1, 5000));
			ClaimParameters(parameters, nowUtc);
			return (await QueryAsync<RecallResponse>(
				$"SELECT r.* FROM {Tbl("RecallResponses")} r INNER JOIN {Tbl("Recalls")} c ON c.{Col("RecallId")} = r.{Col("RecallId")} " +
				$"AND c.{Col("DepartmentId")} = r.{Col("DepartmentId")} WHERE r.{Col("RecallResponseId")} > {P}After AND {Claimable("r.")} " +
				$"AND c.{Col("Status")} = {P}Open AND (c.{Col("ClosesOn")} IS NULL OR c.{Col("ClosesOn")} > {P}Now) " +
				$"ORDER BY r.{Col("RecallResponseId")} {Paging()}",
				parameters, cancellationToken)).ToList();
		}

		private static void ClaimParameters(DynamicParameters parameters, DateTime nowUtc)
		{
			parameters.Add("Open", (int)RecallStatuses.Open);
			parameters.Add("Pending", (int)RecallAnswers.Pending);
			Sm5Sql.Ts(parameters, "Now", nowUtc);
			Sm5Sql.Ts(parameters, "Stale", nowUtc - RecallLimits.SendClaimLease);
		}

		/// <summary>
		/// Never claimed, or claimed more than <see cref="RecallLimits.SendClaimLease"/> ago with no outcome recorded (nothing delivered and
		/// still Pending: the sender stopped between the claim and <see cref="MarkSentAsync"/>). Needs @Pending and @Stale.
		/// </summary>
		private string Claimable(string alias) =>
			$"({alias}{Col("SentOn")} IS NULL OR ({alias}{Col("SentOn")} < {P}Stale AND {alias}{Col("ChannelsSent")} = 0 AND {alias}{Col("Answer")} = {P}Pending))";

		/// <summary>The response's recall is open and its close time has not passed (correlated on the updated row; needs @DepartmentId, @Open, @Now).</summary>
		private string OpenRecall() =>
			$"EXISTS (SELECT 1 FROM {Tbl("Recalls")} c WHERE c.{Col("DepartmentId")} = {P}DepartmentId " +
			$"AND c.{Col("RecallId")} = {Tbl("RecallResponses")}.{Col("RecallId")} AND c.{Col("Status")} = {P}Open " +
			$"AND (c.{Col("ClosesOn")} IS NULL OR c.{Col("ClosesOn")} > {P}Now))";

		public Task<int> MarkNoAnswerAsync(int departmentId, int recallId, CancellationToken cancellationToken = default) =>
			ExecuteAsync(
				$"UPDATE {Tbl("RecallResponses")} SET {Col("Answer")} = {P}NoAnswer " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("RecallId")} = {P}Id AND {Col("Answer")} = {P}Pending",
				new { DepartmentId = departmentId, Id = recallId, NoAnswer = (int)RecallAnswers.NoAnswer, Pending = (int)RecallAnswers.Pending }, cancellationToken);

		private sealed class AnswerCount
		{
			public int Answer { get; set; }
			public int Total { get; set; }
		}
	}

	public class ShiftDeploymentHoldsRepository : RmsRepositoryBase<ShiftDeploymentHold>, IShiftDeploymentHoldsRepository
	{
		public ShiftDeploymentHoldsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<ShiftDeploymentHold>> GetForDepartmentAsync(int departmentId, bool activeOnly) =>
			(await QueryAsync<ShiftDeploymentHold>(
				$"SELECT * FROM {Tbl("ShiftDeploymentHolds")} WHERE {Col("DepartmentId")} = {P}DepartmentId " +
				(activeOnly ? $"AND {Col("ReleasedOn")} IS NULL " : string.Empty) +
				$"ORDER BY {Col("StartsOnUtc")}, {Col("ShiftDeploymentHoldId")}",
				new { DepartmentId = departmentId })).ToList();

		public async Task<List<ShiftDeploymentHold>> GetForDeploymentAsync(int departmentId, string deploymentId) =>
			(await QueryAsync<ShiftDeploymentHold>(
				$"SELECT * FROM {Tbl("ShiftDeploymentHolds")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DeploymentId")} = {P}DeploymentId " +
				$"ORDER BY {Col("ShiftDeploymentHoldId")}",
				new { DepartmentId = departmentId, DeploymentId = deploymentId })).ToList();

		public Task<ShiftDeploymentHold> GetByPersonnelAsync(int departmentId, string deploymentPersonnelId) =>
			QueryFirstOrDefaultAsync<ShiftDeploymentHold>(
				$"SELECT * FROM {Tbl("ShiftDeploymentHolds")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DeploymentPersonnelId")} = {P}PersonnelId",
				new { DepartmentId = departmentId, PersonnelId = deploymentPersonnelId });

		// Added by RecallService (SM5 deployment holds, agent sm5rec).

		public async Task<List<int>> GetDepartmentsToSyncAsync(CancellationToken cancellationToken = default) =>
			(await QueryAsync<int>(
				$"SELECT d.{Col("DepartmentId")} FROM {Tbl("Deployments")} d WHERE d.{Col("IsDeleted")} = {(IsPostgres ? "FALSE" : "0")} " +
				$"AND d.{Col("Status")} IN ({P}Active, {P}Demobilizing) " +
				$"UNION SELECT h.{Col("DepartmentId")} FROM {Tbl("ShiftDeploymentHolds")} h WHERE h.{Col("ReleasedOn")} IS NULL " +
				$"UNION SELECT v.{Col("DepartmentId")} FROM {Tbl("StaffingVacancies")} v WHERE v.{Col("Source")} = {P}Deployment " +
				$"AND v.{Col("Status")} IN ({P}Open, {P}Offering)",
				new
				{
					Active = (int)Resgrid.Model.Invoicing.DeploymentStatuses.Active, Demobilizing = (int)Resgrid.Model.Invoicing.DeploymentStatuses.Demobilizing,
					Deployment = (int)VacancySources.Deployment, Open = (int)VacancyStatuses.Open, Offering = (int)VacancyStatuses.Offering
				},
				cancellationToken)).OrderBy(id => id).ToList();
	}
}
