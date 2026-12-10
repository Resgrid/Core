using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(467)]
	public class M0467_AddShiftAssignmentWindowsPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("""
				ALTER TABLE public.shiftsignups ADD COLUMN IF NOT EXISTS assignedstartsonutc timestamp without time zone NULL,
					ADD COLUMN IF NOT EXISTS assignedendsonutc timestamp without time zone NULL;
				DO $$
				BEGIN
					IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_shiftsignups_assignedwindow'
						AND conrelid = 'public.shiftsignups'::regclass) THEN
						ALTER TABLE public.shiftsignups ADD CONSTRAINT ck_shiftsignups_assignedwindow CHECK (
							(assignedstartsonutc IS NULL AND assignedendsonutc IS NULL) OR
							(assignedstartsonutc IS NOT NULL AND assignedendsonutc IS NOT NULL AND assignedstartsonutc < assignedendsonutc));
					END IF;
				END $$;
				CREATE INDEX IF NOT EXISTS ix_shiftsignups_waitlists ON public.shiftsignups (shiftid, shiftday) WHERE kind = 3;
				""");
		}

		public override void Down()
		{
			Execute.Sql("""
				DROP INDEX IF EXISTS public.ix_shiftsignups_waitlists;
				ALTER TABLE public.shiftsignups DROP CONSTRAINT IF EXISTS ck_shiftsignups_assignedwindow;
				ALTER TABLE public.shiftsignups DROP COLUMN IF EXISTS assignedstartsonutc, DROP COLUMN IF EXISTS assignedendsonutc;
				""");
		}
	}
}
