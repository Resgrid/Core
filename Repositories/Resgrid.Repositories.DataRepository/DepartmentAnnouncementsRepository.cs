using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Model.Announcements;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Department announcements (M0511). The announcement row and its audience are written in one transaction; an acknowledgement is an
	/// insert that keeps the first one. Optional values are left out of the SQL rather than tested with "@p IS NULL" (untyped null
	/// parameters fail on PostgreSQL).
	/// </summary>
	public class DepartmentAnnouncementsRepository : RmsRepositoryBase<DepartmentAnnouncement>, IDepartmentAnnouncementsRepository
	{
		public DepartmentAnnouncementsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		private static void AddTimestamp(DynamicParameters parameters, string name, DateTime? value)
		{
			var stored = value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Unspecified) : (DateTime?)null;
			// Typed on both engines, so a null end time is a timestamp and not an untyped parameter.
			parameters.Add(name, stored, DbType.DateTime2);
		}

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		private static DateTime? Utc(DateTime? value) => value.HasValue ? Utc(value.Value) : null;

		private static DepartmentAnnouncement AsUtc(DepartmentAnnouncement row)
		{
			row.StartsOn = Utc(row.StartsOn);
			row.EndsOn = Utc(row.EndsOn);
			row.PushedOn = Utc(row.PushedOn);
			row.CreatedOn = Utc(row.CreatedOn);
			row.UpdatedOn = Utc(row.UpdatedOn);
			row.WithdrawnOn = Utc(row.WithdrawnOn);
			return row;
		}

		/// <summary>
		/// Runs <paramref name="work"/> in the caller's transaction, or in one of its own that commits only when the work completes and
		/// rolls back when it throws.
		/// </summary>
		private async Task<TResult> InTransactionAsync<TResult>(Func<Task<TResult>> work, CancellationToken cancellationToken)
		{
			var owns = UnitOfWork.Transaction == null;
			await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				var result = await work();
				if (owns) UnitOfWork.CommitChanges();
				return result;
			}
			catch
			{
				if (owns) UnitOfWork.DiscardChanges();
				throw;
			}
		}

		/// <summary>Not withdrawn and not past its end (an end time that is not set never passes).</summary>
		private string OpenAt(string alias = null)
		{
			var a = alias == null ? string.Empty : alias + ".";
			return $"{a}{Col("WithdrawnOn")} IS NULL AND ({a}{Col("EndsOn")} IS NULL OR {a}{Col("EndsOn")} > {P}Now)";
		}

		private async Task<List<DepartmentAnnouncement>> WithAudienceAsync(IEnumerable<DepartmentAnnouncement> announcements, CancellationToken cancellationToken)
		{
			var rows = announcements.Select(AsUtc).ToList();
			if (rows.Count == 0) return rows;

			// In batches: the list includes every ended and withdrawn announcement, and SQL Server takes at most 2,100 parameters.
			foreach (var batch in rows.Chunk(500))
			{
				var rules = (await QueryAsync<DepartmentAnnouncementAudience>(
					$"SELECT * FROM {Tbl("DepartmentAnnouncementAudiences")} WHERE {InList("DepartmentAnnouncementId", "Ids")} ORDER BY {Col("Kind")}, {Col("RefId")}",
					new { Ids = InListValue(batch.Select(r => r.DepartmentAnnouncementId)) }, cancellationToken)).ToLookup(r => r.DepartmentAnnouncementId);
				foreach (var row in batch)
					row.Audience = rules[row.DepartmentAnnouncementId].Where(r => r.DepartmentId == row.DepartmentId).ToList();
			}

			return rows;
		}

		public async Task<List<DepartmentAnnouncement>> GetForDepartmentAsync(int departmentId, CancellationToken cancellationToken = default) =>
			await WithAudienceAsync(await QueryAsync<DepartmentAnnouncement>(
				$"SELECT * FROM {Tbl("DepartmentAnnouncements")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("StartsOn")} DESC, {Col("DepartmentAnnouncementId")} DESC",
				new { DepartmentId = departmentId }, cancellationToken), cancellationToken);

		public async Task<DepartmentAnnouncement> GetAsync(int departmentId, int announcementId, CancellationToken cancellationToken = default) =>
			(await WithAudienceAsync(await QueryAsync<DepartmentAnnouncement>(
				$"SELECT * FROM {Tbl("DepartmentAnnouncements")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("DepartmentAnnouncementId")} = {P}Id",
				new { DepartmentId = departmentId, Id = announcementId }, cancellationToken), cancellationToken)).FirstOrDefault();

		public async Task<List<DepartmentAnnouncement>> GetUnacknowledgedAsync(int departmentId, string userId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("UserId", userId, DbType.String);
			AddTimestamp(parameters, "Now", utcNow);
			return await WithAudienceAsync(await QueryAsync<DepartmentAnnouncement>(
				$"SELECT a.* FROM {Tbl("DepartmentAnnouncements")} a WHERE a.{Col("DepartmentId")} = {P}DepartmentId AND a.{Col("StartsOn")} <= {P}Now AND {OpenAt("a")} " +
				$"AND NOT EXISTS (SELECT 1 FROM {Tbl("DepartmentAnnouncementAcks")} k WHERE k.{Col("DepartmentAnnouncementId")} = a.{Col("DepartmentAnnouncementId")} " +
				$"AND k.{Col("UserId")} = {CaseInsensitive("UserId")} AND k.{Col("Revision")} = a.{Col("Revision")}) " +
				$"ORDER BY a.{Col("StartsOn")}, a.{Col("DepartmentAnnouncementId")}", parameters, cancellationToken), cancellationToken);
		}

		public Task<int> CountOpenAsync(int departmentId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			AddTimestamp(parameters, "Now", utcNow);
			return ScalarAsync<int>($"SELECT COUNT(*) FROM {Tbl("DepartmentAnnouncements")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {OpenAt()}", parameters, cancellationToken);
		}

		private async Task InsertAudienceAsync(DepartmentAnnouncement announcement, CancellationToken cancellationToken)
		{
			foreach (var rule in announcement.Audience)
			{
				rule.DepartmentAnnouncementId = announcement.DepartmentAnnouncementId;
				rule.DepartmentId = announcement.DepartmentId;
				rule.RefId ??= string.Empty;
				await ExecuteAsync($"INSERT INTO {Tbl("DepartmentAnnouncementAudiences")} ({Cols("DepartmentAnnouncementId", "Kind", "RefId", "DepartmentId")}) " +
					$"VALUES ({P}Id, {P}Kind, {P}RefId, {P}DepartmentId)",
					new { Id = rule.DepartmentAnnouncementId, rule.Kind, rule.RefId, rule.DepartmentId }, cancellationToken);
			}
		}

		public Task<DepartmentAnnouncement> CreateAsync(DepartmentAnnouncement announcement, CancellationToken cancellationToken = default) =>
			InTransactionAsync(async () =>
			{
				await InsertAsync(announcement, cancellationToken);
				await InsertAudienceAsync(announcement, cancellationToken);
				return announcement;
			}, cancellationToken);

		public Task<bool> UpdateContentAsync(DepartmentAnnouncement announcement, bool showAgain, DateTime utcNow, CancellationToken cancellationToken = default) =>
			InTransactionAsync(async () =>
			{
				var parameters = new DynamicParameters();
				parameters.Add("Id", announcement.DepartmentAnnouncementId);
				parameters.Add("DepartmentId", announcement.DepartmentId);
				parameters.Add("Title", announcement.Title, DbType.String);
				parameters.Add("Body", announcement.Body, DbType.String);
				parameters.Add("SendPush", announcement.SendPush);
				parameters.Add("UpdatedByUserId", announcement.UpdatedByUserId, DbType.String);
				AddTimestamp(parameters, "StartsOn", announcement.StartsOn);
				AddTimestamp(parameters, "EndsOn", announcement.EndsOn);
				AddTimestamp(parameters, "UpdatedOn", announcement.UpdatedOn);
				AddTimestamp(parameters, "Now", utcNow);

				// Asked for: (again) still to be sent. Not asked for: one that has not gone out yet is called off, one that has stays recorded.
				var push = announcement.SendPush
					? $"{Col("SendPush")} = {P}SendPush, {Col("PushedOn")} = NULL"
					: $"{Col("SendPush")} = CASE WHEN {Col("PushedOn")} IS NULL THEN {P}SendPush ELSE {Col("SendPush")} END";
				if (await ExecuteAsync($"UPDATE {Tbl("DepartmentAnnouncements")} SET {Col("Title")} = {P}Title, {Col("Body")} = {P}Body, {Col("StartsOn")} = {P}StartsOn, " +
					$"{Col("EndsOn")} = {P}EndsOn, {push}, {Col("UpdatedOn")} = {P}UpdatedOn, {Col("UpdatedByUserId")} = {P}UpdatedByUserId" +
					(showAgain ? $", {Col("Revision")} = {Col("Revision")} + 1 " : " ") +
					$"WHERE {Col("DepartmentAnnouncementId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {OpenAt()}", parameters, cancellationToken) != 1)
					return false;

				await ExecuteAsync($"DELETE FROM {Tbl("DepartmentAnnouncementAudiences")} WHERE {Col("DepartmentAnnouncementId")} = {P}Id",
					new { Id = announcement.DepartmentAnnouncementId }, cancellationToken);
				await InsertAudienceAsync(announcement, cancellationToken);
				return true;
			}, cancellationToken);

		public async Task<bool> WithdrawAsync(int departmentId, int announcementId, string userId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Id", announcementId);
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("UserId", userId, DbType.String);
			AddTimestamp(parameters, "Now", utcNow);
			return await ExecuteAsync($"UPDATE {Tbl("DepartmentAnnouncements")} SET {Col("WithdrawnOn")} = {P}Now, {Col("WithdrawnByUserId")} = {P}UserId " +
				$"WHERE {Col("DepartmentAnnouncementId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId AND {Col("WithdrawnOn")} IS NULL", parameters, cancellationToken) == 1;
		}

		public async Task AcknowledgeAsync(DepartmentAnnouncementAck ack, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Id", ack.DepartmentAnnouncementId);
			parameters.Add("UserId", ack.UserId, DbType.String);
			parameters.Add("Revision", ack.Revision);
			parameters.Add("DepartmentId", ack.DepartmentId);
			AddTimestamp(parameters, "AcknowledgedOn", ack.AcknowledgedOn);
			AddTimestamp(parameters, "ReceivedOn", ack.ReceivedOn);
			var columns = Cols("DepartmentAnnouncementId", "UserId", "Revision", "DepartmentId", "AcknowledgedOn", "ReceivedOn");
			var values = $"{P}Id, {P}UserId, {P}Revision, {P}DepartmentId, {P}AcknowledgedOn, {P}ReceivedOn";
			var table = Tbl("DepartmentAnnouncementAcks");

			if (IsPostgres)
			{
				await ExecuteAsync($"INSERT INTO {table} ({columns}) VALUES ({values}) ON CONFLICT (departmentannouncementid, userid, revision) DO NOTHING", parameters, cancellationToken);
				return;
			}

			try
			{
				await ExecuteAsync($"INSERT INTO {table} ({columns}) SELECT {values} WHERE NOT EXISTS (SELECT 1 FROM {table} " +
					$"WHERE {Col("DepartmentAnnouncementId")} = {P}Id AND {Col("UserId")} = {P}UserId AND {Col("Revision")} = {P}Revision)", parameters, cancellationToken);
			}
			catch (Exception ex) when (IsUniqueViolation(ex))
			{
				// The member's other device closed it at the same moment: it is recorded, which is all that was asked.
			}
		}

		public async Task<List<DepartmentAnnouncementAck>> GetAcksAsync(int departmentId, int announcementId, int revision, CancellationToken cancellationToken = default)
		{
			var rows = (await QueryAsync<DepartmentAnnouncementAck>(
				$"SELECT * FROM {Tbl("DepartmentAnnouncementAcks")} WHERE {Col("DepartmentAnnouncementId")} = {P}Id AND {Col("DepartmentId")} = {P}DepartmentId " +
				$"AND {Col("Revision")} = {P}Revision ORDER BY {Col("AcknowledgedOn")} DESC",
				new { Id = announcementId, DepartmentId = departmentId, Revision = revision }, cancellationToken)).ToList();
			foreach (var row in rows)
			{
				row.AcknowledgedOn = Utc(row.AcknowledgedOn);
				row.ReceivedOn = Utc(row.ReceivedOn);
			}
			return rows;
		}

		private sealed class AckCount
		{
			public int Id { get; set; }
			public int Members { get; set; }
		}

		public async Task<Dictionary<int, int>> GetAckCountsAsync(int departmentId, CancellationToken cancellationToken = default) =>
			(await QueryAsync<AckCount>(
				$"SELECT a.{Col("DepartmentAnnouncementId")} AS {Col("Id")}, COUNT(*) AS {Col("Members")} FROM {Tbl("DepartmentAnnouncements")} a " +
				$"INNER JOIN {Tbl("DepartmentAnnouncementAcks")} k ON k.{Col("DepartmentAnnouncementId")} = a.{Col("DepartmentAnnouncementId")} AND k.{Col("Revision")} = a.{Col("Revision")} " +
				$"WHERE a.{Col("DepartmentId")} = {P}DepartmentId GROUP BY a.{Col("DepartmentAnnouncementId")}",
				new { DepartmentId = departmentId }, cancellationToken)).ToDictionary(c => c.Id, c => c.Members);

		public async Task<List<DepartmentAnnouncement>> GetPushDueAsync(DateTime utcNow, int take, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("SendPush", true);
			parameters.Add("Take", take);
			AddTimestamp(parameters, "Now", utcNow);
			var where = $"FROM {Tbl("DepartmentAnnouncements")} WHERE {Col("SendPush")} = {P}SendPush AND {Col("PushedOn")} IS NULL AND {Col("StartsOn")} <= {P}Now AND {OpenAt()} " +
				$"ORDER BY {Col("StartsOn")}, {Col("DepartmentAnnouncementId")}";
			return await WithAudienceAsync(await QueryAsync<DepartmentAnnouncement>(
				IsPostgres ? $"SELECT * {where} LIMIT {P}Take" : $"SELECT TOP ({P}Take) * {where}", parameters, cancellationToken), cancellationToken);
		}

		public async Task<bool> TryClaimPushAsync(int announcementId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var parameters = new DynamicParameters();
			parameters.Add("Id", announcementId);
			parameters.Add("SendPush", true);
			AddTimestamp(parameters, "Now", utcNow);
			return await ExecuteAsync($"UPDATE {Tbl("DepartmentAnnouncements")} SET {Col("PushedOn")} = {P}Now WHERE {Col("DepartmentAnnouncementId")} = {P}Id " +
				$"AND {Col("SendPush")} = {P}SendPush AND {Col("PushedOn")} IS NULL AND {Col("StartsOn")} <= {P}Now AND {OpenAt()}", parameters, cancellationToken) == 1;
		}
	}
}
