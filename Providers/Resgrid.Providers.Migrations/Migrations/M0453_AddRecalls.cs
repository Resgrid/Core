using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM5 emergency recall, deployment poll and home-station backfill (free, shifts-scheduling-modernization-plan.md §4.10, SM5,
	/// VS26, VS28, VS45):
	/// <list type="bullet">
	/// <item>Recalls: one emergency recall or deployment poll (kind, status, operational message, report-to, target group and roles, needed
	/// count, deployment or call, channels and counts);</item>
	/// <item>RecallResponses: one recipient (answer Coming/Can't with an ETA, channels, token for push and voice);</item>
	/// <item>ShiftDeploymentHolds: a deployed member held off home rosters, owning the off-duty leave period and the backfill vacancies;</item>
	/// <item>the Shifts.Recall flag, seeded on (rollout and kill switch).</item>
	/// </list>
	/// Codes, counts and ids only (answers are never free text). No foreign keys; UnlinkedDepartmentCleanup removes the rows.
	/// Existence-guarded for safe retry.
	/// </summary>
	[Migration(453)]
	public class M0453_AddRecalls : Migration
	{
		public const string FlagKey = "Shifts.Recall";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts emergency recall and deployment backfill', 'Shifts emergency recall, deployment availability poll and home-station backfill (SM5) rollout and kill switch. Off: the recall console, deployment poll and v4 routes are hidden and deployment holds stop syncing; rows already written stay. Seeded on.', 'Shifts', 1);");

			if (!Schema.Table("Recalls").Exists())
			{
				Create.Table("Recalls")
					.WithColumn("RecallId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("Kind").AsInt32().NotNullable()
					.WithColumn("Status").AsInt32().NotNullable()
					.WithColumn("Message").AsString(250).Nullable()
					.WithColumn("ReportTo").AsString(200).Nullable()
					.WithColumn("DepartmentGroupId").AsInt32().Nullable()
					.WithColumn("RoleIds").AsString(1000).Nullable()
					.WithColumn("NeededCount").AsInt32().Nullable()
					.WithColumn("DeploymentId").AsString(128).Nullable()
					.WithColumn("CallId").AsInt32().Nullable()
					.WithColumn("Channels").AsInt32().NotNullable()
					.WithColumn("IncludeOnDuty").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Recipients").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SmsSent").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("VoiceCalls").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("StartedOn").AsDateTime2().NotNullable()
					.WithColumn("StartedByUserId").AsString(128).Nullable()
					.WithColumn("ClosesOn").AsDateTime2().Nullable()
					.WithColumn("ClosedOn").AsDateTime2().Nullable()
					.WithColumn("ClosedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Recalls_Dept_Started' AND object_id = OBJECT_ID('dbo.Recalls')) CREATE INDEX [IX_Recalls_Dept_Started] ON [dbo].[Recalls] ([DepartmentId], [StartedOn]) INCLUDE ([Status], [SmsSent], [VoiceCalls]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Recalls_Status_Closes' AND object_id = OBJECT_ID('dbo.Recalls')) CREATE INDEX [IX_Recalls_Status_Closes] ON [dbo].[Recalls] ([Status], [ClosesOn]);");

			if (!Schema.Table("RecallResponses").Exists())
			{
				Create.Table("RecallResponses")
					.WithColumn("RecallResponseId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("RecallId").AsInt32().NotNullable()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Answer").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("EtaMinutes").AsInt32().Nullable()
					.WithColumn("ChannelsSent").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Token").AsString(32).NotNullable()
					.WithColumn("SentOn").AsDateTime2().Nullable()
					.WithColumn("RespondedOn").AsDateTime2().Nullable()
					.WithColumn("ResponseChannel").AsInt32().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_RecallResponses_Recall_User' AND object_id = OBJECT_ID('dbo.RecallResponses')) CREATE UNIQUE INDEX [UX_RecallResponses_Recall_User] ON [dbo].[RecallResponses] ([RecallId], [UserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_RecallResponses_Token' AND object_id = OBJECT_ID('dbo.RecallResponses')) CREATE UNIQUE INDEX [UX_RecallResponses_Token] ON [dbo].[RecallResponses] ([Token]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RecallResponses_Dept_User' AND object_id = OBJECT_ID('dbo.RecallResponses')) CREATE INDEX [IX_RecallResponses_Dept_User] ON [dbo].[RecallResponses] ([DepartmentId], [UserId]) INCLUDE ([Answer]);");

			if (!Schema.Table("ShiftDeploymentHolds").Exists())
			{
				Create.Table("ShiftDeploymentHolds")
					.WithColumn("ShiftDeploymentHoldId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("DeploymentId").AsString(128).NotNullable()
					.WithColumn("DeploymentPersonnelId").AsString(128).NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("StartsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("EndsOnUtc").AsDateTime2().Nullable()
					.WithColumn("MemberLeavePeriodId").AsInt32().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("ReleasedOn").AsDateTime2().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ShiftDeploymentHolds_Dept_Personnel' AND object_id = OBJECT_ID('dbo.ShiftDeploymentHolds')) CREATE UNIQUE INDEX [UX_ShiftDeploymentHolds_Dept_Personnel] ON [dbo].[ShiftDeploymentHolds] ([DepartmentId], [DeploymentPersonnelId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftDeploymentHolds_Dept_Deployment' AND object_id = OBJECT_ID('dbo.ShiftDeploymentHolds')) CREATE INDEX [IX_ShiftDeploymentHolds_Dept_Deployment] ON [dbo].[ShiftDeploymentHolds] ([DepartmentId], [DeploymentId]) INCLUDE ([ReleasedOn]);");
		}

		public override void Down()
		{
			foreach (var table in new[] { "ShiftDeploymentHolds", "RecallResponses", "Recalls" })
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
