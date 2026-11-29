using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0424_AddFireImpairments: the fire-protection impairment register tables and the Readiness.FireWatch flag (off).
	/// </summary>
	[Migration(424)]
	public class M0424_AddFireImpairmentsPg : Migration
	{
		public override void Up()
		{
			Execute.Sql(
				"INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) " +
				"SELECT 'Readiness.FireWatch', 'Fire protection (Readiness Pro)', 'Fire protection (Readiness Pro) rollout and kill switch: the impairment register and the fire-watch engine (watch types, rounds, missed-round escalation, worker 101). Also needs a Readiness Pro entitlement and Maintenance.WorkOrders. Off: the screens and API return 404 and the sweep skips the department; the data is kept. Seeded off.', 'Readiness', false " +
				"WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Readiness.FireWatch');");

			if (!Schema.Table("fireimpairments").Exists())
			{
				Create.Table("fireimpairments")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("title").AsString(200).NotNullable()
					.WithColumn("kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("state").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("area").AsString(500).Nullable()
					.WithColumn("rmsoccupancyid").AsString(36).Nullable()
					.WithColumn("poiid").AsInt32().Nullable()
					.WithColumn("coordinatoruserid").AsCustom("citext").Nullable()
					.WithColumn("authorizedby").AsCustom("citext").Nullable()
					.WithColumn("authorizedon").AsDateTime2().Nullable()
					.WithColumn("tagnumber").AsString(64).Nullable()
					.WithColumn("plannedstarton").AsDateTime2().Nullable()
					.WithColumn("expectedrestoreon").AsDateTime2().Nullable()
					.WithColumn("startedon").AsDateTime2().Nullable()
					.WithColumn("restoredon").AsDateTime2().Nullable()
					.WithColumn("restoredby").AsCustom("citext").Nullable()
					.WithColumn("restorationtested").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("cancelledon").AsDateTime2().Nullable()
					.WithColumn("thresholdminutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("thresholdexceededon").AsDateTime2().Nullable()
					.WithColumn("measure").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("precautions").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("firewatchid").AsString(36).Nullable()
					.WithColumn("workorderid").AsString(36).Nullable()
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(0);
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_fireimpairments_departmentid_state ON fireimpairments (departmentid, state);");
			if (!Schema.Table("fireimpairmentsystems").Exists())
			{
				Create.Table("fireimpairmentsystems")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("fireimpairmentid").AsString(36).NotNullable()
					.WithColumn("systemtype").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("label").AsString(200).Nullable()
					.WithColumn("inventoryassetid").AsString(36).Nullable()
					.WithColumn("poiid").AsInt32().Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_fireimpairmentsystems_departmentid_fireimpairmentid ON fireimpairmentsystems (departmentid, fireimpairmentid);");
			if (!Schema.Table("fireimpairmentintervals").Exists())
			{
				Create.Table("fireimpairmentintervals")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("fireimpairmentid").AsString(36).NotNullable()
					.WithColumn("startedon").AsDateTime2().NotNullable()
					.WithColumn("endedon").AsDateTime2().Nullable()
					.WithColumn("endedby").AsCustom("citext").Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_fireimpairmentintervals_departmentid_fireimpairmentid ON fireimpairmentintervals (departmentid, fireimpairmentid);");
			if (!Schema.Table("fireimpairmentnotifications").Exists())
			{
				Create.Table("fireimpairmentnotifications")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("fireimpairmentid").AsString(36).NotNullable()
					.WithColumn("party").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("phase").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("method").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("notifiedon").AsDateTime2().NotNullable()
					.WithColumn("contactname").AsString(200).Nullable()
					.WithColumn("reference").AsString(100).Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_fireimpairmentnotifications_departmentid_fireimpairmentid ON fireimpairmentnotifications (departmentid, fireimpairmentid);");
		}

		public override void Down()
		{
			Execute.Sql("DELETE FROM featureflags WHERE flagkey = 'Readiness.FireWatch';");
			Execute.Sql("DROP TABLE IF EXISTS fireimpairmentnotifications;");
			Execute.Sql("DROP TABLE IF EXISTS fireimpairmentintervals;");
			Execute.Sql("DROP TABLE IF EXISTS fireimpairmentsystems;");
			Execute.Sql("DROP TABLE IF EXISTS fireimpairments;");
		}
	}
}
