using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(468)]
	public sealed class M0468_AddDepartmentNumberClaimsPg : Migration
	{
		private const string Table = "departmentnumberclaims";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("family").AsAnsiString(32).NotNullable()
				.WithColumn("numberkey").AsAnsiString(64).NotNullable()
				.WithColumn("canonicalnumber").AsString(int.MaxValue).NotNullable()
				.WithColumn("reservedon").AsDateTime2().NotNullable();

			Create.PrimaryKey("pk_departmentnumberclaims").OnTable(Table).Columns("departmentid", "family", "numberkey");
		}

		public override void Down() => Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM departmentnumberclaims) THEN RAISE EXCEPTION 'Department numbering claims must be preserved'; END IF; DROP TABLE departmentnumberclaims; END $$;");
	}
}
