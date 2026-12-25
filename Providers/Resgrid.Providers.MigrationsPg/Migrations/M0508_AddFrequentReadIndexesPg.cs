using System.Collections.Generic;
using System.Linq;
using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// The PostgreSQL twin of M0508_AddFrequentReadIndexes: indexes for reads that run constantly and had none to use (the
	/// latest status, staffing and unit state, a call's responses and linked calls, unit crews, the PAR worker's open calls
	/// and the shift process log).
	///
	/// As in M0506: CREATE INDEX CONCURRENTLY cannot run inside a transaction, and one that failed part-way leaves an invalid
	/// index that IF NOT EXISTS would keep, so those are dropped first.
	/// </summary>
	[Migration(508, TransactionBehavior.None)]
	public class M0508_AddFrequentReadIndexesPg : Migration
	{
		/// <summary>Table and key columns, in key order.</summary>
		public static readonly IReadOnlyList<(string Table, string[] Columns)> Indexes = new (string Table, string[] Columns)[]
		{
			("actionlogs", new[] { "departmentid", "timestamp" }),
			("actionlogs", new[] { "destinationid", "departmentid" }),
			("callreferences", new[] { "sourcecallid" }),
			("callreferences", new[] { "targetcallid" }),
			("calls", new[] { "state", "checkintimersenabled", "isdeleted" }),
			("processlogs", new[] { "type", "sourceid" }),
			("unitactiveroles", new[] { "departmentid" }),
			("unitactiveroles", new[] { "unitid" }),
			("unitstates", new[] { "destinationid" }),
			("unitstates", new[] { "unitid", "unitstateid" }),
			("userstates", new[] { "departmentid", "timestamp" })
		};

		public override void Up()
		{
			var names = string.Join(", ", Indexes.Select(index => $"'{M0506_AddHostedParityIndexesPg.IndexName(index)}'"));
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
				Execute.Sql($"CREATE INDEX CONCURRENTLY IF NOT EXISTS {M0506_AddHostedParityIndexesPg.IndexName(index)} ON {index.Table} ({string.Join(", ", index.Columns)});");
		}

		public override void Down()
		{
			foreach (var index in Indexes.Reverse())
				Execute.Sql($"DROP INDEX CONCURRENTLY IF EXISTS {M0506_AddHostedParityIndexesPg.IndexName(index)};");
		}
	}
}
