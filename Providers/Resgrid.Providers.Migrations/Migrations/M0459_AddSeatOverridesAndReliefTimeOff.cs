using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM3 leftovers (shifts-scheduling-modernization-plan.md SM3, §4.4, §12.3):
	/// <list type="bullet">
	/// <item>ShiftSeatOverrides: a supervisor seated a member whose qualification for a seat is not current, on one shift day (audit type
	/// SeatQualificationOverridden); unique per department, day, position and member;</item>
	/// <item>ShiftReliefDays.TimeOffRequestId: the approved time-off request a relief day was granted as when its rule names a time-off type
	/// (§4.4 "system time-off of type Relief/Kelly");</item>
	/// <item>TimeOffRequests.Source: 0 a member's request, 1 a relief day (owned by the relief ledger).</item>
	/// </list>
	/// Operational data only. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry (each column only
	/// where its table exists: M0442 and M0447 create them).
	/// </summary>
	[Migration(459)]
	public class M0459_AddSeatOverridesAndReliefTimeOff : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("ShiftSeatOverrides").Exists())
			{
				Create.Table("ShiftSeatOverrides")
					.WithColumn("ShiftSeatOverrideId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ShiftDayId").AsInt32().NotNullable()
					.WithColumn("ShiftPositionId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftSeatOverrides_Dept_Day_Position_User' AND object_id = OBJECT_ID('dbo.ShiftSeatOverrides')) CREATE UNIQUE INDEX [UX_ShiftSeatOverrides_Dept_Day_Position_User] ON [dbo].[ShiftSeatOverrides] ([DepartmentId], [ShiftDayId], [ShiftPositionId], [UserId]);");

			if (Schema.Table("ShiftReliefDays").Exists() && !Schema.Table("ShiftReliefDays").Column("TimeOffRequestId").Exists())
				Alter.Table("ShiftReliefDays").AddColumn("TimeOffRequestId").AsInt32().Nullable();

			if (Schema.Table("TimeOffRequests").Exists() && !Schema.Table("TimeOffRequests").Column("Source").Exists())
				Alter.Table("TimeOffRequests").AddColumn("Source").AsInt32().NotNullable().WithDefaultValue(0);
		}

		public override void Down()
		{
			if (Schema.Table("TimeOffRequests").Exists() && Schema.Table("TimeOffRequests").Column("Source").Exists())
			{
				Execute.Sql(@"DECLARE @name sysname = (SELECT dc.name FROM sys.default_constraints dc
	INNER JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
	WHERE dc.parent_object_id = OBJECT_ID('TimeOffRequests') AND c.name = 'Source');
IF @name IS NOT NULL EXEC('ALTER TABLE TimeOffRequests DROP CONSTRAINT [' + @name + ']');");
				Delete.Column("Source").FromTable("TimeOffRequests");
			}
			if (Schema.Table("ShiftReliefDays").Exists() && Schema.Table("ShiftReliefDays").Column("TimeOffRequestId").Exists())
				Delete.Column("TimeOffRequestId").FromTable("ShiftReliefDays");
			if (Schema.Table("ShiftSeatOverrides").Exists())
				Delete.Table("ShiftSeatOverrides");
		}
	}
}
