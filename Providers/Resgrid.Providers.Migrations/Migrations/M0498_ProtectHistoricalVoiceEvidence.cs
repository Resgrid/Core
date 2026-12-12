using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(498)]
public sealed class M0498_ProtectHistoricalVoiceEvidence : Migration
{
	public override void Up()
	{
		Alter.Table("CallAttachments").AddColumn("IsPrivateVoiceRecording").AsBoolean().NotNullable().WithDefaultValue(false);
		Alter.Table("CallAttachments").AddColumn("IsUnverifiedVoiceRecording").AsBoolean().NotNullable().WithDefaultValue(false);
		Create.Table("HostedDispatchEvidenceMerges")
			.WithColumn("DepartmentId").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("SourceCallId").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("TargetCallId").AsInt32().NotNullable()
			.WithColumn("MergedOnUtc").AsDateTime2().NotNullable();
		Create.Index("IX_HostedDispatchEvidenceMerges_Target").OnTable("HostedDispatchEvidenceMerges")
			.OnColumn("DepartmentId").Ascending().OnColumn("TargetCallId").Ascending();
		Create.Table("HostedDispatchEvidenceClosures")
			.WithColumn("DepartmentId").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("ClosedOnUtc").AsDateTime2().NotNullable();

		Execute.Sql("""
			UPDATE [CallAttachments] SET [IsPrivateVoiceRecording] = 1
			WHERE [CallAttachmentType] = 3 AND (
				EXISTS (SELECT 1 FROM [VoiceIntakeSessions] s JOIN [Calls] c ON c.[CallId] = s.[CallId]
					AND c.[DepartmentId] = s.[DepartmentId]
					WHERE s.[RecordingCallAttachmentId] = [CallAttachments].[CallAttachmentId]
					AND s.[CallId] = [CallAttachments].[CallId])
				OR EXISTS (SELECT 1 FROM [VoiceCarrierRecordings] r JOIN [VoiceCarrierRecordingLegs] l
					ON l.[AccountSid] = r.[AccountSid] AND l.[CallSid] = r.[CallSid] AND l.[DepartmentId] = r.[DepartmentId]
					JOIN [Calls] c ON c.[DepartmentId] = r.[DepartmentId] AND c.[CallId] = l.[CallId]
					WHERE r.[AttachmentId] = [CallAttachments].[CallAttachmentId] AND l.[CallId] = [CallAttachments].[CallId])
				);
			UPDATE [CallAttachments] SET [IsUnverifiedVoiceRecording] = 1
			WHERE [IsPrivateVoiceRecording] = 0 AND [CallAttachmentType] = 3
				AND EXISTS (SELECT 1 FROM [Calls] c WHERE c.[CallId] = [CallAttachments].[CallId] AND c.[CallSource] = 7
					AND (LOWER([FileName]) LIKE 'caller-recording-%.mp3'
						OR ([CallAttachments].[IsProtected] = 1 AND [CallAttachments].[Timestamp] <= c.[LoggedOn])));
			""");
		Execute.Sql("""
			CREATE TRIGGER [KeepPrivateVoiceFileBinding] ON [CallAttachments] AFTER UPDATE AS
			BEGIN
				SET NOCOUNT ON;
				IF EXISTS (SELECT 1 FROM inserted i INNER JOIN deleted d ON i.[CallAttachmentId] = d.[CallAttachmentId]
					WHERE (d.[IsPrivateVoiceRecording] = 1 OR d.[IsUnverifiedVoiceRecording] = 1)
						AND (i.[CallId] <> d.[CallId] OR ISNULL(i.[IsDeleted], 0) <> ISNULL(d.[IsDeleted], 0)
							OR (d.[IsPrivateVoiceRecording] = 1 AND i.[IsPrivateVoiceRecording] = 0)
							OR (d.[IsUnverifiedVoiceRecording] = 1 AND i.[IsUnverifiedVoiceRecording] = 0)))
					THROW 50001, 'A private voice file must keep its evidence classification and originating call.', 1;
			END
			""");
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM [CallAttachments] WITH (TABLOCKX, HOLDLOCK) WHERE [IsPrivateVoiceRecording] = 1 OR [IsUnverifiedVoiceRecording] = 1) OR EXISTS (SELECT 1 FROM [HostedDispatchEvidenceMerges] WITH (TABLOCKX, HOLDLOCK)) OR EXISTS (SELECT 1 FROM [HostedDispatchEvidenceClosures] WITH (TABLOCKX, HOLDLOCK)) THROW 50001, 'Retain historical voice evidence protection when rolling back.', 1;");
		Execute.Sql("DROP TRIGGER [KeepPrivateVoiceFileBinding];");
		Delete.Table("HostedDispatchEvidenceClosures");
		Delete.Table("HostedDispatchEvidenceMerges");
		Delete.Column("IsUnverifiedVoiceRecording").FromTable("CallAttachments");
		Delete.Column("IsPrivateVoiceRecording").FromTable("CallAttachments");
	}
}
