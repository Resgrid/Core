using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(499)]
public sealed class M0499_ProtectPrivateIntakeProcessing : Migration
{
	public override void Up()
	{
		Create.Table("HostedDispatchParticipantWithdrawals")
			.WithColumn("DepartmentId").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("SubjectKey").AsString(200).NotNullable().PrimaryKey()
			.WithColumn("WithdrawnOnUtc").AsDateTime2().NotNullable();
		Alter.Table("Calls").AddColumn("IsPrivateDispatchIntake").AsBoolean().NotNullable().WithDefaultValue(false);
		Alter.Table("IntakeConversations").AddColumn("IsPrivateDispatchIntake").AsBoolean().NotNullable().WithDefaultValue(false);
		Execute.Sql("""
			CREATE TRIGGER RetainPrivateDispatchIntake ON Calls AFTER UPDATE AS
			BEGIN
				SET NOCOUNT ON;
				UPDATE c SET IsPrivateDispatchIntake = 1 FROM Calls c
					INNER JOIN deleted d ON d.CallId = c.CallId
					WHERE d.IsPrivateDispatchIntake = 1 AND c.IsPrivateDispatchIntake = 0;
			END
			""");
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM HostedDispatchParticipantWithdrawals) OR EXISTS (SELECT 1 FROM Calls WHERE IsPrivateDispatchIntake = 1) THROW 50001, 'Preserve private intake and consent history.', 1;");
		Execute.Sql("DROP TRIGGER RetainPrivateDispatchIntake;");
		Delete.Table("HostedDispatchParticipantWithdrawals");
		Delete.Column("IsPrivateDispatchIntake").FromTable("IntakeConversations");
		Delete.Column("IsPrivateDispatchIntake").FromTable("Calls");
	}
}
