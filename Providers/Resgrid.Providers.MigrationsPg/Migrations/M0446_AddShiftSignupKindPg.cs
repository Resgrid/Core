using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0446_AddShiftSignupKind (D20 / SF-05): shiftsignups.kind integer NOT NULL default 0, classified by the same
	/// rules (user ids compared case-insensitively, as the citext columns are). Guarded for safe retry.
	/// </summary>
	[Migration(446)]
	public class M0446_AddShiftSignupKindPg : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"DO $$
BEGIN
	IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'shiftsignups' AND column_name = 'kind') THEN
		ALTER TABLE shiftsignups ADD COLUMN kind integer NOT NULL DEFAULT 0;

		UPDATE shiftsignups ss SET kind = 1
		WHERE ss.denied = true AND (
			(ss.assignedbyuserid IS NOT NULL AND ss.reviewedon IS NOT NULL AND lower(ss.assignedbyuserid::text) = lower(ss.reviewedbyuserid::text)
				AND ss.signuptimestamp = ss.reviewedon)
			OR EXISTS (SELECT 1 FROM shiftpersons sp WHERE sp.shiftid = ss.shiftid AND lower(sp.userid::text) = lower(ss.userid::text)
				AND ((sp.groupid IS NULL AND ss.departmentgroupid IS NULL) OR sp.groupid = ss.departmentgroupid))
			OR (ss.reviewedon IS NOT NULL AND EXISTS (SELECT 1 FROM shifts s WHERE s.shiftid = ss.shiftid
				AND (s.requireapproval IS NULL OR s.requireapproval = false))));

		UPDATE shiftsignups SET kind = 2
		WHERE denied = false AND kind = 0 AND assignedbyuserid IS NOT NULL AND lower(assignedbyuserid::text) <> lower(userid::text);
	END IF;
END $$;");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE shiftsignups DROP COLUMN IF EXISTS kind;");
		}
	}
}
