using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(492)]
public sealed class M0492_AddGuidedVoiceReportRecovery : Migration
{
	public override void Up()
	{
		Alter.Table("HostedDispatchLanguageEvidence").AddColumn("NextGuidedReportAttemptOnUtc").AsDateTime2().Nullable();
		Execute.Sql("""
			CREATE INDEX [IX_HostedDispatchEvidence_GuidedReportDue] ON [HostedDispatchLanguageEvidence]
				([NextGuidedReportAttemptOnUtc], [DepartmentId], [SubjectKey]) WHERE [NextGuidedReportAttemptOnUtc] IS NOT NULL;
			""");
	}

	public override void Down()
	{
		Delete.Index("IX_HostedDispatchEvidence_GuidedReportDue").OnTable("HostedDispatchLanguageEvidence");
		Delete.Column("NextGuidedReportAttemptOnUtc").FromTable("HostedDispatchLanguageEvidence");
	}
}
