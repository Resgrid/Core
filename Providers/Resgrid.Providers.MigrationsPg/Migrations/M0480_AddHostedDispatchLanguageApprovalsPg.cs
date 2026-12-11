using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(480)]
public sealed class M0480_AddHostedDispatchLanguageApprovalsPg : Migration
{
	private const string Table = "hosteddispatchlanguageapprovals";

	public override void Up()
	{
		Create.Table(Table)
			.WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("revision").AsInt32().NotNullable()
			.WithColumn("decisionid").AsString(32).NotNullable()
			.WithColumn("evidence").AsString(int.MaxValue).NotNullable();
		Create.PrimaryKey("pk_hosteddispatchlanguageapprovals").OnTable(Table).Columns("departmentid", "revision");
		Create.UniqueConstraint("ux_hosteddispatchlanguageapprovals_decision").OnTable(Table).Columns("departmentid", "decisionid");
	}

	public override void Down()
	{
		Execute.Sql("LOCK TABLE hosteddispatchlanguageapprovals IN ACCESS EXCLUSIVE MODE;");
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM hosteddispatchlanguageapprovals) THEN RAISE EXCEPTION 'Retain language processing decisions when rolling back.'; END IF; END $$;");
		Delete.Table(Table);
	}
}
