using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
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
	public class M0462_AddWorkforceLaborAnalytics : Migration
	{
		public override void Up()
		{
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Workforce.LaborAnalytics') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Workforce.LaborAnalytics', 'Workforce Pro labor analytics', 'Workforce Pro labor analytics (SM9, shifts plan §7.3) rollout and kill switch, a child of Workforce.Timecards: both must be on. Off: overtime spend, forecasts, leave liability, equalization, funding sources, saved reports and their v4 routes are hidden; the data is kept. Seeded off.', 'Workforce', 0);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlagPrerequisites] p JOIN [FeatureFlags] f ON f.[FeatureFlagId] = p.[FeatureFlagId] JOIN [FeatureFlags] r ON r.[FeatureFlagId] = p.[RequiredFeatureFlagId] WHERE f.[FlagKey] = 'Workforce.LaborAnalytics' AND r.[FlagKey] = 'Workforce.Timecards') INSERT INTO [FeatureFlagPrerequisites] ([FeatureFlagId], [RequiredFeatureFlagId], [RequiredValue]) SELECT f.[FeatureFlagId], r.[FeatureFlagId], NULL FROM [FeatureFlags] f CROSS JOIN [FeatureFlags] r WHERE f.[FlagKey] = 'Workforce.LaborAnalytics' AND r.[FlagKey] = 'Workforce.Timecards';");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Ai.ScheduleAssistant') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Ai.ScheduleAssistant', 'AI schedule assistant', 'Enhanced AI callback and schedule assistant (SM9): drafts vacancy fills and schedule changes a person confirms; never commits. Requires Ai.Enhanced and the Enhanced AI add-on. Seeded off.', 'AI', 0);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlagPrerequisites] p JOIN [FeatureFlags] f ON f.[FeatureFlagId] = p.[FeatureFlagId] JOIN [FeatureFlags] r ON r.[FeatureFlagId] = p.[RequiredFeatureFlagId] WHERE f.[FlagKey] = 'Ai.ScheduleAssistant' AND r.[FlagKey] = 'Ai.Enhanced') INSERT INTO [FeatureFlagPrerequisites] ([FeatureFlagId], [RequiredFeatureFlagId], [RequiredValue]) SELECT f.[FeatureFlagId], r.[FeatureFlagId], NULL FROM [FeatureFlags] f CROSS JOIN [FeatureFlags] r WHERE f.[FlagKey] = 'Ai.ScheduleAssistant' AND r.[FlagKey] = 'Ai.Enhanced';");

			if (!Schema.Table("WorkforceLaborBudgets").Exists())
			{
				Create.Table("WorkforceLaborBudgets")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("StartDate").AsDateTime2().NotNullable()
					.WithColumn("EndDate").AsDateTime2().NotNullable()
					.WithColumn("GroupId").AsInt32().Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceLaborBudgets_Dept_Start' AND object_id = OBJECT_ID('dbo.WorkforceLaborBudgets')) CREATE INDEX [IX_WorkforceLaborBudgets_Dept_Start] ON [dbo].[WorkforceLaborBudgets] ([DepartmentId], [StartDate]);");

			if (!Schema.Table("WorkforceFundingSources").Exists())
			{
				Create.Table("WorkforceFundingSources")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("Reference").AsString(100).Nullable()
					.WithColumn("DeploymentId").AsString(36).Nullable()
					.WithColumn("StartDate").AsDateTime2().Nullable()
					.WithColumn("EndDate").AsDateTime2().Nullable()
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceFundingSources_Dept' AND object_id = OBJECT_ID('dbo.WorkforceFundingSources')) CREATE INDEX [IX_WorkforceFundingSources_Dept] ON [dbo].[WorkforceFundingSources] ([DepartmentId]);");

			if (!Schema.Table("WorkforceFundingTags").Exists())
			{
				Create.Table("WorkforceFundingTags")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("FundingSourceId").AsString(36).NotNullable()
					.WithColumn("TimeEntryId").AsString(36).NotNullable()
					.WithColumn("TimecardId").AsString(36).Nullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("WorkDate").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforceFundingTags_Dept_TimeEntryId' AND object_id = OBJECT_ID('dbo.WorkforceFundingTags')) CREATE UNIQUE INDEX [UX_WorkforceFundingTags_Dept_TimeEntryId] ON [dbo].[WorkforceFundingTags] ([DepartmentId], [TimeEntryId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceFundingTags_Dept_Source' AND object_id = OBJECT_ID('dbo.WorkforceFundingTags')) CREATE INDEX [IX_WorkforceFundingTags_Dept_Source] ON [dbo].[WorkforceFundingTags] ([DepartmentId], [FundingSourceId]);");

			if (!Schema.Table("WorkforceLaborSavedReports").Exists())
			{
				Create.Table("WorkforceLaborSavedReports")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("ViewKey").AsString(50).NotNullable()
					.WithColumn("Filter").AsString(int.MaxValue).Nullable()
					.WithColumn("IsShared").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceLaborSavedReports_Dept' AND object_id = OBJECT_ID('dbo.WorkforceLaborSavedReports')) CREATE INDEX [IX_WorkforceLaborSavedReports_Dept] ON [dbo].[WorkforceLaborSavedReports] ([DepartmentId]);");
		}

		public override void Down()
		{
			// Rollout flags are operator-owned and never removed.
			if (Schema.Table("WorkforceLaborSavedReports").Exists())
				Delete.Table("WorkforceLaborSavedReports");
			if (Schema.Table("WorkforceFundingTags").Exists())
				Delete.Table("WorkforceFundingTags");
			if (Schema.Table("WorkforceFundingSources").Exists())
				Delete.Table("WorkforceFundingSources");
			if (Schema.Table("WorkforceLaborBudgets").Exists())
				Delete.Table("WorkforceLaborBudgets");
		}
	}
}
