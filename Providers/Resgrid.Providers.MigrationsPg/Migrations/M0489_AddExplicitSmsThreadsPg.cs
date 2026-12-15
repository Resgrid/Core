using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(489)]
public sealed class M0489_AddExplicitSmsThreadsPg : Migration
{
	public override void Up()
	{
		Alter.Table("intakeconversations").AddColumn("explicitsmsreply").AsBoolean().NotNullable().WithDefaultValue(false);
		Execute.Sql("""
			DROP INDEX ux_intakeconversations_open;
			CREATE UNIQUE INDEX ux_intakeconversations_open ON intakeconversations (departmentid, channeltype, participantaddress)
				WHERE state = 1 AND explicitsmsreply = false;
			CREATE UNIQUE INDEX ux_intakeconversations_explicitsmscall ON intakeconversations (departmentid, callid)
				WHERE explicitsmsreply = true;
			""");
	}

	public override void Down()
	{
		Execute.Sql("""
			DO $$ BEGIN IF EXISTS (SELECT 1 FROM intakeconversations WHERE explicitsmsreply) THEN
				RAISE EXCEPTION 'Retain explicitly addressed SMS history.';
			END IF; END $$;
			DROP INDEX ux_intakeconversations_explicitsmscall;
			DROP INDEX ux_intakeconversations_open;
			CREATE UNIQUE INDEX ux_intakeconversations_open ON intakeconversations (departmentid, channeltype, participantaddress) WHERE state = 1;
			""");
		Delete.Column("explicitsmsreply").FromTable("intakeconversations");
	}
}
