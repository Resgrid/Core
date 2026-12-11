using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(487)]
public sealed class M0487_AddHostedDispatchDelegationsPg : Migration
{
	public override void Up()
	{
		Create.Table("hosteddispatchlanguagedelegations")
			.WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("departmentmemberid").AsInt32().NotNullable()
			.WithColumn("revision").AsInt32().NotNullable()
			.WithColumn("active").AsBoolean().NotNullable()
			.WithColumn("grantedby").AsString(128).NotNullable()
			.WithColumn("recordedonutc").AsDateTime().NotNullable();
		Create.PrimaryKey("pk_hosteddispatchlanguagedelegations").OnTable("hosteddispatchlanguagedelegations")
			.Columns("departmentid", "departmentmemberid", "revision");
	}

	public override void Down()
	{
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM hosteddispatchlanguagedelegations) THEN RAISE EXCEPTION 'Retain hosted dispatch delegation history.'; END IF; END $$;");
		Delete.Table("hosteddispatchlanguagedelegations");
	}
}
