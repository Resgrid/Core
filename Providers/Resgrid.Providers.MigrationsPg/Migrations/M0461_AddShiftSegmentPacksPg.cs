using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// Shifts SM9 segment packs, free tier (shifts-scheduling-modernization-plan.md SM9, §3.2 R15/R18/R19/R20/R22):
	/// <list type="bullet">
	/// <item>ShiftPackSettings: one JSON settings row per department and pack (activity-points, response-objectives, ecc, ems-demand, eoc,
	/// deployment-alerts), revision-checked.</item>
	/// <item>ActivityCreditEntries: the activity points ledger (append-only; a correction is a reversing entry, at most one per credit). SourceRef dedupes credits synced
	/// from calls, training, calendar events and shift days.</item>
	/// <item>ActivityCreditCorrections: a member's request to correct their credits and its decision.</item>
	/// <item>DeploymentRotationAlerts: one row per alert claimed for a member's day on a deployment (dedupe), with its handoff (DeliveredOn, Revision).</item>
	/// <item>Flags Shifts.ActivityPoints, Shifts.ResponseObjectives, Shifts.EccPack, Shifts.EmsDemand, Shifts.EocPack, Shifts.DeploymentAlerts, seeded on.</item>
	/// </list>
	/// Generic Workforce store rows (GUID text ids, no foreign keys; UnlinkedDepartmentCleanup removes them). Operational data only: no Advanced
	/// Data Protection catalog change. Existence-guarded for safe retry.
	/// </summary>
	[Migration(461)]
	public class M0461_AddShiftSegmentPacksPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Shifts.ActivityPoints', 'Shifts activity points', 'Volunteer activity points and the annual service-credit report (SM9, R15) rollout and kill switch. Off: the points pages, v4 routes, credit sync and scheduled report are hidden or skipped; credits already written stay. Seeded on.', 'Shifts', true WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Shifts.ActivityPoints');");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Shifts.ResponseObjectives', 'Shifts response objectives', 'NFPA 1710/1720-style response-objective reports with editable presets (SM9, R19) rollout and kill switch. Off: the report page, v4 route and scheduled report are hidden. Seeded on.', 'Shifts', true WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Shifts.ResponseObjectives');");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Shifts.EccPack', 'Shifts ECC pack', 'Emergency communications pack (SM9, R18): console position presets, CTO/trainee pairing and the net-available-hours staffing calculator. Off: the pack page and v4 routes are hidden. Seeded on.', 'Shifts', true WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Shifts.EccPack');");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Shifts.EmsDemand', 'Shifts EMS demand', 'EMS demand curves and unit hour utilization (SM9, R18) rollout and kill switch. Off: the page and v4 route are hidden. Seeded on.', 'Shifts', true WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Shifts.EmsDemand');");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Shifts.EocPack', 'Shifts EOC pack', 'Emergency operations center pack (SM9, R22): activation levels, required positions, depth targets and operational-period templates. Off: the pack page and v4 routes are hidden. Seeded on.', 'Shifts', true WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Shifts.EocPack');");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Shifts.DeploymentAlerts', 'Shifts deployment rotation alerts', 'SAR/wildland deployment rotation alerts at configurable days with NWCG presets (SM9, R20). Off: the settings page is hidden and the worker sends no alerts for the department. Seeded on.', 'Shifts', true WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Shifts.DeploymentAlerts');");

			if (!Schema.Table("shiftpacksettings").Exists())
			{
				Create.Table("shiftpacksettings")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("packkey").AsString(50).NotNullable()
					.WithColumn("json").AsString(int.MaxValue).NotNullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable();
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_shiftpacksettings_dept_packkey ON shiftpacksettings (departmentid, packkey);");

			if (!Schema.Table("activitycreditentries").Exists())
			{
				Create.Table("activitycreditentries")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("categorykey").AsString(50).NotNullable()
					.WithColumn("occurredon").AsDateTime2().NotNullable()
					.WithColumn("quantity").AsDecimal(12, 2).NotNullable()
					.WithColumn("sourcekind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("sourceref").AsString(100).Nullable()
					.WithColumn("reversesentryid").AsString(36).Nullable()
					.WithColumn("label").AsString(200).Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_activitycreditentries_dept_userid_occurred ON activitycreditentries (departmentid, userid, occurredon);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_activitycreditentries_dept_occurred ON activitycreditentries (departmentid, occurredon);");
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_activitycreditentries_dept_userid_category_sourceref ON activitycreditentries (departmentid, userid, categorykey, sourceref) WHERE sourceref is not null;");
			// One reversal per credit, whoever writes it (a manual reversal and an approved correction use different source references).
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_activitycreditentries_dept_reversesentryid ON activitycreditentries (departmentid, reversesentryid) WHERE reversesentryid is not null;");

			if (!Schema.Table("activitycreditcorrections").Exists())
			{
				Create.Table("activitycreditcorrections")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("entryid").AsString(36).Nullable()
					.WithColumn("categorykey").AsString(50).NotNullable()
					.WithColumn("occurredon").AsDateTime2().NotNullable()
					.WithColumn("quantity").AsDecimal(12, 2).NotNullable()
					.WithColumn("reason").AsString(500).Nullable()
					.WithColumn("state").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("decidedbyuserid").AsCustom("citext").Nullable()
					.WithColumn("decidedon").AsDateTime2().Nullable()
					.WithColumn("resultentryid").AsString(36).Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_activitycreditcorrections_dept_state ON activitycreditcorrections (departmentid, state);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_activitycreditcorrections_dept_userid ON activitycreditcorrections (departmentid, userid);");

			if (!Schema.Table("deploymentrotationalerts").Exists())
			{
				Create.Table("deploymentrotationalerts")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("deploymentid").AsString(36).NotNullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("day").AsInt32().NotNullable()
					.WithColumn("alertedon").AsDateTime2().NotNullable()
					.WithColumn("deliveredon").AsDateTime2().Nullable()
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			else
			{
				// The handoff columns (a claimed alert whose notice was never handed off is retried) on a table an earlier run created. Rows written
				// before them were sent under the old at-most-once rule, so they count as handed off (never re-sent).
				if (!Schema.Table("deploymentrotationalerts").Column("deliveredon").Exists())
				{
					Execute.Sql("ALTER TABLE deploymentrotationalerts ADD COLUMN IF NOT EXISTS deliveredon timestamp NULL;");
					Execute.Sql("UPDATE deploymentrotationalerts SET deliveredon = alertedon WHERE deliveredon IS NULL;");
				}
				Execute.Sql("ALTER TABLE deploymentrotationalerts ADD COLUMN IF NOT EXISTS revision integer NOT NULL DEFAULT 1;");
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_deploymentrotationalerts_dept_deployment_userid_day ON deploymentrotationalerts (departmentid, deploymentid, userid, day);");
		}

		public override void Down()
		{
			// Rollout flags are operator-owned and never removed.
			if (Schema.Table("deploymentrotationalerts").Exists())
				Delete.Table("deploymentrotationalerts");
			if (Schema.Table("activitycreditcorrections").Exists())
				Delete.Table("activitycreditcorrections");
			if (Schema.Table("activitycreditentries").Exists())
				Delete.Table("activitycreditentries");
			if (Schema.Table("shiftpacksettings").Exists())
				Delete.Table("shiftpacksettings");
		}
	}
}
