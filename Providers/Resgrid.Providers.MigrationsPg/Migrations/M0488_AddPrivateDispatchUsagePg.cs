using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(488)]
public sealed class M0488_AddPrivateDispatchUsagePg : Migration
{
	public override void Up()
	{
		Create.Table("privatedispatchusageevents")
			.WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("kind").AsInt32().NotNullable()
			.WithColumn("sourcekey").AsString(64).NotNullable()
			.WithColumn("observedonutc").AsDateTime().NotNullable()
			.WithColumn("units").AsInt32().Nullable()
			.WithColumn("carrierreference").AsString(1024).Nullable()
			.WithColumn("nextcarriercheckutc").AsDateTime().Nullable();
		Create.PrimaryKey("pk_privatedispatchusageevents").OnTable("privatedispatchusageevents").Columns("departmentid", "kind", "sourcekey");
		Create.Index("ix_privatedispatchusageevents_month").OnTable("privatedispatchusageevents").OnColumn("departmentid").Ascending().OnColumn("observedonutc").Ascending();
		Create.Index("ix_privatedispatchusageevents_carriercheck").OnTable("privatedispatchusageevents").OnColumn("nextcarriercheckutc").Ascending();
	}

	public override void Down()
	{
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM privatedispatchusageevents) THEN RAISE EXCEPTION 'Retain private dispatch usage history.'; END IF; END $$;");
		Delete.Table("privatedispatchusageevents");
	}
}
