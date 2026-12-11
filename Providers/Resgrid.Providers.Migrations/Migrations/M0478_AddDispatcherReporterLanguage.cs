using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(478)]
	public sealed class M0478_AddDispatcherReporterLanguage : Migration
	{
		public override void Up() => Alter.Table("DispatcherQueueItems").AddColumn("ReporterLanguage").AsString(32).Nullable();

		public override void Down() => Delete.Column("ReporterLanguage").FromTable("DispatcherQueueItems");
	}
}
