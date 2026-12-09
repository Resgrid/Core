using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// PR #602 review CR049: adding an ECC console preset to a shift is atomic. ShiftPositions (M0448) has no unique name, and must not get one:
	/// the web editor, v4 and shift templates create same-name seats per group and unit ("Driver" on Engine 1 and on Engine 2), so a unique
	/// (ShiftId, Name) would refuse real seats. Instead a seat a pack adds from a preset carries the preset's key (<c>PresetKey</c>, lowercase;
	/// null for every other seat), and UX_ShiftPositions_Dept_Shift_PresetKey allows one live seat per department, shift and key. Two requests
	/// that both read the shift before either inserted can no longer both add the preset: the second insert is refused and EccPackService reports
	/// the preset as existing.
	///
	/// Filtered to rows with a key that are not deleted, so seats without a key are unconstrained and a preset seat deleted (soft) can be added
	/// again. Every row already there has no key (the column is new), so there is nothing to clean up first. Existence-guarded for safe retry.
	/// </summary>
	[Migration(464)]
	public class M0464_AddShiftPositionPresetKey : Migration
	{
		public const string IndexName = "UX_ShiftPositions_Dept_Shift_PresetKey";

		public override void Up()
		{
			if (!Schema.Table("ShiftPositions").Column("PresetKey").Exists())
				Alter.Table("ShiftPositions").AddColumn("PresetKey").AsString(64).Nullable();

			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '" + IndexName + "' AND object_id = OBJECT_ID('dbo.ShiftPositions')) " +
				"CREATE UNIQUE INDEX [" + IndexName + "] ON [dbo].[ShiftPositions] ([DepartmentId], [ShiftId], [PresetKey]) " +
				"WHERE [PresetKey] IS NOT NULL AND [IsDeleted] = 0;");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = '" + IndexName + "' AND object_id = OBJECT_ID('dbo.ShiftPositions')) " +
				"DROP INDEX [" + IndexName + "] ON [dbo].[ShiftPositions];");

			if (Schema.Table("ShiftPositions").Column("PresetKey").Exists())
				Delete.Column("PresetKey").FromTable("ShiftPositions");
		}
	}
}
