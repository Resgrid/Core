using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// A unit status can carry its own turnout time (see the SQL Server M0509). Null = the department's times.
	/// </summary>
	[Migration(509)]
	public class M0509_AddCustomStateDetailTurnoutPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("ALTER TABLE customstatedetails ADD COLUMN IF NOT EXISTS turnoutseconds integer NULL;");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE customstatedetails DROP COLUMN IF EXISTS turnoutseconds;");
		}
	}
}
