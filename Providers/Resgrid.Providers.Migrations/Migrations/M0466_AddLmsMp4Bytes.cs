using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(466)]
	public class M0466_AddLmsMp4Bytes : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("LmsMediaAssets").Column("Mp4Bytes").Exists())
				Alter.Table("LmsMediaAssets").AddColumn("Mp4Bytes").AsInt64().Nullable();
		}

		public override void Down()
		{
			if (Schema.Table("LmsMediaAssets").Column("Mp4Bytes").Exists())
				Delete.Column("Mp4Bytes").FromTable("LmsMediaAssets");
		}
	}
}
