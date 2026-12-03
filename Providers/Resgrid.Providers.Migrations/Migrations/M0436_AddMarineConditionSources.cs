using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Lifeguard use case G5: marine conditions. MarineConditionSources (one row per station group: NDBC buoy, CO-OPS tide station, NWS
	/// surf zone forecast office and zone) and PublicConditionBoards.ShowMarineConditions (the public page shows each location's water
	/// temperature, waves, tides and rip current risk; off by default). No foreign keys; UnlinkedDepartmentCleanup removes the rows.
	/// Existence-guarded for safe retry.
	/// </summary>
	[Migration(436)]
	public class M0436_AddMarineConditionSources : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("MarineConditionSources").Exists())
			{
				Create.Table("MarineConditionSources")
					.WithColumn("MarineConditionSourceId").AsInt32().NotNullable().PrimaryKey().Identity()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("DepartmentGroupId").AsInt32().NotNullable()
					.WithColumn("BuoyStationId").AsAnsiString(5).Nullable()
					.WithColumn("TideStationId").AsAnsiString(7).Nullable()
					.WithColumn("SurfForecastOffice").AsAnsiString(3).Nullable()
					.WithColumn("SurfZoneId").AsAnsiString(6).Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedByUserId").AsString(128).Nullable();
			}

			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_MarineConditionSources_Group' AND object_id = OBJECT_ID('dbo.MarineConditionSources'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_MarineConditionSources_Group] ON [dbo].[MarineConditionSources] ([DepartmentId], [DepartmentGroupId]);");

			if (Schema.Table("PublicConditionBoards").Exists() && !Schema.Table("PublicConditionBoards").Column("ShowMarineConditions").Exists())
				Alter.Table("PublicConditionBoards").AddColumn("ShowMarineConditions").AsBoolean().NotNullable().WithDefaultValue(false);
		}

		public override void Down()
		{
			if (Schema.Table("PublicConditionBoards").Column("ShowMarineConditions").Exists())
			{
				Execute.Sql(@"
DECLARE @constraint sysname = (SELECT dc.name FROM sys.default_constraints dc JOIN sys.columns c ON c.default_object_id = dc.object_id
	WHERE dc.parent_object_id = OBJECT_ID('dbo.PublicConditionBoards') AND c.name = 'ShowMarineConditions');
IF @constraint IS NOT NULL EXEC('ALTER TABLE [dbo].[PublicConditionBoards] DROP CONSTRAINT [' + @constraint + ']');");
				Delete.Column("ShowMarineConditions").FromTable("PublicConditionBoards");
			}
			if (Schema.Table("MarineConditionSources").Exists())
				Delete.Table("MarineConditionSources");
		}
	}
}
