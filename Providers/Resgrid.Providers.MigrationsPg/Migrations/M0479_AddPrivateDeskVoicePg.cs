using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(479)]
	public sealed class M0479_AddPrivateDeskVoicePg : Migration
	{
		public override void Up()
		{
			Alter.Table("dispatcherqueueitems").AddColumn("privatevoicefallbacknumber").AsString(16).Nullable();
			Execute.Sql("""
				CREATE UNIQUE INDEX ux_dispatcherqueueitems_privatevoiceleg ON dispatcherqueueitems (departmentid, lower(externalreference))
					WHERE privatevoicefallbacknumber IS NOT NULL AND externalreference IS NOT NULL;
				CREATE UNIQUE INDEX ux_dispatcherqueueitems_privatevoiceowner ON dispatcherqueueitems (departmentid, lower(assigneduserid))
					WHERE privatevoicefallbacknumber IS NOT NULL AND assigneduserid IS NOT NULL AND state > 0 AND state < 3;
				""");
		}

		public override void Down()
		{
			Execute.Sql("""
				DO $$ BEGIN
					IF EXISTS (SELECT 1 FROM dispatcherqueueitems WHERE privatevoicefallbacknumber IS NOT NULL) THEN
						RAISE EXCEPTION 'Disable private desk voice entry before rollback. Keep the routing evidence.';
					END IF;
				END $$;
				DROP INDEX ux_dispatcherqueueitems_privatevoiceowner;
				DROP INDEX ux_dispatcherqueueitems_privatevoiceleg;
				""");
			Delete.Column("privatevoicefallbacknumber").FromTable("dispatcherqueueitems");
		}
	}
}
