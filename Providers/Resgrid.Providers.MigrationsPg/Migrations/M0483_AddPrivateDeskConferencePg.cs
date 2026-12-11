using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(483)]
public sealed class M0483_AddPrivateDeskConferencePg : Migration
{
	public override void Up()
	{
		Alter.Table("dispatcherqueueitems")
			.AddColumn("privatevoiceconferencestate").AsString(4000).Nullable()
			.AddColumn("privatevoicehandoffuserid").AsString(128).Nullable()
			.AddColumn("privatevoicehandoffexpireson").AsDateTime().Nullable();
		Execute.Sql("""
			CREATE UNIQUE INDEX ux_dispatcherqueueitems_privatevoicehandoff ON dispatcherqueueitems (departmentid, lower(privatevoicehandoffuserid))
			WHERE privatevoicehandoffuserid IS NOT NULL AND state < 3;
			""");
	}

	public override void Down()
	{
		Execute.Sql("DROP INDEX ux_dispatcherqueueitems_privatevoicehandoff;");
		Delete.Column("privatevoicehandoffexpireson").FromTable("dispatcherqueueitems");
		Delete.Column("privatevoicehandoffuserid").FromTable("dispatcherqueueitems");
		Delete.Column("privatevoiceconferencestate").FromTable("dispatcherqueueitems");
	}
}
