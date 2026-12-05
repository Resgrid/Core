using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Lifeguard use case G1: the public conditions page. PublicConditionBoards (one per department: unguessable token, on/off, title, level
	/// set, staffing and weather-alert choices, embedding), PublicConditionLocations (the station groups on the page and each one's current
	/// level, hazards and note), PublicConditionNotices (published notices for the page or a location, with start, expiry and removal) and
	/// PublicConditionChanges (the condition log: which flag flew when, set by whom). Seeds the feature flag Public.Conditions off. No foreign
	/// keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(435)]
	public class M0435_AddPublicConditions : Migration
	{
		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = 'Public.Conditions') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('Public.Conditions', 'Public conditions page', 'Public conditions page (lifeguard use case G1) rollout and kill switch: the staff screens, the anonymous page at /public/conditions/{token}, its embed route and JSON feed. Off: the screens return 404 and every public route is a plain 404; the data is kept. Seeded off.', 'Public', 0);");

			if (!Schema.Table("PublicConditionBoards").Exists())
			{
				Create.Table("PublicConditionBoards")
					.WithColumn("PublicConditionBoardId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("Token").AsAnsiString(32).NotNullable()
					.WithColumn("IsEnabled").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("Title").AsString(200).Nullable()
					.WithColumn("Intro").AsString(1000).Nullable()
					.WithColumn("LevelSet").AsString(50).Nullable()
					.WithColumn("StaffingWording").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("StaffingUnitTypes").AsString(1000).Nullable()
					.WithColumn("StaffingMaxAgeHours").AsInt32().NotNullable().WithDefaultValue(12)
					.WithColumn("WeatherAlertMode").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("WeatherAlertEvents").AsString(2000).Nullable()
					.WithColumn("EmbedEnabled").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("EmbedOrigins").AsString(1000).Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}

			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PublicConditionBoards_Department' AND object_id = OBJECT_ID('dbo.PublicConditionBoards'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_PublicConditionBoards_Department] ON [dbo].[PublicConditionBoards] ([DepartmentId]);");
			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PublicConditionBoards_Token' AND object_id = OBJECT_ID('dbo.PublicConditionBoards'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_PublicConditionBoards_Token] ON [dbo].[PublicConditionBoards] ([Token]);");

			if (!Schema.Table("PublicConditionLocations").Exists())
			{
				Create.Table("PublicConditionLocations")
					.WithColumn("PublicConditionLocationId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("DepartmentGroupId").AsInt32().NotNullable()
					.WithColumn("PublicName").AsString(200).Nullable()
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsVisible").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("Level").AsString(50).Nullable()
					.WithColumn("Hazards").AsString(500).Nullable()
					.WithColumn("Note").AsString(500).Nullable()
					.WithColumn("ConditionUpdatedOn").AsDateTime2().Nullable()
					.WithColumn("ConditionUpdatedByUserId").AsString(128).Nullable();
			}

			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PublicConditionLocations_Group' AND object_id = OBJECT_ID('dbo.PublicConditionLocations'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_PublicConditionLocations_Group] ON [dbo].[PublicConditionLocations] ([DepartmentId], [DepartmentGroupId]);");

			if (!Schema.Table("PublicConditionNotices").Exists())
			{
				Create.Table("PublicConditionNotices")
					.WithColumn("PublicConditionNoticeId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("PublicConditionLocationId").AsInt32().Nullable()
					.WithColumn("Severity").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Title").AsString(200).NotNullable()
					.WithColumn("Body").AsString(2000).Nullable()
					.WithColumn("StartsOn").AsDateTime2().NotNullable()
					.WithColumn("ExpiresOn").AsDateTime2().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("RemovedOn").AsDateTime2().Nullable()
					.WithColumn("RemovedByUserId").AsString(128).Nullable();
			}

			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PublicConditionNotices_Department' AND object_id = OBJECT_ID('dbo.PublicConditionNotices'))
	CREATE NONCLUSTERED INDEX [IX_PublicConditionNotices_Department] ON [dbo].[PublicConditionNotices] ([DepartmentId], [RemovedOn], [ExpiresOn]);");

			if (!Schema.Table("PublicConditionChanges").Exists())
			{
				Create.Table("PublicConditionChanges")
					.WithColumn("PublicConditionChangeId").AsInt64().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("PublicConditionLocationId").AsInt32().NotNullable()
					.WithColumn("Level").AsString(50).Nullable()
					.WithColumn("Hazards").AsString(500).Nullable()
					.WithColumn("Note").AsString(500).Nullable()
					.WithColumn("ChangedOn").AsDateTime2().NotNullable()
					.WithColumn("ChangedByUserId").AsString(128).Nullable();
			}

			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PublicConditionChanges_Location' AND object_id = OBJECT_ID('dbo.PublicConditionChanges'))
	CREATE NONCLUSTERED INDEX [IX_PublicConditionChanges_Location] ON [dbo].[PublicConditionChanges] ([DepartmentId], [PublicConditionLocationId], [ChangedOn]);");
		}

		public override void Down()
		{
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] = 'Public.Conditions';");
			if (Schema.Table("PublicConditionChanges").Exists())
				Delete.Table("PublicConditionChanges");
			if (Schema.Table("PublicConditionNotices").Exists())
				Delete.Table("PublicConditionNotices");
			if (Schema.Table("PublicConditionLocations").Exists())
				Delete.Table("PublicConditionLocations");
			if (Schema.Table("PublicConditionBoards").Exists())
				Delete.Table("PublicConditionBoards");
		}
	}
}
