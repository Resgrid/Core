using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(490)]
public sealed class M0490_AddPrivateVoiceSiteRouting : Migration
{
	public override void Up() => Alter.Table("DispatcherQueueItems").AddColumn("PrivateVoiceSiteRouting").AsString(1024).Nullable();

	public override void Down()
	{
		Execute.Sql("""
			IF EXISTS (SELECT 1 FROM [DispatcherQueueItems] WHERE [PrivateVoiceSiteRouting] IS NOT NULL)
				THROW 51000, 'Retain private voice site routing history.', 1;
			""");
		Delete.Column("PrivateVoiceSiteRouting").FromTable("DispatcherQueueItems");
	}
}
