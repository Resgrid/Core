using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM5 open shifts (free, shifts-scheduling-modernization-plan.md §4.10, SM5):
	/// <list type="bullet">
	/// <item>StaffingVacancies: one open seat (shift day, position, role, group, window), cause, source and dedupe key, status and the fill;</item>
	/// <item>VacancyCampaigns: one callback run per vacancy (mode, channels, waves, offer minutes, quiet hours, caps and counts);</item>
	/// <item>VacancyOffers: one candidate per campaign (wave, list position, status, skip reason, token for push/voice/link);</item>
	/// <item>VacancyOfferEvents: the append-only offer log, hash-chained per department (unique department + sequence);</item>
	/// <item>VacancyOfferChainCheckpoints: the last verified point of each department's chain;</item>
	/// <item>the Shifts.Vacancies flag, seeded on (rollout and kill switch).</item>
	/// </list>
	/// Codes and ids only (no free text, no Advanced Data Protection). No foreign keys; UnlinkedDepartmentCleanup removes the rows.
	/// Existence-guarded for safe retry.
	/// </summary>
	[Migration(452)]
	public class M0452_AddVacancies : Migration
	{
		public const string FlagKey = "Shifts.Vacancies";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Shifts open shifts and callbacks', 'Shifts vacancies, callback campaigns and the offer log (SM5) rollout and kill switch. Off: the vacancy and callback pages and v4 routes are hidden, the worker sends no waves for the department and no vacancy opens automatically; rows already written stay. Seeded on.', 'Shifts', 1);");

			if (!Schema.Table("StaffingVacancies").Exists())
			{
				Create.Table("StaffingVacancies")
					.WithColumn("StaffingVacancyId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("ShiftId").AsInt32().Nullable()
					.WithColumn("ShiftDayId").AsInt32().Nullable()
					.WithColumn("ShiftPositionId").AsInt32().Nullable()
					.WithColumn("RoleId").AsInt32().Nullable()
					.WithColumn("DepartmentGroupId").AsInt32().Nullable()
					.WithColumn("StartsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("EndsOnUtc").AsDateTime2().NotNullable()
					.WithColumn("Cause").AsInt32().NotNullable()
					.WithColumn("Source").AsInt32().NotNullable()
					.WithColumn("SourceId").AsString(64).Nullable()
					.WithColumn("DedupeKey").AsString(128).Nullable()
					.WithColumn("ReplacesUserId").AsString(128).Nullable()
					.WithColumn("Status").AsInt32().NotNullable()
					.WithColumn("VacancyCampaignId").AsInt32().Nullable()
					.WithColumn("FilledByUserId").AsString(128).Nullable()
					.WithColumn("FilledVia").AsInt32().Nullable()
					.WithColumn("FilledOn").AsDateTime2().Nullable()
					.WithColumn("ReasonCode").AsInt32().Nullable()
					.WithColumn("UnfilledNotifiedOn").AsDateTime2().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StaffingVacancies_Dept_Window' AND object_id = OBJECT_ID('dbo.StaffingVacancies')) CREATE INDEX [IX_StaffingVacancies_Dept_Window] ON [dbo].[StaffingVacancies] ([DepartmentId], [StartsOnUtc], [EndsOnUtc]) INCLUDE ([Status]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StaffingVacancies_Dept_ShiftDay' AND object_id = OBJECT_ID('dbo.StaffingVacancies')) CREATE INDEX [IX_StaffingVacancies_Dept_ShiftDay] ON [dbo].[StaffingVacancies] ([DepartmentId], [ShiftDayId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_StaffingVacancies_Status_Start' AND object_id = OBJECT_ID('dbo.StaffingVacancies')) CREATE INDEX [IX_StaffingVacancies_Status_Start] ON [dbo].[StaffingVacancies] ([Status], [StartsOnUtc]);");
			// Automatic vacancies never open twice for one shortage (filtered: manual vacancies carry no key).
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_StaffingVacancies_Dept_Dedupe' AND object_id = OBJECT_ID('dbo.StaffingVacancies')) CREATE UNIQUE INDEX [UX_StaffingVacancies_Dept_Dedupe] ON [dbo].[StaffingVacancies] ([DepartmentId], [DedupeKey]) WHERE [DedupeKey] IS NOT NULL;");

			if (!Schema.Table("VacancyCampaigns").Exists())
			{
				Create.Table("VacancyCampaigns")
					.WithColumn("VacancyCampaignId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("StaffingVacancyId").AsInt32().NotNullable()
					.WithColumn("Mode").AsInt32().NotNullable()
					.WithColumn("Status").AsInt32().NotNullable()
					.WithColumn("Channels").AsInt32().NotNullable()
					.WithColumn("WaveSize").AsInt32().NotNullable()
					.WithColumn("WaveMinutes").AsInt32().NotNullable()
					.WithColumn("OfferMinutes").AsInt32().NotNullable()
					.WithColumn("CurrentWave").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("NextWaveOnUtc").AsDateTime2().Nullable()
					.WithColumn("RespectQuietHours").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("SmsCap").AsInt32().Nullable()
					.WithColumn("VoiceCap").AsInt32().Nullable()
					.WithColumn("EstimatedSms").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("EstimatedVoice").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SmsSent").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("VoiceCalls").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("EmailsSent").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("PushesSent").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("StartedOn").AsDateTime2().NotNullable()
					.WithColumn("StartedByUserId").AsString(128).Nullable()
					.WithColumn("EndedOn").AsDateTime2().Nullable()
					.WithColumn("EndedByUserId").AsString(128).Nullable()
					.WithColumn("ReasonCode").AsInt32().Nullable();
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VacancyCampaigns_Dept_Vacancy' AND object_id = OBJECT_ID('dbo.VacancyCampaigns')) CREATE INDEX [IX_VacancyCampaigns_Dept_Vacancy] ON [dbo].[VacancyCampaigns] ([DepartmentId], [StaffingVacancyId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VacancyCampaigns_Status_NextWave' AND object_id = OBJECT_ID('dbo.VacancyCampaigns')) CREATE INDEX [IX_VacancyCampaigns_Status_NextWave] ON [dbo].[VacancyCampaigns] ([Status], [NextWaveOnUtc]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VacancyCampaigns_Dept_Started' AND object_id = OBJECT_ID('dbo.VacancyCampaigns')) CREATE INDEX [IX_VacancyCampaigns_Dept_Started] ON [dbo].[VacancyCampaigns] ([DepartmentId], [StartedOn]) INCLUDE ([SmsSent], [VoiceCalls]);");

			if (!Schema.Table("VacancyOffers").Exists())
			{
				Create.Table("VacancyOffers")
					.WithColumn("VacancyOfferId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("VacancyCampaignId").AsInt32().NotNullable()
					.WithColumn("StaffingVacancyId").AsInt32().NotNullable()
					.WithColumn("UserId").AsString(128).NotNullable()
					.WithColumn("Wave").AsInt32().NotNullable()
					.WithColumn("ListPosition").AsInt32().NotNullable()
					.WithColumn("Status").AsInt32().NotNullable()
					.WithColumn("SkipReason").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ChannelsSent").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Token").AsString(32).NotNullable()
					.WithColumn("SentOn").AsDateTime2().Nullable()
					.WithColumn("ExpiresOn").AsDateTime2().Nullable()
					.WithColumn("RespondedOn").AsDateTime2().Nullable()
					.WithColumn("ResponseChannel").AsInt32().Nullable();
			}
			// One offer per member per campaign (dedupe), and the token is the push code, voice and link handle.
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_VacancyOffers_Campaign_User' AND object_id = OBJECT_ID('dbo.VacancyOffers')) CREATE UNIQUE INDEX [UX_VacancyOffers_Campaign_User] ON [dbo].[VacancyOffers] ([VacancyCampaignId], [UserId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_VacancyOffers_Token' AND object_id = OBJECT_ID('dbo.VacancyOffers')) CREATE UNIQUE INDEX [UX_VacancyOffers_Token] ON [dbo].[VacancyOffers] ([Token]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VacancyOffers_Dept_User' AND object_id = OBJECT_ID('dbo.VacancyOffers')) CREATE INDEX [IX_VacancyOffers_Dept_User] ON [dbo].[VacancyOffers] ([DepartmentId], [UserId]) INCLUDE ([Status], [ExpiresOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VacancyOffers_Status_Expires' AND object_id = OBJECT_ID('dbo.VacancyOffers')) CREATE INDEX [IX_VacancyOffers_Status_Expires] ON [dbo].[VacancyOffers] ([Status], [ExpiresOn]);");

			if (!Schema.Table("VacancyOfferEvents").Exists())
			{
				Create.Table("VacancyOfferEvents")
					.WithColumn("VacancyOfferEventId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("EventId").AsString(32).NotNullable()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("Sequence").AsInt64().NotNullable()
					.WithColumn("StaffingVacancyId").AsInt32().NotNullable()
					.WithColumn("VacancyCampaignId").AsInt32().Nullable()
					.WithColumn("VacancyOfferId").AsInt32().Nullable()
					.WithColumn("UserId").AsString(128).Nullable()
					.WithColumn("Action").AsInt32().NotNullable()
					.WithColumn("Channel").AsInt32().Nullable()
					.WithColumn("Wave").AsInt32().Nullable()
					.WithColumn("ListPosition").AsInt32().Nullable()
					.WithColumn("ReasonCode").AsInt32().Nullable()
					.WithColumn("ActorUserId").AsString(128).Nullable()
					.WithColumn("OccurredUtc").AsDateTime2().NotNullable()
					.WithColumn("PreviousHash").AsString(64).NotNullable()
					.WithColumn("Hash").AsString(64).NotNullable();
			}
			// The unique department + sequence index serializes chain writers across hosts.
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_VacancyOfferEvents_Dept_Sequence' AND object_id = OBJECT_ID('dbo.VacancyOfferEvents')) CREATE UNIQUE INDEX [UX_VacancyOfferEvents_Dept_Sequence] ON [dbo].[VacancyOfferEvents] ([DepartmentId], [Sequence]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_VacancyOfferEvents_Dept_Vacancy' AND object_id = OBJECT_ID('dbo.VacancyOfferEvents')) CREATE INDEX [IX_VacancyOfferEvents_Dept_Vacancy] ON [dbo].[VacancyOfferEvents] ([DepartmentId], [StaffingVacancyId]);");

			if (!Schema.Table("VacancyOfferChainCheckpoints").Exists())
			{
				Create.Table("VacancyOfferChainCheckpoints")
					.WithColumn("DepartmentId").AsInt32().NotNullable().PrimaryKey()
					.WithColumn("Sequence").AsInt64().NotNullable()
					.WithColumn("Hash").AsString(64).NotNullable()
					.WithColumn("VerifiedOn").AsDateTime2().NotNullable()
					.WithColumn("IsBroken").AsBoolean().NotNullable().WithDefaultValue(false);
			}
		}

		public override void Down()
		{
			foreach (var table in new[] { "VacancyOfferChainCheckpoints", "VacancyOfferEvents", "VacancyOffers", "VacancyCampaigns", "StaffingVacancies" })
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
