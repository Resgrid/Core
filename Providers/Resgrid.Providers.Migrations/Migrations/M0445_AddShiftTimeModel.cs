using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM1 time model (free tier, shifts-scheduling-modernization-plan.md §4.2, SF-16, SF-18):
	/// <list type="bullet">
	/// <item>Shifts.StartMinuteOfDay (0–1439) and Shifts.DurationMinutes (1 minute to 14 days): the shift's time as a start plus a length, so a
	/// shift can run longer than 24 hours. NULL on rows saved before SM1; the roster resolver then reads the StartTime/EndTime text, and the
	/// next save of the shift fills them;</item>
	/// <item>ShiftDays.StartsOnUtc and ShiftDays.EndsOnUtc: the day's instants in the department's zone, written when a day is added and
	/// recomputed for future days when the shift's times change. Past days keep theirs (frozen), so an edit never rewrites history;</item>
	/// <item>IX_ShiftDays_StartsOnUtc on (StartsOnUtc, EndsOnUtc) including ShiftId, for the resolver's range reads.</item>
	/// </list>
	/// Additive and existence-guarded; every column is operational (no Advanced Data Protection catalog entry).
	/// </summary>
	[Migration(445)]
	public class M0445_AddShiftTimeModel : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("Shifts").Column("StartMinuteOfDay").Exists())
				Alter.Table("Shifts").AddColumn("StartMinuteOfDay").AsInt32().Nullable();

			if (!Schema.Table("Shifts").Column("DurationMinutes").Exists())
				Alter.Table("Shifts").AddColumn("DurationMinutes").AsInt32().Nullable();

			if (!Schema.Table("ShiftDays").Column("StartsOnUtc").Exists())
				Alter.Table("ShiftDays").AddColumn("StartsOnUtc").AsDateTime2().Nullable();

			if (!Schema.Table("ShiftDays").Column("EndsOnUtc").Exists())
				Alter.Table("ShiftDays").AddColumn("EndsOnUtc").AsDateTime2().Nullable();

			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftDays_StartsOnUtc' AND object_id = OBJECT_ID('dbo.ShiftDays')) " +
				"CREATE INDEX [IX_ShiftDays_StartsOnUtc] ON [dbo].[ShiftDays] ([StartsOnUtc], [EndsOnUtc]) INCLUDE ([ShiftId]);");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ShiftDays_StartsOnUtc' AND object_id = OBJECT_ID('dbo.ShiftDays')) DROP INDEX [IX_ShiftDays_StartsOnUtc] ON [dbo].[ShiftDays];");

			if (Schema.Table("ShiftDays").Column("EndsOnUtc").Exists())
				Delete.Column("EndsOnUtc").FromTable("ShiftDays");
			if (Schema.Table("ShiftDays").Column("StartsOnUtc").Exists())
				Delete.Column("StartsOnUtc").FromTable("ShiftDays");
			if (Schema.Table("Shifts").Column("DurationMinutes").Exists())
				Delete.Column("DurationMinutes").FromTable("Shifts");
			if (Schema.Table("Shifts").Column("StartMinuteOfDay").Exists())
				Delete.Column("StartMinuteOfDay").FromTable("Shifts");
		}
	}
}
