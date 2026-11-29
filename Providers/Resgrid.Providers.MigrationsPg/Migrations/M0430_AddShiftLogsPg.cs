using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0430_AddShiftLogs: the Workforce Pro shift log tables (shiftloganchors, shiftloglinks; member ids as citext), the
	/// one-log-per-anchor-window unique index and the Workforce.ShiftLog flag (off).
	/// </summary>
	[Migration(430)]
	public class M0430_AddShiftLogsPg : Migration
	{
		public const string FlagKey = "Workforce.ShiftLog";

		public override void Up()
		{
			Execute.Sql(
				"INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) " +
				"SELECT '" + FlagKey + "', 'Workforce Pro shift log', " +
				"'Workforce Pro shift log and handover (SM12) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: the shift log pages, anchors and v4 routes are hidden and the sweep opens no log; the logs (Records records) are kept. Seeded off.', " +
				"'Workforce', false " +
				"WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = '" + FlagKey + "');");

			if (!Schema.Table("shiftloganchors").Exists())
			{
				Create.Table("shiftloganchors")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("kind").AsInt32().NotNullable()
					.WithColumn("shiftid").AsInt32().Nullable()
					.WithColumn("groupid").AsInt32().NotNullable()
					.WithColumn("dailystartminute").AsInt32().Nullable()
					.WithColumn("timezoneid").AsString(100).Nullable()
					.WithColumn("isactive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("opensfromutc").AsDateTime2().NotNullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_shiftloganchors_departmentid_isactive ON shiftloganchors (departmentid, isactive);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_shiftloganchors_isactive_departmentid ON shiftloganchors (isactive, departmentid);");

			if (!Schema.Table("shiftloglinks").Exists())
			{
				Create.Table("shiftloglinks")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("recordid").AsString(36).NotNullable()
					.WithColumn("anchorid").AsString(36).NotNullable()
					.WithColumn("shiftid").AsInt32().Nullable()
					.WithColumn("shiftdayid").AsInt32().Nullable()
					.WithColumn("groupid").AsInt32().NotNullable()
					.WithColumn("windowstartutc").AsDateTime2().NotNullable()
					.WithColumn("windowendutc").AsDateTime2().NotNullable()
					.WithColumn("handoversignedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("handoversignedon").AsDateTime2().Nullable()
					.WithColumn("handoversignatureid").AsInt32().Nullable()
					.WithColumn("acknowledgedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("acknowledgedon").AsDateTime2().Nullable()
					.WithColumn("finalizedon").AsDateTime2().Nullable()
					.WithColumn("finalizedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("reviewedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("reviewedon").AsDateTime2().Nullable()
					.WithColumn("rosteruseridsjson").AsString(int.MaxValue).Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_shiftloglinks_departmentid_anchorid_windowstartutc ON shiftloglinks (departmentid, anchorid, windowstartutc);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_shiftloglinks_departmentid_groupid_windowstartutc ON shiftloglinks (departmentid, groupid, windowstartutc);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_shiftloglinks_departmentid_recordid ON shiftloglinks (departmentid, recordid);");
		}

		public override void Down()
		{
			Execute.Sql("DROP TABLE IF EXISTS shiftloglinks;");
			Execute.Sql("DROP TABLE IF EXISTS shiftloganchors;");
			Execute.Sql("DELETE FROM featureflags WHERE flagkey = '" + FlagKey + "';");
		}
	}
}
