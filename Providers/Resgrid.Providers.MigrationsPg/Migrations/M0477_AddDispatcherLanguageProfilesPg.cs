using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(477)]
	public sealed class M0477_AddDispatcherLanguageProfilesPg : Migration
	{
		private const string Table = "dispatcherlanguageprofiles";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("departmentmemberid").AsInt32().NotNullable()
				.WithColumn("revision").AsInt32().NotNullable()
				.WithColumn("spokenlanguagesjson").AsString(1024).NotNullable()
				.WithColumn("writtenlanguagesjson").AsString(1024).NotNullable()
				.WithColumn("confirmedonutc").AsDateTime2().NotNullable()
				.WithColumn("confirmedbyuserid").AsString(128).NotNullable();

			Create.PrimaryKey("pk_dispatcherlanguageprofiles").OnTable(Table).Columns("departmentid", "departmentmemberid", "revision");
		}

		public override void Down()
		{
			Execute.Sql("""
				DO $$ BEGIN
					IF EXISTS (SELECT 1 FROM dispatcherlanguageprofiles) THEN
						RAISE EXCEPTION 'Keep dispatcher language profile history when rolling back.';
					END IF;
				END $$;
				""");
			Delete.Table(Table);
		}
	}
}
