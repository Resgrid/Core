using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(480)]
public sealed class M0480_AddHostedDispatchLanguageApprovals : Migration
{
	private const string Table = "HostedDispatchLanguageApprovals";

	public override void Up()
	{
		Create.Table(Table)
			.WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("Revision").AsInt32().NotNullable()
			.WithColumn("DecisionId").AsString(32).NotNullable()
			.WithColumn("Evidence").AsString(int.MaxValue).NotNullable();
		Create.PrimaryKey("PK_HostedDispatchLanguageApprovals").OnTable(Table).Columns("DepartmentId", "Revision");
		Create.UniqueConstraint("UX_HostedDispatchLanguageApprovals_Decision").OnTable(Table).Columns("DepartmentId", "DecisionId");
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM [HostedDispatchLanguageApprovals] WITH (TABLOCKX, HOLDLOCK)) THROW 50001, 'Retain language processing decisions when rolling back.', 1;");
		Delete.Table(Table);
	}
}
