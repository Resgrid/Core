using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0464_AddShiftPositionPresetKey (PR #602 review CR049): shiftpositions.presetkey (varchar, lowercase key of the pack preset a
	/// seat was added from; null otherwise) and the partial unique index ux_shiftpositions_dept_shift_presetkey, one live seat per department,
	/// shift and key. Names stay unconstrained (same-name seats per group and unit are legitimate). No cleanup: every existing row has no key.
	/// Guarded for safe retry.
	/// </summary>
	[Migration(464)]
	public class M0464_AddShiftPositionPresetKeyPg : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
ALTER TABLE public.shiftpositions ADD COLUMN IF NOT EXISTS presetkey varchar(64) NULL;
CREATE UNIQUE INDEX IF NOT EXISTS ux_shiftpositions_dept_shift_presetkey ON public.shiftpositions (departmentid, shiftid, presetkey)
	WHERE presetkey IS NOT NULL AND isdeleted = FALSE;");
		}

		public override void Down()
		{
			Execute.Sql(@"
DROP INDEX IF EXISTS public.ux_shiftpositions_dept_shift_presetkey;
ALTER TABLE public.shiftpositions DROP COLUMN IF EXISTS presetkey;");
		}
	}
}
