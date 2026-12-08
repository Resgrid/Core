using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM2 workspace (free, shifts-scheduling-modernization-plan.md SM2):
	/// <list type="bullet">
	/// <item>ShiftPersons.EffectiveFrom / EffectiveTo: department-local dates (inclusive, null = open) that make a standing roster row
	/// effective-dated, so "From this day on" (VS9) ends one row and starts another instead of rewriting the past;</item>
	/// <item>ShiftTemplates: saved day rosters and shift definitions (ids as JSON) for "apply template" and copy day/week (VS10);</item>
	/// <item>RosterShareViews: views per share token per day (live roster links and station displays), counts only;</item>
	/// <item>the Shifts.Workspace flag, seeded on (staged rollout and kill switch; not a classic fallback).</item>
	/// </list>
	/// Operational data only. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(455)]
	public class M0455_AddShiftWorkspace : Migration
	{
		public const string FlagKey = "Shifts.Workspace";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts workspace', 'Shifts workspace (SM2) staged rollout and kill switch: the roster board, calendar, sign-up board, My schedule, approvals, templates, bulk changes, share links and station displays. Off: the workspace tabs and v4 board routes are hidden; data already written stays. Seeded on.', 'Shifts', 1);");

			Execute.Sql(@"
IF COL_LENGTH('dbo.ShiftPersons', 'EffectiveFrom') IS NULL
	ALTER TABLE [dbo].[ShiftPersons] ADD [EffectiveFrom] date NULL;
IF COL_LENGTH('dbo.ShiftPersons', 'EffectiveTo') IS NULL
	ALTER TABLE [dbo].[ShiftPersons] ADD [EffectiveTo] date NULL;");

			Execute.Sql(@"
IF OBJECT_ID('dbo.ShiftTemplates', 'U') IS NULL
	CREATE TABLE [dbo].[ShiftTemplates] (
		[ShiftTemplateId] int IDENTITY(1,1) NOT NULL,
		[DepartmentId] int NOT NULL,
		[Kind] int NOT NULL,
		[Name] nvarchar(200) NOT NULL,
		[ShiftId] int NULL,
		[DepartmentGroupId] int NULL,
		[PayloadJson] nvarchar(max) NULL,
		[CreatedByUserId] nvarchar(128) NULL,
		[CreatedOnUtc] datetime2 NOT NULL,
		[UpdatedByUserId] nvarchar(128) NULL,
		[UpdatedOnUtc] datetime2 NOT NULL,
		[IsDeleted] bit NOT NULL CONSTRAINT [DF_ShiftTemplates_IsDeleted] DEFAULT (0),
		CONSTRAINT [PK_ShiftTemplates] PRIMARY KEY CLUSTERED ([ShiftTemplateId])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftTemplates_Dept_Kind' AND object_id = OBJECT_ID('dbo.ShiftTemplates'))
	CREATE NONCLUSTERED INDEX [IX_ShiftTemplates_Dept_Kind] ON [dbo].[ShiftTemplates] ([DepartmentId], [Kind]) INCLUDE ([IsDeleted]);");

			Execute.Sql(@"
IF OBJECT_ID('dbo.RosterShareViews', 'U') IS NULL
	CREATE TABLE [dbo].[RosterShareViews] (
		[RosterShareViewId] int IDENTITY(1,1) NOT NULL,
		[RosterShareTokenId] int NOT NULL,
		[DepartmentId] int NOT NULL,
		[Day] date NOT NULL,
		[Views] int NOT NULL CONSTRAINT [DF_RosterShareViews_Views] DEFAULT (0),
		CONSTRAINT [PK_RosterShareViews] PRIMARY KEY CLUSTERED ([RosterShareViewId])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_RosterShareViews_Token_Day' AND object_id = OBJECT_ID('dbo.RosterShareViews'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_RosterShareViews_Token_Day] ON [dbo].[RosterShareViews] ([RosterShareTokenId], [Day]);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RosterShareViews_Dept' AND object_id = OBJECT_ID('dbo.RosterShareViews'))
	CREATE NONCLUSTERED INDEX [IX_RosterShareViews_Dept] ON [dbo].[RosterShareViews] ([DepartmentId], [Day]);");
		}

		public override void Down()
		{
			Execute.Sql("IF OBJECT_ID('dbo.RosterShareViews', 'U') IS NOT NULL DROP TABLE [dbo].[RosterShareViews];");
			Execute.Sql("IF OBJECT_ID('dbo.ShiftTemplates', 'U') IS NOT NULL DROP TABLE [dbo].[ShiftTemplates];");
			Execute.Sql("IF COL_LENGTH('dbo.ShiftPersons', 'EffectiveTo') IS NOT NULL ALTER TABLE [dbo].[ShiftPersons] DROP COLUMN [EffectiveTo];");
			Execute.Sql("IF COL_LENGTH('dbo.ShiftPersons', 'EffectiveFrom') IS NOT NULL ALTER TABLE [dbo].[ShiftPersons] DROP COLUMN [EffectiveFrom];");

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
