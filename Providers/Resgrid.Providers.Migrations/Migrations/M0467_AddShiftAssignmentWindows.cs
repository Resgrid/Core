using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(467)]
	public class M0467_AddShiftAssignmentWindows : Migration
	{
		public override void Up()
		{
			if (!Schema.Table("ShiftSignups").Column("AssignedStartsOnUtc").Exists())
				Alter.Table("ShiftSignups").AddColumn("AssignedStartsOnUtc").AsDateTime2().Nullable();
			if (!Schema.Table("ShiftSignups").Column("AssignedEndsOnUtc").Exists())
				Alter.Table("ShiftSignups").AddColumn("AssignedEndsOnUtc").AsDateTime2().Nullable();

			Execute.Sql("""
				IF OBJECT_ID(N'dbo.CK_ShiftSignups_AssignedWindow', N'C') IS NULL
					ALTER TABLE dbo.ShiftSignups ADD CONSTRAINT CK_ShiftSignups_AssignedWindow CHECK (
						(AssignedStartsOnUtc IS NULL AND AssignedEndsOnUtc IS NULL) OR
						(AssignedStartsOnUtc IS NOT NULL AND AssignedEndsOnUtc IS NOT NULL AND AssignedStartsOnUtc < AssignedEndsOnUtc));
				""");
			if (!Schema.Table("ShiftSignups").Index("IX_ShiftSignups_Waitlists").Exists())
				Execute.Sql("CREATE INDEX IX_ShiftSignups_Waitlists ON dbo.ShiftSignups (ShiftId, ShiftDay) WHERE Kind = 3;");
		}

		public override void Down()
		{
			Execute.Sql("""
				DROP INDEX IF EXISTS IX_ShiftSignups_Waitlists ON dbo.ShiftSignups;
				ALTER TABLE dbo.ShiftSignups DROP CONSTRAINT IF EXISTS CK_ShiftSignups_AssignedWindow;
				""");
			if (Schema.Table("ShiftSignups").Column("AssignedStartsOnUtc").Exists())
				Delete.Column("AssignedStartsOnUtc").FromTable("ShiftSignups");
			if (Schema.Table("ShiftSignups").Column("AssignedEndsOnUtc").Exists())
				Delete.Column("AssignedEndsOnUtc").FromTable("ShiftSignups");
		}
	}
}
