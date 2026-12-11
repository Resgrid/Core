using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(486)]
public sealed class M0486_PersistIntakeSmsRouting : Migration
{
	public override void Up()
	{
		Alter.Table("IntakeConversations").AddColumn("FirstOfferLanguage").AsString(16).Nullable();
		Create.Table("IntakeSmsStopReceipts")
			.WithColumn("ReceiptId").AsString(64).PrimaryKey()
			.WithColumn("ThreadIds").AsString(int.MaxValue).NotNullable();

		// Recover the preference for older conversations already linked to the Desk.
		if (Schema.Table("DispatcherQueueItems").Column("ReporterLanguage").Exists())
			Execute.Sql("""
				UPDATE thread SET FirstOfferLanguage = item.ReporterLanguage
				FROM IntakeConversations thread INNER JOIN DispatcherQueueItems item
					ON thread.DepartmentId = item.DepartmentId AND thread.DeskItemId = item.DispatcherQueueItemId
				WHERE thread.ChannelType = 1 AND item.ReporterLanguage IS NOT NULL;
				""");
	}

	public override void Down()
	{
		Delete.Table("IntakeSmsStopReceipts");
		Delete.Column("FirstOfferLanguage").FromTable("IntakeConversations");
	}
}
