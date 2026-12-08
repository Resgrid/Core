using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM3 rotations (free tier D28, shifts-scheduling-modernization-plan.md SM3, R01, R02):
	/// <list type="bullet">
	/// <item>RotationPatterns: a department's work/off grids (crews, cycle, grid text, preset key, version);</item>
	/// <item>ShiftRotations: one per shift (D8: a platoon is an ordinary Shift), binding it to a pattern's crew from an anchor date, with the
	/// rolling generation horizon and the last date generated;</item>
	/// <item>ShiftDayExceptions: skipped, holiday and moved rotation days, one per shift and date;</item>
	/// <item>ReliefRules, ReliefRuleMembers and ShiftReliefDays: Kelly days (one tour in N off, staggered by member relief group) and the
	/// ledger of relief days granted, unique per rule, member and date;</item>
	/// <item>the Shifts.Rotations flag, seeded on (rollout and kill switch).</item>
	/// </list>
	/// Every column is operational (no free text beyond the exception note), so nothing is catalogued for Advanced Data Protection. No foreign
	/// keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(447)]
	public class M0447_AddRotations : Migration
	{
		public const string FlagKey = "Shifts.Rotations";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts rotations', 'Shifts rotations and positions (SM3) rollout and kill switch. Off: the rotation, position and role coverage pages and v4 routes are hidden and the rotation generation worker is skipped; generated shift days and relief days already written stay. Seeded on.', 'Shifts', 1);");

			if (!Schema.Table("RotationPatterns").Exists())
			{
				Create.Table("RotationPatterns")
					.WithColumn("RotationPatternId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("CycleDays").AsInt32().NotNullable()
					.WithColumn("Crews").AsString(250).NotNullable()
					.WithColumn("Grid").AsString(int.MaxValue).NotNullable()
					.WithColumn("PresetKey").AsString(32).Nullable()
					.WithColumn("Version").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable()
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RotationPatterns_Dept' AND object_id = OBJECT_ID('dbo.RotationPatterns')) CREATE INDEX [IX_RotationPatterns_Dept] ON [dbo].[RotationPatterns] ([DepartmentId]);");

			if (!Schema.Table("ShiftRotations").Exists())
			{
				Create.Table("ShiftRotations")
					.WithColumn("ShiftRotationId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().NotNullable()
					.WithColumn("RotationPatternId").AsInt32().NotNullable()
					.WithColumn("Crew").AsString(16).NotNullable()
					.WithColumn("ShiftCode").AsString(4).Nullable()
					.WithColumn("AnchorDate").AsDateTime2().NotNullable()
					.WithColumn("GenerateDaysAhead").AsInt32().NotNullable().WithDefaultValue(400)
					.WithColumn("GeneratedThrough").AsDateTime2().Nullable()
					.WithColumn("PatternVersion").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftRotations_Shift' AND object_id = OBJECT_ID('dbo.ShiftRotations')) CREATE UNIQUE INDEX [UX_ShiftRotations_Shift] ON [dbo].[ShiftRotations] ([ShiftId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftRotations_Dept_Pattern' AND object_id = OBJECT_ID('dbo.ShiftRotations')) CREATE INDEX [IX_ShiftRotations_Dept_Pattern] ON [dbo].[ShiftRotations] ([DepartmentId], [RotationPatternId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftRotations_Active' AND object_id = OBJECT_ID('dbo.ShiftRotations')) CREATE INDEX [IX_ShiftRotations_Active] ON [dbo].[ShiftRotations] ([IsActive], [GeneratedThrough]);");

			if (!Schema.Table("ShiftDayExceptions").Exists())
			{
				Create.Table("ShiftDayExceptions")
					.WithColumn("ShiftDayExceptionId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().NotNullable()
					.WithColumn("Day").AsDateTime2().NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("MovedToDay").AsDateTime2().Nullable()
					.WithColumn("Note").AsString(500).Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftDayExceptions_Shift_Day' AND object_id = OBJECT_ID('dbo.ShiftDayExceptions')) CREATE UNIQUE INDEX [UX_ShiftDayExceptions_Shift_Day] ON [dbo].[ShiftDayExceptions] ([ShiftId], [Day]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftDayExceptions_Dept' AND object_id = OBJECT_ID('dbo.ShiftDayExceptions')) CREATE INDEX [IX_ShiftDayExceptions_Dept] ON [dbo].[ShiftDayExceptions] ([DepartmentId], [ShiftId]);");

			if (!Schema.Table("ReliefRules").Exists())
			{
				Create.Table("ReliefRules")
					.WithColumn("ReliefRuleId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().NotNullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("EveryNthTour").AsInt32().NotNullable()
					.WithColumn("TimeOffTypeId").AsInt32().Nullable()
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("AppliedThrough").AsDateTime2().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReliefRules_Dept_Shift' AND object_id = OBJECT_ID('dbo.ReliefRules')) CREATE INDEX [IX_ReliefRules_Dept_Shift] ON [dbo].[ReliefRules] ([DepartmentId], [ShiftId]);");

			if (!Schema.Table("ReliefRuleMembers").Exists())
			{
				Create.Table("ReliefRuleMembers")
					.WithColumn("ReliefRuleMemberId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ReliefRuleId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("ReliefGroup").AsInt32().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ReliefRuleMembers_Rule_User' AND object_id = OBJECT_ID('dbo.ReliefRuleMembers')) CREATE UNIQUE INDEX [UX_ReliefRuleMembers_Rule_User] ON [dbo].[ReliefRuleMembers] ([ReliefRuleId], [UserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReliefRuleMembers_Dept' AND object_id = OBJECT_ID('dbo.ReliefRuleMembers')) CREATE INDEX [IX_ReliefRuleMembers_Dept] ON [dbo].[ReliefRuleMembers] ([DepartmentId]);");

			if (!Schema.Table("ShiftReliefDays").Exists())
			{
				Create.Table("ShiftReliefDays")
					.WithColumn("ShiftReliefDayId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ReliefRuleId").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Day").AsDateTime2().NotNullable()
					.WithColumn("MemberLeavePeriodId").AsInt32().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CancelledOn").AsDateTime2().Nullable()
					.WithColumn("CancelledByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftReliefDays_Rule_User_Day' AND object_id = OBJECT_ID('dbo.ShiftReliefDays')) CREATE UNIQUE INDEX [UX_ShiftReliefDays_Rule_User_Day] ON [dbo].[ShiftReliefDays] ([ReliefRuleId], [UserId], [Day]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftReliefDays_Dept_Day' AND object_id = OBJECT_ID('dbo.ShiftReliefDays')) CREATE INDEX [IX_ShiftReliefDays_Dept_Day] ON [dbo].[ShiftReliefDays] ([DepartmentId], [Day]);");
		}

		public override void Down()
		{
			foreach (var table in new[] { "ShiftReliefDays", "ReliefRuleMembers", "ReliefRules", "ShiftDayExceptions", "ShiftRotations", "RotationPatterns" })
				if (Schema.Table(table).Exists())
					Delete.Table(table);

			// The flag's overrides, usage, targeting rules and prerequisite edges (either side) reference it: they go first.
			const string flag = "(SELECT [FeatureFlagId] FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "')";
			Execute.Sql("DELETE FROM [FeatureFlagOverrides] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagUsages] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagTargetingRules] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagPrerequisites] WHERE [FeatureFlagId] IN " + flag + " OR [RequiredFeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "';");
		}
	}
}
