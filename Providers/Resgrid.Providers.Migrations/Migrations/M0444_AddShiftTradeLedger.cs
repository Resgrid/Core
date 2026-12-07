using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM4 trade ledger (free tier, shifts-scheduling-modernization-plan.md §4.9, R06, VS37):
	/// <list type="bullet">
	/// <item>ShiftTradeLedgerEntries: the append-only ledger of hours owed between members. A completed trade writes one Worked row per side
	/// (who worked for whom, when, hours, due date); Reversed, Forgiven, Adjusted and OverdueNotified rows record every later change. EntryKey
	/// is unique per department so a retried or concurrent write records once. Every column is operational (no free text; D38 keeps the trade
	/// note on ShiftSignupTrades), so nothing is catalogued for Advanced Data Protection;</item>
	/// <item>ShiftTradePolicies: one row per department with the trade rules (approval mode and threshold, open requests, hours owed, lead time,
	/// repayment window, overdue notice);</item>
	/// <item>the Shifts.TradeLedger flag, seeded on.</item>
	/// </list>
	/// No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(444)]
	public class M0444_AddShiftTradeLedger : Migration
	{
		public const string FlagKey = "Shifts.TradeLedger";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts trade ledger', 'Shifts trade ledger (SM4) rollout and kill switch. Off: the ledger pages and v4 routes are hidden, completed trades record nothing, the trade rules are not applied and the ledger sweep is skipped; recorded rows stay. Seeded on.', 'Shifts', 1);");

			if (!Schema.Table("ShiftTradeLedgerEntries").Exists())
			{
				Create.Table("ShiftTradeLedgerEntries")
					.WithColumn("ShiftTradeLedgerEntryId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("EntryKey").AsString(100).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("ShiftSignupTradeId").AsInt32().Nullable()
					.WithColumn("Leg").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("OwedByUserId").AsString(128).Nullable()
					.WithColumn("OwedToUserId").AsString(128).Nullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("ShiftSignupId").AsInt32().Nullable()
					.WithColumn("WorkshiftDayId").AsString(128).Nullable()
					.WithColumn("WorkDate").AsDateTime2().Nullable()
					.WithColumn("StartsOnUtc").AsDateTime2().Nullable()
					.WithColumn("EndsOnUtc").AsDateTime2().Nullable()
					.WithColumn("Hours").AsDecimal(9, 2).NotNullable().WithDefaultValue(0)
					.WithColumn("RelatedEntryId").AsInt32().Nullable()
					.WithColumn("DueOn").AsDateTime2().Nullable()
					.WithColumn("ReasonCode").AsInt32().Nullable()
					.WithColumn("ActorUserId").AsString(128).Nullable()
					.WithColumn("OccurredOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftTradeLedgerEntries_Dept_Key' AND object_id = OBJECT_ID('dbo.ShiftTradeLedgerEntries')) CREATE UNIQUE INDEX [UX_ShiftTradeLedgerEntries_Dept_Key] ON [dbo].[ShiftTradeLedgerEntries] ([DepartmentId], [EntryKey]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftTradeLedgerEntries_Dept_OwedBy' AND object_id = OBJECT_ID('dbo.ShiftTradeLedgerEntries')) CREATE INDEX [IX_ShiftTradeLedgerEntries_Dept_OwedBy] ON [dbo].[ShiftTradeLedgerEntries] ([DepartmentId], [OwedByUserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftTradeLedgerEntries_Dept_OwedTo' AND object_id = OBJECT_ID('dbo.ShiftTradeLedgerEntries')) CREATE INDEX [IX_ShiftTradeLedgerEntries_Dept_OwedTo] ON [dbo].[ShiftTradeLedgerEntries] ([DepartmentId], [OwedToUserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftTradeLedgerEntries_Dept_Trade' AND object_id = OBJECT_ID('dbo.ShiftTradeLedgerEntries')) CREATE INDEX [IX_ShiftTradeLedgerEntries_Dept_Trade] ON [dbo].[ShiftTradeLedgerEntries] ([DepartmentId], [ShiftSignupTradeId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftTradeLedgerEntries_Kind_DueOn' AND object_id = OBJECT_ID('dbo.ShiftTradeLedgerEntries')) CREATE INDEX [IX_ShiftTradeLedgerEntries_Kind_DueOn] ON [dbo].[ShiftTradeLedgerEntries] ([Kind], [DueOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftTradeLedgerEntries_Kind_WorkDate' AND object_id = OBJECT_ID('dbo.ShiftTradeLedgerEntries')) CREATE INDEX [IX_ShiftTradeLedgerEntries_Kind_WorkDate] ON [dbo].[ShiftTradeLedgerEntries] ([Kind], [WorkDate]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftTradeLedgerEntries_Dept_Related' AND object_id = OBJECT_ID('dbo.ShiftTradeLedgerEntries')) CREATE INDEX [IX_ShiftTradeLedgerEntries_Dept_Related] ON [dbo].[ShiftTradeLedgerEntries] ([DepartmentId], [RelatedEntryId]);");

			if (!Schema.Table("ShiftTradePolicies").Exists())
			{
				Create.Table("ShiftTradePolicies")
					.WithColumn("ShiftTradePolicyId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ApprovalMode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ApprovalAboveHoursOwed").AsDecimal(9, 2).Nullable()
					.WithColumn("MaxOpenRequests").AsInt32().Nullable()
					.WithColumn("MaxHoursOwed").AsDecimal(9, 2).Nullable()
					.WithColumn("LeadTimeHours").AsInt32().Nullable()
					.WithColumn("RepaymentDays").AsInt32().Nullable()
					.WithColumn("NotifyOverdue").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftTradePolicies_Dept' AND object_id = OBJECT_ID('dbo.ShiftTradePolicies')) CREATE UNIQUE INDEX [UX_ShiftTradePolicies_Dept] ON [dbo].[ShiftTradePolicies] ([DepartmentId]);");
		}

		public override void Down()
		{
			if (Schema.Table("ShiftTradePolicies").Exists())
				Delete.Table("ShiftTradePolicies");
			if (Schema.Table("ShiftTradeLedgerEntries").Exists())
				Delete.Table("ShiftTradeLedgerEntries");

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
