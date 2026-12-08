using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// Workforce Pro SM7 gap pass (shifts-scheduling-modernization-plan.md §4.13-§4.15, §12.4-§12.5, §15.1); the PostgreSQL twin of
	/// M0458_AddWorkforcePayFacts: workforceworkentries.timecardlineid / shiftdayid, workforcetimeentries.shiftdayid,
	/// workforcetimecards.approvalrequestid, workforcepayrollexportprofiles.egressacknowledgedon / egressacknowledgedbyuserid,
	/// workforcepayrulesets.geofencemode / geofenceradiusmeters, workforcetimepunches.geofenceresult / distancemeters / kioskid, and table
	/// workforcetimeclockkiosks (createdby / updatedby citext like every Workforce Pro row-store table). Operational columns only; no foreign keys;
	/// existence-guarded for safe retry.
	/// </summary>
	[Migration(458)]
	public class M0458_AddWorkforcePayFactsPg : Migration
	{
		public override void Up()
		{
			if (Schema.Table("workforceworkentries").Exists())
			{
				if (!Schema.Table("workforceworkentries").Column("timecardlineid").Exists())
					Alter.Table("workforceworkentries").AddColumn("timecardlineid").AsString(36).Nullable();
				if (!Schema.Table("workforceworkentries").Column("shiftdayid").Exists())
					Alter.Table("workforceworkentries").AddColumn("shiftdayid").AsInt32().Nullable();
			}
			if (!Schema.Table("workforcetimeentries").Column("shiftdayid").Exists())
				Alter.Table("workforcetimeentries").AddColumn("shiftdayid").AsInt32().Nullable();
			if (!Schema.Table("workforcetimecards").Column("approvalrequestid").Exists())
				Alter.Table("workforcetimecards").AddColumn("approvalrequestid").AsInt32().Nullable();
			if (!Schema.Table("workforcepayrollexportprofiles").Column("egressacknowledgedon").Exists())
				Alter.Table("workforcepayrollexportprofiles").AddColumn("egressacknowledgedon").AsDateTime2().Nullable();
			if (!Schema.Table("workforcepayrollexportprofiles").Column("egressacknowledgedbyuserid").Exists())
				Alter.Table("workforcepayrollexportprofiles").AddColumn("egressacknowledgedbyuserid").AsString(128).Nullable();
			if (!Schema.Table("workforcepayrulesets").Column("geofencemode").Exists())
				Alter.Table("workforcepayrulesets").AddColumn("geofencemode").AsInt32().NotNullable().WithDefaultValue(0);
			if (!Schema.Table("workforcepayrulesets").Column("geofenceradiusmeters").Exists())
				Alter.Table("workforcepayrulesets").AddColumn("geofenceradiusmeters").AsInt32().Nullable();
			if (!Schema.Table("workforcetimepunches").Column("geofenceresult").Exists())
				Alter.Table("workforcetimepunches").AddColumn("geofenceresult").AsInt32().Nullable();
			if (!Schema.Table("workforcetimepunches").Column("distancemeters").Exists())
				Alter.Table("workforcetimepunches").AddColumn("distancemeters").AsDecimal(12, 2).Nullable();
			if (!Schema.Table("workforcetimepunches").Column("kioskid").Exists())
				Alter.Table("workforcetimepunches").AddColumn("kioskid").AsString(36).Nullable();

			if (!Schema.Table("workforcetimeclockkiosks").Exists())
			{
				Create.Table("workforcetimeclockkiosks")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("departmentgroupid").AsInt32().Nullable()
					.WithColumn("codesecret").AsString(100).NotNullable()
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcetimeclockkiosks_departmentid ON workforcetimeclockkiosks (departmentid);");
		}

		public override void Down()
		{
			Execute.Sql("DROP TABLE IF EXISTS workforcetimeclockkiosks;");
			Execute.Sql(@"ALTER TABLE IF EXISTS workforcetimepunches DROP COLUMN IF EXISTS kioskid, DROP COLUMN IF EXISTS distancemeters, DROP COLUMN IF EXISTS geofenceresult;
ALTER TABLE IF EXISTS workforcepayrulesets DROP COLUMN IF EXISTS geofenceradiusmeters, DROP COLUMN IF EXISTS geofencemode;
ALTER TABLE IF EXISTS workforcepayrollexportprofiles DROP COLUMN IF EXISTS egressacknowledgedbyuserid, DROP COLUMN IF EXISTS egressacknowledgedon;
ALTER TABLE IF EXISTS workforcetimecards DROP COLUMN IF EXISTS approvalrequestid;
ALTER TABLE IF EXISTS workforcetimeentries DROP COLUMN IF EXISTS shiftdayid;
ALTER TABLE IF EXISTS workforceworkentries DROP COLUMN IF EXISTS shiftdayid, DROP COLUMN IF EXISTS timecardlineid;");
		}
	}
}
