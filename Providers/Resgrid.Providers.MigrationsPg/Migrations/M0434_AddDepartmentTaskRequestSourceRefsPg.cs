using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// PostgreSQL twin of M0434_AddDepartmentTaskRequestSourceRefs: departmenttasks.requestsourceref (a create's own spelling of a source the
	/// stored sourceref normalizes). departmenttasks.requestid is character varying from M0433, so it already compares case-sensitively like
	/// the SQL Server twin's binary collation: nothing to change there.
	/// </summary>
	[Migration(434)]
	public class M0434_AddDepartmentTaskRequestSourceRefsPg : Migration
	{
		public override void Up()
		{
			Execute.Sql("ALTER TABLE departmenttasks ADD COLUMN IF NOT EXISTS requestsourceref character varying(200) NULL;");
		}

		public override void Down()
		{
			Execute.Sql("ALTER TABLE departmenttasks DROP COLUMN IF EXISTS requestsourceref;");
		}
	}
}
