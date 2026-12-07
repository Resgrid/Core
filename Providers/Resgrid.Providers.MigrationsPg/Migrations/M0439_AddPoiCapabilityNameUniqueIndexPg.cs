using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// One POI capability per name in a department; see the SQL Server M0439_AddPoiCapabilityNameUniqueIndex. name is citext,
	/// so the plain unique index, and the merge's grouping before it, compare names ignoring case; citext never calls two
	/// different emoji (or an emoji and nothing) equal, so unlike SQL Server no collation change is needed. The merge rewrites
	/// merged-away ids in the same capability id lists. The table is locked in SHARE ROW EXCLUSIVE mode for the migration's
	/// transaction: reads go on, writes wait for the index.
	/// </summary>
	[Migration(439)]
	public class M0439_AddPoiCapabilityNameUniqueIndexPg : Migration
	{
		/// <summary>
		/// The comma-separated capability id lists rewritten by the merge: table, key, the cast its key and list parameters need
		/// (M0323 made aidestinationadvices' key varchar and its list text; the rest are citext) and the list columns of one row.
		/// Within a row, an id an earlier list keeps is dropped from the later ones.
		/// </summary>
		public static readonly (string Table, string Key, string Cast, string[] Columns)[] IdLists =
		{
			("poiavailabilities", "poiavailabilityid", "::citext", new[] { "unavailablecapabilityids" }),
			("destinationrules", "destinationruleid", "::citext", new[] { "requiredcapabilityids", "preferredcapabilityids" }),
			("aidestinationadvices", "aidestinationadviceid", "", new[] { "requiredcapabilityids" })
		};

		public override void Up()
		{
			if (!Schema.Table("poicapabilities").Exists())
				return;

			var lists = IdLists.Where(x => Schema.Table(x.Table).Exists()).ToArray();
			Execute.WithConnection((connection, transaction) => MergeDuplicateNames(connection, transaction, lists));

			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_poicapabilities_department_name ON poicapabilities (departmentid, name);");
		}

		public override void Down()
		{
			// The merged duplicates are not restored: there is nothing to tell them apart by.
			Execute.Sql("DROP INDEX IF EXISTS ux_poicapabilities_department_name;");
		}

		private static void MergeDuplicateNames(IDbConnection connection, IDbTransaction transaction, (string Table, string Key, string Cast, string[] Columns)[] lists)
		{
			NonQuery(connection, transaction, "LOCK TABLE poicapabilities IN SHARE ROW EXCLUSIVE MODE;");

			var merges = new List<(string Loser, string Winner, int DepartmentId)>();
			using (var command = Command(connection, transaction,
				@"SELECT poicapabilityid::text, winnerid::text, departmentid FROM (
	SELECT poicapabilityid, departmentid,
		FIRST_VALUE(poicapabilityid) OVER (PARTITION BY departmentid, name ORDER BY sort, poicapabilityid) AS winnerid
	FROM poicapabilities) c
WHERE c.poicapabilityid <> c.winnerid"))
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
					"DELETE FROM poicapabilityassignments WHERE poicapabilityid = @loser::citext AND poiid IN " +
					"(SELECT poiid FROM poicapabilityassignments WHERE poicapabilityid = @winner::citext)",
					("loser", merge.Loser), ("winner", merge.Winner));
				NonQuery(connection, transaction,
					"UPDATE poicapabilityassignments SET poicapabilityid = @winner::citext WHERE poicapabilityid = @loser::citext",
					("loser", merge.Loser), ("winner", merge.Winner));
			}

			var winners = merges.ToDictionary(x => x.Loser, x => x.Winner, StringComparer.OrdinalIgnoreCase);
			foreach (var departmentId in merges.Select(x => x.DepartmentId).Distinct())
			{
				foreach (var list in lists)
					RewriteDepartmentIdLists(connection, transaction, list.Table, list.Key, list.Cast, list.Columns, departmentId, winners);
			}

			foreach (var merge in merges)
				NonQuery(connection, transaction, "DELETE FROM poicapabilities WHERE poicapabilityid = @loser::citext", ("loser", merge.Loser));
		}

		/// <summary>
		/// The department's rows of one table whose lists name a merged id, rewritten by <see cref="RewriteIdLists"/>. The rows are
		/// read FOR UPDATE, locked to the migration's commit, so a rule or availability saved while the migration runs waits for it
		/// instead of being overwritten by the list values read here.
		/// </summary>
		private static void RewriteDepartmentIdLists(IDbConnection connection, IDbTransaction transaction, string table, string key, string cast,
			string[] columns, int departmentId, IReadOnlyDictionary<string, string> winners)
		{
			var rows = new List<(string Id, string[] Lists)>();
			using (var command = Command(connection, transaction,
				$"SELECT {key}::text, {string.Join(", ", columns.Select(c => c + "::text"))} FROM {table} " +
				$"WHERE departmentid = @departmentid AND ({string.Join(" OR ", columns.Select(c => c + " IS NOT NULL"))}) FOR UPDATE",
				("departmentid", departmentId)))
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
					$"UPDATE {table} SET {string.Join(", ", columns.Select((c, i) => $"{c} = @list{i}{cast}"))} WHERE {key} = @id{cast}",
					columns.Select((c, i) => ("list" + i, (object)rewritten.Ids[i])).Append(("id", row.Id)).ToArray());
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
