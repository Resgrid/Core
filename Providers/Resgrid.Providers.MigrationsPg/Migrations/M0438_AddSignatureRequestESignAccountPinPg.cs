using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0438_AddSignatureRequestESignAccountPin: signaturerequests.esignprovideraccountid (NULL = the shared
	/// platform token, a value = the department's own esignprovideraccounts row), backfilled for every envelope created before the
	/// shared team existed. Guarded for safe retry.
	/// </summary>
	[Migration(438)]
	public class M0438_AddSignatureRequestESignAccountPinPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("ALTER TABLE signaturerequests ADD COLUMN IF NOT EXISTS esignprovideraccountid integer NULL;");

			// The backfill only runs while the legacy table exists: M0514 drops it, and a re-run after that has nothing to copy.
			Execute.Sql(@"
DO $$
BEGIN
	IF to_regclass('public.esignprovideraccounts') IS NOT NULL THEN
		EXECUTE 'UPDATE signaturerequests r SET esignprovideraccountid = a.esignprovideraccountid
FROM esignprovideraccounts a
WHERE a.departmentid = r.departmentid AND a.providerkind = r.providerkind
	AND r.providerkind = 1 AND r.providerenvelopeid IS NOT NULL AND r.esignprovideraccountid IS NULL';
	END IF;
END $$;");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE signaturerequests DROP COLUMN IF EXISTS esignprovideraccountid;");
		}
	}
}
