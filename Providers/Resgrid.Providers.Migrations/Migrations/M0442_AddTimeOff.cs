using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM4 time off (free tier, shifts-scheduling-modernization-plan.md §4.7, §12.5, D45):
	/// <list type="bullet">
	/// <item>TimeOffTypes: the department's kinds of time off with their rules (notice, approval, documentation, training pause, limits,
	/// staffing) and the Workforce Pro SM7 hooks PayCodeId and AccrualBankTypeId (nullable, owned by SM7);</item>
	/// <item>TimeOffPolicies: department default or per-group routing and limits; TimeOffBlackouts: dates limited types cannot use;</item>
	/// <item>TimeOffRequests: one request (member, type, window, hours, state and routing are operational; Reason is private, ADP
	/// catalog 41 timeoffrequests.reason, sealed in protected departments with the IsProtected marker);</item>
	/// <item>TimeOffDecisions: the append-only history (Note private, ADP 41 timeoffdecisions.note);</item>
	/// <item>TimeOffRequestFiles: attached documents as base64 text (FileName and Content private, ADP 41);</item>
	/// <item>TimeOffSlotClaims: one row per counted place under a slot limit; the unique key is what stops two approvals taking the
	/// last place;</item>
	/// <item>the Shifts.TimeOff flag, seeded on.</item>
	/// </list>
	/// No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(442)]
	public class M0442_AddTimeOff : Migration
	{
		public const string FlagKey = "Shifts.TimeOff";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts time off', 'Shifts time off (SM4) rollout and kill switch. Off: the time-off pages, v4 routes and the time-off sweep are hidden or skipped; approved time off already on the leave record stays. Seeded on.', 'Shifts', 1);");

			if (!Schema.Table("TimeOffTypes").Exists())
			{
				Create.Table("TimeOffTypes")
					.WithColumn("TimeOffTypeId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("Code").AsString(16).Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Color").AsString(20).Nullable()
					.WithColumn("Category").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsPaid").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("CountsAsHoursWorked").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("RequiresApproval").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("MinNoticeHours").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("RequiresDocumentation").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("RequiresReason").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("PausesTraining").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ExemptFromLimits").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("AllowPartialDay").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("StaffingLevel").AsInt32().Nullable()
					.WithColumn("ReturnStaffingLevel").AsInt32().Nullable()
					.WithColumn("PayCodeId").AsString(36).Nullable()
					.WithColumn("AccrualBankTypeId").AsString(36).Nullable()
					.WithColumn("IsArchived").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TimeOffTypes_DepartmentId' AND object_id = OBJECT_ID('dbo.TimeOffTypes')) CREATE INDEX [IX_TimeOffTypes_DepartmentId] ON [dbo].[TimeOffTypes] ([DepartmentId], [SortOrder]);");

			if (!Schema.Table("TimeOffPolicies").Exists())
			{
				Create.Table("TimeOffPolicies")
					.WithColumn("TimeOffPolicyId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("DepartmentGroupId").AsInt32().Nullable()
					.WithColumn("ApprovalMode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("GroupAdminsApprove").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("ApproverRoleIds").AsString(1000).Nullable()
					.WithColumn("EscalateAfterHours").AsInt32().Nullable()
					.WithColumn("MaxOffPerDay").AsInt32().Nullable()
					.WithColumn("MaxOffPerShiftDay").AsInt32().Nullable()
					.WithColumn("MaxAdvanceDays").AsInt32().Nullable()
					.WithColumn("MaxRequestDays").AsInt32().Nullable()
					.WithColumn("AutoApproveMaxHours").AsDecimal(9, 2).Nullable()
					.WithColumn("MemberCancelUntilHours").AsInt32().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}
			// One policy per (department, group); the department default has no group (filtered: SQL Server treats NULLs as equal in a unique index).
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_TimeOffPolicies_Department_Group' AND object_id = OBJECT_ID('dbo.TimeOffPolicies')) CREATE UNIQUE INDEX [UX_TimeOffPolicies_Department_Group] ON [dbo].[TimeOffPolicies] ([DepartmentId], [DepartmentGroupId]) WHERE [DepartmentGroupId] IS NOT NULL;");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_TimeOffPolicies_Department_Default' AND object_id = OBJECT_ID('dbo.TimeOffPolicies')) CREATE UNIQUE INDEX [UX_TimeOffPolicies_Department_Default] ON [dbo].[TimeOffPolicies] ([DepartmentId]) WHERE [DepartmentGroupId] IS NULL;");

			if (!Schema.Table("TimeOffBlackouts").Exists())
			{
				Create.Table("TimeOffBlackouts")
					.WithColumn("TimeOffBlackoutId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("TimeOffPolicyId").AsInt32().NotNullable()
					.WithColumn("StartDate").AsDateTime2().NotNullable()
					.WithColumn("EndDate").AsDateTime2().NotNullable()
					.WithColumn("Label").AsString(200).Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TimeOffBlackouts_Department_Policy' AND object_id = OBJECT_ID('dbo.TimeOffBlackouts')) CREATE INDEX [IX_TimeOffBlackouts_Department_Policy] ON [dbo].[TimeOffBlackouts] ([DepartmentId], [TimeOffPolicyId]);");

			if (!Schema.Table("TimeOffRequests").Exists())
			{
				Create.Table("TimeOffRequests")
					.WithColumn("TimeOffRequestId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("TimeOffTypeId").AsInt32().NotNullable()
					.WithColumn("StartsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("EndsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("IsPartial").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Hours").AsDecimal(9, 2).NotNullable().WithDefaultValue(0)
					.WithColumn("ShiftDays").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("State").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("Reason").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ProtectedCatalogVersion").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("HasDocument").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("TimeOffPolicyId").AsInt32().Nullable()
					.WithColumn("ApprovalMode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ApprovalRequestId").AsInt32().Nullable()
					.WithColumn("AwaitingStep").AsInt32().Nullable()
					.WithColumn("SubmittedOn").AsDateTime2().NotNullable()
					.WithColumn("SubmittedByUserId").AsString(128).Nullable()
					.WithColumn("DecidedOn").AsDateTime2().Nullable()
					.WithColumn("DecidedByUserId").AsString(128).Nullable()
					.WithColumn("EscalatedOn").AsDateTime2().Nullable()
					.WithColumn("CancelledOn").AsDateTime2().Nullable()
					.WithColumn("CancelledByUserId").AsString(128).Nullable()
					.WithColumn("LeaveStaffingAppliedOn").AsDateTime2().Nullable()
					.WithColumn("LeaveStaffingUserStateId").AsInt32().Nullable()
					.WithColumn("ReturnStaffingAppliedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TimeOffRequests_Department_User_Starts' AND object_id = OBJECT_ID('dbo.TimeOffRequests')) CREATE INDEX [IX_TimeOffRequests_Department_User_Starts] ON [dbo].[TimeOffRequests] ([DepartmentId], [UserId], [StartsOnUtc]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TimeOffRequests_Department_State_Starts' AND object_id = OBJECT_ID('dbo.TimeOffRequests')) CREATE INDEX [IX_TimeOffRequests_Department_State_Starts] ON [dbo].[TimeOffRequests] ([DepartmentId], [State], [StartsOnUtc]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TimeOffRequests_State_Starts' AND object_id = OBJECT_ID('dbo.TimeOffRequests')) CREATE INDEX [IX_TimeOffRequests_State_Starts] ON [dbo].[TimeOffRequests] ([State], [StartsOnUtc], [EndsOnUtc]);");

			if (!Schema.Table("TimeOffDecisions").Exists())
			{
				Create.Table("TimeOffDecisions")
					.WithColumn("TimeOffDecisionId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("TimeOffRequestId").AsInt32().NotNullable()
					.WithColumn("Step").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ActorUserId").AsString(128).Nullable()
					.WithColumn("Outcome").AsInt32().NotNullable()
					.WithColumn("OutsideChain").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Note").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ProtectedCatalogVersion").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("OccurredOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TimeOffDecisions_Department_Request' AND object_id = OBJECT_ID('dbo.TimeOffDecisions')) CREATE INDEX [IX_TimeOffDecisions_Department_Request] ON [dbo].[TimeOffDecisions] ([DepartmentId], [TimeOffRequestId]);");

			if (!Schema.Table("TimeOffRequestFiles").Exists())
			{
				Create.Table("TimeOffRequestFiles")
					.WithColumn("TimeOffRequestFileId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("TimeOffRequestId").AsInt32().NotNullable()
					.WithColumn("FileName").AsString(int.MaxValue).Nullable()
					.WithColumn("ContentType").AsString(200).Nullable()
					.WithColumn("Size").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ProtectedCatalogVersion").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("UploadedByUserId").AsString(128).Nullable()
					.WithColumn("UploadedOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TimeOffRequestFiles_Department_Request' AND object_id = OBJECT_ID('dbo.TimeOffRequestFiles')) CREATE INDEX [IX_TimeOffRequestFiles_Department_Request] ON [dbo].[TimeOffRequestFiles] ([DepartmentId], [TimeOffRequestId]);");

			if (!Schema.Table("TimeOffSlotClaims").Exists())
			{
				Create.Table("TimeOffSlotClaims")
					.WithColumn("TimeOffSlotClaimId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("TimeOffRequestId").AsInt32().NotNullable()
					.WithColumn("ScopeKey").AsString(64).NotNullable()
					.WithColumn("SlotDate").AsDateTime2().NotNullable()
					.WithColumn("SlotNumber").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_TimeOffSlotClaims_Slot' AND object_id = OBJECT_ID('dbo.TimeOffSlotClaims')) CREATE UNIQUE INDEX [UX_TimeOffSlotClaims_Slot] ON [dbo].[TimeOffSlotClaims] ([DepartmentId], [ScopeKey], [SlotDate], [SlotNumber]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_TimeOffSlotClaims_Request' AND object_id = OBJECT_ID('dbo.TimeOffSlotClaims')) CREATE INDEX [IX_TimeOffSlotClaims_Request] ON [dbo].[TimeOffSlotClaims] ([DepartmentId], [TimeOffRequestId]);");
		}

		public override void Down()
		{
			// The leave periods approved time off wrote (D45) go while their requests can still be told apart; manual leave stays.
			Execute.Sql("IF COL_LENGTH('dbo.MemberLeavePeriods', 'TimeOffRequestId') IS NOT NULL " +
				"EXEC('DELETE FROM [dbo].[MemberLeavePeriods] WHERE [Source] = 1 OR [TimeOffRequestId] IS NOT NULL');");

			foreach (var table in new[] { "TimeOffSlotClaims", "TimeOffRequestFiles", "TimeOffDecisions", "TimeOffRequests", "TimeOffBlackouts", "TimeOffPolicies", "TimeOffTypes" })
			{
				if (Schema.Table(table).Exists())
					Delete.Table(table);
			}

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
