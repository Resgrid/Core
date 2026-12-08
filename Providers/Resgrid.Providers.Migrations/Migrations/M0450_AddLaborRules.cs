using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM4 labor rules as data (free safety kinds, shifts-scheduling-modernization-plan.md §4.12, SM4, R11, R12, R26):
	/// <list type="bullet">
	/// <item>LaborRuleSets: a department's packs (NWCG, EU WTD, UK WTR, Canada, fatigue basics, custom) with a version, an effective date and
	/// the member classes they apply to;</item>
	/// <item>LaborRules: one row per rule (kind, JSON parameters, severity, the points it is checked at);</item>
	/// <item>LaborRuleOverrides: append-only record of Block and RequireReason findings someone went ahead with; the reason is ADP catalog
	/// 43 (laborruleoverrides.reason, sealed in protected departments with the IsProtected marker);</item>
	/// <item>LaborRuleOptOuts: working-time opt-outs (EU WTD art. 22 / UK WTR reg. 5), dates only;</item>
	/// <item>the Shifts.LaborRules flag, seeded on (rollout and kill switch; a department without a rule set evaluates nothing).</item>
	/// </list>
	/// No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(450)]
	public class M0450_AddLaborRules : Migration
	{
		public const string FlagKey = "Shifts.LaborRules";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts labor rules', 'Shifts labor and rest rules (SM4) rollout and kill switch. Off: the labor rules pages and v4 routes are hidden and no rule is evaluated at sign-up, assignment or trade; rule sets, overrides and opt-outs already written stay. Seeded on (a department evaluates nothing until it adds a rule set).', 'Shifts', 1);");

			if (!Schema.Table("LaborRuleSets").Exists())
			{
				Create.Table("LaborRuleSets")
					.WithColumn("LaborRuleSetId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("PackKey").AsString(32).NotNullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Version").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("EffectiveFrom").AsDateTime2().NotNullable()
					.WithColumn("AppliesToClasses").AsString(200).Nullable()
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable()
					.WithColumn("IsDeleted").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LaborRuleSets_Dept' AND object_id = OBJECT_ID('dbo.LaborRuleSets')) CREATE INDEX [IX_LaborRuleSets_Dept] ON [dbo].[LaborRuleSets] ([DepartmentId]) INCLUDE ([IsDeleted], [IsActive]);");

			if (!Schema.Table("LaborRules").Exists())
			{
				Create.Table("LaborRules")
					.WithColumn("LaborRuleId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("LaborRuleSetId").AsInt32().NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("Parameters").AsString(2000).Nullable()
					.WithColumn("Severity").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("AppliesAt").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LaborRules_Dept_Set' AND object_id = OBJECT_ID('dbo.LaborRules')) CREATE INDEX [IX_LaborRules_Dept_Set] ON [dbo].[LaborRules] ([DepartmentId], [LaborRuleSetId]);");

			if (!Schema.Table("LaborRuleOverrides").Exists())
			{
				Create.Table("LaborRuleOverrides")
					.WithColumn("LaborRuleOverrideId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("LaborRuleSetId").AsInt32().NotNullable()
					.WithColumn("RuleSetVersion").AsInt32().NotNullable()
					.WithColumn("LaborRuleId").AsInt32().NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("Severity").AsInt32().NotNullable()
					.WithColumn("Point").AsInt32().NotNullable()
					.WithColumn("SubjectUserId").AsString(128).NotNullable()
					.WithColumn("SubjectKind").AsString(32).NotNullable()
					.WithColumn("SubjectId").AsString(64).Nullable()
					.WithColumn("Measure").AsString(64).Nullable()
					.WithColumn("Reason").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ProtectedCatalogVersion").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("OverriddenByUserId").AsString(128).NotNullable()
					.WithColumn("OverriddenOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LaborRuleOverrides_Dept_On' AND object_id = OBJECT_ID('dbo.LaborRuleOverrides')) CREATE INDEX [IX_LaborRuleOverrides_Dept_On] ON [dbo].[LaborRuleOverrides] ([DepartmentId], [OverriddenOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LaborRuleOverrides_Dept_User' AND object_id = OBJECT_ID('dbo.LaborRuleOverrides')) CREATE INDEX [IX_LaborRuleOverrides_Dept_User] ON [dbo].[LaborRuleOverrides] ([DepartmentId], [SubjectUserId]);");

			if (!Schema.Table("LaborRuleOptOuts").Exists())
			{
				Create.Table("LaborRuleOptOuts")
					.WithColumn("LaborRuleOptOutId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("SignedOn").AsDateTime2().NotNullable()
					.WithColumn("WithdrawnOn").AsDateTime2().Nullable()
					.WithColumn("RecordedByUserId").AsString(128).Nullable()
					.WithColumn("RecordedOn").AsDateTime2().NotNullable()
					.WithColumn("WithdrawnByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_LaborRuleOptOuts_Dept_User' AND object_id = OBJECT_ID('dbo.LaborRuleOptOuts')) CREATE INDEX [IX_LaborRuleOptOuts_Dept_User] ON [dbo].[LaborRuleOptOuts] ([DepartmentId], [UserId]);");
			// One opt-out of a kind in force per member: a concurrent second record loses on the insert (LaborRuleErrors.OptOutExists).
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_LaborRuleOptOuts_InForce' AND object_id = OBJECT_ID('dbo.LaborRuleOptOuts')) CREATE UNIQUE INDEX [UX_LaborRuleOptOuts_InForce] ON [dbo].[LaborRuleOptOuts] ([DepartmentId], [UserId], [Kind]) WHERE [WithdrawnOn] IS NULL;");
		}

		public override void Down()
		{
			foreach (var table in new[] { "LaborRuleOptOuts", "LaborRuleOverrides", "LaborRules", "LaborRuleSets" })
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
