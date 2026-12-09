using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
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
	public class M0461_AddShiftSegmentPacks : Migration
	{
		public override void Up()
		{
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Shifts.ActivityPoints') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Shifts.ActivityPoints', 'Shifts activity points', 'Volunteer activity points and the annual service-credit report (SM9, R15) rollout and kill switch. Off: the points pages, v4 routes, credit sync and scheduled report are hidden or skipped; credits already written stay. Seeded on.', 'Shifts', 1);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Shifts.ResponseObjectives') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Shifts.ResponseObjectives', 'Shifts response objectives', 'NFPA 1710/1720-style response-objective reports with editable presets (SM9, R19) rollout and kill switch. Off: the report page, v4 route and scheduled report are hidden. Seeded on.', 'Shifts', 1);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Shifts.EccPack') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Shifts.EccPack', 'Shifts ECC pack', 'Emergency communications pack (SM9, R18): console position presets, CTO/trainee pairing and the net-available-hours staffing calculator. Off: the pack page and v4 routes are hidden. Seeded on.', 'Shifts', 1);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Shifts.EmsDemand') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Shifts.EmsDemand', 'Shifts EMS demand', 'EMS demand curves and unit hour utilization (SM9, R18) rollout and kill switch. Off: the page and v4 route are hidden. Seeded on.', 'Shifts', 1);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Shifts.EocPack') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Shifts.EocPack', 'Shifts EOC pack', 'Emergency operations center pack (SM9, R22): activation levels, required positions, depth targets and operational-period templates. Off: the pack page and v4 routes are hidden. Seeded on.', 'Shifts', 1);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Shifts.DeploymentAlerts') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Shifts.DeploymentAlerts', 'Shifts deployment rotation alerts', 'SAR/wildland deployment rotation alerts at configurable days with NWCG presets (SM9, R20). Off: the settings page is hidden and the worker sends no alerts for the department. Seeded on.', 'Shifts', 1);");

			if (!Schema.Table("ShiftPackSettings").Exists())
			{
				Create.Table("ShiftPackSettings")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("PackKey").AsString(50).NotNullable()
					.WithColumn("Json").AsString(int.MaxValue).NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftPackSettings_Dept_PackKey' AND object_id = OBJECT_ID('dbo.ShiftPackSettings')) CREATE UNIQUE INDEX [UX_ShiftPackSettings_Dept_PackKey] ON [dbo].[ShiftPackSettings] ([DepartmentId], [PackKey]);");

			if (!Schema.Table("ActivityCreditEntries").Exists())
			{
				Create.Table("ActivityCreditEntries")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("CategoryKey").AsString(50).NotNullable()
					.WithColumn("OccurredOn").AsDateTime2().NotNullable()
					.WithColumn("Quantity").AsDecimal(12, 2).NotNullable()
					.WithColumn("SourceKind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SourceRef").AsString(100).Nullable()
					.WithColumn("ReversesEntryId").AsString(36).Nullable()
					.WithColumn("Label").AsString(200).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ActivityCreditEntries_Dept_UserId_Occurred' AND object_id = OBJECT_ID('dbo.ActivityCreditEntries')) CREATE INDEX [IX_ActivityCreditEntries_Dept_UserId_Occurred] ON [dbo].[ActivityCreditEntries] ([DepartmentId], [UserId], [OccurredOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ActivityCreditEntries_Dept_Occurred' AND object_id = OBJECT_ID('dbo.ActivityCreditEntries')) CREATE INDEX [IX_ActivityCreditEntries_Dept_Occurred] ON [dbo].[ActivityCreditEntries] ([DepartmentId], [OccurredOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ActivityCreditEntries_Dept_UserId_Category_SourceRef' AND object_id = OBJECT_ID('dbo.ActivityCreditEntries')) CREATE UNIQUE INDEX [UX_ActivityCreditEntries_Dept_UserId_Category_SourceRef] ON [dbo].[ActivityCreditEntries] ([DepartmentId], [UserId], [CategoryKey], [SourceRef]) WHERE SourceRef IS NOT NULL;");
			// One reversal per credit, whoever writes it (a manual reversal and an approved correction use different source references).
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ActivityCreditEntries_Dept_ReversesEntryId' AND object_id = OBJECT_ID('dbo.ActivityCreditEntries')) CREATE UNIQUE INDEX [UX_ActivityCreditEntries_Dept_ReversesEntryId] ON [dbo].[ActivityCreditEntries] ([DepartmentId], [ReversesEntryId]) WHERE ReversesEntryId IS NOT NULL;");

			if (!Schema.Table("ActivityCreditCorrections").Exists())
			{
				Create.Table("ActivityCreditCorrections")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("EntryId").AsString(36).Nullable()
					.WithColumn("CategoryKey").AsString(50).NotNullable()
					.WithColumn("OccurredOn").AsDateTime2().NotNullable()
					.WithColumn("Quantity").AsDecimal(12, 2).NotNullable()
					.WithColumn("Reason").AsString(500).Nullable()
					.WithColumn("State").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("DecidedByUserId").AsString(128).Nullable()
					.WithColumn("DecidedOn").AsDateTime2().Nullable()
					.WithColumn("ResultEntryId").AsString(36).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ActivityCreditCorrections_Dept_State' AND object_id = OBJECT_ID('dbo.ActivityCreditCorrections')) CREATE INDEX [IX_ActivityCreditCorrections_Dept_State] ON [dbo].[ActivityCreditCorrections] ([DepartmentId], [State]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ActivityCreditCorrections_Dept_UserId' AND object_id = OBJECT_ID('dbo.ActivityCreditCorrections')) CREATE INDEX [IX_ActivityCreditCorrections_Dept_UserId] ON [dbo].[ActivityCreditCorrections] ([DepartmentId], [UserId]);");

			if (!Schema.Table("DeploymentRotationAlerts").Exists())
			{
				Create.Table("DeploymentRotationAlerts")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("DeploymentId").AsString(36).NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Day").AsInt32().NotNullable()
					.WithColumn("AlertedOn").AsDateTime2().NotNullable()
					.WithColumn("DeliveredOn").AsDateTime2().Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			else
			{
				// The handoff columns (a claimed alert whose notice was never handed off is retried) on a table an earlier run created. Rows written
				// before them were sent under the old at-most-once rule, so they count as handed off (never re-sent).
				if (!Schema.Table("DeploymentRotationAlerts").Column("DeliveredOn").Exists())
				{
					Alter.Table("DeploymentRotationAlerts").AddColumn("DeliveredOn").AsDateTime2().Nullable();
					Execute.Sql("UPDATE [dbo].[DeploymentRotationAlerts] SET [DeliveredOn] = [AlertedOn] WHERE [DeliveredOn] IS NULL;");
				}
				if (!Schema.Table("DeploymentRotationAlerts").Column("Revision").Exists())
					Alter.Table("DeploymentRotationAlerts").AddColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_DeploymentRotationAlerts_Dept_Deployment_UserId_Day' AND object_id = OBJECT_ID('dbo.DeploymentRotationAlerts')) CREATE UNIQUE INDEX [UX_DeploymentRotationAlerts_Dept_Deployment_UserId_Day] ON [dbo].[DeploymentRotationAlerts] ([DepartmentId], [DeploymentId], [UserId], [Day]);");
		}

		public override void Down()
		{
			// Rollout flags are operator-owned and never removed.
			if (Schema.Table("DeploymentRotationAlerts").Exists())
				Delete.Table("DeploymentRotationAlerts");
			if (Schema.Table("ActivityCreditCorrections").Exists())
				Delete.Table("ActivityCreditCorrections");
			if (Schema.Table("ActivityCreditEntries").Exists())
				Delete.Table("ActivityCreditEntries");
			if (Schema.Table("ShiftPackSettings").Exists())
				Delete.Table("ShiftPackSettings");
		}
	}
}
