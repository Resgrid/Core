using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0427_AddAssetLifecycle: the asset lifecycle tables (classes, requirements, per-asset states, service events, route runs).
	/// </summary>
	[Migration(427)]
	public class M0427_AddAssetLifecyclePg : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("assetclasses").Exists())
			{
				Create.Table("assetclasses")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(200).NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("itemidsjson").AsCustom("text").Nullable()
					.WithColumn("isactive").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("isdeleted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_assetclasses_departmentid ON assetclasses (departmentid);");
			if (!Schema.Table("assetservicerequirements").Exists())
			{
				Create.Table("assetservicerequirements")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("assetclassid").AsString(36).NotNullable()
					.WithColumn("name").AsString(200).NotNullable()
					.WithColumn("code").AsString(32).Nullable()
					.WithColumn("intervalunit").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("interval").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("basis").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("performer").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("leaddays").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("isactive").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("isdeleted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_assetservicerequirements_departmentid_assetclassid ON assetservicerequirements (departmentid, assetclassid);");
			if (!Schema.Table("assetrequirementstates").Exists())
			{
				Create.Table("assetrequirementstates")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("assetid").AsString(36).NotNullable()
					.WithColumn("itemid").AsString(36).Nullable()
					.WithColumn("assetclassid").AsString(36).NotNullable()
					.WithColumn("requirementid").AsString(36).NotNullable()
					.WithColumn("applies").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("confirmedby").AsCustom("citext").Nullable()
					.WithColumn("confirmedon").AsDateTime2().Nullable()
					.WithColumn("anchoron").AsDateTime2().Nullable()
					.WithColumn("lastserviceon").AsDateTime2().Nullable()
					.WithColumn("lastresult").AsInt32().Nullable()
					.WithColumn("nextdueon").AsDateTime2().Nullable()
					.WithColumn("dueemittedfor").AsDateTime2().Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable();
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_assetrequirementstates_departmentid_assetid_requirementid ON assetrequirementstates (departmentid, assetid, requirementid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_assetrequirementstates_departmentid_assetid ON assetrequirementstates (departmentid, assetid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_assetrequirementstates_departmentid_requirementid ON assetrequirementstates (departmentid, requirementid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_assetrequirementstates_applies_nextdueon ON assetrequirementstates (applies, nextdueon);");
			if (!Schema.Table("assetserviceevents").Exists())
			{
				Create.Table("assetserviceevents")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("assetid").AsString(36).NotNullable()
					.WithColumn("itemid").AsString(36).Nullable()
					.WithColumn("assetclassid").AsString(36).Nullable()
					.WithColumn("requirementid").AsString(36).Nullable()
					.WithColumn("performedon").AsDateTime2().NotNullable()
					.WithColumn("result").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("performedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("vendor").AsString(200).Nullable()
					.WithColumn("technician").AsString(200).Nullable()
					.WithColumn("tagnumber").AsString(64).Nullable()
					.WithColumn("source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("routerunid").AsString(36).Nullable()
					.WithColumn("importbatchid").AsString(36).Nullable()
					.WithColumn("workorderid").AsString(36).Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_assetserviceevents_departmentid_assetid ON assetserviceevents (departmentid, assetid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_assetserviceevents_departmentid_routerunid ON assetserviceevents (departmentid, routerunid);");
			if (!Schema.Table("assetrouteruns").Exists())
			{
				Create.Table("assetrouteruns")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("assetclassid").AsString(36).NotNullable()
					.WithColumn("requirementid").AsString(36).NotNullable()
					.WithColumn("locationid").AsString(36).Nullable()
					.WithColumn("completedon").AsDateTime2().Nullable()
					.WithColumn("assets").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("recorded").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("failed").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("missing").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("updatedon").AsDateTime2().NotNullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_assetrouteruns_departmentid ON assetrouteruns (departmentid);");
		}

		public override void Down()
		{
			Execute.Sql("DROP TABLE IF EXISTS assetrouteruns;");
			Execute.Sql("DROP TABLE IF EXISTS assetserviceevents;");
			Execute.Sql("DROP TABLE IF EXISTS assetrequirementstates;");
			Execute.Sql("DROP TABLE IF EXISTS assetservicerequirements;");
			Execute.Sql("DROP TABLE IF EXISTS assetclasses;");
		}
	}
}
