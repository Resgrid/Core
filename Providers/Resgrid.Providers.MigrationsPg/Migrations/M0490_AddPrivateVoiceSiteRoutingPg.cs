using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(490)]
public sealed class M0490_AddPrivateVoiceSiteRoutingPg : Migration
{
	public override void Up() => Alter.Table("dispatcherqueueitems").AddColumn("privatevoicesiterouting").AsString(1024).Nullable();

	public override void Down()
	{
		Execute.Sql("""
			DO $$ BEGIN IF EXISTS (SELECT 1 FROM dispatcherqueueitems WHERE privatevoicesiterouting IS NOT NULL) THEN
				RAISE EXCEPTION 'Retain private voice site routing history.'; END IF; END $$;
			""");
		Delete.Column("privatevoicesiterouting").FromTable("dispatcherqueueitems");
	}
}
