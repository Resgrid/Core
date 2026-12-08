using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM7 gap pass (shifts-scheduling-modernization-plan.md §4.13-§4.15, §12.4-§12.5, §15.1):
	/// <list type="bullet">
	/// <item>WorkforceWorkEntries.TimecardLineId / ShiftDayId: the Business Ops copy of a locked card names the timecard line and shift day each
	/// costing fact came from (§4.13), so field costing and pay data read the same facts.</item>
	/// <item>WorkforceTimeEntries.ShiftDayId: the shift day a roster, holdover or callback line belongs to.</item>
	/// <item>WorkforceTimecards.ApprovalRequestId: the approval chain request of a submitted card when the department routes timecards through
	/// the approvals engine (§12.4).</item>
	/// <item>WorkforcePayrollExportProfiles.EgressAcknowledgedOn / EgressAcknowledgedByUserId: the egress acknowledgement a profile needs before
	/// its batches leave Resgrid by Workflow (§12.5).</item>
	/// <item>WorkforcePayRuleSets.GeofenceMode / GeofenceRadiusMeters and WorkforceTimePunches.GeofenceResult / DistanceMeters / KioskId: the time
	/// clock's location check and kiosk punches (§7.3).</item>
	/// <item>Table WorkforceTimeClockKiosks: station screens showing a rotating code members scan to punch from their own signed-in device.</item>
	/// </list>
	/// Operational columns only (no Advanced Data Protection catalog change; the kiosk secret is a presence code key, not personal data). GUID
	/// text ids, no foreign keys (UnlinkedDepartmentCleanup removes the kiosk rows). Existence-guarded for safe retry.
	/// </summary>
	[Migration(458)]
	public class M0458_AddWorkforcePayFacts : Migration
	{
		public override void Up()
		{
			if (Schema.Table("WorkforceWorkEntries").Exists())
			{
				if (!Schema.Table("WorkforceWorkEntries").Column("TimecardLineId").Exists())
					Alter.Table("WorkforceWorkEntries").AddColumn("TimecardLineId").AsString(36).Nullable();
				if (!Schema.Table("WorkforceWorkEntries").Column("ShiftDayId").Exists())
					Alter.Table("WorkforceWorkEntries").AddColumn("ShiftDayId").AsInt32().Nullable();
			}
			if (!Schema.Table("WorkforceTimeEntries").Column("ShiftDayId").Exists())
				Alter.Table("WorkforceTimeEntries").AddColumn("ShiftDayId").AsInt32().Nullable();
			if (!Schema.Table("WorkforceTimecards").Column("ApprovalRequestId").Exists())
				Alter.Table("WorkforceTimecards").AddColumn("ApprovalRequestId").AsInt32().Nullable();
			if (!Schema.Table("WorkforcePayrollExportProfiles").Column("EgressAcknowledgedOn").Exists())
				Alter.Table("WorkforcePayrollExportProfiles").AddColumn("EgressAcknowledgedOn").AsDateTime2().Nullable();
			if (!Schema.Table("WorkforcePayrollExportProfiles").Column("EgressAcknowledgedByUserId").Exists())
				Alter.Table("WorkforcePayrollExportProfiles").AddColumn("EgressAcknowledgedByUserId").AsString(128).Nullable();
			if (!Schema.Table("WorkforcePayRuleSets").Column("GeofenceMode").Exists())
				Alter.Table("WorkforcePayRuleSets").AddColumn("GeofenceMode").AsInt32().NotNullable().WithDefaultValue(0);
			if (!Schema.Table("WorkforcePayRuleSets").Column("GeofenceRadiusMeters").Exists())
				Alter.Table("WorkforcePayRuleSets").AddColumn("GeofenceRadiusMeters").AsInt32().Nullable();
			if (!Schema.Table("WorkforceTimePunches").Column("GeofenceResult").Exists())
				Alter.Table("WorkforceTimePunches").AddColumn("GeofenceResult").AsInt32().Nullable();
			if (!Schema.Table("WorkforceTimePunches").Column("DistanceMeters").Exists())
				Alter.Table("WorkforceTimePunches").AddColumn("DistanceMeters").AsDecimal(12, 2).Nullable();
			if (!Schema.Table("WorkforceTimePunches").Column("KioskId").Exists())
				Alter.Table("WorkforceTimePunches").AddColumn("KioskId").AsString(36).Nullable();

			if (!Schema.Table("WorkforceTimeClockKiosks").Exists())
			{
				Create.Table("WorkforceTimeClockKiosks")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("DepartmentGroupId").AsInt32().Nullable()
					.WithColumn("CodeSecret").AsString(100).NotNullable()
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceTimeClockKiosks_DepartmentId' AND object_id = OBJECT_ID('dbo.WorkforceTimeClockKiosks')) CREATE INDEX [IX_WorkforceTimeClockKiosks_DepartmentId] ON [dbo].[WorkforceTimeClockKiosks] ([DepartmentId]);");
		}

		public override void Down()
		{
			if (Schema.Table("WorkforceTimeClockKiosks").Exists())
				Delete.Table("WorkforceTimeClockKiosks");
			DropColumn("WorkforceTimePunches", "KioskId");
			DropColumn("WorkforceTimePunches", "DistanceMeters");
			DropColumn("WorkforceTimePunches", "GeofenceResult");
			DropColumn("WorkforcePayRuleSets", "GeofenceRadiusMeters");
			DropDefaultedColumn("WorkforcePayRuleSets", "GeofenceMode");
			DropColumn("WorkforcePayrollExportProfiles", "EgressAcknowledgedByUserId");
			DropColumn("WorkforcePayrollExportProfiles", "EgressAcknowledgedOn");
			DropColumn("WorkforceTimecards", "ApprovalRequestId");
			DropColumn("WorkforceTimeEntries", "ShiftDayId");
			DropColumn("WorkforceWorkEntries", "ShiftDayId");
			DropColumn("WorkforceWorkEntries", "TimecardLineId");
		}

		private void DropColumn(string table, string column)
		{
			if (Schema.Table(table).Exists() && Schema.Table(table).Column(column).Exists())
				Delete.Column(column).FromTable(table);
		}

		private void DropDefaultedColumn(string table, string column)
		{
			if (!Schema.Table(table).Exists() || !Schema.Table(table).Column(column).Exists()) return;
			Execute.Sql($@"DECLARE @name sysname = (SELECT dc.name FROM sys.default_constraints dc
	INNER JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
	WHERE dc.parent_object_id = OBJECT_ID('{table}') AND c.name = '{column}');
IF @name IS NOT NULL EXEC('ALTER TABLE {table} DROP CONSTRAINT [' + @name + ']');");
			Delete.Column(column).FromTable(table);
		}
	}
}
