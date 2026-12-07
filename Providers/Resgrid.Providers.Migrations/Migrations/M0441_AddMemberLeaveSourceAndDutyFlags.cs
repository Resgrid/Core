using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shared leave record (shifts plan §4.7, D45): MemberLeavePeriods becomes the one "member is away" record that Shifts, staffing
	/// automation, approvals and training read. Source (0 manual, 1 Shifts time off), TimeOffRequestId (the approved request that wrote
	/// the period; at most one period per request), PausesTraining (training due dates pause) and OffDuty (off rosters and staffing
	/// automation). Existing rows were all entered for training: they keep pausing training and are off duty except light duty (Kind 3),
	/// backfilled only when the column is first added. Guarded for safe retry.
	/// </summary>
	[Migration(441)]
	public class M0441_AddMemberLeaveSourceAndDutyFlags : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF COL_LENGTH('dbo.MemberLeavePeriods', 'Source') IS NULL
	ALTER TABLE [dbo].[MemberLeavePeriods] ADD [Source] int NOT NULL CONSTRAINT [DF_MemberLeavePeriods_Source] DEFAULT (0);

IF COL_LENGTH('dbo.MemberLeavePeriods', 'TimeOffRequestId') IS NULL
	ALTER TABLE [dbo].[MemberLeavePeriods] ADD [TimeOffRequestId] int NULL;

IF COL_LENGTH('dbo.MemberLeavePeriods', 'PausesTraining') IS NULL
	ALTER TABLE [dbo].[MemberLeavePeriods] ADD [PausesTraining] bit NOT NULL CONSTRAINT [DF_MemberLeavePeriods_PausesTraining] DEFAULT (1);

IF COL_LENGTH('dbo.MemberLeavePeriods', 'OffDuty') IS NULL
BEGIN
	ALTER TABLE [dbo].[MemberLeavePeriods] ADD [OffDuty] bit NOT NULL CONSTRAINT [DF_MemberLeavePeriods_OffDuty] DEFAULT (1);
	EXEC('UPDATE [dbo].[MemberLeavePeriods] SET [OffDuty] = 0 WHERE [Kind] = 3');
END");

			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_MemberLeavePeriods_TimeOffRequest' AND object_id = OBJECT_ID('dbo.MemberLeavePeriods'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_MemberLeavePeriods_TimeOffRequest] ON [dbo].[MemberLeavePeriods] ([DepartmentId], [TimeOffRequestId])
		WHERE [TimeOffRequestId] IS NOT NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MemberLeavePeriods_Department_Starts' AND object_id = OBJECT_ID('dbo.MemberLeavePeriods'))
	CREATE NONCLUSTERED INDEX [IX_MemberLeavePeriods_Department_Starts] ON [dbo].[MemberLeavePeriods] ([DepartmentId], [StartsOn]) INCLUDE ([EndsOn], [OffDuty]);");
		}

		public override void Down()
		{
			Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MemberLeavePeriods_Department_Starts' AND object_id = OBJECT_ID('dbo.MemberLeavePeriods'))
	DROP INDEX [IX_MemberLeavePeriods_Department_Starts] ON [dbo].[MemberLeavePeriods];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_MemberLeavePeriods_TimeOffRequest' AND object_id = OBJECT_ID('dbo.MemberLeavePeriods'))
	DROP INDEX [UX_MemberLeavePeriods_TimeOffRequest] ON [dbo].[MemberLeavePeriods];
IF COL_LENGTH('dbo.MemberLeavePeriods', 'OffDuty') IS NOT NULL
BEGIN
	ALTER TABLE [dbo].[MemberLeavePeriods] DROP CONSTRAINT [DF_MemberLeavePeriods_OffDuty];
	ALTER TABLE [dbo].[MemberLeavePeriods] DROP COLUMN [OffDuty];
END
IF COL_LENGTH('dbo.MemberLeavePeriods', 'PausesTraining') IS NOT NULL
BEGIN
	ALTER TABLE [dbo].[MemberLeavePeriods] DROP CONSTRAINT [DF_MemberLeavePeriods_PausesTraining];
	ALTER TABLE [dbo].[MemberLeavePeriods] DROP COLUMN [PausesTraining];
END
IF COL_LENGTH('dbo.MemberLeavePeriods', 'TimeOffRequestId') IS NOT NULL
	ALTER TABLE [dbo].[MemberLeavePeriods] DROP COLUMN [TimeOffRequestId];
IF COL_LENGTH('dbo.MemberLeavePeriods', 'Source') IS NOT NULL
BEGIN
	ALTER TABLE [dbo].[MemberLeavePeriods] DROP CONSTRAINT [DF_MemberLeavePeriods_Source];
	ALTER TABLE [dbo].[MemberLeavePeriods] DROP COLUMN [Source];
END");
		}
	}
}
