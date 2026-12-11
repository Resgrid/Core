using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(485)]
public sealed class M0485_AddDispatcherShiftLanguageOverrides : Migration
{
	private const string Table = "DispatcherShiftLanguageOverrides";

	public override void Up()
	{
		Create.Table(Table)
			.WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("ShiftDayId").AsInt32().NotNullable()
			.WithColumn("DepartmentMemberId").AsInt32().NotNullable()
			.WithColumn("Revision").AsInt32().NotNullable()
			.WithColumn("UnavailableSpokenJson").AsString(1024).NotNullable()
			.WithColumn("UnavailableWrittenJson").AsString(1024).NotNullable()
			.WithColumn("ConfirmedOnUtc").AsDateTime2().NotNullable()
			.WithColumn("ConfirmedByUserId").AsString(128).NotNullable();
		Create.PrimaryKey("PK_DispatcherShiftLanguageOverrides").OnTable(Table)
			.Columns("DepartmentId", "ShiftDayId", "DepartmentMemberId", "Revision");
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM [DispatcherShiftLanguageOverrides] WITH (TABLOCKX, HOLDLOCK)) THROW 50001, 'Keep dispatcher shift language history when rolling back.', 1;");
		Delete.Table(Table);
	}
}
