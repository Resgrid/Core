using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(478)]
	public sealed class M0478_AddDispatcherReporterLanguagePg : Migration
	{
		public override void Up() => Alter.Table("dispatcherqueueitems").AddColumn("reporterlanguage").AsString(32).Nullable();

		public override void Down() => Delete.Column("reporterlanguage").FromTable("dispatcherqueueitems");
	}
}
