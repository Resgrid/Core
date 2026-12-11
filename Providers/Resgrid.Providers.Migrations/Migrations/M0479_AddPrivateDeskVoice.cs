using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(479)]
	public sealed class M0479_AddPrivateDeskVoice : Migration
	{
		public override void Up()
		{
			Alter.Table("DispatcherQueueItems").AddColumn("PrivateVoiceFallbackNumber").AsString(16).Nullable();
			Execute.Sql("""
				CREATE UNIQUE INDEX [UX_DispatcherQueueItems_PrivateVoiceLeg] ON [DispatcherQueueItems] ([DepartmentId], [ExternalReference])
					WHERE [PrivateVoiceFallbackNumber] IS NOT NULL AND [ExternalReference] IS NOT NULL;
				CREATE UNIQUE INDEX [UX_DispatcherQueueItems_PrivateVoiceOwner] ON [DispatcherQueueItems] ([DepartmentId], [AssignedUserId])
					WHERE [PrivateVoiceFallbackNumber] IS NOT NULL AND [AssignedUserId] IS NOT NULL AND [State] > 0 AND [State] < 3;
				""");
		}

		public override void Down()
		{
			Execute.Sql("""
				IF EXISTS (SELECT 1 FROM [DispatcherQueueItems] WHERE [PrivateVoiceFallbackNumber] IS NOT NULL)
					THROW 50001, 'Disable private desk voice entry before rollback. Keep the routing evidence.', 1;
				DROP INDEX [UX_DispatcherQueueItems_PrivateVoiceOwner] ON [DispatcherQueueItems];
				DROP INDEX [UX_DispatcherQueueItems_PrivateVoiceLeg] ON [DispatcherQueueItems];
				""");
			Delete.Column("PrivateVoiceFallbackNumber").FromTable("DispatcherQueueItems");
		}
	}
}
