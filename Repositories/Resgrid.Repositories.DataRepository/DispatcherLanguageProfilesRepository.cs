using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	public sealed class DispatcherLanguageProfilesRepository : RmsRepositoryBase<DepartmentMember>, IDispatcherLanguageProfilesRepository
	{
		private const string Table = "DispatcherLanguageProfiles";
		private const string ShiftOverrides = "DispatcherShiftLanguageOverrides";

		public DispatcherLanguageProfilesRepository(IConnectionProvider connections, SqlConfiguration config, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connections, config, unitOfWork, queryFactory) { }

		public async Task<IReadOnlyDictionary<string, DispatcherLanguageProfile>> GetForDepartmentAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			var sql = $"""
				SELECT m.{Col("UserId")}, p.{Col("Revision")}, p.{Col("SpokenLanguagesJson")}, p.{Col("WrittenLanguagesJson")},
					p.{Col("ConfirmedOnUtc")}, p.{Col("ConfirmedByUserId")}
				FROM {Tbl(Table)} p
				INNER JOIN {Tbl("DepartmentMembers")} m
					ON m.{Col("DepartmentId")} = p.{Col("DepartmentId")}
					AND m.{Col("DepartmentMemberId")} = p.{Col("DepartmentMemberId")}
				WHERE p.{Col("DepartmentId")} = {P}DepartmentId AND {ActiveMembership("m")}
					AND NOT EXISTS (
						SELECT 1 FROM {Tbl(Table)} n
						WHERE n.{Col("DepartmentId")} = p.{Col("DepartmentId")}
							AND n.{Col("DepartmentMemberId")} = p.{Col("DepartmentMemberId")}
							AND n.{Col("Revision")} > p.{Col("Revision")}
					)
				""";
			var rows = (await QueryAsync<LanguageRow>(sql, new { DepartmentId = departmentId }, cancellationToken)).ToList();
			return rows.GroupBy(row => row.UserId, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
				.ToDictionary(group => group.Key, group => group.Single().ToProfile(), StringComparer.OrdinalIgnoreCase);
		}

		public async Task<bool> TryAppendAsync(int departmentId, int membershipId, DispatcherLanguageProfile revision, CancellationToken cancellationToken = default)
		{
			if (revision.Revision <= 0)
				return false;

			if (UnitOfWork.Transaction != null)
				throw new InvalidOperationException("Dispatcher language profile updates require their own transaction.");

			await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await LockRecordsDepartmentAsync(departmentId, cancellationToken);
				var columns = new[] { "DepartmentId", "DepartmentMemberId", "Revision", "SpokenLanguagesJson", "WrittenLanguagesJson", "ConfirmedOnUtc", "ConfirmedByUserId" };
				var sql = $"""
					INSERT INTO {Tbl(Table)} ({Cols(columns)})
					SELECT {string.Join(", ", columns.Select(column => P + column))}
					WHERE EXISTS (SELECT 1 FROM {Tbl("DepartmentMembers")} m WHERE
						m.{Col("DepartmentId")} = {P}DepartmentId AND m.{Col("DepartmentMemberId")} = {P}DepartmentMemberId
						AND m.{Col("UserId")} = {CaseInsensitive("UserId")} AND {ActiveMembership("m")})
						AND {P}ExpectedRevision = (
							SELECT COALESCE(MAX(p.{Col("Revision")}), 0) FROM {Tbl(Table)} p
							WHERE p.{Col("DepartmentId")} = {P}DepartmentId AND p.{Col("DepartmentMemberId")} = {P}DepartmentMemberId)
					""";
				var changed = await ExecuteAsync(sql, new
				{
					DepartmentId = departmentId,
					DepartmentMemberId = membershipId,
					revision.UserId,
					revision.Revision,
					ExpectedRevision = revision.Revision - 1,
					SpokenLanguagesJson = JsonConvert.SerializeObject(revision.SpokenLanguages),
					WrittenLanguagesJson = JsonConvert.SerializeObject(revision.WrittenLanguages),
					ConfirmedOnUtc = DatabaseTimestamp(revision.ConfirmedOnUtc.Value),
					revision.ConfirmedByUserId
				}, cancellationToken);
				await UnitOfWork.CommitChangesAsync(cancellationToken);
				return changed == 1;
			}
			catch
			{
				UnitOfWork.DiscardChanges();
				throw;
			}
		}

		public async Task<IReadOnlyList<DispatcherShiftLanguageOverride>> GetShiftOverridesAsync(int departmentId, IReadOnlyCollection<int> shiftDays, CancellationToken token)
		{
			if (shiftDays.Count == 0)
				return [];
			var dayFilter = IsPostgres ? $"= ANY({P}Days)" : $"IN {P}Days";
			var rows = await QueryAsync<ShiftOverrideRow>($"""
				SELECT m.{Col("UserId")}, p.{Col("ShiftDayId")}, p.{Col("Revision")}, p.{Col("UnavailableSpokenJson")},
					p.{Col("UnavailableWrittenJson")}, p.{Col("ConfirmedOnUtc")}, p.{Col("ConfirmedByUserId")}
				FROM {Tbl(ShiftOverrides)} p
				INNER JOIN {Tbl("DepartmentMembers")} m
					ON m.{Col("DepartmentId")} = p.{Col("DepartmentId")} AND m.{Col("DepartmentMemberId")} = p.{Col("DepartmentMemberId")}
				WHERE p.{Col("DepartmentId")} = {P}DepartmentId AND p.{Col("ShiftDayId")} {dayFilter} AND {ActiveMembership("m")}
					AND NOT EXISTS (SELECT 1 FROM {Tbl(ShiftOverrides)} n
						WHERE n.{Col("DepartmentId")} = p.{Col("DepartmentId")} AND n.{Col("ShiftDayId")} = p.{Col("ShiftDayId")}
						AND n.{Col("DepartmentMemberId")} = p.{Col("DepartmentMemberId")} AND n.{Col("Revision")} > p.{Col("Revision")})
				""", new { DepartmentId = departmentId, Days = shiftDays.ToArray() }, token);
			return rows.Select(row => row.ToOverride()).ToList();
		}

		public async Task<bool> TryAppendShiftOverrideAsync(int departmentId, int membershipId, DispatcherShiftLanguageOverride revision, CancellationToken token)
		{
			if (UnitOfWork.Transaction != null)
				throw new InvalidOperationException("Dispatcher shift language updates require their own transaction.");

			await UnitOfWork.CreateOrGetConnectionAsync(token);
			try
			{
				await LockRecordsDepartmentAsync(departmentId, token);
				var columns = new[] { "DepartmentId", "ShiftDayId", "DepartmentMemberId", "Revision", "UnavailableSpokenJson",
					"UnavailableWrittenJson", "ConfirmedOnUtc", "ConfirmedByUserId" };
				var count = await ExecuteAsync($"""
					INSERT INTO {Tbl(ShiftOverrides)} ({Cols(columns)})
					SELECT {string.Join(", ", columns.Select(column => P + column))}
					WHERE EXISTS (SELECT 1 FROM {Tbl("DepartmentMembers")} m WHERE
						m.{Col("DepartmentId")} = {P}DepartmentId AND m.{Col("DepartmentMemberId")} = {P}DepartmentMemberId
						AND m.{Col("UserId")} = {CaseInsensitive("UserId")} AND {ActiveMembership("m")})
						AND EXISTS (SELECT 1 FROM {Tbl("ShiftDays")} d INNER JOIN {Tbl("Shifts")} s ON d.{Col("ShiftId")} = s.{Col("ShiftId")}
							WHERE d.{Col("ShiftDayId")} = {P}ShiftDayId AND s.{Col("DepartmentId")} = {P}DepartmentId)
						AND {P}ExpectedRevision = (SELECT COALESCE(MAX(p.{Col("Revision")}), 0) FROM {Tbl(ShiftOverrides)} p
							WHERE p.{Col("DepartmentId")} = {P}DepartmentId AND p.{Col("ShiftDayId")} = {P}ShiftDayId
							AND p.{Col("DepartmentMemberId")} = {P}DepartmentMemberId)
					""", new
				{
					DepartmentId = departmentId, DepartmentMemberId = membershipId, revision.ShiftDayId, revision.UserId, revision.Revision,
					ExpectedRevision = revision.Revision - 1, UnavailableSpokenJson = JsonConvert.SerializeObject(revision.UnavailableSpoken),
					UnavailableWrittenJson = JsonConvert.SerializeObject(revision.UnavailableWritten),
					ConfirmedOnUtc = DatabaseTimestamp(revision.ConfirmedOnUtc), revision.ConfirmedByUserId
				}, token);
				await UnitOfWork.CommitChangesAsync(token);
				return count == 1;
			}
			catch
			{
				UnitOfWork.DiscardChanges();
				throw;
			}
		}

		private static string ActiveMembership(string alias)
		{
			var zero = IsPostgres ? "FALSE" : "0";
			return $"COALESCE({alias}.{Col("IsDeleted")}, {zero}) = {zero} AND COALESCE({alias}.{Col("IsDisabled")}, {zero}) = {zero}";
		}

		private sealed class LanguageRow
		{
			public string UserId { get; set; }
			public int Revision { get; set; }
			public string SpokenLanguagesJson { get; set; }
			public string WrittenLanguagesJson { get; set; }
			public DateTime ConfirmedOnUtc { get; set; }
			public string ConfirmedByUserId { get; set; }

			public DispatcherLanguageProfile ToProfile() => new DispatcherLanguageProfile
			{
				UserId = UserId,
				Revision = Revision,
				SpokenLanguages = JsonConvert.DeserializeObject<string[]>(SpokenLanguagesJson) ?? Array.Empty<string>(),
				WrittenLanguages = JsonConvert.DeserializeObject<string[]>(WrittenLanguagesJson) ?? Array.Empty<string>(),
				ConfirmedOnUtc = DateTime.SpecifyKind(ConfirmedOnUtc, DateTimeKind.Utc),
				ConfirmedByUserId = ConfirmedByUserId
			};
		}

		private sealed class ShiftOverrideRow
		{
			public int ShiftDayId { get; set; }
			public string UserId { get; set; }
			public int Revision { get; set; }
			public string UnavailableSpokenJson { get; set; }
			public string UnavailableWrittenJson { get; set; }
			public DateTime ConfirmedOnUtc { get; set; }
			public string ConfirmedByUserId { get; set; }

			public DispatcherShiftLanguageOverride ToOverride() => new(ShiftDayId, UserId, Revision,
				JsonConvert.DeserializeObject<string[]>(UnavailableSpokenJson) ?? [], JsonConvert.DeserializeObject<string[]>(UnavailableWrittenJson) ?? [],
				DateTime.SpecifyKind(ConfirmedOnUtc, DateTimeKind.Utc), ConfirmedByUserId);
		}
	}
}
