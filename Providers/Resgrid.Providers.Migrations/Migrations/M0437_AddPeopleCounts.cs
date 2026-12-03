using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// People Counts (generic people-count ingest; lifeguard use case G2b). PeopleCountAreas (the places counted: a beach zone, a hall,
	/// an entrance; code unique per department), PeopleCountReadings (counts as received, key area + minute, kept 35 days) and
	/// PeopleCountHours (hourly rows recomputed from the readings, kept). Counts only: no images, device or person identifiers.
	/// No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(437)]
	public class M0437_AddPeopleCounts : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("PeopleCountAreas").Exists())
			{
				Create.Table("PeopleCountAreas")
					.WithColumn("PeopleCountAreaId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("DepartmentGroupId").AsInt32().Nullable()
					.WithColumn("Name").AsString(100).NotNullable()
					.WithColumn("Code").AsAnsiString(50).NotNullable()
					.WithColumn("Capacity").AsInt32().Nullable()
					.WithColumn("WarningPercent").AsInt32().NotNullable().WithDefaultValue(85)
					.WithColumn("SortOrder").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("IsActive").AsBoolean().NotNullable().WithDefaultValue(true)
					.WithColumn("AlertLevel").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("AlertLevelChangedOn").AsDateTime2().Nullable()
					.WithColumn("LastReadingOn").AsDateTime2().Nullable()
					.WithColumn("LastOccupancy").AsInt32().Nullable()
					.WithColumn("LastOccupancyOn").AsDateTime2().Nullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedByUserId").AsString(128).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}

			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PeopleCountAreas_Code' AND object_id = OBJECT_ID('dbo.PeopleCountAreas'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_PeopleCountAreas_Code] ON [dbo].[PeopleCountAreas] ([DepartmentId], [Code]);

IF OBJECT_ID('dbo.PeopleCountReadings', 'U') IS NULL
	CREATE TABLE [dbo].[PeopleCountReadings] (
		[PeopleCountAreaId] int NOT NULL,
		[DepartmentId] int NOT NULL,
		[ObservedOn] datetime2 NOT NULL,
		[Occupancy] int NULL,
		[Entries] int NULL,
		[Exits] int NULL,
		[IntervalMinutes] int NOT NULL CONSTRAINT [DF_PeopleCountReadings_IntervalMinutes] DEFAULT (0),
		[Source] int NOT NULL,
		[ReceivedOn] datetime2 NOT NULL,
		[EnteredByUserId] nvarchar(128) NULL,
		CONSTRAINT [PK_PeopleCountReadings] PRIMARY KEY CLUSTERED ([PeopleCountAreaId], [ObservedOn])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PeopleCountReadings_Department' AND object_id = OBJECT_ID('dbo.PeopleCountReadings'))
	CREATE NONCLUSTERED INDEX [IX_PeopleCountReadings_Department] ON [dbo].[PeopleCountReadings] ([DepartmentId], [ObservedOn]);

IF OBJECT_ID('dbo.PeopleCountHours', 'U') IS NULL
	CREATE TABLE [dbo].[PeopleCountHours] (
		[PeopleCountAreaId] int NOT NULL,
		[DepartmentId] int NOT NULL,
		[HourStart] datetime2 NOT NULL,
		[Samples] int NOT NULL,
		[OccupancyPeak] int NULL,
		[OccupancyAverage] decimal(12, 2) NULL,
		[Entries] int NULL,
		[Exits] int NULL,
		[UpdatedOn] datetime2 NOT NULL,
		CONSTRAINT [PK_PeopleCountHours] PRIMARY KEY CLUSTERED ([PeopleCountAreaId], [HourStart])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PeopleCountHours_Department' AND object_id = OBJECT_ID('dbo.PeopleCountHours'))
	CREATE NONCLUSTERED INDEX [IX_PeopleCountHours_Department] ON [dbo].[PeopleCountHours] ([DepartmentId], [HourStart]);");
		}

		public override void Down()
		{
			Execute.Sql(@"
IF OBJECT_ID('dbo.PeopleCountHours', 'U') IS NOT NULL DROP TABLE [dbo].[PeopleCountHours];
IF OBJECT_ID('dbo.PeopleCountReadings', 'U') IS NOT NULL DROP TABLE [dbo].[PeopleCountReadings];");
			if (Schema.Table("PeopleCountAreas").Exists())
				Delete.Table("PeopleCountAreas");
		}
	}
}
