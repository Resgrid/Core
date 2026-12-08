using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0456_AddDepartmentLinkRosterShare: departmentlinks.departmentshareroster and linkeddepartmentshareroster
	/// (boolean, false). Guarded for safe retry.
	/// </summary>
	[Migration(456)]
	public class M0456_AddDepartmentLinkRosterSharePg : Migration
	{
		private static readonly string[] Columns = { "departmentshareroster", "linkeddepartmentshareroster" };

		public override void Up()
		{
			foreach (var column in Columns)
				Execute.Sql($"ALTER TABLE IF EXISTS public.departmentlinks ADD COLUMN IF NOT EXISTS {column} boolean NOT NULL DEFAULT false;");
		}

		public override void Down()
		{
			foreach (var column in Columns)
				Execute.Sql($"ALTER TABLE IF EXISTS public.departmentlinks DROP COLUMN IF EXISTS {column};");
		}
	}
}
