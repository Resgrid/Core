using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM12 Shift log and handover (shifts-scheduling-modernization-plan.md §11.6, D37, §12.5):
	/// <list type="bullet">
	/// <item>ShiftLogAnchors: when a department's logs open (a shift group's shift days, or a daily time per group), with the zone and the
	/// no-backfill floor OpensFromUtc;</item>
	/// <item>ShiftLogLinks: one Records record per anchor window (unique on DepartmentId, AnchorId, WindowStartUtc so the sweep's auto-create
	/// is idempotent), the crew used, the handover sign-off and acknowledgement and the supervisor review of the finalized log;</item>
	/// <item>the Workforce.ShiftLog flag (child of Workforce.Pro), seeded off.</item>
	/// </list>
	/// Every column is operational (ids, states, times, member ids): the entry text and the handover summary are Records fields with
	/// ProtectionRequired, under the Records catalog. GUID text ids. No foreign keys; UnlinkedDepartmentCleanup removes the rows.
	/// Existence-guarded for safe retry.
	/// </summary>
	[Migration(430)]
	public class M0430_AddShiftLogs : Migration
	{
		public const string FlagKey = "Workforce.ShiftLog";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Workforce Pro shift log', 'Workforce Pro shift log and handover (SM12) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: the shift log pages, anchors and v4 routes are hidden and the sweep opens no log; the logs (Records records) are kept. Seeded off.', 'Workforce', 0);");

			if (!Schema.Table("ShiftLogAnchors").Exists())
			{
				Create.Table("ShiftLogAnchors")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("GroupId").AsInt32().NotNullable()
					.WithColumn("DailyStartMinute").AsInt32().Nullable()
					.WithColumn("TimeZoneId").AsString(100).Nullable()
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("OpensFromUtc").AsDateTime2().NotNullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftLogAnchors_DepartmentId_IsActive' AND object_id = OBJECT_ID('dbo.ShiftLogAnchors')) CREATE INDEX [IX_ShiftLogAnchors_DepartmentId_IsActive] ON [dbo].[ShiftLogAnchors] ([DepartmentId], [IsActive]);");
			// The sweep's work list: departments with an active anchor.
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftLogAnchors_IsActive_DepartmentId' AND object_id = OBJECT_ID('dbo.ShiftLogAnchors')) CREATE INDEX [IX_ShiftLogAnchors_IsActive_DepartmentId] ON [dbo].[ShiftLogAnchors] ([IsActive], [DepartmentId]);");

			if (!Schema.Table("ShiftLogLinks").Exists())
			{
				Create.Table("ShiftLogLinks")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("RecordId").AsString(36).NotNullable()
					.WithColumn("AnchorId").AsString(36).NotNullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("ShiftDayId").AsInt32().Nullable()
					.WithColumn("GroupId").AsInt32().NotNullable()
					.WithColumn("WindowStartUtc").AsDateTime2().NotNullable()
					.WithColumn("WindowEndUtc").AsDateTime2().NotNullable()
					.WithColumn("HandoverSignedByUserId").AsString(128).Nullable()
					.WithColumn("HandoverSignedOn").AsDateTime2().Nullable()
					.WithColumn("HandoverSignatureId").AsInt32().Nullable()
					.WithColumn("AcknowledgedByUserId").AsString(128).Nullable()
					.WithColumn("AcknowledgedOn").AsDateTime2().Nullable()
					.WithColumn("FinalizedOn").AsDateTime2().Nullable()
					.WithColumn("FinalizedByUserId").AsString(128).Nullable()
					// The supervisor review of the finalized log (§11.5 "My reviews", §11.6): who marked it reviewed and when.
					.WithColumn("ReviewedByUserId").AsString(128).Nullable()
					.WithColumn("ReviewedOn").AsDateTime2().Nullable()
					.WithColumn("RosterUserIdsJson").AsString(int.MaxValue).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			// One log per anchor window: a re-run or a concurrent sweep (both worker hosts) opens nothing twice.
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftLogLinks_DepartmentId_AnchorId_WindowStartUtc' AND object_id = OBJECT_ID('dbo.ShiftLogLinks')) CREATE UNIQUE INDEX [UX_ShiftLogLinks_DepartmentId_AnchorId_WindowStartUtc] ON [dbo].[ShiftLogLinks] ([DepartmentId], [AnchorId], [WindowStartUtc]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftLogLinks_DepartmentId_GroupId_WindowStartUtc' AND object_id = OBJECT_ID('dbo.ShiftLogLinks')) CREATE INDEX [IX_ShiftLogLinks_DepartmentId_GroupId_WindowStartUtc] ON [dbo].[ShiftLogLinks] ([DepartmentId], [GroupId], [WindowStartUtc]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftLogLinks_DepartmentId_RecordId' AND object_id = OBJECT_ID('dbo.ShiftLogLinks')) CREATE INDEX [IX_ShiftLogLinks_DepartmentId_RecordId] ON [dbo].[ShiftLogLinks] ([DepartmentId], [RecordId]);");
		}

		public override void Down()
		{
			if (Schema.Table("ShiftLogLinks").Exists())
				Delete.Table("ShiftLogLinks");
			if (Schema.Table("ShiftLogAnchors").Exists())
				Delete.Table("ShiftLogAnchors");
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "';");
		}
	}
}
