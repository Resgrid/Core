using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(500)]
public sealed class M0500_DurablePrivateDispatchReporting : Migration
{
	public override void Up()
	{
		Create.Table("PrivateDispatchSmsReports")
			.WithColumn("DepartmentId").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("CallId").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("ReceivedOnUtc").AsDateTime2().NotNullable();
		Create.Index("IX_PrivateDispatchSmsReports_Month").OnTable("PrivateDispatchSmsReports")
			.OnColumn("DepartmentId").Ascending().OnColumn("ReceivedOnUtc").Ascending();
		Create.Table("PrivateDispatchSmsReportCoverage").WithColumn("StartedOnUtc").AsDateTime2().NotNullable().PrimaryKey();
		Execute.Sql("INSERT INTO PrivateDispatchSmsReportCoverage (StartedOnUtc) VALUES (SYSUTCDATETIME());");
		Alter.Table("PrivateDispatchUsageEvents").AddColumn("RateRevision").AsString(40).Nullable();
		Execute.Sql("""
			INSERT INTO PrivateDispatchSmsReports (DepartmentId, CallId, ReceivedOnUtc)
			SELECT DepartmentId, CallId, MIN(ReceivedOn) FROM IntakeMessages
			WHERE ChannelType = 1 AND State = 2 AND CallId IS NOT NULL GROUP BY DepartmentId, CallId;
			""");
		Execute.Sql("""
			CREATE TRIGGER ObservePrivateDispatchSmsReport ON IntakeMessages AFTER INSERT, UPDATE AS
			BEGIN
				SET NOCOUNT ON;
				INSERT INTO PrivateDispatchSmsReports (DepartmentId, CallId, ReceivedOnUtc)
				SELECT i.DepartmentId, i.CallId, MIN(i.ReceivedOn) FROM inserted i
				WHERE i.ChannelType = 1 AND i.State = 2 AND i.CallId IS NOT NULL AND NOT EXISTS (
					SELECT 1 FROM PrivateDispatchSmsReports r WITH (UPDLOCK, HOLDLOCK)
					WHERE r.DepartmentId = i.DepartmentId AND r.CallId = i.CallId)
				GROUP BY i.DepartmentId, i.CallId;
			END
			""");
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM PrivateDispatchSmsReports) THROW 50001, 'Preserve durable SMS reporting history.', 1;");
		Execute.Sql("IF EXISTS (SELECT 1 FROM PrivateDispatchUsageEvents WHERE RateRevision IS NOT NULL) THROW 50001, 'Preserve usage rate revision history.', 1;");
		Execute.Sql("DROP TRIGGER ObservePrivateDispatchSmsReport;");
		Delete.Column("RateRevision").FromTable("PrivateDispatchUsageEvents");
		Delete.Table("PrivateDispatchSmsReportCoverage");
		Delete.Table("PrivateDispatchSmsReports");
	}
}
