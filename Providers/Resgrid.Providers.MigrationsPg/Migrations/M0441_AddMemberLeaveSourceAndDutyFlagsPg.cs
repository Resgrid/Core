using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0441_AddMemberLeaveSourceAndDutyFlags: memberleaveperiods.source, timeoffrequestid (unique per department
	/// when set), pausestraining and offduty; light duty (kind 3) backfilled as not off duty when offduty is first added. Guarded for
	/// safe retry.
	/// </summary>
	[Migration(441)]
	public class M0441_AddMemberLeaveSourceAndDutyFlagsPg : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
ALTER TABLE memberleaveperiods ADD COLUMN IF NOT EXISTS source integer NOT NULL DEFAULT 0;
ALTER TABLE memberleaveperiods ADD COLUMN IF NOT EXISTS timeoffrequestid integer NULL;
ALTER TABLE memberleaveperiods ADD COLUMN IF NOT EXISTS pausestraining boolean NOT NULL DEFAULT TRUE;

DO $$
BEGIN
	IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'memberleaveperiods' AND column_name = 'offduty') THEN
		ALTER TABLE memberleaveperiods ADD COLUMN offduty boolean NOT NULL DEFAULT TRUE;
		UPDATE memberleaveperiods SET offduty = FALSE WHERE kind = 3;
	END IF;
END $$;

CREATE UNIQUE INDEX IF NOT EXISTS ux_memberleaveperiods_timeoffrequest ON memberleaveperiods (departmentid, timeoffrequestid) WHERE timeoffrequestid IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_memberleaveperiods_department_starts ON memberleaveperiods (departmentid, startson);");
		}

		public override void Down()
		{
			Execute.Sql(@"
DROP INDEX IF EXISTS ix_memberleaveperiods_department_starts;
DROP INDEX IF EXISTS ux_memberleaveperiods_timeoffrequest;
ALTER TABLE memberleaveperiods DROP COLUMN IF EXISTS offduty;
ALTER TABLE memberleaveperiods DROP COLUMN IF EXISTS pausestraining;
ALTER TABLE memberleaveperiods DROP COLUMN IF EXISTS timeoffrequestid;
ALTER TABLE memberleaveperiods DROP COLUMN IF EXISTS source;");
		}
	}
}
