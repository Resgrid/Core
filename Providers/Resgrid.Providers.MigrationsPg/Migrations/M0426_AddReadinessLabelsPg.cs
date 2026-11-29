using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0426_AddReadinessLabels: readinesslabels and its unique code index.
	/// </summary>
	[Migration(426)]
	public class M0426_AddReadinessLabelsPg : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("readinesslabels").Exists())
			{
				Create.Table("readinesslabels")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("code").AsString(16).NotNullable()
					.WithColumn("targettype").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("targetid").AsString(64).Nullable()
					.WithColumn("caption").AsString(200).Nullable()
					.WithColumn("retiredon").AsDateTime2().Nullable()
					.WithColumn("retiredby").AsCustom("citext").Nullable();
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_readinesslabels_code ON readinesslabels (code);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_readinesslabels_departmentid_targettype_targetid ON readinesslabels (departmentid, targettype, targetid);");
		}

		public override void Down()
		{
			Execute.Sql("DROP TABLE IF EXISTS readinesslabels;");
		}
	}
}
