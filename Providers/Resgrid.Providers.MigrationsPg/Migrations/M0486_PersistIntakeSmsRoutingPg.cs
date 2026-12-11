using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(486)]
public sealed class M0486_PersistIntakeSmsRoutingPg : Migration
{
	public override void Up()
	{
		Alter.Table("intakeconversations").AddColumn("firstofferlanguage").AsString(16).Nullable();
		Create.Table("intakesmsstopreceipts")
			.WithColumn("receiptid").AsString(64).PrimaryKey()
			.WithColumn("threadids").AsCustom("text").NotNullable();

		// Recover the preference for older conversations already linked to the Desk.
		if (Schema.Table("dispatcherqueueitems").Column("reporterlanguage").Exists())
			Execute.Sql("""
				UPDATE intakeconversations thread SET firstofferlanguage = item.reporterlanguage
				FROM dispatcherqueueitems item
				WHERE thread.departmentid = item.departmentid
					AND thread.deskitemid = item.dispatcherqueueitemid
					AND thread.channeltype = 1 AND item.reporterlanguage IS NOT NULL;
				""");
	}

	public override void Down()
	{
		Delete.Table("intakesmsstopreceipts");
		Delete.Column("firstofferlanguage").FromTable("intakeconversations");
	}
}
