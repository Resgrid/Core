using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(481)]
public sealed class M0481_AddHostedDispatchLanguageEvidencePg : Migration
{
	private const string Table = "hosteddispatchlanguageevidence";

	public override void Up()
	{
		Create.Table(Table)
			.WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("subjectkey").AsString(96).NotNullable()
			.WithColumn("revision").AsInt32().NotNullable()
			.WithColumn("evidence").AsString(int.MaxValue).NotNullable();
		Create.PrimaryKey("pk_hosteddispatchlanguageevidence").OnTable(Table).Columns("departmentid", "subjectkey", "revision");
	}

	public override void Down()
	{
		Execute.Sql("LOCK TABLE hosteddispatchlanguageevidence IN ACCESS EXCLUSIVE MODE;");
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM hosteddispatchlanguageevidence) THEN RAISE EXCEPTION 'Retain language evidence when rolling back.'; END IF; END $$;");
		Delete.Table(Table);
	}
}
