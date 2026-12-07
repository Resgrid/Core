using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM4 look-ahead coverage analyzer (free, shifts-scheduling-modernization-plan.md SM4, SF-11, VS17, VS18):
	/// <list type="bullet">
	/// <item>ShiftCoverageAlerts: one row per department and need fingerprint (shift day, kind, group, role, position) with the required and
	/// filled counts, first/last seen, when schedulers were told and when it was resolved;</item>
	/// <item>the Shifts.Coverage flag, seeded on (rollout and kill switch).</item>
	/// </list>
	/// Operational data only. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(451)]
	public class M0451_AddShiftCoverageAlerts : Migration
	{
		public const string FlagKey = "Shifts.Coverage";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts coverage look-ahead', 'Shifts look-ahead coverage analyzer and shortfall alerts (SM4) rollout and kill switch. Off: the coverage page and v4 routes are hidden and the analyzer worker skips the department; alerts already written stay. Seeded on.', 'Shifts', 1);");

			if (!Schema.Table("ShiftCoverageAlerts").Exists())
			{
				Create.Table("ShiftCoverageAlerts")
					.WithColumn("ShiftCoverageAlertId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().NotNullable()
					.WithColumn("ShiftDayId").AsInt32().NotNullable()
					.WithColumn("Day").AsDateTime2().NotNullable()
					.WithColumn("StartsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("EndsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("DepartmentGroupId").AsInt32().Nullable()
					.WithColumn("RoleId").AsInt32().Nullable()
					.WithColumn("ShiftPositionId").AsInt32().Nullable()
					.WithColumn("Required").AsInt32().NotNullable()
					.WithColumn("Filled").AsInt32().NotNullable()
					.WithColumn("Fingerprint").AsString(128).NotNullable()
					.WithColumn("FirstSeenOn").AsDateTime2().NotNullable()
					.WithColumn("LastSeenOn").AsDateTime2().NotNullable()
					.WithColumn("NotifiedOn").AsDateTime2().Nullable()
					.WithColumn("ResolvedOn").AsDateTime2().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftCoverageAlerts_Dept_Fingerprint' AND object_id = OBJECT_ID('dbo.ShiftCoverageAlerts')) CREATE UNIQUE INDEX [UX_ShiftCoverageAlerts_Dept_Fingerprint] ON [dbo].[ShiftCoverageAlerts] ([DepartmentId], [Fingerprint]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftCoverageAlerts_Dept_Day' AND object_id = OBJECT_ID('dbo.ShiftCoverageAlerts')) CREATE INDEX [IX_ShiftCoverageAlerts_Dept_Day] ON [dbo].[ShiftCoverageAlerts] ([DepartmentId], [Day]) INCLUDE ([ResolvedOn]);");
		}

		public override void Down()
		{
			if (Schema.Table("ShiftCoverageAlerts").Exists())
				Delete.Table("ShiftCoverageAlerts");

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
