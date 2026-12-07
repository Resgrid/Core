using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shift-driven staffing (shifts plan §13, slice SA): ShiftDutyStaffingChanges, one row per duty window (a member on one shift
	/// day) with what was done at its start and end. The unique window key (department, source, member, window start) is the claim
	/// that stops two passes changing one member twice; the filtered open index serves the worker's pass. Ids, instants and outcomes
	/// only. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(440)]
	public class M0440_AddShiftDutyStaffingChanges : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF OBJECT_ID('dbo.ShiftDutyStaffingChanges', 'U') IS NULL
	CREATE TABLE [dbo].[ShiftDutyStaffingChanges] (
		[ShiftDutyStaffingChangeId] int IDENTITY(1,1) NOT NULL,
		[DepartmentId] int NOT NULL,
		[SourceKind] int NOT NULL,
		[SourceId] int NOT NULL,
		[ShiftId] int NOT NULL,
		[UserId] nvarchar(128) NOT NULL,
		[WindowStartsOnUtc] datetime2 NOT NULL,
		[WindowEndsOnUtc] datetime2 NOT NULL,
		[StartOutcome] int NOT NULL,
		[StartDueOnUtc] datetime2 NOT NULL,
		[StartedOnUtc] datetime2 NULL,
		[StartUserStateId] int NULL,
		[EndOutcome] int NULL,
		[EndDueOnUtc] datetime2 NULL,
		[EndedOnUtc] datetime2 NULL,
		[EndUserStateId] int NULL,
		[DeferredSinceUtc] datetime2 NULL,
		[Attempts] int NOT NULL CONSTRAINT [DF_ShiftDutyStaffingChanges_Attempts] DEFAULT (0),
		[UpdatedOnUtc] datetime2 NOT NULL,
		CONSTRAINT [PK_ShiftDutyStaffingChanges] PRIMARY KEY CLUSTERED ([ShiftDutyStaffingChangeId])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftDutyStaffingChanges_Window' AND object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_ShiftDutyStaffingChanges_Window] ON [dbo].[ShiftDutyStaffingChanges] ([DepartmentId], [SourceKind], [SourceId], [UserId], [WindowStartsOnUtc]);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftDutyStaffingChanges_Open' AND object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges'))
	CREATE NONCLUSTERED INDEX [IX_ShiftDutyStaffingChanges_Open] ON [dbo].[ShiftDutyStaffingChanges] ([DepartmentId]) WHERE [EndOutcome] IS NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftDutyStaffingChanges_Window_Start' AND object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges'))
	CREATE NONCLUSTERED INDEX [IX_ShiftDutyStaffingChanges_Window_Start] ON [dbo].[ShiftDutyStaffingChanges] ([DepartmentId], [WindowStartsOnUtc]);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftDutyStaffingChanges_StartUserState' AND object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges'))
	CREATE NONCLUSTERED INDEX [IX_ShiftDutyStaffingChanges_StartUserState] ON [dbo].[ShiftDutyStaffingChanges] ([DepartmentId], [StartUserStateId]) WHERE [StartUserStateId] IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftDutyStaffingChanges_EndUserState' AND object_id = OBJECT_ID('dbo.ShiftDutyStaffingChanges'))
	CREATE NONCLUSTERED INDEX [IX_ShiftDutyStaffingChanges_EndUserState] ON [dbo].[ShiftDutyStaffingChanges] ([DepartmentId], [EndUserStateId]) WHERE [EndUserStateId] IS NOT NULL;");
		}

		public override void Down()
		{
			Execute.Sql("IF OBJECT_ID('dbo.ShiftDutyStaffingChanges', 'U') IS NOT NULL DROP TABLE [dbo].[ShiftDutyStaffingChanges];");
		}
	}
}
