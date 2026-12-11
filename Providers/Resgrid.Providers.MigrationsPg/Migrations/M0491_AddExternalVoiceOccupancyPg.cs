using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(491)]
public sealed class M0491_AddExternalVoiceOccupancyPg : Migration
{
	public override void Up()
	{
		Create.Table("externalvoicelegs")
			.WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("bindingid").AsString(32).NotNullable()
			.WithColumn("legkey").AsString(64).NotNullable()
			.WithColumn("eventsequence").AsInt64().NotNullable()
			.WithColumn("occurredonutc").AsDateTime().NotNullable()
			.WithColumn("busyuntilutc").AsDateTime().Nullable()
			.WithColumn("retainuntilutc").AsDateTime().NotNullable();
		Create.PrimaryKey("pk_externalvoicelegs").OnTable("externalvoicelegs").Columns("departmentid", "bindingid", "legkey");
		Create.Index("ix_externalvoicelegs_busy").OnTable("externalvoicelegs")
			.OnColumn("departmentid").Ascending().OnColumn("bindingid").Ascending().OnColumn("busyuntilutc").Ascending();
		Create.Index("ix_externalvoicelegs_expiry").OnTable("externalvoicelegs").OnColumn("retainuntilutc").Ascending();
	}

	public override void Down() => Delete.Table("externalvoicelegs");
}
