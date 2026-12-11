using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(488)]
public sealed class M0488_AddPrivateDispatchUsage : Migration
{
	public override void Up()
	{
		Create.Table("PrivateDispatchUsageEvents")
			.WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("Kind").AsInt32().NotNullable()
			.WithColumn("SourceKey").AsString(64).NotNullable()
			.WithColumn("ObservedOnUtc").AsDateTime2().NotNullable()
			.WithColumn("Units").AsInt32().Nullable()
			.WithColumn("CarrierReference").AsString(1024).Nullable()
			.WithColumn("NextCarrierCheckUtc").AsDateTime2().Nullable();
		Create.PrimaryKey("PK_PrivateDispatchUsageEvents").OnTable("PrivateDispatchUsageEvents").Columns("DepartmentId", "Kind", "SourceKey");
		Create.Index("IX_PrivateDispatchUsageEvents_Month").OnTable("PrivateDispatchUsageEvents").OnColumn("DepartmentId").Ascending().OnColumn("ObservedOnUtc").Ascending();
		Create.Index("IX_PrivateDispatchUsageEvents_CarrierCheck").OnTable("PrivateDispatchUsageEvents").OnColumn("NextCarrierCheckUtc").Ascending();
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM PrivateDispatchUsageEvents) THROW 50001, 'Retain private dispatch usage history.', 1;");
		Delete.Table("PrivateDispatchUsageEvents");
	}
}
