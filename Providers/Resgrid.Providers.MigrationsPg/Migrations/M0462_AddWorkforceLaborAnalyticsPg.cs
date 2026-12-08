using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// Workforce Pro SM9 labor analytics and the AI schedule assistant flag (shifts-scheduling-modernization-plan.md SM9, §7.3, §12.4-§12.5):
	/// <list type="bullet">
	/// <item>WorkforceLaborBudgets: an overtime budget per period (and optionally per group). The amounts live in the wholly private Content (Advanced
	/// Data Protection catalog 44, workforcelaborbudgets.content, Personnel family); name, period and group are operational.</item>
	/// <item>WorkforceFundingSources / WorkforceFundingTags: grants, deployments and reimbursement claims, and the time entries whose hours they pay
	/// for (one source per entry). Operational: names, references, ids and dates.</item>
	/// <item>WorkforceLaborSavedReports: saved view definitions (view and filters only; figures are computed on every run, so no money is stored).</item>
	/// <item>Flags Workforce.LaborAnalytics (child of Workforce.Timecards) and Ai.ScheduleAssistant (child of Ai.Enhanced), seeded off.</item>
	/// </list>
	/// Generic Workforce store rows (GUID text ids, no foreign keys; UnlinkedDepartmentCleanup removes them). Existence-guarded for safe retry.
	/// </summary>
	[Migration(462)]
	public class M0462_AddWorkforceLaborAnalyticsPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Workforce.LaborAnalytics', 'Workforce Pro labor analytics', 'Workforce Pro labor analytics (SM9, shifts plan §7.3) rollout and kill switch, a child of Workforce.Timecards: both must be on. Off: overtime spend, forecasts, leave liability, equalization, funding sources, saved reports and their v4 routes are hidden; the data is kept. Seeded off.', 'Workforce', false WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Workforce.LaborAnalytics');");
			Execute.Sql("INSERT INTO featureflagprerequisites (featureflagid, requiredfeatureflagid, requiredvalue) SELECT f.featureflagid, r.featureflagid, NULL FROM featureflags f CROSS JOIN featureflags r WHERE f.flagkey = 'Workforce.LaborAnalytics' AND r.flagkey = 'Workforce.Timecards' AND NOT EXISTS (SELECT 1 FROM featureflagprerequisites p WHERE p.featureflagid = f.featureflagid AND p.requiredfeatureflagid = r.featureflagid);");
			Execute.Sql("INSERT INTO featureflags (flagkey, name, description, category, isenabledglobally) SELECT 'Ai.ScheduleAssistant', 'AI schedule assistant', 'Enhanced AI callback and schedule assistant (SM9): drafts vacancy fills and schedule changes a person confirms; never commits. Requires Ai.Enhanced and the Enhanced AI add-on. Seeded off.', 'AI', false WHERE NOT EXISTS (SELECT 1 FROM featureflags WHERE flagkey = 'Ai.ScheduleAssistant');");
			Execute.Sql("INSERT INTO featureflagprerequisites (featureflagid, requiredfeatureflagid, requiredvalue) SELECT f.featureflagid, r.featureflagid, NULL FROM featureflags f CROSS JOIN featureflags r WHERE f.flagkey = 'Ai.ScheduleAssistant' AND r.flagkey = 'Ai.Enhanced' AND NOT EXISTS (SELECT 1 FROM featureflagprerequisites p WHERE p.featureflagid = f.featureflagid AND p.requiredfeatureflagid = r.featureflagid);");

			if (!Schema.Table("workforcelaborbudgets").Exists())
			{
				Create.Table("workforcelaborbudgets")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("startdate").AsDateTime2().NotNullable()
					.WithColumn("enddate").AsDateTime2().NotNullable()
					.WithColumn("groupid").AsInt32().Nullable()
					.WithColumn("content").AsString(int.MaxValue).Nullable()
					.WithColumn("isprotected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcelaborbudgets_dept_start ON workforcelaborbudgets (departmentid, startdate);");

			if (!Schema.Table("workforcefundingsources").Exists())
			{
				Create.Table("workforcefundingsources")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("kind").AsInt32().NotNullable()
					.WithColumn("reference").AsString(100).Nullable()
					.WithColumn("deploymentid").AsString(36).Nullable()
					.WithColumn("startdate").AsDateTime2().Nullable()
					.WithColumn("enddate").AsDateTime2().Nullable()
					.WithColumn("isarchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcefundingsources_dept ON workforcefundingsources (departmentid);");

			if (!Schema.Table("workforcefundingtags").Exists())
			{
				Create.Table("workforcefundingtags")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("fundingsourceid").AsString(36).NotNullable()
					.WithColumn("timeentryid").AsString(36).NotNullable()
					.WithColumn("timecardid").AsString(36).Nullable()
					.WithColumn("userid").AsCustom("citext").NotNullable()
					.WithColumn("workdate").AsDateTime2().NotNullable();
			}
			Execute.Sql("CREATE UNIQUE INDEX IF NOT EXISTS ux_workforcefundingtags_dept_timeentryid ON workforcefundingtags (departmentid, timeentryid);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcefundingtags_dept_source ON workforcefundingtags (departmentid, fundingsourceid);");

			if (!Schema.Table("workforcelaborsavedreports").Exists())
			{
				Create.Table("workforcelaborsavedreports")
					.WithColumn("id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("departmentid").AsInt32().NotNullable()
					.WithColumn("createdon").AsDateTime2().NotNullable()
					.WithColumn("createdby").AsCustom("citext").Nullable()
					.WithColumn("name").AsString(100).NotNullable()
					.WithColumn("viewkey").AsString(50).NotNullable()
					.WithColumn("filter").AsString(int.MaxValue).Nullable()
					.WithColumn("isshared").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("updatedon").AsDateTime2().NotNullable()
					.WithColumn("updatedby").AsCustom("citext").Nullable();
			}
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_workforcelaborsavedreports_dept ON workforcelaborsavedreports (departmentid);");
		}

		public override void Down()
		{
			// Rollout flags are operator-owned and never removed.
			if (Schema.Table("workforcelaborsavedreports").Exists())
				Delete.Table("workforcelaborsavedreports");
			if (Schema.Table("workforcefundingtags").Exists())
				Delete.Table("workforcefundingtags");
			if (Schema.Table("workforcefundingsources").Exists())
				Delete.Table("workforcefundingsources");
			if (Schema.Table("workforcelaborbudgets").Exists())
				Delete.Table("workforcelaborbudgets");
		}
	}
}
