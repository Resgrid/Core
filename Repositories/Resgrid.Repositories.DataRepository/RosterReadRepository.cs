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
	/// <summary>
	/// Shifts SM1 roster reads (shifts plan §4.3, SF-08, SF-13): plain date-bounded queries on both engines, and every failure is thrown
	/// (<see cref="RmsRepositoryBase{T}"/> logs and rethrows), so a database timeout is never read as "nobody on duty".
	/// </summary>
	public class RosterReadRepository : RmsRepositoryBase<ShiftDay>, IRosterReadRepository
	{
		public RosterReadRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public async Task<List<Shift>> GetShiftDefinitionsAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			var parameters = new { DepartmentId = departmentId };
			var shifts = (await QueryAsync<Shift>(
				$"SELECT * FROM {Tbl("Shifts")} WHERE {Col("DepartmentId")} = {P}DepartmentId ORDER BY {Col("ShiftId")}", parameters, cancellationToken)).ToList();

			if (shifts.Count == 0)
				return shifts;

			var inDepartment = $"INNER JOIN {Tbl("Shifts")} s ON s.{Col("ShiftId")} = x.{Col("ShiftId")} WHERE s.{Col("DepartmentId")} = {P}DepartmentId";

			var people = (await QueryAsync<ShiftPerson>($"SELECT x.* FROM {Tbl("ShiftPersons")} x {inDepartment}", parameters, cancellationToken)).ToList();
			var admins = (await QueryAsync<ShiftAdmin>($"SELECT x.* FROM {Tbl("ShiftAdmins")} x {inDepartment}", parameters, cancellationToken)).ToList();
			var groups = (await QueryAsync<ShiftGroup>($"SELECT x.* FROM {Tbl("ShiftGroups")} x {inDepartment}", parameters, cancellationToken)).ToList();
			var roles = (await QueryAsync<ShiftGroupRole>(
				$"SELECT r.* FROM {Tbl("ShiftGroupRoles")} r INNER JOIN {Tbl("ShiftGroups")} x ON x.{Col("ShiftGroupId")} = r.{Col("ShiftGroupId")} {inDepartment}",
				parameters, cancellationToken)).ToList();
			var departmentGroups = (await QueryAsync<DepartmentGroup>(
				$"SELECT * FROM {Tbl("DepartmentGroups")} WHERE {Col("DepartmentId")} = {P}DepartmentId", parameters, cancellationToken))
				.ToDictionary(x => x.DepartmentGroupId);

			var rolesByGroup = roles.GroupBy(x => x.ShiftGroupId).ToDictionary(g => g.Key, g => g.ToList());
			foreach (var group in groups)
			{
				group.Roles = rolesByGroup.TryGetValue(group.ShiftGroupId, out var groupRoles) ? groupRoles : new List<ShiftGroupRole>();
				group.DepartmentGroup = departmentGroups.TryGetValue(group.DepartmentGroupId, out var departmentGroup) ? departmentGroup : null;
			}

			var peopleByShift = people.GroupBy(x => x.ShiftId).ToDictionary(g => g.Key, g => g.ToList());
			var adminsByShift = admins.GroupBy(x => x.ShiftId).ToDictionary(g => g.Key, g => g.ToList());
			var groupsByShift = groups.GroupBy(x => x.ShiftId).ToDictionary(g => g.Key, g => g.ToList());

			foreach (var shift in shifts)
			{
				shift.Personnel = peopleByShift.TryGetValue(shift.ShiftId, out var shiftPeople) ? shiftPeople : new List<ShiftPerson>();
				shift.Admins = adminsByShift.TryGetValue(shift.ShiftId, out var shiftAdmins) ? shiftAdmins : new List<ShiftAdmin>();
				shift.Groups = groupsByShift.TryGetValue(shift.ShiftId, out var shiftGroups) ? shiftGroups : new List<ShiftGroup>();
				shift.Days = new List<ShiftDay>();
				shift.Signups = new List<ShiftSignup>();
			}

			return shifts;
		}

		public async Task<List<ShiftDay>> GetShiftDaysInRangeAsync(int departmentId, DateTime fromLocalDate, DateTime toLocalDate, CancellationToken cancellationToken = default)
		{
			if (toLocalDate.Date < fromLocalDate.Date)
				(fromLocalDate, toLocalDate) = (toLocalDate, fromLocalDate);

			return (await QueryAsync<ShiftDay>(
				$"SELECT d.* FROM {Tbl("ShiftDays")} d INNER JOIN {Tbl("Shifts")} s ON s.{Col("ShiftId")} = d.{Col("ShiftId")} " +
				$"WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND d.{Col("Day")} >= {P}FromDate AND d.{Col("Day")} < {P}ToDate " +
				$"ORDER BY d.{Col("Day")}, d.{Col("ShiftDayId")}",
				new
				{
					DepartmentId = departmentId,
					FromDate = DatabaseTimestamp(DateTime.SpecifyKind(fromLocalDate.Date, DateTimeKind.Unspecified)),
					ToDate = DatabaseTimestamp(DateTime.SpecifyKind(toLocalDate.Date.AddDays(1), DateTimeKind.Unspecified))
				}, cancellationToken)).ToList();
		}

		public async Task<List<ShiftDay>> GetShiftDaysEndingAfterAsync(int departmentId, DateTime fromLocalDate, DateTime toLocalDate, DateTime endsAfterUtc,
			CancellationToken cancellationToken = default)
		{
			if (toLocalDate.Date < fromLocalDate.Date)
				(fromLocalDate, toLocalDate) = (toLocalDate, fromLocalDate);

			var parameters = new DynamicParameters();
			parameters.Add("DepartmentId", departmentId);
			parameters.Add("FromDate", DatabaseTimestamp(DateTime.SpecifyKind(fromLocalDate.Date, DateTimeKind.Unspecified)));
			parameters.Add("ToDate", DatabaseTimestamp(DateTime.SpecifyKind(toLocalDate.Date.AddDays(1), DateTimeKind.Unspecified)));
			parameters.Add("EndsAfter", DatabaseTimestamp(DateTime.SpecifyKind(endsAfterUtc, DateTimeKind.Utc)), System.Data.DbType.DateTime2);
			return (await QueryAsync<ShiftDay>(
				$"SELECT d.* FROM {Tbl("ShiftDays")} d INNER JOIN {Tbl("Shifts")} s ON s.{Col("ShiftId")} = d.{Col("ShiftId")} " +
				$"WHERE s.{Col("DepartmentId")} = {P}DepartmentId AND d.{Col("Day")} >= {P}FromDate AND d.{Col("Day")} < {P}ToDate " +
				$"AND d.{Col("EndsOnUtc")} IS NOT NULL AND d.{Col("EndsOnUtc")} > {P}EndsAfter " +
				$"ORDER BY d.{Col("Day")}, d.{Col("ShiftDayId")}",
				parameters, cancellationToken)).ToList();
		}

		public async Task<List<ShiftDay>> GetShiftDaysForShiftAsync(int shiftId, CancellationToken cancellationToken = default) =>
			(await QueryAsync<ShiftDay>(
				$"SELECT * FROM {Tbl("ShiftDays")} WHERE {Col("ShiftId")} = {P}ShiftId ORDER BY {Col("Day")}, {Col("ShiftDayId")}",
				new { ShiftId = shiftId }, cancellationToken)).ToList();

		public Task<int> UpdateShiftDayInstantsAsync(int shiftDayId, DateTime? startsOnUtc, DateTime? endsOnUtc, CancellationToken cancellationToken = default) =>
			ExecuteAsync(
				$"UPDATE {Tbl("ShiftDays")} SET {Col("StartsOnUtc")} = {P}StartsOnUtc, {Col("EndsOnUtc")} = {P}EndsOnUtc WHERE {Col("ShiftDayId")} = {P}ShiftDayId",
				new
				{
					ShiftDayId = shiftDayId,
					StartsOnUtc = startsOnUtc.HasValue ? DatabaseTimestamp(startsOnUtc.Value) : (DateTime?)null,
					EndsOnUtc = endsOnUtc.HasValue ? DatabaseTimestamp(endsOnUtc.Value) : (DateTime?)null
				}, cancellationToken);

		public Task<int> UpdateShiftTimesAsync(int shiftId, int startMinuteOfDay, int durationMinutes, string startTime, string endTime,
			CancellationToken cancellationToken = default) =>
			ExecuteAsync(
				$"UPDATE {Tbl("Shifts")} SET {Col("StartMinuteOfDay")} = {P}StartMinuteOfDay, {Col("DurationMinutes")} = {P}DurationMinutes, " +
				$"{Col("StartTime")} = {P}StartTime, {Col("EndTime")} = {P}EndTime WHERE {Col("ShiftId")} = {P}ShiftId",
				new { ShiftId = shiftId, StartMinuteOfDay = startMinuteOfDay, DurationMinutes = durationMinutes, StartTime = startTime, EndTime = endTime },
				cancellationToken);
	}
}
