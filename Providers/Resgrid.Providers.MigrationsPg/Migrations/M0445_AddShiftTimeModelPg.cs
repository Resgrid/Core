using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0445_AddShiftTimeModel: shifts.startminuteofday and shifts.durationminutes, shiftdays.startsonutc and
	/// shiftdays.endsonutc (all nullable) and ix_shiftdays_startsonutc. Guarded for safe retry.
	/// </summary>
	[Migration(445)]
	public class M0445_AddShiftTimeModelPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("ALTER TABLE public.shifts ADD COLUMN IF NOT EXISTS startminuteofday integer NULL;");
			Execute.Sql("ALTER TABLE public.shifts ADD COLUMN IF NOT EXISTS durationminutes integer NULL;");
			Execute.Sql("ALTER TABLE public.shiftdays ADD COLUMN IF NOT EXISTS startsonutc timestamp without time zone NULL;");
			Execute.Sql("ALTER TABLE public.shiftdays ADD COLUMN IF NOT EXISTS endsonutc timestamp without time zone NULL;");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_shiftdays_startsonutc ON public.shiftdays (startsonutc, endsonutc) INCLUDE (shiftid);");
		}

		public override void Down()
		{
			Execute.Sql("DROP INDEX IF EXISTS public.ix_shiftdays_startsonutc;");
			Execute.Sql("ALTER TABLE public.shiftdays DROP COLUMN IF EXISTS endsonutc;");
			Execute.Sql("ALTER TABLE public.shiftdays DROP COLUMN IF EXISTS startsonutc;");
			Execute.Sql("ALTER TABLE public.shifts DROP COLUMN IF EXISTS durationminutes;");
			Execute.Sql("ALTER TABLE public.shifts DROP COLUMN IF EXISTS startminuteofday;");
		}
	}
}
