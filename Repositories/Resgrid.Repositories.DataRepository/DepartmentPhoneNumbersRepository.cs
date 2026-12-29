using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>Dedicated department numbers (DepartmentPhoneNumbers, M0323). PhoneNumber is citext on PostgreSQL.</summary>
	public class DepartmentPhoneNumbersRepository : RmsRepositoryBase<DepartmentPhoneNumber>, IDepartmentPhoneNumbersRepository
	{
		public DepartmentPhoneNumbersRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<DepartmentPhoneNumber>> GetByNumberAsync(string phoneNumber, IReadOnlyCollection<int> statuses, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(phoneNumber) || statuses == null || statuses.Count == 0)
				return new List<DepartmentPhoneNumber>();

			var sql = $"SELECT * FROM {Tbl("DepartmentPhoneNumbers")} WHERE {Col("PhoneNumber")} = {CaseInsensitive("PhoneNumber")} " +
				$"AND {InList("Status", "Statuses")} ORDER BY {Col("CreatedOn")} DESC";

			return (await QueryAsync<DepartmentPhoneNumber>(sql, new { PhoneNumber = phoneNumber, Statuses = InListValue(statuses) }, cancellationToken)).ToList();
		}

		public async Task<List<DepartmentPhoneNumber>> GetByStatusesAsync(IReadOnlyCollection<int> statuses, CancellationToken cancellationToken = default)
		{
			if (statuses == null || statuses.Count == 0)
				return new List<DepartmentPhoneNumber>();

			var sql = $"SELECT * FROM {Tbl("DepartmentPhoneNumbers")} WHERE {InList("Status", "Statuses")} " +
				$"ORDER BY {Col("DepartmentId")}, {Col("CreatedOn")}";

			return (await QueryAsync<DepartmentPhoneNumber>(sql, new { Statuses = InListValue(statuses) }, cancellationToken)).ToList();
		}

		private static readonly string[] ClaimColumns =
		{
			"DepartmentPhoneNumberId", "DepartmentId", "PhoneNumber", "Provider", "ProviderNumberId", "CountryCode", "SmsCapable", "VoiceCapable", "Status",
			"SmsIntakeEnabled", "VoiceIntakeEnabled", "VoiceRecordingEnabled", "ProvisionedByUserId", "ReleaseWarningsSent", "CreatedOn"
		};

		public async Task<bool> TryClaimAsync(DepartmentPhoneNumber row, int maxHeld, CancellationToken cancellationToken = default)
		{
			if (row == null)
				throw new ArgumentNullException(nameof(row));

			const string held = "1, 2, 3"; // Provisioning, Active, Lapsed: DepartmentPhoneNumber.IsHeld.
			var values = string.Join(", ", ClaimColumns.Select(c => P + c));

			// The count and the insert are one statement. SQL Server holds the counted key range until it ends, so a second claim of the
			// department waits and counts the first. PostgreSQL would count from a snapshot taken before that wait, so the department is
			// locked by a statement of its own first: both run in the command's one implicit transaction, and the insert sees what the
			// previous holder of the lock committed.
			var sql = IsPostgres
				? $"SELECT pg_advisory_xact_lock(515, {P}DepartmentId); INSERT INTO {Tbl("DepartmentPhoneNumbers")} ({Cols(ClaimColumns)}) SELECT {values} " +
				  $"WHERE (SELECT COUNT(*) FROM {Tbl("DepartmentPhoneNumbers")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Status")} IN ({held})) < {P}MaxHeld"
				: $"INSERT INTO {Tbl("DepartmentPhoneNumbers")} ({Cols(ClaimColumns)}) SELECT {values} " +
				  $"WHERE (SELECT COUNT(*) FROM {Tbl("DepartmentPhoneNumbers")} WITH (UPDLOCK, HOLDLOCK, INDEX([IX_DepartmentPhoneNumbers_Department])) " +
				  $"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("Status")} IN ({held})) < {P}MaxHeld";

			var inserted = await ExecuteAsync(sql, new
			{
				row.DepartmentPhoneNumberId, row.DepartmentId, row.PhoneNumber, row.Provider, row.ProviderNumberId, row.CountryCode, row.SmsCapable, row.VoiceCapable,
				row.Status, row.SmsIntakeEnabled, row.VoiceIntakeEnabled, row.VoiceRecordingEnabled, row.ProvisionedByUserId, row.ReleaseWarningsSent,
				CreatedOn = DatabaseTimestamp(row.CreatedOn), MaxHeld = maxHeld
			}, cancellationToken);

			return inserted == 1;
		}

		public async Task<bool> TryBeginReleaseAsync(string departmentPhoneNumberId, int expectedStatus, DateTime startedOn, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(departmentPhoneNumberId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl("DepartmentPhoneNumbers")} SET {Col("ReleasedOn")} = {P}StartedOn, {Col("UpdatedOn")} = {P}StartedOn " +
				$"WHERE {Col("DepartmentPhoneNumberId")} = {P}Id AND {Col("Status")} = {P}Status AND {Col("ReleasedOn")} IS NULL",
				new { Id = departmentPhoneNumberId, Status = expectedStatus, StartedOn = DatabaseTimestamp(startedOn) }, cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TryReactivateAsync(string departmentPhoneNumberId, DateTime updatedOn, string lastError, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(departmentPhoneNumberId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl("DepartmentPhoneNumbers")} SET {Col("Status")} = {P}Active, {Col("AddonInactiveSince")} = NULL, {Col("ReleaseAfter")} = NULL, " +
				$"{Col("ReleaseWarningsSent")} = 0, {Col("LastReleaseWarningOn")} = NULL, {Col("LastError")} = {P}LastError, {Col("UpdatedOn")} = {P}UpdatedOn " +
				$"WHERE {Col("DepartmentPhoneNumberId")} = {P}Id AND {Col("Status")} = {P}Lapsed AND {Col("ReleasedOn")} IS NULL",
				new
				{
					Id = departmentPhoneNumberId,
					Active = (int)DepartmentPhoneNumberStatuses.Active,
					Lapsed = (int)DepartmentPhoneNumberStatuses.Lapsed,
					LastError = lastError,
					UpdatedOn = DatabaseTimestamp(updatedOn)
				}, cancellationToken);

			return updated == 1;
		}

		public async Task<bool> TrySetRoutingStateAsync(string departmentPhoneNumberId, string lastError, DateTime updatedOn, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(departmentPhoneNumberId))
				return false;

			var updated = await ExecuteAsync(
				$"UPDATE {Tbl("DepartmentPhoneNumbers")} SET {Col("LastError")} = {P}LastError, {Col("UpdatedOn")} = {P}UpdatedOn " +
				$"WHERE {Col("DepartmentPhoneNumberId")} = {P}Id AND {Col("Status")} = {P}Active AND {Col("ReleasedOn")} IS NULL",
				new
				{
					Id = departmentPhoneNumberId,
					Active = (int)DepartmentPhoneNumberStatuses.Active,
					LastError = lastError,
					UpdatedOn = DatabaseTimestamp(updatedOn)
				}, cancellationToken);

			return updated == 1;
		}
	}
}
