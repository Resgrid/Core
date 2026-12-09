using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM6 Hiring Assistant (shifts-scheduling-modernization-plan.md §4.11, SM6):
	/// <list type="bullet">
	/// <item>CallbackLists: ranking lists (style, seed, fill kinds, priority, the shift an oncoming-shift fallback binds, version, policy JSON, resets);</item>
	/// <item>CallbackListMembers: per-member list settings only (tier, exemption reason code);</item>
	/// <item>CallbackListCharges: the append-only charge ledger every position is derived from, hash-chained per department (unique department + sequence);</item>
	/// <item>CallbackChargeChainCheckpoints: the last verified point of each department's ledger chain;</item>
	/// <item>CallbackListSnapshots: the ranked order an offer or forced hire was made from (sealed with a hash; replayable);</item>
	/// <item>VacancyCampaigns: + CallbackListId, CallbackListSnapshotId, BatchKey, FillKind, PostingClosesOnUtc; VacancyOffers: + CallbackListId,
	/// CallbackListSnapshotId, ListRank, RefusalChargedOn (the once-only batch refusal claim), BatchClaimKey (one claimed seat per member
	/// per batch: unique where set);</item>
	/// <item>the Workforce.HiringAssistant flag (child of Workforce.Pro), seeded off.</item>
	/// </list>
	/// Codes, ids and hours only (no free text, no Advanced Data Protection). No foreign keys; UnlinkedDepartmentCleanup removes the rows.
	/// Existence-guarded for safe retry.
	/// </summary>
	[Migration(463)]
	public class M0463_AddCallbackLists : Migration
	{
		public const string FlagKey = "Workforce.HiringAssistant";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Workforce Pro hiring assistant', 'Workforce Pro SM6 ranking lists (rotating, hours, seniority, static), charge ledger, ranked and posting callbacks, forced hire and holdover order. Needs Workforce.Pro and the add-on. Off: the pages and v4 routes are hidden and vacancies use first-come callbacks; lists and the ledger stay. Seeded off.', 'Workforce', 0);");

			if (!Schema.Table("CallbackLists").Exists())
			{
				Create.Table("CallbackLists")
					.WithColumn("CallbackListId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Style").AsInt32().NotNullable()
					.WithColumn("SeedSource").AsInt32().NotNullable()
					.WithColumn("FillKinds").AsInt32().NotNullable()
					.WithColumn("Priority").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("IsActive").AsBoolean().NotNullable()
					.WithColumn("Version").AsInt32().NotNullable()
					.WithColumn("Policy").AsString(int.MaxValue).NotNullable()
					.WithColumn("LastResetOn").AsDateTime2().Nullable()
					.WithColumn("NextResetOnUtc").AsDateTime2().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackLists_Dept' AND object_id = OBJECT_ID('dbo.CallbackLists')) CREATE INDEX [IX_CallbackLists_Dept] ON [dbo].[CallbackLists] ([DepartmentId], [IsActive]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackLists_NextReset' AND object_id = OBJECT_ID('dbo.CallbackLists')) CREATE INDEX [IX_CallbackLists_NextReset] ON [dbo].[CallbackLists] ([NextResetOnUtc]) WHERE [NextResetOnUtc] IS NOT NULL;");

			if (!Schema.Table("CallbackListMembers").Exists())
			{
				Create.Table("CallbackListMembers")
					.WithColumn("CallbackListMemberId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CallbackListId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Tier").AsInt32().NotNullable()
					.WithColumn("IsExempt").AsBoolean().NotNullable()
					.WithColumn("ExemptReasonCode").AsInt32().NotNullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_CallbackListMembers_List_User' AND object_id = OBJECT_ID('dbo.CallbackListMembers')) CREATE UNIQUE INDEX [UX_CallbackListMembers_List_User] ON [dbo].[CallbackListMembers] ([DepartmentId], [CallbackListId], [UserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackListMembers_Dept_User' AND object_id = OBJECT_ID('dbo.CallbackListMembers')) CREATE INDEX [IX_CallbackListMembers_Dept_User] ON [dbo].[CallbackListMembers] ([DepartmentId], [UserId]);");

			if (!Schema.Table("CallbackListCharges").Exists())
			{
				Create.Table("CallbackListCharges")
					.WithColumn("CallbackListChargeId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("EventId").AsString(32).NotNullable()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("Sequence").AsInt64().NotNullable()
					.WithColumn("CallbackListId").AsInt32().NotNullable()
					.WithColumn("ListVersion").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).Nullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("Moves").AsBoolean().NotNullable()
					.WithColumn("Hours").AsDecimal(9, 2).NotNullable()
					.WithColumn("SortValue").AsInt64().Nullable()
					.WithColumn("Flags").AsInt32().NotNullable()
					.WithColumn("StaffingVacancyId").AsInt32().Nullable()
					.WithColumn("VacancyCampaignId").AsInt32().Nullable()
					.WithColumn("VacancyOfferId").AsInt32().Nullable()
					.WithColumn("CallbackListSnapshotId").AsInt32().Nullable()
					.WithColumn("CorrectsChargeId").AsInt32().Nullable()
					.WithColumn("ReasonCode").AsInt32().Nullable()
					.WithColumn("ActorUserId").AsString(128).Nullable()
					.WithColumn("OccurredUtc").AsDateTime2().NotNullable()
					.WithColumn("PreviousHash").AsString(64).NotNullable()
					.WithColumn("Hash").AsString(64).NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_CallbackListCharges_Dept_Sequence' AND object_id = OBJECT_ID('dbo.CallbackListCharges')) CREATE UNIQUE INDEX [UX_CallbackListCharges_Dept_Sequence] ON [dbo].[CallbackListCharges] ([DepartmentId], [Sequence]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackListCharges_Dept_List' AND object_id = OBJECT_ID('dbo.CallbackListCharges')) CREATE INDEX [IX_CallbackListCharges_Dept_List] ON [dbo].[CallbackListCharges] ([DepartmentId], [CallbackListId], [Sequence]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackListCharges_Dept_User' AND object_id = OBJECT_ID('dbo.CallbackListCharges')) CREATE INDEX [IX_CallbackListCharges_Dept_User] ON [dbo].[CallbackListCharges] ([DepartmentId], [UserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackListCharges_Dept_Vacancy' AND object_id = OBJECT_ID('dbo.CallbackListCharges')) CREATE INDEX [IX_CallbackListCharges_Dept_Vacancy] ON [dbo].[CallbackListCharges] ([DepartmentId], [StaffingVacancyId]) WHERE [StaffingVacancyId] IS NOT NULL;");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackListCharges_Dept_Corrects' AND object_id = OBJECT_ID('dbo.CallbackListCharges')) CREATE INDEX [IX_CallbackListCharges_Dept_Corrects] ON [dbo].[CallbackListCharges] ([DepartmentId], [CorrectsChargeId]) WHERE [CorrectsChargeId] IS NOT NULL;");

			if (!Schema.Table("CallbackChargeChainCheckpoints").Exists())
			{
				Create.Table("CallbackChargeChainCheckpoints")
					.WithColumn("DepartmentId").AsInt32().NotNullable().PrimaryKey()
					.WithColumn("Sequence").AsInt64().NotNullable()
					.WithColumn("Hash").AsString(64).NotNullable()
					.WithColumn("VerifiedOn").AsDateTime2().NotNullable()
					.WithColumn("IsBroken").AsBoolean().NotNullable();
			}

			if (!Schema.Table("CallbackListSnapshots").Exists())
			{
				Create.Table("CallbackListSnapshots")
					.WithColumn("CallbackListSnapshotId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CallbackListId").AsInt32().NotNullable()
					.WithColumn("ListVersion").AsInt32().NotNullable()
					.WithColumn("Purpose").AsInt32().NotNullable()
					.WithColumn("StaffingVacancyId").AsInt32().Nullable()
					.WithColumn("VacancyCampaignId").AsInt32().Nullable()
					.WithColumn("ChargeSequence").AsInt64().NotNullable()
					.WithColumn("Entries").AsString(int.MaxValue).NotNullable()
					.WithColumn("Policy").AsString(int.MaxValue).NotNullable()
					.WithColumn("TakenOn").AsDateTime2().NotNullable()
					.WithColumn("TakenByUserId").AsString(128).Nullable()
					.WithColumn("Hash").AsString(64).NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackListSnapshots_Dept_List' AND object_id = OBJECT_ID('dbo.CallbackListSnapshots')) CREATE INDEX [IX_CallbackListSnapshots_Dept_List] ON [dbo].[CallbackListSnapshots] ([DepartmentId], [CallbackListId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_CallbackListSnapshots_Dept_Vacancy' AND object_id = OBJECT_ID('dbo.CallbackListSnapshots')) CREATE INDEX [IX_CallbackListSnapshots_Dept_Vacancy] ON [dbo].[CallbackListSnapshots] ([DepartmentId], [StaffingVacancyId]) WHERE [StaffingVacancyId] IS NOT NULL;");

			if (Schema.Table("VacancyCampaigns").Exists())
			{
				if (!Schema.Table("VacancyCampaigns").Column("CallbackListId").Exists())
					Alter.Table("VacancyCampaigns").AddColumn("CallbackListId").AsInt32().Nullable();
				if (!Schema.Table("VacancyCampaigns").Column("CallbackListSnapshotId").Exists())
					Alter.Table("VacancyCampaigns").AddColumn("CallbackListSnapshotId").AsInt32().Nullable();
				if (!Schema.Table("VacancyCampaigns").Column("BatchKey").Exists())
					Alter.Table("VacancyCampaigns").AddColumn("BatchKey").AsString(32).Nullable();
				if (!Schema.Table("VacancyCampaigns").Column("FillKind").Exists())
					Alter.Table("VacancyCampaigns").AddColumn("FillKind").AsInt32().NotNullable().WithDefaultValue(0);
				if (!Schema.Table("VacancyCampaigns").Column("PostingClosesOnUtc").Exists())
					Alter.Table("VacancyCampaigns").AddColumn("PostingClosesOnUtc").AsDateTime2().Nullable();
			}
			Execute.Sql("IF OBJECT_ID('dbo.VacancyCampaigns') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VacancyCampaigns_Dept_Batch' AND object_id = OBJECT_ID('dbo.VacancyCampaigns')) CREATE INDEX [IX_VacancyCampaigns_Dept_Batch] ON [dbo].[VacancyCampaigns] ([DepartmentId], [BatchKey]) WHERE [BatchKey] IS NOT NULL;");

			if (Schema.Table("VacancyOffers").Exists())
			{
				if (!Schema.Table("VacancyOffers").Column("CallbackListId").Exists())
					Alter.Table("VacancyOffers").AddColumn("CallbackListId").AsInt32().Nullable();
				if (!Schema.Table("VacancyOffers").Column("CallbackListSnapshotId").Exists())
					Alter.Table("VacancyOffers").AddColumn("CallbackListSnapshotId").AsInt32().Nullable();
				if (!Schema.Table("VacancyOffers").Column("ListRank").Exists())
					Alter.Table("VacancyOffers").AddColumn("ListRank").AsInt32().Nullable();
				if (!Schema.Table("VacancyOffers").Column("RefusalChargedOn").Exists())
					Alter.Table("VacancyOffers").AddColumn("RefusalChargedOn").AsDateTime2().Nullable();
				if (!Schema.Table("VacancyOffers").Column("BatchClaimKey").Exists())
					Alter.Table("VacancyOffers").AddColumn("BatchClaimKey").AsString(200).Nullable();
			}
			// A member fills at most one seat of a multi-vacancy batch: the claim key (batch + member) is unique where set.
			Execute.Sql("IF OBJECT_ID('dbo.VacancyOffers') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_VacancyOffers_Dept_BatchClaim' AND object_id = OBJECT_ID('dbo.VacancyOffers')) CREATE UNIQUE INDEX [UX_VacancyOffers_Dept_BatchClaim] ON [dbo].[VacancyOffers] ([DepartmentId], [BatchClaimKey]) WHERE [BatchClaimKey] IS NOT NULL;");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VacancyCampaigns_Dept_Batch' AND object_id = OBJECT_ID('dbo.VacancyCampaigns')) DROP INDEX [IX_VacancyCampaigns_Dept_Batch] ON [dbo].[VacancyCampaigns];");
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_VacancyOffers_Dept_BatchClaim' AND object_id = OBJECT_ID('dbo.VacancyOffers')) DROP INDEX [UX_VacancyOffers_Dept_BatchClaim] ON [dbo].[VacancyOffers];");
			foreach (var column in new[] { "BatchClaimKey", "RefusalChargedOn", "ListRank", "CallbackListSnapshotId", "CallbackListId" })
				if (Schema.Table("VacancyOffers").Exists() && Schema.Table("VacancyOffers").Column(column).Exists())
					Delete.Column(column).FromTable("VacancyOffers");
			if (Schema.Table("VacancyCampaigns").Exists() && Schema.Table("VacancyCampaigns").Column("FillKind").Exists())
			{
				// The default constraint goes first (SQL Server will not drop a column a default still binds).
				Execute.Sql("DECLARE @c sysname = (SELECT d.name FROM sys.default_constraints d JOIN sys.columns c ON c.default_object_id = d.object_id " +
				            "WHERE d.parent_object_id = OBJECT_ID('dbo.VacancyCampaigns') AND c.name = 'FillKind'); IF @c IS NOT NULL EXEC('ALTER TABLE [dbo].[VacancyCampaigns] DROP CONSTRAINT [' + @c + ']');");
			}
			foreach (var column in new[] { "PostingClosesOnUtc", "FillKind", "BatchKey", "CallbackListSnapshotId", "CallbackListId" })
				if (Schema.Table("VacancyCampaigns").Exists() && Schema.Table("VacancyCampaigns").Column(column).Exists())
					Delete.Column(column).FromTable("VacancyCampaigns");

			foreach (var table in new[] { "CallbackListSnapshots", "CallbackChargeChainCheckpoints", "CallbackListCharges", "CallbackListMembers", "CallbackLists" })
				if (Schema.Table(table).Exists())
					Delete.Table(table);

			const string flag = "(SELECT [FeatureFlagId] FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "')";
			Execute.Sql("DELETE FROM [FeatureFlagOverrides] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagUsages] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagTargetingRules] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagPrerequisites] WHERE [FeatureFlagId] IN " + flag + " OR [RequiredFeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "';");
		}
	}
}
