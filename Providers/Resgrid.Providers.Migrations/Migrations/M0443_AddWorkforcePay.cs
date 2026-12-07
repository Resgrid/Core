using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM7 time and pay (shifts-scheduling-modernization-plan.md §4.7-§4.17, §14): pay codes, pay calendars, rule sets (FLSA 7(k),
	/// 40-hour and contract presets; RulesJson), member pay setup, timecards with their entries and append-only events, web time clock punches,
	/// leave / comp-time banks with their rules and append-only ledger, payroll export profiles and immutable export batches. Content columns are
	/// wholly private JSON (ADP catalog 42, sealed for protected departments with the IsProtected marker). EmployeeCompensationProfiles gains
	/// UserId for the member scope (CompensationScopes.Member): Workforce Pro writes member pay rates there and Business Ops reads them, so a
	/// department with both add-ons enters a rate once. Flags Workforce.Timecards, .TimeClock, .Accruals and .PayrollExport (children of
	/// Workforce.Pro) seeded off. GUID text ids; no foreign keys (UnlinkedDepartmentCleanup removes the rows). Existence-guarded for safe retry.
	/// </summary>
	[Migration(443)]
	public class M0443_AddWorkforcePay : Migration
	{
		public override void Up()
		{
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Workforce.Timecards') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Workforce.Timecards', 'Workforce Pro timecards and pay', 'Workforce Pro time and pay (SM7) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: pay setup, timecards, the labor cost report, their v4 routes and the pay sweep are hidden or skipped; the data is kept. Seeded off.', 'Workforce', 0);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Workforce.TimeClock') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Workforce.TimeClock', 'Workforce Pro time clock', 'Workforce Pro web time clock (SM7), a child of Workforce.Timecards. Off: punches are hidden and refused; timecards build from the roster only. Seeded off.', 'Workforce', 0);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Workforce.Accruals') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Workforce.Accruals', 'Workforce Pro leave banks', 'Workforce Pro leave and comp-time banks (SM7), a child of Workforce.Timecards. Off: balances, grants and payouts are hidden or skipped; the ledger is kept. Seeded off.', 'Workforce', 0);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Workforce.PayrollExport') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Workforce.PayrollExport', 'Workforce Pro payroll export', 'Workforce Pro payroll export batches (SM7), a child of Workforce.Timecards. Off: export profiles and batches are hidden and refused; past batches are kept. Seeded off.', 'Workforce', 0);");

			if (!Schema.Table("WorkforcePayCodes").Exists())
			{
				Create.Table("WorkforcePayCodes")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Code").AsString(20).NotNullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Category").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Basis").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Multiplier").AsDecimal(18, 4).NotNullable().WithDefaultValue(1m)
					.WithColumn("FlatAmount").AsDecimal(18, 4).Nullable()
					.WithColumn("ExternalCode").AsString(50).Nullable()
					.WithColumn("CostingPayCode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("CountsAsHoursWorked").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("IsPaid").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("AccrualBankId").AsString(36).Nullable()
					.WithColumn("Color").AsString(20).Nullable()
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("SystemKey").AsString(50).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePayCodes_Dept_Sort' AND object_id = OBJECT_ID('dbo.WorkforcePayCodes')) CREATE INDEX [IX_WorkforcePayCodes_Dept_Sort] ON [dbo].[WorkforcePayCodes] ([DepartmentId], [SortOrder]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePayCodes_Dept_Code' AND object_id = OBJECT_ID('dbo.WorkforcePayCodes')) CREATE INDEX [IX_WorkforcePayCodes_Dept_Code] ON [dbo].[WorkforcePayCodes] ([DepartmentId], [Code]);");

			if (!Schema.Table("WorkforcePayCalendars").Exists())
			{
				Create.Table("WorkforcePayCalendars")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Frequency").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("AnchorDate").AsDateTime2().NotNullable()
					.WithColumn("SecondPeriodStartDay").AsInt32().NotNullable().WithDefaultValue(16)
					.WithColumn("PayDateOffsetDays").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsDefault").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePayCalendars_Dept' AND object_id = OBJECT_ID('dbo.WorkforcePayCalendars')) CREATE INDEX [IX_WorkforcePayCalendars_Dept] ON [dbo].[WorkforcePayCalendars] ([DepartmentId]);");

			if (!Schema.Table("WorkforcePayRuleSets").Exists())
			{
				Create.Table("WorkforcePayRuleSets")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("PresetKey").AsString(50).Nullable()
					.WithColumn("Version").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("EffectiveFrom").AsDateTime2().NotNullable()
					.WithColumn("PayCalendarId").AsString(36).Nullable()
					.WithColumn("WorkPeriodDays").AsInt32().NotNullable().WithDefaultValue(7)
					.WithColumn("WorkPeriodAnchor").AsDateTime2().NotNullable()
					.WithColumn("TimeClockMode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("RoleIdsCsv").AsString(1000).Nullable()
					.WithColumn("IsDefault").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Priority").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("RulesJson").AsString(int.MaxValue).Nullable()
					.WithColumn("RegularPayCodeId").AsString(36).Nullable()
					.WithColumn("OvertimePayCodeId").AsString(36).Nullable()
					.WithColumn("DoubleTimePayCodeId").AsString(36).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePayRuleSets_Dept' AND object_id = OBJECT_ID('dbo.WorkforcePayRuleSets')) CREATE INDEX [IX_WorkforcePayRuleSets_Dept] ON [dbo].[WorkforcePayRuleSets] ([DepartmentId]);");

			if (!Schema.Table("WorkforcePayMembers").Exists())
			{
				Create.Table("WorkforcePayMembers")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("RuleSetId").AsString(36).Nullable()
					.WithColumn("CostCenter").AsString(100).Nullable()
					.WithColumn("ServiceStartDate").AsDateTime2().Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforcePayMembers_Dept_UserId' AND object_id = OBJECT_ID('dbo.WorkforcePayMembers')) CREATE UNIQUE INDEX [UX_WorkforcePayMembers_Dept_UserId] ON [dbo].[WorkforcePayMembers] ([DepartmentId], [UserId]);");

			if (!Schema.Table("WorkforceTimecards").Exists())
			{
				Create.Table("WorkforceTimecards")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("PayCalendarId").AsString(36).NotNullable()
					.WithColumn("PeriodStart").AsDateTime2().NotNullable()
					.WithColumn("PeriodEnd").AsDateTime2().NotNullable()
					.WithColumn("RuleSetId").AsString(36).Nullable()
					.WithColumn("RuleSetVersion").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("State").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("TotalHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("RegularHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("OvertimeHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("DoubleTimeHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("LeaveHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("OtherHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("CompEarnedHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("FindingCount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("BlockingCount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("PayLinesJson").AsString(int.MaxValue).Nullable()
					.WithColumn("FindingsJson").AsString(int.MaxValue).Nullable()
					.WithColumn("CompElectionHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("CalculatedOn").AsDateTime2().Nullable()
					.WithColumn("SubmittedOn").AsDateTime2().Nullable()
					.WithColumn("SubmittedByUserId").AsString(128).Nullable()
					.WithColumn("ApprovedOn").AsDateTime2().Nullable()
					.WithColumn("ApprovedByUserId").AsString(128).Nullable()
					.WithColumn("LockedOn").AsDateTime2().Nullable()
					.WithColumn("LockedByUserId").AsString(128).Nullable()
					.WithColumn("ExportBatchId").AsString(36).Nullable()
					.WithColumn("ExportedOn").AsDateTime2().Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforceTimecards_Dept_UserId_Cal_Start' AND object_id = OBJECT_ID('dbo.WorkforceTimecards')) CREATE UNIQUE INDEX [UX_WorkforceTimecards_Dept_UserId_Cal_Start] ON [dbo].[WorkforceTimecards] ([DepartmentId], [UserId], [PayCalendarId], [PeriodStart]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceTimecards_Dept_Cal_Start_State' AND object_id = OBJECT_ID('dbo.WorkforceTimecards')) CREATE INDEX [IX_WorkforceTimecards_Dept_Cal_Start_State] ON [dbo].[WorkforceTimecards] ([DepartmentId], [PayCalendarId], [PeriodStart], [State]);");

			if (!Schema.Table("WorkforceTimeEntries").Exists())
			{
				Create.Table("WorkforceTimeEntries")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("TimecardId").AsString(36).NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("WorkDate").AsDateTime2().NotNullable()
					.WithColumn("StartsOnUtc").AsDateTime2().Nullable()
					.WithColumn("EndsOnUtc").AsDateTime2().Nullable()
					.WithColumn("Hours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("Units").AsDecimal(18, 4).Nullable()
					.WithColumn("PayCodeId").AsString(36).Nullable()
					.WithColumn("Source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SourceRef").AsString(200).Nullable()
					.WithColumn("IsSystem").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("IsExcluded").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("SleepInterrupted").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("AdjustsTimecardId").AsString(36).Nullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("CallId").AsInt32().Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceTimeEntries_Dept_TimecardId' AND object_id = OBJECT_ID('dbo.WorkforceTimeEntries')) CREATE INDEX [IX_WorkforceTimeEntries_Dept_TimecardId] ON [dbo].[WorkforceTimeEntries] ([DepartmentId], [TimecardId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceTimeEntries_Dept_UserId_WorkDate' AND object_id = OBJECT_ID('dbo.WorkforceTimeEntries')) CREATE INDEX [IX_WorkforceTimeEntries_Dept_UserId_WorkDate] ON [dbo].[WorkforceTimeEntries] ([DepartmentId], [UserId], [WorkDate]);");

			if (!Schema.Table("WorkforceTimecardEvents").Exists())
			{
				Create.Table("WorkforceTimecardEvents")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("TimecardId").AsString(36).NotNullable()
					.WithColumn("UserId").AsString(128).Nullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("FromState").AsInt32().Nullable()
					.WithColumn("ToState").AsInt32().Nullable()
					.WithColumn("EntryId").AsString(36).Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceTimecardEvents_Dept_TimecardId_Created' AND object_id = OBJECT_ID('dbo.WorkforceTimecardEvents')) CREATE INDEX [IX_WorkforceTimecardEvents_Dept_TimecardId_Created] ON [dbo].[WorkforceTimecardEvents] ([DepartmentId], [TimecardId], [CreatedOn]);");

			if (!Schema.Table("WorkforceTimePunches").Exists())
			{
				Create.Table("WorkforceTimePunches")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("PunchedOn").AsDateTime2().NotNullable()
					.WithColumn("Source").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Latitude").AsDecimal(12, 7).Nullable()
					.WithColumn("Longitude").AsDecimal(12, 7).Nullable()
					.WithColumn("AccuracyMeters").AsDecimal(10, 2).Nullable()
					.WithColumn("ReplacesPunchId").AsString(36).Nullable()
					.WithColumn("IsVoid").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceTimePunches_Dept_UserId_PunchedOn' AND object_id = OBJECT_ID('dbo.WorkforceTimePunches')) CREATE INDEX [IX_WorkforceTimePunches_Dept_UserId_PunchedOn] ON [dbo].[WorkforceTimePunches] ([DepartmentId], [UserId], [PunchedOn]);");

			if (!Schema.Table("WorkforceAccrualBanks").Exists())
			{
				Create.Table("WorkforceAccrualBanks")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Code").AsString(20).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("AllowNegative").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("MaxBalanceHours").AsDecimal(18, 4).Nullable()
					.WithColumn("CarryoverMaxHours").AsDecimal(18, 4).Nullable()
					.WithColumn("FiscalYearStartMonth").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("PayoutPayCodeId").AsString(36).Nullable()
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceAccrualBanks_Dept_Sort' AND object_id = OBJECT_ID('dbo.WorkforceAccrualBanks')) CREATE INDEX [IX_WorkforceAccrualBanks_Dept_Sort] ON [dbo].[WorkforceAccrualBanks] ([DepartmentId], [SortOrder]);");

			if (!Schema.Table("WorkforceAccrualRules").Exists())
			{
				Create.Table("WorkforceAccrualRules")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("BankId").AsString(36).NotNullable()
					.WithColumn("Name").AsString(100).Nullable()
					.WithColumn("RoleIdsCsv").AsString(1000).Nullable()
					.WithColumn("MinServiceMonths").AsInt32().Nullable()
					.WithColumn("MaxServiceMonths").AsInt32().Nullable()
					.WithColumn("Method").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("RateHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("WaitingDays").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceAccrualRules_Dept_BankId' AND object_id = OBJECT_ID('dbo.WorkforceAccrualRules')) CREATE INDEX [IX_WorkforceAccrualRules_Dept_BankId] ON [dbo].[WorkforceAccrualRules] ([DepartmentId], [BankId]);");

			if (!Schema.Table("WorkforceAccrualEntries").Exists())
			{
				Create.Table("WorkforceAccrualEntries")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("BankId").AsString(36).NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Hours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("EffectiveOn").AsDateTime2().NotNullable()
					.WithColumn("SourceKind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SourceRef").AsString(200).Nullable()
					.WithColumn("ReversesEntryId").AsString(36).Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceAccrualEntries_Dept_UserId_BankId_Eff' AND object_id = OBJECT_ID('dbo.WorkforceAccrualEntries')) CREATE INDEX [IX_WorkforceAccrualEntries_Dept_UserId_BankId_Eff] ON [dbo].[WorkforceAccrualEntries] ([DepartmentId], [UserId], [BankId], [EffectiveOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforceAccrualEntries_Dept_UserId_BankId_SourceRef' AND object_id = OBJECT_ID('dbo.WorkforceAccrualEntries')) CREATE UNIQUE INDEX [UX_WorkforceAccrualEntries_Dept_UserId_BankId_SourceRef] ON [dbo].[WorkforceAccrualEntries] ([DepartmentId], [UserId], [BankId], [SourceRef]) WHERE [SourceRef] IS NOT NULL;");

			if (!Schema.Table("WorkforcePayrollExportProfiles").Exists())
			{
				Create.Table("WorkforcePayrollExportProfiles")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Format").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Grouping").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IncludeHeader").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("DateFormat").AsString(30).Nullable()
					.WithColumn("DecimalPlaces").AsInt32().NotNullable().WithDefaultValue(2)
					.WithColumn("ColumnsJson").AsString(int.MaxValue).Nullable()
					.WithColumn("PayCodeMapJson").AsString(int.MaxValue).Nullable()
					.WithColumn("PresetKey").AsString(50).Nullable()
					.WithColumn("IncludeAmounts").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Version").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePayrollExportProfiles_Dept' AND object_id = OBJECT_ID('dbo.WorkforcePayrollExportProfiles')) CREATE INDEX [IX_WorkforcePayrollExportProfiles_Dept] ON [dbo].[WorkforcePayrollExportProfiles] ([DepartmentId]);");

			if (!Schema.Table("WorkforcePayrollExportBatches").Exists())
			{
				Create.Table("WorkforcePayrollExportBatches")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("ProfileId").AsString(36).NotNullable()
					.WithColumn("ProfileVersion").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("ProfileName").AsString(100).Nullable()
					.WithColumn("PayCalendarId").AsString(36).NotNullable()
					.WithColumn("PeriodStart").AsDateTime2().NotNullable()
					.WithColumn("PeriodEnd").AsDateTime2().NotNullable()
					.WithColumn("TimecardCount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("MemberCount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("LineCount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("TotalHours").AsDecimal(18, 4).NotNullable().WithDefaultValue(0m)
					.WithColumn("Checksum").AsString(64).Nullable()
					.WithColumn("FileName").AsString(255).Nullable()
					.WithColumn("ContentType").AsString(100).Nullable()
					.WithColumn("SupersedesBatchId").AsString(36).Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePayrollExportBatches_Dept_Cal_Start_Created' AND object_id = OBJECT_ID('dbo.WorkforcePayrollExportBatches')) CREATE INDEX [IX_WorkforcePayrollExportBatches_Dept_Cal_Start_Created] ON [dbo].[WorkforcePayrollExportBatches] ([DepartmentId], [PayCalendarId], [PeriodStart], [CreatedOn]);");

			if (Schema.Table("EmployeeCompensationProfiles").Exists() && !Schema.Table("EmployeeCompensationProfiles").Column("UserId").Exists())
				Alter.Table("EmployeeCompensationProfiles").AddColumn("UserId").AsString(128).Nullable();
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'EmployeeCompensationProfiles') AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EmployeeCompensationProfiles_DepartmentId_UserId' AND object_id = OBJECT_ID('dbo.EmployeeCompensationProfiles')) CREATE INDEX [IX_EmployeeCompensationProfiles_DepartmentId_UserId] ON [dbo].[EmployeeCompensationProfiles] ([DepartmentId], [UserId]) WHERE [UserId] IS NOT NULL;");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_EmployeeCompensationProfiles_DepartmentId_UserId' AND object_id = OBJECT_ID('dbo.EmployeeCompensationProfiles')) DROP INDEX [IX_EmployeeCompensationProfiles_DepartmentId_UserId] ON [dbo].[EmployeeCompensationProfiles];");
			if (Schema.Table("EmployeeCompensationProfiles").Exists() && Schema.Table("EmployeeCompensationProfiles").Column("UserId").Exists())
				Delete.Column("UserId").FromTable("EmployeeCompensationProfiles");
			if (Schema.Table("WorkforcePayrollExportBatches").Exists())
				Delete.Table("WorkforcePayrollExportBatches");
			if (Schema.Table("WorkforcePayrollExportProfiles").Exists())
				Delete.Table("WorkforcePayrollExportProfiles");
			if (Schema.Table("WorkforceAccrualEntries").Exists())
				Delete.Table("WorkforceAccrualEntries");
			if (Schema.Table("WorkforceAccrualRules").Exists())
				Delete.Table("WorkforceAccrualRules");
			if (Schema.Table("WorkforceAccrualBanks").Exists())
				Delete.Table("WorkforceAccrualBanks");
			if (Schema.Table("WorkforceTimePunches").Exists())
				Delete.Table("WorkforceTimePunches");
			if (Schema.Table("WorkforceTimecardEvents").Exists())
				Delete.Table("WorkforceTimecardEvents");
			if (Schema.Table("WorkforceTimeEntries").Exists())
				Delete.Table("WorkforceTimeEntries");
			if (Schema.Table("WorkforceTimecards").Exists())
				Delete.Table("WorkforceTimecards");
			if (Schema.Table("WorkforcePayMembers").Exists())
				Delete.Table("WorkforcePayMembers");
			if (Schema.Table("WorkforcePayRuleSets").Exists())
				Delete.Table("WorkforcePayRuleSets");
			if (Schema.Table("WorkforcePayCalendars").Exists())
				Delete.Table("WorkforcePayCalendars");
			if (Schema.Table("WorkforcePayCodes").Exists())
				Delete.Table("WorkforcePayCodes");
			// The flags' overrides, usage, targeting rules and prerequisite edges (either side) reference them: they go first (as M0442/M0444).
			const string flags = "(SELECT [FeatureFlagId] FROM [FeatureFlags] WHERE [FlagKey] IN ('Workforce.Timecards', 'Workforce.TimeClock', 'Workforce.Accruals', 'Workforce.PayrollExport'))";
			Execute.Sql("DELETE FROM [FeatureFlagOverrides] WHERE [FeatureFlagId] IN " + flags + ";");
			Execute.Sql("DELETE FROM [FeatureFlagUsages] WHERE [FeatureFlagId] IN " + flags + ";");
			Execute.Sql("DELETE FROM [FeatureFlagTargetingRules] WHERE [FeatureFlagId] IN " + flags + ";");
			Execute.Sql("DELETE FROM [FeatureFlagPrerequisites] WHERE [FeatureFlagId] IN " + flags + " OR [RequiredFeatureFlagId] IN " + flags + ";");
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] IN ('Workforce.Timecards', 'Workforce.TimeClock', 'Workforce.Accruals', 'Workforce.PayrollExport');");
		}
	}
}
