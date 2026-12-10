using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(466)]
	public class M0466_AddLmsMp4BytesPg : Migration
	{
		public override void Up() => Execute.Sql("ALTER TABLE public.lmsmediaassets ADD COLUMN IF NOT EXISTS mp4bytes bigint");

		public override void Down() => Execute.Sql("ALTER TABLE public.lmsmediaassets DROP COLUMN IF EXISTS mp4bytes");
	}
}
