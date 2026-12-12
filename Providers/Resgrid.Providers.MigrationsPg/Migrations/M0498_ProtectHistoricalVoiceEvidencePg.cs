using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(498)]
public sealed class M0498_ProtectHistoricalVoiceEvidencePg : Migration
{
	public override void Up()
	{
		Alter.Table("callattachments").AddColumn("isprivatevoicerecording").AsBoolean().NotNullable().WithDefaultValue(false);
		Alter.Table("callattachments").AddColumn("isunverifiedvoicerecording").AsBoolean().NotNullable().WithDefaultValue(false);
		Create.Table("hosteddispatchevidencemerges")
			.WithColumn("departmentid").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("sourcecallid").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("targetcallid").AsInt32().NotNullable()
			.WithColumn("mergedonutc").AsDateTime().NotNullable();
		Create.Index("ix_hosteddispatchevidencemerges_target").OnTable("hosteddispatchevidencemerges")
			.OnColumn("departmentid").Ascending().OnColumn("targetcallid").Ascending();
		Create.Table("hosteddispatchevidenceclosures")
			.WithColumn("departmentid").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("closedonutc").AsDateTime().NotNullable();

		Execute.Sql("""
			UPDATE callattachments SET isprivatevoicerecording = TRUE
			WHERE callattachmenttype = 3 AND (
				EXISTS (SELECT 1 FROM voiceintakesessions s JOIN calls c ON c.callid = s.callid
					AND c.departmentid = s.departmentid
					WHERE s.recordingcallattachmentid = callattachments.callattachmentid
					AND s.callid = callattachments.callid)
				OR EXISTS (SELECT 1 FROM voicecarrierrecordings r JOIN voicecarrierrecordinglegs l
					ON l.accountsid = r.accountsid AND l.callsid = r.callsid AND l.departmentid = r.departmentid
					JOIN calls c ON c.departmentid = r.departmentid AND c.callid = l.callid
					WHERE r.attachmentid = callattachments.callattachmentid AND l.callid = callattachments.callid)
				);
			UPDATE callattachments SET isunverifiedvoicerecording = TRUE
			WHERE isprivatevoicerecording = FALSE AND callattachmenttype = 3
				AND EXISTS (SELECT 1 FROM calls c WHERE c.callid = callattachments.callid AND c.callsource = 7
					AND (LOWER(filename) LIKE 'caller-recording-%.mp3'
						OR (callattachments.isprotected = TRUE AND callattachments.timestamp <= c.loggedon)));
			""");
		Execute.Sql("""
			CREATE FUNCTION keep_private_voice_file_binding() RETURNS trigger LANGUAGE plpgsql AS $$
			BEGIN
				IF (OLD.isprivatevoicerecording OR OLD.isunverifiedvoicerecording) AND
					(NEW.callid IS DISTINCT FROM OLD.callid OR NEW.isdeleted IS DISTINCT FROM OLD.isdeleted
					 OR (OLD.isprivatevoicerecording AND NOT NEW.isprivatevoicerecording)
					 OR (OLD.isunverifiedvoicerecording AND NOT NEW.isunverifiedvoicerecording)) THEN
					RAISE EXCEPTION 'A private voice file must keep its evidence classification and originating call';
				END IF;
				RETURN NEW;
			END $$;
			CREATE TRIGGER keep_private_voice_file_binding BEFORE UPDATE OF callid, isdeleted, isprivatevoicerecording, isunverifiedvoicerecording
				ON callattachments FOR EACH ROW EXECUTE FUNCTION keep_private_voice_file_binding();
			""");
	}

	public override void Down()
	{
		Execute.Sql("LOCK TABLE callattachments, hosteddispatchevidencemerges, hosteddispatchevidenceclosures IN ACCESS EXCLUSIVE MODE;");
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM callattachments WHERE isprivatevoicerecording = TRUE OR isunverifiedvoicerecording = TRUE) OR EXISTS (SELECT 1 FROM hosteddispatchevidencemerges) OR EXISTS (SELECT 1 FROM hosteddispatchevidenceclosures) THEN RAISE EXCEPTION 'Retain historical voice evidence protection when rolling back.'; END IF; END $$;");
		Execute.Sql("DROP TRIGGER keep_private_voice_file_binding ON callattachments; DROP FUNCTION keep_private_voice_file_binding();");
		Delete.Table("hosteddispatchevidenceclosures");
		Delete.Table("hosteddispatchevidencemerges");
		Delete.Column("isunverifiedvoicerecording").FromTable("callattachments");
		Delete.Column("isprivatevoicerecording").FromTable("callattachments");
	}
}
