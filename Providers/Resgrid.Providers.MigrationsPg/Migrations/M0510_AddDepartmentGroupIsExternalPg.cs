using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// Marks a group whose units and people belong to another organization (see the SQL Server M0510). Default off.
	/// </summary>
	[Migration(510)]
	public class M0510_AddDepartmentGroupIsExternalPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("ALTER TABLE departmentgroups ADD COLUMN IF NOT EXISTS isexternal boolean NOT NULL DEFAULT false;");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE departmentgroups DROP COLUMN IF EXISTS isexternal;");
		}
	}
}
