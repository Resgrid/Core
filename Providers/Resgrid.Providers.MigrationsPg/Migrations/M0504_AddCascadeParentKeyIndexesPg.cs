using System.Collections.Generic;
using System.Linq;
using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// The PostgreSQL twin of M0504_AddCascadeParentKeyIndexes: an index leading with the parent key on every child table
	/// the repository cascade writes. Re-saving an entity with int-keyed children runs
	/// <c>DELETE FROM child WHERE parentkey = @ParentId AND childid NOT IN (...)</c>, which scans the whole child table
	/// without one. M0001 creates no secondary index, and the hosted SQL Server only has these as EF-era leftovers, so
	/// every PostgreSQL install lacked all of them.
	///
	/// PostgreSQL index names are unique per schema, so each is named for its table (ix_table_column). Every PostgreSQL
	/// database is built by these migrations, which never created any of them, so IF NOT EXISTS on the name is the whole
	/// guard. TransactionBehavior.None because CREATE INDEX CONCURRENTLY cannot run inside a transaction; a concurrent build
	/// that failed part-way leaves an invalid index behind, which IF NOT EXISTS would then keep, so those are dropped first
	/// and a re-run builds them again.
	/// </summary>
	[Migration(504, TransactionBehavior.None)]
	public class M0504_AddCascadeParentKeyIndexesPg : Migration
	{
		/// <summary>Child table and its key columns; the first is the parent key the cascade deletes by.</summary>
		public static readonly IReadOnlyList<(string Table, string[] Columns)> Indexes = new (string Table, string[] Columns)[]
		{
			("messagerecipients", new[] { "messageid", "userid" }),
			("calendaritemattendees", new[] { "calendaritemid" }),
			("callattachments", new[] { "callid" }),
			("calldispatchgroups", new[] { "callid" }),
			("calldispatchroles", new[] { "callid" }),
			("calldispatches", new[] { "callid" }),
			("calldispatchunits", new[] { "callid" }),
			("callnotes", new[] { "callid" }),
			("commanddefinitionrolepersonnelroles", new[] { "commanddefinitionroleid" }),
			("commanddefinitionroles", new[] { "commanddefinitionid" }),
			("commanddefinitionroleunittypes", new[] { "commanddefinitionroleid" }),
			("customstatedetails", new[] { "customstateid" }),
			("departmentgroupmembers", new[] { "departmentgroupid" }),
			("departmentmembers", new[] { "rankid" }),
			("dispatchprotocolattachments", new[] { "dispatchprotocolid" }),
			("dispatchprotocolquestionanswers", new[] { "dispatchprotocolquestionid" }),
			("dispatchprotocolquestions", new[] { "dispatchprotocolid" }),
			("dispatchprotocoltriggers", new[] { "dispatchprotocolid" }),
			("distributionlistmembers", new[] { "distributionlistid" }),
			("logunits", new[] { "logid" }),
			("logusers", new[] { "logid" }),
			("personnelroleusers", new[] { "personnelroleid" }),
			("planlimits", new[] { "planid" }),
			("pois", new[] { "poitypeid" }),
			("resourceorderfills", new[] { "resourceorderitemid" }),
			("resourceorderfillunits", new[] { "resourceorderfillid" }),
			("resourceorderitems", new[] { "resourceorderid" }),
			("shiftadmins", new[] { "shiftid" }),
			("shiftgroupassignments", new[] { "shiftgroupid" }),
			("shiftgrouproles", new[] { "shiftgroupid" }),
			("shiftgroups", new[] { "shiftid" }),
			("shiftpersons", new[] { "shiftid" }),
			("shiftsignuptradeusers", new[] { "shiftsignuptradeid" }),
			("shiftsignuptradeusershifts", new[] { "shiftsignuptradeuserid" }),
			("shiftstaffingpersons", new[] { "shiftstaffingid" }),
			("trainingattachments", new[] { "trainingid" }),
			("trainingquestionanswers", new[] { "trainingquestionid" }),
			("trainingquestions", new[] { "trainingid" }),
			("unitstateroles", new[] { "unitstateid" })
		};

		/// <summary>At most 62 characters, inside PostgreSQL's 63-byte identifier limit (CascadeParentKeyIndexTests holds it).</summary>
		public static string IndexName((string Table, string[] Columns) index) =>
			$"ix_{index.Table}_{string.Join("_", index.Columns)}";

		public override void Up()
		{
			var names = string.Join(", ", Indexes.Select(index => $"'{IndexName(index)}'"));
			Execute.Sql($@"
				DO $$
				DECLARE invalid_index record;
				BEGIN
					FOR invalid_index IN
						SELECT n.nspname AS schema_name, c.relname AS index_name
						FROM pg_class c
						JOIN pg_index i ON i.indexrelid = c.oid
						JOIN pg_namespace n ON n.oid = c.relnamespace
						WHERE n.nspname = current_schema()
						AND c.relname IN ({names})
						AND NOT i.indisvalid
					LOOP
						EXECUTE format('DROP INDEX %I.%I', invalid_index.schema_name, invalid_index.index_name);
					END LOOP;
				END $$;");

			foreach (var index in Indexes)
				Execute.Sql($"CREATE INDEX CONCURRENTLY IF NOT EXISTS {IndexName(index)} ON {index.Table} ({string.Join(", ", index.Columns)});");
		}

		public override void Down()
		{
			foreach (var index in Indexes.Reverse())
				Execute.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {IndexName(index)};");
		}
	}
}
