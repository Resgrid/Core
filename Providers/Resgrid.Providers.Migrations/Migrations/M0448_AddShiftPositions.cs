using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM3 positions and the role coverage hierarchy (free tier D28, shifts-scheduling-modernization-plan.md SM3, R09, R10, R22, VS16):
	/// <list type="bullet">
	/// <item>ShiftPositions: seats on a shift (optionally per shift group and unit) needing a personnel role, with a minimum count, a time-of-day
	/// window and the qualification mode (Warn, Block; SF-21). A seat without a unit is a minimum complement (D28);</item>
	/// <item>PersonnelRoleCoverages: which role can fill a seat needing another, acting or not, with the acting pay code (read by SM7); unique per
	/// department, role and covered role.</item>
	/// </list>
	/// Operational data only. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(448)]
	public class M0448_AddShiftPositions : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("ShiftPositions").Exists())
			{
				Create.Table("ShiftPositions")
					.WithColumn("ShiftPositionId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().NotNullable()
					.WithColumn("DepartmentGroupId").AsInt32().Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("RequiredRoleId").AsInt32().Nullable()
					.WithColumn("UnitId").AsInt32().Nullable()
					.WithColumn("MinimumCount").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("IsRequired").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("QualificationMode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ActiveFromMinute").AsInt32().Nullable()
					.WithColumn("ActiveToMinute").AsInt32().Nullable()
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftPositions_Dept_Shift' AND object_id = OBJECT_ID('dbo.ShiftPositions')) CREATE INDEX [IX_ShiftPositions_Dept_Shift] ON [dbo].[ShiftPositions] ([DepartmentId], [ShiftId]);");

			if (!Schema.Table("PersonnelRoleCoverages").Exists())
			{
				Create.Table("PersonnelRoleCoverages")
					.WithColumn("PersonnelRoleCoverageId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("RoleId").AsInt32().NotNullable()
					.WithColumn("CoversRoleId").AsInt32().NotNullable()
					.WithColumn("IsActing").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("PayCode").AsString(32).Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PersonnelRoleCoverages_Dept_Role_Covers' AND object_id = OBJECT_ID('dbo.PersonnelRoleCoverages')) CREATE UNIQUE INDEX [UX_PersonnelRoleCoverages_Dept_Role_Covers] ON [dbo].[PersonnelRoleCoverages] ([DepartmentId], [RoleId], [CoversRoleId]);");
		}

		public override void Down()
		{
			if (Schema.Table("PersonnelRoleCoverages").Exists())
				Delete.Table("PersonnelRoleCoverages");
			if (Schema.Table("ShiftPositions").Exists())
				Delete.Table("ShiftPositions");
		}
	}
}
