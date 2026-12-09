using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority (shifts-scheduling-modernization-plan.md §4.16, SM8, §12): the seniority list and policy (D11; rank
	/// order is the revived Ranks.SortWeight), bid rounds with their options and bidders, the append-only pick ledger (unique per round and
	/// sequence, and per round and client request id) and standing position (seat) holders. TimeOffRequests gains SourceKey ("bid:{pickId}",
	/// unique per department when set) so a vacation pick's time off is written once. Flag Workforce.Bids (a child of Workforce.Pro) seeded
	/// off. GUID text ids; every column operational (no ADP catalog); no foreign keys (UnlinkedDepartmentCleanup removes the rows).
	/// Existence-guarded for safe retry.
	/// </summary>
	[Migration(460)]
	public class M0460_AddShiftBids : Migration
	{
		public override void Up()
		{
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Workforce.Bids') INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) VALUES ('Workforce.Bids', 'Workforce Pro bids and seniority', 'Workforce Pro bids and seniority (SM8) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: the seniority list, bid rounds, their v4 routes and the round timers are hidden or skipped; the data is kept. Seeded off.', 'Workforce', 0);");

			if (!Schema.Table("WorkforceMemberSeniorities").Exists())
			{
				Create.Table("WorkforceMemberSeniorities")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("SeniorityDate").AsDateTime2().Nullable()
					.WithColumn("ListNumber").AsInt32().Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforceMemberSeniorities_Dept_UserId' AND object_id = OBJECT_ID('dbo.WorkforceMemberSeniorities')) CREATE UNIQUE INDEX [UX_WorkforceMemberSeniorities_Dept_UserId] ON [dbo].[WorkforceMemberSeniorities] ([DepartmentId], [UserId]);");

			if (!Schema.Table("WorkforceSeniorityPolicies").Exists())
			{
				Create.Table("WorkforceSeniorityPolicies")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("DefaultFromEmployment").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("TieBreaks").AsString(200).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforceSeniorityPolicies_Dept' AND object_id = OBJECT_ID('dbo.WorkforceSeniorityPolicies')) CREATE UNIQUE INDEX [UX_WorkforceSeniorityPolicies_Dept] ON [dbo].[WorkforceSeniorityPolicies] ([DepartmentId]);");

			if (!Schema.Table("WorkforceBidRounds").Exists())
			{
				Create.Table("WorkforceBidRounds")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Status").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("OrderMode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("LaneMode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("AudienceKind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("AudienceIds").AsString(4000).Nullable()
					.WithColumn("OpensOn").AsDateTime2().Nullable()
					.WithColumn("ClosesOn").AsDateTime2().Nullable()
					.WithColumn("TurnMinutes").AsInt32().NotNullable().WithDefaultValue(1440)
					.WithColumn("TimeoutBehavior").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("PicksPerMember").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("PeriodStart").AsDateTime2().Nullable()
					.WithColumn("PeriodEnd").AsDateTime2().Nullable()
					.WithColumn("ApplyFrom").AsDateTime2().Nullable()
					.WithColumn("TimeOffTypeId").AsInt32().Nullable()
					.WithColumn("MinDaysPerPick").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("MaxDaysPerPick").AsInt32().NotNullable().WithDefaultValue(14)
					.WithColumn("MaxDaysPerMember").AsInt32().Nullable()
					.WithColumn("SlotScope").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SlotLimitPerDay").AsInt32().Nullable()
					.WithColumn("CountExistingTimeOff").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("ReliefRuleId").AsInt32().Nullable()
					.WithColumn("Notify").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("OpenedOn").AsDateTime2().Nullable()
					.WithColumn("OpenedBy").AsString(128).Nullable()
					.WithColumn("ClosedOn").AsDateTime2().Nullable()
					.WithColumn("ClosedBy").AsString(128).Nullable()
					.WithColumn("CloseReason").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("PausedOn").AsDateTime2().Nullable()
					.WithColumn("ReliefRefreshFrom").AsDateTime2().Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			// A relief round's pending relief-day rewrite (a pick's group change whose days are not rewritten yet; the bid sweep retries it).
			if (Schema.Table("WorkforceBidRounds").Exists() && !Schema.Table("WorkforceBidRounds").Column("ReliefRefreshFrom").Exists())
				Alter.Table("WorkforceBidRounds").AddColumn("ReliefRefreshFrom").AsDateTime2().Nullable();
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceBidRounds_Dept_Status' AND object_id = OBJECT_ID('dbo.WorkforceBidRounds')) CREATE INDEX [IX_WorkforceBidRounds_Dept_Status] ON [dbo].[WorkforceBidRounds] ([DepartmentId], [Status]);");

			if (!Schema.Table("WorkforceBidOptions").Exists())
			{
				Create.Table("WorkforceBidOptions")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("RoundId").AsString(36).NotNullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("GroupId").AsInt32().Nullable()
					.WithColumn("ShiftPositionId").AsInt32().Nullable()
					.WithColumn("ReliefGroup").AsInt32().Nullable()
					.WithColumn("Capacity").AsInt32().Nullable()
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceBidOptions_Dept_RoundId' AND object_id = OBJECT_ID('dbo.WorkforceBidOptions')) CREATE INDEX [IX_WorkforceBidOptions_Dept_RoundId] ON [dbo].[WorkforceBidOptions] ([DepartmentId], [RoundId]);");

			if (!Schema.Table("WorkforceBidders").Exists())
			{
				Create.Table("WorkforceBidders")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("RoundId").AsString(36).NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Lane").AsString(64).Nullable()
					.WithColumn("Position").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SeniorityDate").AsDateTime2().Nullable()
					.WithColumn("SeniorityDateSource").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("RankOrder").AsInt32().Nullable()
					.WithColumn("ListNumber").AsInt32().Nullable()
					.WithColumn("EmploymentStart").AsDateTime2().Nullable()
					.WithColumn("State").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("PicksMade").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("TurnsTaken").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("TurnStartedOn").AsDateTime2().Nullable()
					.WithColumn("TurnDueOn").AsDateTime2().Nullable()
					.WithColumn("FinishedOn").AsDateTime2().Nullable()
					.WithColumn("LastReason").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("MovedToEnd").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforceBidders_Dept_RoundId_UserId' AND object_id = OBJECT_ID('dbo.WorkforceBidders')) CREATE UNIQUE INDEX [UX_WorkforceBidders_Dept_RoundId_UserId] ON [dbo].[WorkforceBidders] ([DepartmentId], [RoundId], [UserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceBidders_Dept_State_TurnDueOn' AND object_id = OBJECT_ID('dbo.WorkforceBidders')) CREATE INDEX [IX_WorkforceBidders_Dept_State_TurnDueOn] ON [dbo].[WorkforceBidders] ([DepartmentId], [State], [TurnDueOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceBidders_Dept_UserId' AND object_id = OBJECT_ID('dbo.WorkforceBidders')) CREATE INDEX [IX_WorkforceBidders_Dept_UserId] ON [dbo].[WorkforceBidders] ([DepartmentId], [UserId]);");

			if (!Schema.Table("WorkforceBidPicks").Exists())
			{
				Create.Table("WorkforceBidPicks")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("RoundId").AsString(36).NotNullable()
					.WithColumn("BidderId").AsString(36).NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Sequence").AsInt32().NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Reason").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("OptionId").AsString(36).Nullable()
					.WithColumn("StartDate").AsDateTime2().Nullable()
					.WithColumn("EndDate").AsDateTime2().Nullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("ShiftPositionId").AsInt32().Nullable()
					.WithColumn("ReliefRuleId").AsInt32().Nullable()
					.WithColumn("ReliefGroup").AsInt32().Nullable()
					.WithColumn("PreviousReliefGroup").AsInt32().Nullable()
					.WithColumn("PreviousShiftId").AsInt32().Nullable()
					.WithColumn("PreviousGroupId").AsInt32().Nullable()
					.WithColumn("VoidsPickId").AsString(36).Nullable()
					.WithColumn("OnBehalf").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ActorUserId").AsString(128).Nullable()
					.WithColumn("RequestId").AsString(64).Nullable()
					.WithColumn("AppliedKind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("AppliedRef").AsString(64).Nullable()
					.WithColumn("RosterUndo").AsString(int.MaxValue).Nullable();
			}
			// A shift pick's undo data (the roster rows it changed, with their dates), so a void restores exactly what the pick replaced.
			if (Schema.Table("WorkforceBidPicks").Exists() && !Schema.Table("WorkforceBidPicks").Column("RosterUndo").Exists())
				Alter.Table("WorkforceBidPicks").AddColumn("RosterUndo").AsString(int.MaxValue).Nullable();
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforceBidPicks_Dept_RoundId_Sequence' AND object_id = OBJECT_ID('dbo.WorkforceBidPicks')) CREATE UNIQUE INDEX [UX_WorkforceBidPicks_Dept_RoundId_Sequence] ON [dbo].[WorkforceBidPicks] ([DepartmentId], [RoundId], [Sequence]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_WorkforceBidPicks_Dept_RoundId_RequestId' AND object_id = OBJECT_ID('dbo.WorkforceBidPicks')) CREATE UNIQUE INDEX [UX_WorkforceBidPicks_Dept_RoundId_RequestId] ON [dbo].[WorkforceBidPicks] ([DepartmentId], [RoundId], [RequestId]) WHERE [RequestId] IS NOT NULL;");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceBidPicks_Dept_UserId' AND object_id = OBJECT_ID('dbo.WorkforceBidPicks')) CREATE INDEX [IX_WorkforceBidPicks_Dept_UserId] ON [dbo].[WorkforceBidPicks] ([DepartmentId], [UserId]);");

			if (!Schema.Table("WorkforcePositionHolders").Exists())
			{
				Create.Table("WorkforcePositionHolders")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("ShiftId").AsInt32().NotNullable()
					.WithColumn("ShiftPositionId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("EffectiveFrom").AsDateTime2().NotNullable()
					.WithColumn("EffectiveTo").AsDateTime2().Nullable()
					.WithColumn("SourcePickId").AsString(36).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePositionHolders_Dept_ShiftPositionId' AND object_id = OBJECT_ID('dbo.WorkforcePositionHolders')) CREATE INDEX [IX_WorkforcePositionHolders_Dept_ShiftPositionId] ON [dbo].[WorkforcePositionHolders] ([DepartmentId], [ShiftPositionId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePositionHolders_Dept_UserId' AND object_id = OBJECT_ID('dbo.WorkforcePositionHolders')) CREATE INDEX [IX_WorkforcePositionHolders_Dept_UserId] ON [dbo].[WorkforcePositionHolders] ([DepartmentId], [UserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforcePositionHolders_Dept_ShiftId' AND object_id = OBJECT_ID('dbo.WorkforcePositionHolders')) CREATE INDEX [IX_WorkforcePositionHolders_Dept_ShiftId] ON [dbo].[WorkforcePositionHolders] ([DepartmentId], [ShiftId]);");

			// A vacation pick's time off carries its apply key, so the pick is applied once however often it is retried.
			if (Schema.Table("TimeOffRequests").Exists() && !Schema.Table("TimeOffRequests").Column("SourceKey").Exists())
				Alter.Table("TimeOffRequests").AddColumn("SourceKey").AsString(64).Nullable();
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.tables WHERE name = 'TimeOffRequests') AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_TimeOffRequests_Dept_SourceKey' AND object_id = OBJECT_ID('dbo.TimeOffRequests')) CREATE UNIQUE INDEX [UX_TimeOffRequests_Dept_SourceKey] ON [dbo].[TimeOffRequests] ([DepartmentId], [SourceKey]) WHERE [SourceKey] IS NOT NULL;");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_TimeOffRequests_Dept_SourceKey' AND object_id = OBJECT_ID('dbo.TimeOffRequests')) DROP INDEX [UX_TimeOffRequests_Dept_SourceKey] ON [dbo].[TimeOffRequests];");
			if (Schema.Table("TimeOffRequests").Exists() && Schema.Table("TimeOffRequests").Column("SourceKey").Exists())
				Delete.Column("SourceKey").FromTable("TimeOffRequests");
			if (Schema.Table("WorkforcePositionHolders").Exists())
				Delete.Table("WorkforcePositionHolders");
			if (Schema.Table("WorkforceBidPicks").Exists())
				Delete.Table("WorkforceBidPicks");
			if (Schema.Table("WorkforceBidders").Exists())
				Delete.Table("WorkforceBidders");
			if (Schema.Table("WorkforceBidOptions").Exists())
				Delete.Table("WorkforceBidOptions");
			if (Schema.Table("WorkforceBidRounds").Exists())
				Delete.Table("WorkforceBidRounds");
			if (Schema.Table("WorkforceSeniorityPolicies").Exists())
				Delete.Table("WorkforceSeniorityPolicies");
			if (Schema.Table("WorkforceMemberSeniorities").Exists())
				Delete.Table("WorkforceMemberSeniorities");
			// The flag's overrides, usage, targeting rules and prerequisite edges (either side) reference it: they go first (as M0443).
			const string flag = "(SELECT [FeatureFlagId] FROM [FeatureFlags] WHERE [FlagKey] = 'Workforce.Bids')";
			Execute.Sql("DELETE FROM [FeatureFlagOverrides] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagUsages] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagTargetingRules] WHERE [FeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlagPrerequisites] WHERE [FeatureFlagId] IN " + flag + " OR [RequiredFeatureFlagId] IN " + flag + ";");
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] = 'Workforce.Bids';");
		}
	}
}
