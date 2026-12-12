using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(496)]
public sealed class M0496_AddVoiceCarrierRecordingManifestPg : Migration
{
	public override void Up()
	{
		Create.Table("voicecarrierrecordinglegs")
			.WithColumn("accountsid").AsAnsiString(34).NotNullable().PrimaryKey()
			.WithColumn("callsid").AsAnsiString(34).NotNullable().PrimaryKey()
			.WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("sessionid").AsString(36).NotNullable()
			.WithColumn("callid").AsInt32().Nullable()
			.WithColumn("startedonutc").AsDateTime().NotNullable();

		Create.Table("voicecarrierrecordings")
			.WithColumn("accountsid").AsAnsiString(34).NotNullable().PrimaryKey()
			.WithColumn("recordingsid").AsAnsiString(34).NotNullable().PrimaryKey()
			.WithColumn("callsid").AsAnsiString(34).NotNullable()
			.WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("coveragestartedonutc").AsDateTime().Nullable()
			.WithColumn("durationseconds").AsInt32().Nullable()
			.WithColumn("state").AsInt32().NotNullable()
			.WithColumn("attachmentid").AsInt32().Nullable()
			.WithColumn("archivechunks").AsInt32().Nullable()
			.WithColumn("sha256").AsAnsiString(64).Nullable()
			.WithColumn("carrierdeletedonutc").AsDateTime().Nullable()
			.WithColumn("nextattemptonutc").AsDateTime().NotNullable()
			.WithColumn("lease").AsAnsiString(32).Nullable();
		Create.ForeignKey("fk_voicecarrierrecordings_leg")
			.FromTable("voicecarrierrecordings").ForeignColumns("accountsid", "callsid")
			.ToTable("voicecarrierrecordinglegs").PrimaryColumns("accountsid", "callsid");
		Create.Index("IX_VoiceCarrierRecordings_Due").OnTable("voicecarrierrecordings")
			.OnColumn("accountsid").Ascending().OnColumn("carrierdeletedonutc").Ascending().OnColumn("nextattemptonutc").Ascending();
		Create.Index("IX_VoiceCarrierRecordings_Leg").OnTable("voicecarrierrecordings")
			.OnColumn("accountsid").Ascending().OnColumn("callsid").Ascending();
		Create.Index("IX_VoiceCarrierRecordingLegs_Department").OnTable("voicecarrierrecordinglegs").OnColumn("departmentid").Ascending().OnColumn("sessionid").Ascending();
	}

	public override void Down()
	{
		Execute.Sql("LOCK TABLE voicecarrierrecordinglegs, voicecarrierrecordings IN ACCESS EXCLUSIVE MODE;");
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM voicecarrierrecordinglegs) THEN RAISE EXCEPTION 'Retain carrier recording history when rolling back.'; END IF; END $$;");
		Delete.Table("voicecarrierrecordings");
		Delete.Table("voicecarrierrecordinglegs");
	}
}
