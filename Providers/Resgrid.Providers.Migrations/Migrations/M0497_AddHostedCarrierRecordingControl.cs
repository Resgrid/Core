using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(497)]
public sealed class M0497_AddHostedCarrierRecordingControl : Migration
{
	private const string Table = "VoiceCarrierRecordingLegs";

	public override void Up()
	{
		Alter.Table(Table).AddColumn("HostedConsentRevision").AsInt32().Nullable();
		Alter.Table(Table).AddColumn("HostedApprovalRevision").AsInt32().Nullable();
		Alter.Table(Table).AddColumn("HostedNumberId").AsString(36).Nullable();
		Alter.Table(Table).AddColumn("HostedRecordingSid").AsAnsiString(34).Nullable();
		Alter.Table(Table).AddColumn("ConsentWithdrawnOnUtc").AsDateTime2().Nullable();
		Alter.Table(Table).AddColumn("ConsentWithdrawnBy").AsString(128).Nullable();
		Alter.Table(Table).AddColumn("CaptureEndedOnUtc").AsDateTime2().Nullable();
		Alter.Table(Table).AddColumn("ControlDueOnUtc").AsDateTime2().Nullable();
		Alter.Table(Table).AddColumn("AlertDueOnUtc").AsDateTime2().Nullable();
		Alter.Table(Table).AddColumn("CarrierExpiryOnUtc").AsDateTime2().Nullable();
		Create.Index("IX_VoiceCarrierRecordingLegs_Control").OnTable(Table).OnColumn("AccountSid").Ascending().OnColumn("ControlDueOnUtc").Ascending();
		Create.Index("IX_VoiceCarrierRecordingLegs_Alert").OnTable(Table).OnColumn("AccountSid").Ascending().OnColumn("AlertDueOnUtc").Ascending();
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM [VoiceCarrierRecordingLegs] WITH (TABLOCKX, HOLDLOCK) WHERE [HostedConsentRevision] IS NOT NULL) THROW 50001, 'Retain hosted carrier consent history when rolling back.', 1;");
		Delete.Index("IX_VoiceCarrierRecordingLegs_Alert").OnTable(Table);
		Delete.Index("IX_VoiceCarrierRecordingLegs_Control").OnTable(Table);
		Delete.Column("CarrierExpiryOnUtc").FromTable(Table);
		Delete.Column("AlertDueOnUtc").FromTable(Table);
		Delete.Column("ControlDueOnUtc").FromTable(Table);
		Delete.Column("CaptureEndedOnUtc").FromTable(Table);
		Delete.Column("ConsentWithdrawnBy").FromTable(Table);
		Delete.Column("ConsentWithdrawnOnUtc").FromTable(Table);
		Delete.Column("HostedRecordingSid").FromTable(Table);
		Delete.Column("HostedNumberId").FromTable(Table);
		Delete.Column("HostedApprovalRevision").FromTable(Table);
		Delete.Column("HostedConsentRevision").FromTable(Table);
	}
}
