using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM10/SM12 crew anchors after SM3 (shifts-scheduling-modernization-plan.md §11.4, §11.6, D37; §15.1 gaps closed 2026-12-07):
	/// <list type="bullet">
	/// <item>ShiftLogAnchors.Crew: a Crew anchor's SM3 crew label (ShiftLogAnchorKinds.Crew = 3), one log per tour of the crew's bound shifts;</item>
	/// <item>DepartmentTaskRecurrences.Crew: a per-shift recurrence that follows an SM3 crew's tours.</item>
	/// </list>
	/// Both are operational (a crew label, as ShiftRotations.Crew, nvarchar(16)). Crew and OnDutyCrew task audiences need no column: the label
	/// (or "*") is stored in DepartmentTasks.AudienceId. Existence-guarded for safe retry.
	/// </summary>
	[Migration(457)]
	public class M0457_AddWorkforceCrewAnchors : Migration
	{
		public override void Up()
		{
			if (Schema.Table("ShiftLogAnchors").Exists() && !Schema.Table("ShiftLogAnchors").Column("Crew").Exists())
				Alter.Table("ShiftLogAnchors").AddColumn("Crew").AsString(16).Nullable();
			if (Schema.Table("DepartmentTaskRecurrences").Exists() && !Schema.Table("DepartmentTaskRecurrences").Column("Crew").Exists())
				Alter.Table("DepartmentTaskRecurrences").AddColumn("Crew").AsString(16).Nullable();
		}

		public override void Down()
		{
			if (Schema.Table("DepartmentTaskRecurrences").Exists() && Schema.Table("DepartmentTaskRecurrences").Column("Crew").Exists())
				Delete.Column("Crew").FromTable("DepartmentTaskRecurrences");
			if (Schema.Table("ShiftLogAnchors").Exists() && Schema.Table("ShiftLogAnchors").Column("Crew").Exists())
				Delete.Column("Crew").FromTable("ShiftLogAnchors");
		}
	}
}
