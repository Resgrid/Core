using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(485)]
public sealed class M0485_AddDispatcherShiftLanguageOverridesPg : Migration
{
	private const string Table = "dispatchershiftlanguageoverrides";

	public override void Up()
	{
		Create.Table(Table)
			.WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("shiftdayid").AsInt32().NotNullable()
			.WithColumn("departmentmemberid").AsInt32().NotNullable()
			.WithColumn("revision").AsInt32().NotNullable()
			.WithColumn("unavailablespokenjson").AsString(1024).NotNullable()
			.WithColumn("unavailablewrittenjson").AsString(1024).NotNullable()
			.WithColumn("confirmedonutc").AsDateTime2().NotNullable()
			.WithColumn("confirmedbyuserid").AsString(128).NotNullable();
		Create.PrimaryKey("pk_dispatchershiftlanguageoverrides").OnTable(Table)
			.Columns("departmentid", "shiftdayid", "departmentmemberid", "revision");
	}

	public override void Down()
	{
		Execute.Sql("LOCK TABLE dispatchershiftlanguageoverrides IN ACCESS EXCLUSIVE MODE;");
		Execute.Sql("""
			DO $$ BEGIN
				IF EXISTS (SELECT 1 FROM dispatchershiftlanguageoverrides) THEN
					RAISE EXCEPTION 'Keep dispatcher shift language history when rolling back.';
				END IF;
			END $$;
			""");
		Delete.Table(Table);
	}
}
