using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

// PostgreSQL requires concurrent index builds outside a transaction.
[Migration(492, TransactionBehavior.None)]
public sealed class M0492_AddGuidedVoiceReportRecoveryPg : Migration
{
	public override void Up()
	{
		Execute.Sql("ALTER TABLE hosteddispatchlanguageevidence ADD COLUMN IF NOT EXISTS nextguidedreportattemptonutc timestamp without time zone;");
		Execute.Sql("""
			DO $$
			BEGIN
				IF EXISTS (SELECT 1 FROM pg_index
					WHERE indexrelid = to_regclass('ix_hosteddispatchevidence_guidedreportdue') AND NOT indisvalid) THEN
					DROP INDEX ix_hosteddispatchevidence_guidedreportdue;
				END IF;
			END $$;
			""");
		Execute.Sql("""
			CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_hosteddispatchevidence_guidedreportdue ON hosteddispatchlanguageevidence
				(nextguidedreportattemptonutc, departmentid, subjectkey) WHERE nextguidedreportattemptonutc IS NOT NULL;
			""");
	}

	public override void Down()
	{
		// Downgrade the application and stop workers before removing retry scheduling.
		Execute.Sql("DROP INDEX CONCURRENTLY IF EXISTS ix_hosteddispatchevidence_guidedreportdue;");
		Execute.Sql("ALTER TABLE hosteddispatchlanguageevidence DROP COLUMN IF EXISTS nextguidedreportattemptonutc;");
	}
}
