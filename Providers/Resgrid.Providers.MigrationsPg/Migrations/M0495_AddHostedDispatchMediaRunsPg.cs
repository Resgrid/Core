using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(495)]
public sealed class M0495_AddHostedDispatchMediaRunsPg : Migration
{
	public override void Up()
	{
		Execute.Sql("""
			CREATE TABLE hosteddispatchmediaruns (
				departmentid integer NOT NULL, runid varchar(32) NOT NULL, interactionkey varchar(64) NOT NULL, kind integer NOT NULL,
				sessionid varchar(32), questionindex integer, questionattempt integer, startedonutc timestamp NOT NULL,
				observedonutc timestamp NOT NULL, leaseuntilutc timestamp NOT NULL, endedonutc timestamp, endreason integer,
				receivedbytes integer NOT NULL DEFAULT 0, storedbytes integer NOT NULL DEFAULT 0, lastchunk integer NOT NULL DEFAULT 0, observedchunk integer,
				PRIMARY KEY (departmentid, runid));
			CREATE INDEX ix_hosteddispatchmediaruns_lease ON hosteddispatchmediaruns (departmentid, leaseuntilutc) WHERE endedonutc IS NULL;
			CREATE INDEX ix_hosteddispatchmediaruns_interaction ON hosteddispatchmediaruns (departmentid, interactionkey);
			""");
	}

	public override void Down()
	{
		Execute.Sql("""
			LOCK TABLE hosteddispatchmediaruns IN ACCESS EXCLUSIVE MODE;
			DO $$ BEGIN
				IF EXISTS (SELECT 1 FROM hosteddispatchmediaruns) THEN RAISE EXCEPTION 'Retain voice media coverage when rolling back.'; END IF;
			END $$;
			DROP TABLE hosteddispatchmediaruns;
			""");
	}
}
