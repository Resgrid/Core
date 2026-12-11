using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(481)]
public sealed class M0481_AddHostedDispatchLanguageEvidence : Migration
{
	private const string Table = "HostedDispatchLanguageEvidence";

	public override void Up()
	{
		Create.Table(Table)
			.WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("SubjectKey").AsString(96).NotNullable()
			.WithColumn("Revision").AsInt32().NotNullable()
			.WithColumn("Evidence").AsString(int.MaxValue).NotNullable();
		Create.PrimaryKey("PK_HostedDispatchLanguageEvidence").OnTable(Table).Columns("DepartmentId", "SubjectKey", "Revision");
	}

	public override void Down()
	{
		// The default migration transaction holds the write lock through the drop. An unlocked check could miss a committed append.
		Execute.Sql("IF EXISTS (SELECT 1 FROM [HostedDispatchLanguageEvidence] WITH (TABLOCKX, HOLDLOCK)) THROW 50001, 'Retain language evidence when rolling back.', 1;");
		Delete.Table(Table);
	}
}
