using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// One POI capability per name in a department. M0315 indexed PoiCapabilities by department only, so two creates of the
	/// same new name at once (two admins on Mapping > POI Capabilities, or an admin and a POI import) could both insert, and
	/// the department's POIs then split across two capability ids. MappingService checks names in memory first and catches
	/// this index's violation for the race.
	///
	/// Name first moves to Latin1_General_100_CI_AS_SC. Under the database default (SQL_Latin1_General_CP1_CI_AS) a character
	/// outside the Basic Multilingual Plane has no sort weight, so "Helipad 🚁" = "Helipad" (M0270): the index would refuse, and
	/// the merge below would fold, two capabilities the service and PostgreSQL's citext tell apart. The new collation is still
	/// case-insensitive and accent-sensitive. Only IX_PoiCapabilities_Department (DepartmentId) indexes the table, so the column
	/// changes in place.
	///
	/// Any duplicates already there are then merged, grouped by (DepartmentId, Name) under the new collation, the same
	/// comparison the index makes: the row with the lowest Sort (then id) stays; the others' POI assignments move to it (an
	/// assignment the POI already has is dropped, not doubled); their ids become its id in every capability id list
	/// (<see cref="IdLists"/>), because DestinationRuleResolver drops ids it does not know, so a rule still naming a merged-away
	/// id would silently lose that requirement; then they are deleted. The ALTER's schema lock and the table lock below hold
	/// PoiCapabilities until the migration's transaction commits, so a create while it runs cannot slip in a new duplicate
	/// before the index exists. Existence-guarded for safe retry.
	/// </summary>
	[Migration(439)]
	public class M0439_AddPoiCapabilityNameUniqueIndex : Migration
	{
		private const string IndexName = "UX_PoiCapabilities_Department_Name";

		/// <summary>
		/// The comma-separated capability id lists rewritten by the merge: table, key and the list columns of one row. Within a
		/// row, an id an earlier list keeps is dropped from the later ones, so a rule's preferred capabilities never repeat a
		/// required one (as DestinationRulesService saves them).
		/// </summary>
		public static readonly (string Table, string Key, string[] Columns)[] IdLists =
		{
			("PoiAvailabilities", "PoiAvailabilityId", new[] { "UnavailableCapabilityIds" }),
			("DestinationRules", "DestinationRuleId", new[] { "RequiredCapabilityIds", "PreferredCapabilityIds" }),
			("AiDestinationAdvices", "AiDestinationAdviceId", new[] { "RequiredCapabilityIds" })
		};

		public override void Up()
		{
			if (!Schema.Table("PoiCapabilities").Exists() || Schema.Table("PoiCapabilities").Index(IndexName).Exists())
				return;

			Execute.Sql("ALTER TABLE [PoiCapabilities] ALTER COLUMN [Name] nvarchar(100) COLLATE Latin1_General_100_CI_AS_SC NOT NULL;");

			var lists = IdLists.Where(x => Schema.Table(x.Table).Exists()).ToArray();
			Execute.WithConnection((connection, transaction) => MergeDuplicateNames(connection, transaction, lists));

			Create.Index(IndexName).OnTable("PoiCapabilities")
				.OnColumn("DepartmentId").Ascending()
				.OnColumn("Name").Ascending()
				.WithOptions().Unique();
		}

		public override void Down()
		{
			if (!Schema.Table("PoiCapabilities").Exists())
				return;

			// The merged duplicates are not restored: there is nothing to tell them apart by.
			if (Schema.Table("PoiCapabilities").Index(IndexName).Exists())
				Delete.Index(IndexName).OnTable("PoiCapabilities");

			Execute.Sql("ALTER TABLE [PoiCapabilities] ALTER COLUMN [Name] nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL;");
		}

		private static void MergeDuplicateNames(IDbConnection connection, IDbTransaction transaction, (string Table, string Key, string[] Columns)[] lists)
		{
			// A table-level update lock: inserts wait for the migration's transaction (and so for the index).
			NonQuery(connection, transaction, "SELECT COUNT(*) FROM [PoiCapabilities] WITH (UPDLOCK, TABLOCK, HOLDLOCK)");

			var merges = new List<(string Loser, string Winner, int DepartmentId)>();
			using (var command = Command(connection, transaction,
				@"SELECT [PoiCapabilityId], [WinnerId], [DepartmentId] FROM (
	SELECT [PoiCapabilityId], [DepartmentId],
		FIRST_VALUE([PoiCapabilityId]) OVER (PARTITION BY [DepartmentId], [Name] ORDER BY [Sort], [PoiCapabilityId]) AS [WinnerId]
	FROM [PoiCapabilities]) c
WHERE c.[PoiCapabilityId] <> c.[WinnerId]"))
			using (var reader = command.ExecuteReader())
			{
				while (reader.Read())
					merges.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
			}

			if (merges.Count == 0)
				return;

			// Losers move one at a time, so a POI tagged with two losers of one name ends with a single assignment.
			foreach (var merge in merges)
			{
				NonQuery(connection, transaction,
					"DELETE FROM [PoiCapabilityAssignments] WHERE [PoiCapabilityId] = @Loser AND [PoiId] IN " +
					"(SELECT [PoiId] FROM [PoiCapabilityAssignments] WHERE [PoiCapabilityId] = @Winner)",
					("@Loser", merge.Loser), ("@Winner", merge.Winner));
				NonQuery(connection, transaction,
					"UPDATE [PoiCapabilityAssignments] SET [PoiCapabilityId] = @Winner WHERE [PoiCapabilityId] = @Loser",
					("@Loser", merge.Loser), ("@Winner", merge.Winner));
			}

			var winners = merges.ToDictionary(x => x.Loser, x => x.Winner, StringComparer.OrdinalIgnoreCase);
			foreach (var departmentId in merges.Select(x => x.DepartmentId).Distinct())
			{
				foreach (var list in lists)
					RewriteDepartmentIdLists(connection, transaction, list.Table, list.Key, list.Columns, departmentId, winners);
			}

			foreach (var merge in merges)
				NonQuery(connection, transaction, "DELETE FROM [PoiCapabilities] WHERE [PoiCapabilityId] = @Loser", ("@Loser", merge.Loser));
		}

		/// <summary>
		/// The department's rows of one table whose lists name a merged id, rewritten by <see cref="RewriteIdLists"/>. The rows are
		/// read under update locks held to the migration's commit, so a rule or availability saved while the migration runs waits
		/// for it instead of being overwritten by the list values read here.
		/// </summary>
		private static void RewriteDepartmentIdLists(IDbConnection connection, IDbTransaction transaction, string table, string key, string[] columns,
			int departmentId, IReadOnlyDictionary<string, string> winners)
		{
			var rows = new List<(string Id, string[] Lists)>();
			using (var command = Command(connection, transaction,
				$"SELECT [{key}], {string.Join(", ", columns.Select(c => $"[{c}]"))} FROM [{table}] WITH (UPDLOCK, HOLDLOCK) " +
				$"WHERE [DepartmentId] = @DepartmentId AND ({string.Join(" OR ", columns.Select(c => $"[{c}] IS NOT NULL"))})",
				("@DepartmentId", departmentId)))
			using (var reader = command.ExecuteReader())
			{
				while (reader.Read())
					rows.Add((reader.GetString(0), Enumerable.Range(1, columns.Length).Select(i => reader.IsDBNull(i) ? null : reader.GetString(i)).ToArray()));
			}

			foreach (var row in rows)
			{
				var rewritten = RewriteIdLists(row.Lists, winners);
				if (!rewritten.Changed)
					continue;

				NonQuery(connection, transaction,
					$"UPDATE [{table}] SET {string.Join(", ", columns.Select((c, i) => $"[{c}] = @List{i}"))} WHERE [{key}] = @Id",
					columns.Select((c, i) => ("@List" + i, (object)rewritten.Ids[i])).Append(("@Id", row.Id)).ToArray());
			}
		}

		/// <summary>
		/// The comma list with each merged id replaced by the id it merged into, parsed like PoiAvailabilityRules.ParseIds
		/// (trimmed, no blanks, no duplicates ignoring case), order kept. Changed only when the list named a merged id.
		/// </summary>
		public static (bool Changed, string Ids) RewriteIds(string ids, IReadOnlyDictionary<string, string> winners)
		{
			var rewritten = RewriteIdLists(new[] { ids }, winners);
			return (rewritten.Changed, rewritten.Ids[0]);
		}

		/// <summary>
		/// One row's lists rewritten as <see cref="RewriteIds"/>, an id kept by an earlier list dropped from the later ones (a rule's
		/// preferred capabilities never repeat a required one); an emptied list becomes null. Changed only when a list named a merged
		/// id; otherwise every list is returned as it was.
		/// </summary>
		public static (bool Changed, string[] Ids) RewriteIdLists(IReadOnlyList<string> lists, IReadOnlyDictionary<string, string> winners)
		{
			var parsed = lists.Select(ParseIds).ToList();
			if (!parsed.Any(ids => ids.Any(winners.ContainsKey)))
				return (false, lists.ToArray());

			var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			return (true, parsed.Select(ids =>
			{
				var list = ids.Select(x => winners.TryGetValue(x, out var winner) ? winner : x).Where(kept.Add).ToList();
				return list.Count == 0 ? null : string.Join(",", list);
			}).ToArray());
		}

		private static List<string> ParseIds(string ids)
		{
			return (ids ?? string.Empty).Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
		}

		private static IDbCommand Command(IDbConnection connection, IDbTransaction transaction, string sql, params (string Name, object Value)[] parameters)
		{
			var command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandTimeout = 300;
			command.CommandText = sql;

			foreach (var (name, value) in parameters)
			{
				var parameter = command.CreateParameter();
				parameter.ParameterName = name;
				parameter.DbType = value is int ? DbType.Int32 : DbType.String;
				parameter.Value = value ?? DBNull.Value;
				command.Parameters.Add(parameter);
			}

			return command;
		}

		private static void NonQuery(IDbConnection connection, IDbTransaction transaction, string sql, params (string Name, object Value)[] parameters)
		{
			using var command = Command(connection, transaction, sql, parameters);
			command.ExecuteNonQuery();
		}
	}
}
