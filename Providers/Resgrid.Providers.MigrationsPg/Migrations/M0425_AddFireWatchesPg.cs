using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0425_AddFireWatches: the fire-watch tables and the hot-work permit columns.
	/// </summary>
	[Migration(425)]
	public class M0425_AddFireWatchesPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("ALTER TABLE rmspermittypes ADD COLUMN IF NOT EXISTS firewatchtypeid varchar(36) NULL;");
			Execute.Sql("ALTER TABLE rmspermits ADD COLUMN IF NOT EXISTS workarea varchar(500) NULL;");
			Execute.Sql("ALTER TABLE rmspermits ADD COLUMN IF NOT EXISTS operatoruserid citext NULL;");
			Execute.Sql("ALTER TABLE rmspermits ADD COLUMN IF NOT EXISTS authorizedbyuserid citext NULL;");
			Execute.Sql("ALTER TABLE rmspermits ADD COLUMN IF NOT EXISTS workcompletedon timestamp NULL;");
			Execute.Sql("ALTER TABLE rmspermits ADD COLUMN IF NOT EXISTS firewatchid varchar(36) NULL;");

			if (!Schema.Table("firewatchtypes").Exists())
			{
				Create.Table("firewatchtypes")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(200).NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("minimumminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("monitoringminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("roundintervalminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("graceminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("stepminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("supervisoruserid").AsCustom("citext").Nullable()
					.WithColumn("supervisorroleid").AsInt32().Nullable()
					.WithColumn("leaduserid").AsCustom("citext").Nullable()
					.WithColumn("leadgroupid").AsInt32().Nullable()
					.WithColumn("pagegroupid").AsInt32().Nullable()
					.WithColumn("requirescan").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("isactive").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("isdeleted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatchtypes_departmentid ON firewatchtypes (departmentid);");
			if (!Schema.Table("firewatches").Exists())
			{
				Create.Table("firewatches")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("firewatchtypeid").AsString(36).Nullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("rmspermitid").AsString(36).Nullable()
					.WithColumn("fireimpairmentid").AsString(36).Nullable()
					.WithColumn("callid").AsInt32().Nullable()
					.WithColumn("title").AsString(200).NotNullable()
					.WithColumn("area").AsString(500).Nullable()
					.WithColumn("rmsoccupancyid").AsString(36).Nullable()
					.WithColumn("poiid").AsInt32().Nullable()
					.WithColumn("operatoruserid").AsCustom("citext").Nullable()
					.WithColumn("state").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("startedon").AsDateTime2().NotNullable()
					.WithColumn("minimumendon").AsDateTime2().Nullable()
					.WithColumn("monitoringendon").AsDateTime2().Nullable()
					.WithColumn("roundintervalminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("graceminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("stepminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("nextrounddueon").AsDateTime2().Nullable()
					.WithColumn("missedsince").AsDateTime2().Nullable()
					.WithColumn("escalationstep").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("lastescalatedon").AsDateTime2().Nullable()
					.WithColumn("lastroundon").AsDateTime2().Nullable()
					.WithColumn("rounds").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("missedrounds").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("supervisoruserid").AsCustom("citext").Nullable()
					.WithColumn("supervisorroleid").AsInt32().Nullable()
					.WithColumn("leaduserid").AsCustom("citext").Nullable()
					.WithColumn("leadgroupid").AsInt32().Nullable()
					.WithColumn("pagegroupid").AsInt32().Nullable()
					.WithColumn("requirescan").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("closedon").AsDateTime2().Nullable()
					.WithColumn("closedby").AsCustom("citext").Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(0);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatches_departmentid_state ON firewatches (departmentid, state);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatches_departmentid_rmspermitid ON firewatches (departmentid, rmspermitid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatches_departmentid_fireimpairmentid ON firewatches (departmentid, fireimpairmentid);");
			if (!Schema.Table("firewatchwatchers").Exists())
			{
				Create.Table("firewatchwatchers")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("firewatchid").AsString(36).NotNullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("handoverfromuserid").AsCustom("citext").Nullable()
					.WithColumn("acceptedon").AsDateTime2().Nullable()
					.WithColumn("endedon").AsDateTime2().Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatchwatchers_departmentid_firewatchid ON firewatchwatchers (departmentid, firewatchid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatchwatchers_departmentid_userid ON firewatchwatchers (departmentid, userid);");
			if (!Schema.Table("firewatchcheckpoints").Exists())
			{
				Create.Table("firewatchcheckpoints")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("firewatchid").AsString(36).NotNullable()
					.WithColumn("sequence").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("name").AsString(200).NotNullable()
					.WithColumn("labelid").AsString(36).Nullable()
					.WithColumn("isdeleted").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatchcheckpoints_departmentid_firewatchid ON firewatchcheckpoints (departmentid, firewatchid);");
			if (!Schema.Table("firewatchrounds").Exists())
			{
				Create.Table("firewatchrounds")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("firewatchid").AsString(36).NotNullable()
					.WithColumn("sequence").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("dueon").AsDateTime2().Nullable()
					.WithColumn("performedon").AsDateTime2().NotNullable()
					.WithColumn("devicerecordedon").AsDateTime2().Nullable()
					.WithColumn("performedby").AsCustom("citext").Nullable()
					.WithColumn("method").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("observation").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("checkpointidsjson").AsCustom("text").Nullable()
					.WithColumn("checkpointsscanned").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("checkpointstotal").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("recordedoffline").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("latitude").AsDecimal(10, 7).Nullable()
					.WithColumn("longitude").AsDecimal(10, 7).Nullable()
					.WithColumn("late").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("requestid").AsString(64).Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatchrounds_departmentid_firewatchid ON firewatchrounds (departmentid, firewatchid);");
			if (!Schema.Table("firewatchevents").Exists())
			{
				Create.Table("firewatchevents")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("firewatchid").AsString(36).NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("step").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("dueon").AsDateTime2().Nullable()
					.WithColumn("recipients").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("subjectuserid").AsCustom("citext").Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_firewatchevents_departmentid_firewatchid ON firewatchevents (departmentid, firewatchid);");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE rmspermits DROP COLUMN IF EXISTS firewatchid;");
			Execute.Sql("ALTER TABLE rmspermits DROP COLUMN IF EXISTS workcompletedon;");
			Execute.Sql("ALTER TABLE rmspermits DROP COLUMN IF EXISTS authorizedbyuserid;");
			Execute.Sql("ALTER TABLE rmspermits DROP COLUMN IF EXISTS operatoruserid;");
			Execute.Sql("ALTER TABLE rmspermits DROP COLUMN IF EXISTS workarea;");
			Execute.Sql("ALTER TABLE rmspermittypes DROP COLUMN IF EXISTS firewatchtypeid;");
			Execute.Sql("DROP TABLE IF EXISTS firewatchevents;");
			Execute.Sql("DROP TABLE IF EXISTS firewatchrounds;");
			Execute.Sql("DROP TABLE IF EXISTS firewatchcheckpoints;");
			Execute.Sql("DROP TABLE IF EXISTS firewatchwatchers;");
			Execute.Sql("DROP TABLE IF EXISTS firewatches;");
			Execute.Sql("DROP TABLE IF EXISTS firewatchtypes;");
		}
	}
}
