using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

// Online index construction runs outside a schema transaction. Up and Down are safe to rerun after an interrupted statement.
[Migration(483, TransactionBehavior.None)]
public sealed class M0483_AddPrivateDeskConference : Migration
{
	public override void Up()
	{
		var table = Schema.Table("DispatcherQueueItems");
		if (!table.Column("PrivateVoiceConferenceState").Exists())
			Alter.Table("DispatcherQueueItems").AddColumn("PrivateVoiceConferenceState").AsString(4000).Nullable();
		if (!table.Column("PrivateVoiceHandoffUserId").Exists())
			Alter.Table("DispatcherQueueItems").AddColumn("PrivateVoiceHandoffUserId").AsString(128).Nullable();
		if (!table.Column("PrivateVoiceHandoffExpiresOn").Exists())
			Alter.Table("DispatcherQueueItems").AddColumn("PrivateVoiceHandoffExpiresOn").AsDateTime2().Nullable();

		// The shared helper builds offline only on editions that lack online index support.
		Execute.Sql(SqlServerOnlineIndex.Create("UX_DispatcherQueueItems_PrivateVoiceHandoff", "DispatcherQueueItems",
			["[DepartmentId]", "[PrivateVoiceHandoffUserId]"], unique: true, filter: "[PrivateVoiceHandoffUserId] IS NOT NULL AND [State] < 3"));
	}

	public override void Down()
	{
		Execute.Sql("DROP INDEX IF EXISTS UX_DispatcherQueueItems_PrivateVoiceHandoff ON DispatcherQueueItems;");
		var table = Schema.Table("DispatcherQueueItems");
		if (table.Column("PrivateVoiceHandoffExpiresOn").Exists())
			Delete.Column("PrivateVoiceHandoffExpiresOn").FromTable("DispatcherQueueItems");
		if (table.Column("PrivateVoiceHandoffUserId").Exists())
			Delete.Column("PrivateVoiceHandoffUserId").FromTable("DispatcherQueueItems");
		if (table.Column("PrivateVoiceConferenceState").Exists())
			Delete.Column("PrivateVoiceConferenceState").FromTable("DispatcherQueueItems");
	}
}
