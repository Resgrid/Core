using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(496)]
public sealed class M0496_AddVoiceCarrierRecordingManifest : Migration
{
	private const string Legs = "VoiceCarrierRecordingLegs";
	private const string Recordings = "VoiceCarrierRecordings";

	public override void Up()
	{
		Create.Table(Legs)
			.WithColumn("AccountSid").AsAnsiString(34).NotNullable().PrimaryKey()
			.WithColumn("CallSid").AsAnsiString(34).NotNullable().PrimaryKey()
			.WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("SessionId").AsString(36).NotNullable()
			.WithColumn("CallId").AsInt32().Nullable()
			.WithColumn("StartedOnUtc").AsDateTime2().NotNullable();

		Create.Table(Recordings)
			.WithColumn("AccountSid").AsAnsiString(34).NotNullable().PrimaryKey()
			.WithColumn("RecordingSid").AsAnsiString(34).NotNullable().PrimaryKey()
			.WithColumn("CallSid").AsAnsiString(34).NotNullable()
			.WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("CoverageStartedOnUtc").AsDateTime2().Nullable()
			.WithColumn("DurationSeconds").AsInt32().Nullable()
			.WithColumn("State").AsInt32().NotNullable()
			.WithColumn("AttachmentId").AsInt32().Nullable()
			.WithColumn("ArchiveChunks").AsInt32().Nullable()
			.WithColumn("Sha256").AsAnsiString(64).Nullable()
			.WithColumn("CarrierDeletedOnUtc").AsDateTime2().Nullable()
			.WithColumn("NextAttemptOnUtc").AsDateTime2().NotNullable()
			.WithColumn("Lease").AsAnsiString(32).Nullable();
		Create.ForeignKey("FK_VoiceCarrierRecordings_Leg")
			.FromTable(Recordings).ForeignColumns("AccountSid", "CallSid")
			.ToTable(Legs).PrimaryColumns("AccountSid", "CallSid");
		Create.Index("IX_VoiceCarrierRecordings_Due").OnTable(Recordings)
			.OnColumn("AccountSid").Ascending().OnColumn("CarrierDeletedOnUtc").Ascending().OnColumn("NextAttemptOnUtc").Ascending();
		Create.Index("IX_VoiceCarrierRecordings_Leg").OnTable(Recordings)
			.OnColumn("AccountSid").Ascending().OnColumn("CallSid").Ascending();
		Create.Index("IX_VoiceCarrierRecordingLegs_Department").OnTable(Legs).OnColumn("DepartmentId").Ascending().OnColumn("SessionId").Ascending();
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM [VoiceCarrierRecordingLegs] WITH (TABLOCKX, HOLDLOCK)) THROW 50001, 'Retain carrier recording history when rolling back.', 1;");
		Delete.Table(Recordings);
		Delete.Table(Legs);
	}
}
