using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0457_AddWorkforceCrewAnchors: shiftloganchors.crew and departmenttaskrecurrences.crew, an SM3 crew label (citext,
	/// compared case-insensitively like the SQL Server twin's default collation).
	/// </summary>
	[Migration(457)]
	public class M0457_AddWorkforceCrewAnchorsPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("ALTER TABLE IF EXISTS shiftloganchors ADD COLUMN IF NOT EXISTS crew citext NULL;");
			Execute.Sql("ALTER TABLE IF EXISTS departmenttaskrecurrences ADD COLUMN IF NOT EXISTS crew citext NULL;");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE IF EXISTS departmenttaskrecurrences DROP COLUMN IF EXISTS crew;");
			Execute.Sql("ALTER TABLE IF EXISTS shiftloganchors DROP COLUMN IF EXISTS crew;");
		}
	}
}
