using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(483)]
public sealed class M0483_AddPrivateDeskConference : Migration
{
	public override void Up()
	{
		Alter.Table("DispatcherQueueItems")
			.AddColumn("PrivateVoiceConferenceState").AsString(4000).Nullable()
			.AddColumn("PrivateVoiceHandoffUserId").AsString(128).Nullable()
			.AddColumn("PrivateVoiceHandoffExpiresOn").AsDateTime2().Nullable();
		Execute.Sql("""
			CREATE UNIQUE INDEX UX_DispatcherQueueItems_PrivateVoiceHandoff ON DispatcherQueueItems (DepartmentId, PrivateVoiceHandoffUserId)
			WHERE PrivateVoiceHandoffUserId IS NOT NULL AND State < 3;
			""");
	}

	public override void Down()
	{
		Execute.Sql("DROP INDEX UX_DispatcherQueueItems_PrivateVoiceHandoff ON DispatcherQueueItems;");
		Delete.Column("PrivateVoiceHandoffExpiresOn").FromTable("DispatcherQueueItems");
		Delete.Column("PrivateVoiceHandoffUserId").FromTable("DispatcherQueueItems");
		Delete.Column("PrivateVoiceConferenceState").FromTable("DispatcherQueueItems");
	}
}
