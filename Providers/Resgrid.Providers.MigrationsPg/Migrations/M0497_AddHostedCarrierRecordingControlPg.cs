using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(497)]
public sealed class M0497_AddHostedCarrierRecordingControlPg : Migration
{
	private const string Table = "voicecarrierrecordinglegs";

	public override void Up()
	{
		Alter.Table(Table).AddColumn("hostedconsentrevision").AsInt32().Nullable();
		Alter.Table(Table).AddColumn("hostedapprovalrevision").AsInt32().Nullable();
		Alter.Table(Table).AddColumn("hostednumberid").AsString(36).Nullable();
		Alter.Table(Table).AddColumn("hostedrecordingsid").AsAnsiString(34).Nullable();
		Alter.Table(Table).AddColumn("consentwithdrawnonutc").AsDateTime().Nullable();
		Alter.Table(Table).AddColumn("consentwithdrawnby").AsString(128).Nullable();
		Alter.Table(Table).AddColumn("captureendedonutc").AsDateTime().Nullable();
		Alter.Table(Table).AddColumn("controldueonutc").AsDateTime().Nullable();
		Alter.Table(Table).AddColumn("alertdueonutc").AsDateTime().Nullable();
		Alter.Table(Table).AddColumn("carrierexpiryonutc").AsDateTime().Nullable();
		Create.Index("ix_voicecarrierrecordinglegs_control").OnTable(Table).OnColumn("accountsid").Ascending().OnColumn("controldueonutc").Ascending();
		Create.Index("ix_voicecarrierrecordinglegs_alert").OnTable(Table).OnColumn("accountsid").Ascending().OnColumn("alertdueonutc").Ascending();
	}

	public override void Down()
	{
		Execute.Sql("LOCK TABLE voicecarrierrecordinglegs IN ACCESS EXCLUSIVE MODE;");
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM voicecarrierrecordinglegs WHERE hostedconsentrevision IS NOT NULL) THEN RAISE EXCEPTION 'Retain hosted carrier consent history when rolling back.'; END IF; END $$;");
		Delete.Index("ix_voicecarrierrecordinglegs_alert").OnTable(Table);
		Delete.Index("ix_voicecarrierrecordinglegs_control").OnTable(Table);
		Delete.Column("carrierexpiryonutc").FromTable(Table);
		Delete.Column("alertdueonutc").FromTable(Table);
		Delete.Column("controldueonutc").FromTable(Table);
		Delete.Column("captureendedonutc").FromTable(Table);
		Delete.Column("consentwithdrawnby").FromTable(Table);
		Delete.Column("consentwithdrawnonutc").FromTable(Table);
		Delete.Column("hostedrecordingsid").FromTable(Table);
		Delete.Column("hostednumberid").FromTable(Table);
		Delete.Column("hostedapprovalrevision").FromTable(Table);
		Delete.Column("hostedconsentrevision").FromTable(Table);
	}
}
