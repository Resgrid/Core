using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(487)]
public sealed class M0487_AddHostedDispatchDelegations : Migration
{
	public override void Up()
	{
		Create.Table("HostedDispatchLanguageDelegations")
			.WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("DepartmentMemberId").AsInt32().NotNullable()
			.WithColumn("Revision").AsInt32().NotNullable()
			.WithColumn("Active").AsBoolean().NotNullable()
			.WithColumn("GrantedBy").AsString(128).NotNullable()
			.WithColumn("RecordedOnUtc").AsDateTime2().NotNullable();
		Create.PrimaryKey("PK_HostedDispatchLanguageDelegations").OnTable("HostedDispatchLanguageDelegations")
			.Columns("DepartmentId", "DepartmentMemberId", "Revision");
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM HostedDispatchLanguageDelegations) THROW 50001, 'Retain hosted dispatch delegation history.', 1;");
		Delete.Table("HostedDispatchLanguageDelegations");
	}
}
