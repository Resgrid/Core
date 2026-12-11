using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(482)]
public sealed class M0482_AddPrivateDeskCallback : Migration
{
	public override void Up() => Alter.Table("DispatcherQueueItems").AddColumn("PrivateVoiceCallbackRequestedOn").AsDateTime2().Nullable();

	public override void Down() => Delete.Column("PrivateVoiceCallbackRequestedOn").FromTable("DispatcherQueueItems");
}
