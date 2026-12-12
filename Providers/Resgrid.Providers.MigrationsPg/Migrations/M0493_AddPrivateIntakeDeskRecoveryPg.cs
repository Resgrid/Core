using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(493, TransactionBehavior.None)]
public sealed class M0493_AddPrivateIntakeDeskRecoveryPg : Migration
{
	public override void Up()
	{
		Execute.Sql("""
			ALTER TABLE intakemessages
				ADD COLUMN IF NOT EXISTS deskrecoverykind integer,
				ADD COLUMN IF NOT EXISTS deskrecoverylanguage varchar(16),
				ADD COLUMN IF NOT EXISTS deskreviewstartedonutc timestamp without time zone,
				ADD COLUMN IF NOT EXISTS nextdeskrecoveryonutc timestamp without time zone,
				ADD COLUMN IF NOT EXISTS deskescalatedonutc timestamp without time zone;
			ALTER TABLE calls ADD COLUMN IF NOT EXISTS intakeclaimid varchar(36);
			DO $$ BEGIN
				IF EXISTS (SELECT 1 FROM pg_index WHERE indexrelid = to_regclass('ix_intakemessages_deskrecoverydue') AND NOT indisvalid) THEN
					DROP INDEX ix_intakemessages_deskrecoverydue;
				END IF;
				IF EXISTS (SELECT 1 FROM pg_index WHERE indexrelid = to_regclass('ux_calls_intakeclaim') AND NOT indisvalid) THEN
					DROP INDEX ux_calls_intakeclaim;
				END IF;
			END $$;
			""");
		Execute.Sql("""
			CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_intakemessages_deskrecoverydue ON intakemessages
				(nextdeskrecoveryonutc, intakemessageid) WHERE nextdeskrecoveryonutc IS NOT NULL;
			""");
		Execute.Sql("CREATE UNIQUE INDEX CONCURRENTLY IF NOT EXISTS ux_calls_intakeclaim ON calls (departmentid, intakeclaimid) WHERE intakeclaimid IS NOT NULL;");
	}

	public override void Down()
	{
		// Stop Desk workers and downgrade the writers before removing recovery scheduling.
		Execute.Sql("DROP INDEX CONCURRENTLY IF EXISTS ux_calls_intakeclaim;");
		Execute.Sql("ALTER TABLE calls DROP COLUMN IF EXISTS intakeclaimid;");
		Execute.Sql("DROP INDEX CONCURRENTLY IF EXISTS ix_intakemessages_deskrecoverydue;");
		Execute.Sql("""
			ALTER TABLE intakemessages DROP COLUMN IF EXISTS nextdeskrecoveryonutc, DROP COLUMN IF EXISTS deskrecoverykind,
				DROP COLUMN IF EXISTS deskrecoverylanguage, DROP COLUMN IF EXISTS deskreviewstartedonutc, DROP COLUMN IF EXISTS deskescalatedonutc;
			""");
	}
}
