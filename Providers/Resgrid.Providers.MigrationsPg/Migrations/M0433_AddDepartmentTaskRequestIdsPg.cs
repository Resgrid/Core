using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0433_AddDepartmentTaskRequestIds: departmenttasks.requestid (the create's client request id, unique per creator in
	/// a department through a partial unique index on departmentid, createdby (citext), requestid), with the manual tasks' "req:{id}" SourceRef
	/// moved into it.
	/// </summary>
	[Migration(433)]
	public class M0433_AddDepartmentTaskRequestIdsPg : Migration
	{
		public const string IndexName = "ux_departmenttasks_departmentid_createdby_requestid";

		public override void Up()
		{
			Execute.Sql("ALTER TABLE departmenttasks ADD COLUMN IF NOT EXISTS requestid character varying(64) NULL;");

			// The ids manual tasks carried in sourceref (the old lookup kept them unique per creator, so the index below cannot collide).
			Execute.Sql(
				"UPDATE departmenttasks SET requestid = substring(sourceref from 5 for 64), sourceref = NULL " +
				"WHERE sourcekind = 0 AND sourceref LIKE 'req:%' AND length(sourceref) > 4 AND requestid IS NULL;");

			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS " + IndexName + " ON departmenttasks (departmentid, createdby, requestid) WHERE requestid IS NOT NULL;");
		}

		public override void Down()
		{
			Execute.Sql("DROP INDEX IF EXISTS " + IndexName + ";");
			// Manual tasks get their "req:{id}" sourceref back (the shape the code before this migration looks up).
			Execute.Sql(
				"DO $$ BEGIN " +
				"IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'departmenttasks' AND column_name = 'requestid') THEN " +
				"UPDATE departmenttasks SET sourceref = 'req:' || requestid WHERE sourcekind = 0 AND requestid IS NOT NULL AND sourceref IS NULL; " +
				"END IF; END $$;");
			Execute.Sql("ALTER TABLE departmenttasks DROP COLUMN IF EXISTS requestid;");
		}
	}
}
