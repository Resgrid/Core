using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM4 availability (free, shifts-scheduling-modernization-plan.md §4.3, §4.6, SM4, R13, R14, R28, SF-35):
	/// <list type="bullet">
	/// <item>MemberAvailabilities: available, unavailable, preferred and stand-by windows, weekly or one-off, with stand-by response minutes
	/// and an optional staffing level (converted Staffing Schedules keep their ScheduledTaskId);</item>
	/// <item>MemberLaborClasses: a member's labor classes with effective dates;</item>
	/// <item>ShiftSegmentAdjustments: partial, holdover and early-relief segments a supervisor recorded on a shift day;</item>
	/// <item>the Shifts.Availability flag, seeded on (rollout and kill switch).</item>
	/// </list>
	/// Operational data only (§12.5: kind and windows are pinned operational; no free text). No foreign keys; UnlinkedDepartmentCleanup
	/// removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(449)]
	public class M0449_AddMemberAvailability : Migration
	{
		public const string FlagKey = "Shifts.Availability";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts availability', 'Shifts availability, stand-by, labor classes and partial/holdover/early-relief segments (SM4) rollout and kill switch. Off: the availability pages and v4 routes are hidden, availability staffing levels are not applied and segment adjustments are not read by the roster; rows already written stay. Seeded on.', 'Shifts', 1);");

			if (!Schema.Table("MemberAvailabilities").Exists())
			{
				Create.Table("MemberAvailabilities")
					.WithColumn("MemberAvailabilityId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("DaysOfWeek").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("StartMinuteOfDay").AsInt32().Nullable()
					.WithColumn("DurationMinutes").AsInt32().Nullable()
					.WithColumn("EffectiveFrom").AsDateTime2().Nullable()
					.WithColumn("EffectiveTo").AsDateTime2().Nullable()
					.WithColumn("StartsOnUtc").AsDateTime2().Nullable()
					.WithColumn("EndsOnUtc").AsDateTime2().Nullable()
					.WithColumn("ResponseMinutes").AsInt32().Nullable()
					.WithColumn("StaffingLevel").AsInt32().Nullable()
					.WithColumn("Source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ScheduledTaskId").AsInt32().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable()
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MemberAvailabilities_Dept_User' AND object_id = OBJECT_ID('dbo.MemberAvailabilities')) CREATE INDEX [IX_MemberAvailabilities_Dept_User] ON [dbo].[MemberAvailabilities] ([DepartmentId], [UserId]) INCLUDE ([IsDeleted]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MemberAvailabilities_Dept_Window' AND object_id = OBJECT_ID('dbo.MemberAvailabilities')) CREATE INDEX [IX_MemberAvailabilities_Dept_Window] ON [dbo].[MemberAvailabilities] ([DepartmentId], [StartsOnUtc], [EndsOnUtc]) INCLUDE ([DaysOfWeek], [IsDeleted]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MemberAvailabilities_StaffingLevel' AND object_id = OBJECT_ID('dbo.MemberAvailabilities')) CREATE INDEX [IX_MemberAvailabilities_StaffingLevel] ON [dbo].[MemberAvailabilities] ([DepartmentId]) WHERE [StaffingLevel] IS NOT NULL AND [IsDeleted] = 0;");

			if (!Schema.Table("MemberLaborClasses").Exists())
			{
				Create.Table("MemberLaborClasses")
					.WithColumn("MemberLaborClassId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("ClassKind").AsInt32().NotNullable()
					.WithColumn("CustomName").AsString(50).Nullable()
					.WithColumn("EffectiveFrom").AsDateTime2().Nullable()
					.WithColumn("EffectiveTo").AsDateTime2().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MemberLaborClasses_Dept_User' AND object_id = OBJECT_ID('dbo.MemberLaborClasses')) CREATE INDEX [IX_MemberLaborClasses_Dept_User] ON [dbo].[MemberLaborClasses] ([DepartmentId], [UserId]);");

			if (!Schema.Table("ShiftSegmentAdjustments").Exists())
			{
				Create.Table("ShiftSegmentAdjustments")
					.WithColumn("ShiftSegmentAdjustmentId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().NotNullable()
					.WithColumn("ShiftDayId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("DepartmentGroupId").AsInt32().Nullable()
					.WithColumn("StartsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("EndsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable()
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftSegmentAdjustments_Dept_Day' AND object_id = OBJECT_ID('dbo.ShiftSegmentAdjustments')) CREATE INDEX [IX_ShiftSegmentAdjustments_Dept_Day] ON [dbo].[ShiftSegmentAdjustments] ([DepartmentId], [ShiftDayId]) INCLUDE ([IsDeleted]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftSegmentAdjustments_Dept_Window' AND object_id = OBJECT_ID('dbo.ShiftSegmentAdjustments')) CREATE INDEX [IX_ShiftSegmentAdjustments_Dept_Window] ON [dbo].[ShiftSegmentAdjustments] ([DepartmentId], [StartsOnUtc], [EndsOnUtc]);");
		}

		public override void Down()
		{
			foreach (var table in new[] { "ShiftSegmentAdjustments", "MemberLaborClasses", "MemberAvailabilities" })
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
