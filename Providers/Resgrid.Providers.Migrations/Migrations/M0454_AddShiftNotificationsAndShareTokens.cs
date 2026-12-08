using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM1 rest (shifts-scheduling-modernization-plan.md SM1):
	/// <list type="bullet">
	/// <item>ShiftDutyStaffingChanges.SourceKey: the text source id of a duty window (the WorkshiftDayId of a static shift crew day, D6), part
	/// of the unique window key, so shift-driven staffing can cover static crews. Existing rows get '' (shift days keep their int SourceId);</item>
	/// <item>ShiftNotificationPreferences: a member's shift-notice opt-outs and digest choice (SF-19);</item>
	/// <item>ShiftNotificationQueue: shift notices held past quiet hours or for a member's digest;</item>
	/// <item>RosterShareTokens: hashed, revocable bearer tokens for calendar feeds (VS49) and, from SM2, live roster links and station
	/// displays. Only the SHA-256 of a token is stored.</item>
	/// </list>
	/// Operational data only. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(454)]
	public class M0454_AddShiftNotificationsAndShareTokens : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF COL_LENGTH('dbo.ShiftDutyStaffingChanges', 'SourceKey') IS NULL
	ALTER TABLE [dbo].[ShiftDutyStaffingChanges] ADD [SourceKey] nvarchar(128) NOT NULL CONSTRAINT [DF_ShiftDutyStaffingChanges_SourceKey] DEFAULT (N'');");

			Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes i WHERE i.name = 'UX_ShiftDutyStaffingChanges_Window' AND i.object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges'))
	AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
		JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
		WHERE i.name = 'UX_ShiftDutyStaffingChanges_Window' AND i.object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges') AND c.name = 'SourceKey')
	DROP INDEX [UX_ShiftDutyStaffingChanges_Window] ON [dbo].[ShiftDutyStaffingChanges];

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftDutyStaffingChanges_Window' AND object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_ShiftDutyStaffingChanges_Window] ON [dbo].[ShiftDutyStaffingChanges] ([DepartmentId], [SourceKind], [SourceId], [SourceKey], [UserId], [WindowStartsOnUtc]);");

			Execute.Sql(@"
IF OBJECT_ID('dbo.ShiftNotificationPreferences', 'U') IS NULL
	CREATE TABLE [dbo].[ShiftNotificationPreferences] (
		[ShiftNotificationPreferenceId] int IDENTITY(1,1) NOT NULL,
		[DepartmentId] int NOT NULL,
		[UserId] nvarchar(128) NOT NULL,
		[OptOutCategories] int NOT NULL CONSTRAINT [DF_ShiftNotificationPreferences_OptOut] DEFAULT (0),
		[Digest] bit NOT NULL CONSTRAINT [DF_ShiftNotificationPreferences_Digest] DEFAULT (0),
		[UpdatedOnUtc] datetime2 NOT NULL,
		CONSTRAINT [PK_ShiftNotificationPreferences] PRIMARY KEY CLUSTERED ([ShiftNotificationPreferenceId])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftNotificationPreferences_Dept_User' AND object_id = OBJECT_ID('dbo.ShiftNotificationPreferences'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_ShiftNotificationPreferences_Dept_User] ON [dbo].[ShiftNotificationPreferences] ([DepartmentId], [UserId]);");

			Execute.Sql(@"
IF OBJECT_ID('dbo.ShiftNotificationQueue', 'U') IS NULL
	CREATE TABLE [dbo].[ShiftNotificationQueue] (
		[ShiftNotificationQueueEntryId] int IDENTITY(1,1) NOT NULL,
		[DepartmentId] int NOT NULL,
		[UserId] nvarchar(128) NOT NULL,
		[Category] int NOT NULL,
		[Decision] int NOT NULL,
		[Title] nvarchar(200) NULL,
		[Message] nvarchar(2000) NOT NULL,
		[EventCode] nvarchar(64) NULL,
		[ShiftId] int NULL,
		[ShiftDayId] int NULL,
		[CreatedOnUtc] datetime2 NOT NULL,
		[DueOnUtc] datetime2 NOT NULL,
		CONSTRAINT [PK_ShiftNotificationQueue] PRIMARY KEY CLUSTERED ([ShiftNotificationQueueEntryId])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftNotificationQueue_Due' AND object_id = OBJECT_ID('dbo.ShiftNotificationQueue'))
	CREATE NONCLUSTERED INDEX [IX_ShiftNotificationQueue_Due] ON [dbo].[ShiftNotificationQueue] ([DueOnUtc]) INCLUDE ([DepartmentId], [UserId]);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftNotificationQueue_Dept_User' AND object_id = OBJECT_ID('dbo.ShiftNotificationQueue'))
	CREATE NONCLUSTERED INDEX [IX_ShiftNotificationQueue_Dept_User] ON [dbo].[ShiftNotificationQueue] ([DepartmentId], [UserId]);");

			Execute.Sql(@"
IF OBJECT_ID('dbo.RosterShareTokens', 'U') IS NULL
	CREATE TABLE [dbo].[RosterShareTokens] (
		[RosterShareTokenId] int IDENTITY(1,1) NOT NULL,
		[DepartmentId] int NOT NULL,
		[Kind] int NOT NULL,
		[UserId] nvarchar(128) NULL,
		[TokenHash] varchar(64) NOT NULL,
		[TokenPrefix] nvarchar(16) NULL,
		[Name] nvarchar(200) NULL,
		[ScopeJson] nvarchar(4000) NULL,
		[CreatedByUserId] nvarchar(128) NULL,
		[CreatedOnUtc] datetime2 NOT NULL,
		[ExpiresOnUtc] datetime2 NULL,
		[RevokedOnUtc] datetime2 NULL,
		[RevokedByUserId] nvarchar(128) NULL,
		[LastUsedOnUtc] datetime2 NULL,
		[UseCount] int NOT NULL CONSTRAINT [DF_RosterShareTokens_UseCount] DEFAULT (0),
		CONSTRAINT [PK_RosterShareTokens] PRIMARY KEY CLUSTERED ([RosterShareTokenId])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_RosterShareTokens_TokenHash' AND object_id = OBJECT_ID('dbo.RosterShareTokens'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_RosterShareTokens_TokenHash] ON [dbo].[RosterShareTokens] ([TokenHash]);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RosterShareTokens_Dept_Kind' AND object_id = OBJECT_ID('dbo.RosterShareTokens'))
	CREATE NONCLUSTERED INDEX [IX_RosterShareTokens_Dept_Kind] ON [dbo].[RosterShareTokens] ([DepartmentId], [Kind]) INCLUDE ([UserId], [RevokedOnUtc]);");
		}

		public override void Down()
		{
			Execute.Sql("IF OBJECT_ID('dbo.RosterShareTokens', 'U') IS NOT NULL DROP TABLE [dbo].[RosterShareTokens];");
			Execute.Sql("IF OBJECT_ID('dbo.ShiftNotificationQueue', 'U') IS NOT NULL DROP TABLE [dbo].[ShiftNotificationQueue];");
			Execute.Sql("IF OBJECT_ID('dbo.ShiftNotificationPreferences', 'U') IS NOT NULL DROP TABLE [dbo].[ShiftNotificationPreferences];");

			// Static-crew windows cannot be keyed without SourceKey: they go before the old key comes back.
			Execute.Sql(@"
IF COL_LENGTH('dbo.ShiftDutyStaffingChanges', 'SourceKey') IS NOT NULL
BEGIN
	DELETE FROM [dbo].[ShiftDutyStaffingChanges] WHERE [SourceKind] = 2;
	IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftDutyStaffingChanges_Window' AND object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges'))
		DROP INDEX [UX_ShiftDutyStaffingChanges_Window] ON [dbo].[ShiftDutyStaffingChanges];
	ALTER TABLE [dbo].[ShiftDutyStaffingChanges] DROP CONSTRAINT [DF_ShiftDutyStaffingChanges_SourceKey];
	ALTER TABLE [dbo].[ShiftDutyStaffingChanges] DROP COLUMN [SourceKey];
	CREATE UNIQUE NONCLUSTERED INDEX [UX_ShiftDutyStaffingChanges_Window] ON [dbo].[ShiftDutyStaffingChanges] ([DepartmentId], [SourceKind], [SourceId], [UserId], [WindowStartsOnUtc]);
END");
		}
	}
}
