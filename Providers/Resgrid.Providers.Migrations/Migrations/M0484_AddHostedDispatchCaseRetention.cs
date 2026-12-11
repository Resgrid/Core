using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(484)]
public sealed class M0484_AddHostedDispatchCaseRetention : Migration
{
	public override void Up()
	{
		Alter.Table("HostedDispatchLanguageEvidence")
			.AddColumn("CallId").AsInt32().Nullable()
			.AddColumn("InteractionKey").AsString(64).Nullable()
			.AddColumn("RecordedOnUtc").AsDateTime2().Nullable()
			.AddColumn("ExpiresOnUtc").AsDateTime2().Nullable();
		Create.Index("IX_HostedDispatchLanguageEvidence_Expires").OnTable("HostedDispatchLanguageEvidence").OnColumn("ExpiresOnUtc").Ascending();
		Create.Index("IX_HostedDispatchLanguageEvidence_Call").OnTable("HostedDispatchLanguageEvidence")
			.OnColumn("DepartmentId").Ascending().OnColumn("CallId").Ascending().OnColumn("RecordedOnUtc").Descending();
		Create.Index("IX_HostedDispatchLanguageEvidence_Interaction").OnTable("HostedDispatchLanguageEvidence")
			.OnColumn("DepartmentId").Ascending().OnColumn("InteractionKey").Ascending();
		Create.Table("HostedDispatchEvidenceInteractions").WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("InteractionKey").AsString(64).NotNullable().WithColumn("CallId").AsInt32().NotNullable();
		Create.PrimaryKey("PK_HostedDispatchEvidenceInteractions").OnTable("HostedDispatchEvidenceInteractions").Columns("DepartmentId", "InteractionKey");
		Create.Table("HostedDispatchEvidenceControls").WithColumn("DepartmentId").AsInt32().NotNullable()
			.WithColumn("CallId").AsInt32().NotNullable().WithColumn("Revision").AsInt32().NotNullable()
			.WithColumn("State").AsInt32().NotNullable().WithColumn("Evidence").AsString(int.MaxValue).NotNullable();
		Create.PrimaryKey("PK_HostedDispatchEvidenceControls").OnTable("HostedDispatchEvidenceControls").Columns("DepartmentId", "CallId", "Revision");
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM [HostedDispatchEvidenceControls] WITH (TABLOCKX, HOLDLOCK)) OR EXISTS (SELECT 1 FROM [HostedDispatchLanguageEvidence] WITH (TABLOCKX, HOLDLOCK) WHERE [RecordedOnUtc] IS NOT NULL) THROW 50001, 'Retain hosted dispatch evidence controls when rolling back.', 1;");
		Delete.Index("IX_HostedDispatchLanguageEvidence_Expires").OnTable("HostedDispatchLanguageEvidence");
		Delete.Column("ExpiresOnUtc").FromTable("HostedDispatchLanguageEvidence");
		Delete.Table("HostedDispatchEvidenceControls");
		Delete.Table("HostedDispatchEvidenceInteractions");
		Delete.Index("IX_HostedDispatchLanguageEvidence_Call").OnTable("HostedDispatchLanguageEvidence");
		Delete.Index("IX_HostedDispatchLanguageEvidence_Interaction").OnTable("HostedDispatchLanguageEvidence");
		Delete.Column("RecordedOnUtc").FromTable("HostedDispatchLanguageEvidence");
		Delete.Column("InteractionKey").FromTable("HostedDispatchLanguageEvidence");
		Delete.Column("CallId").FromTable("HostedDispatchLanguageEvidence");
	}
}
