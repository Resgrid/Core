using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(482)]
public sealed class M0482_AddPrivateDeskCallbackPg : Migration
{
	public override void Up() => Alter.Table("dispatcherqueueitems").AddColumn("privatevoicecallbackrequestedon").AsDateTime().Nullable();

	public override void Down() => Delete.Column("privatevoicecallbackrequestedon").FromTable("dispatcherqueueitems");
}
