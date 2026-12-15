using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(495)]
public sealed class M0495_AddHostedDispatchMediaRuns : Migration
{
	private const string Table = "HostedDispatchMediaRuns";

	public override void Up()
	{
		Create.Table(Table)
			.WithColumn("DepartmentId").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("RunId").AsString(32).NotNullable().PrimaryKey()
			.WithColumn("InteractionKey").AsString(64).NotNullable()
			.WithColumn("Kind").AsInt32().NotNullable()
			.WithColumn("SessionId").AsString(32).Nullable()
			.WithColumn("QuestionIndex").AsInt32().Nullable()
			.WithColumn("QuestionAttempt").AsInt32().Nullable()
			.WithColumn("StartedOnUtc").AsDateTime2().NotNullable()
			.WithColumn("ObservedOnUtc").AsDateTime2().NotNullable()
			.WithColumn("LeaseUntilUtc").AsDateTime2().NotNullable()
			.WithColumn("EndedOnUtc").AsDateTime2().Nullable()
			.WithColumn("EndReason").AsInt32().Nullable()
			.WithColumn("ReceivedBytes").AsInt32().NotNullable().WithDefaultValue(0)
			.WithColumn("StoredBytes").AsInt32().NotNullable().WithDefaultValue(0)
			.WithColumn("LastChunk").AsInt32().NotNullable().WithDefaultValue(0)
			.WithColumn("ObservedChunk").AsInt32().Nullable();
		Execute.Sql("CREATE INDEX [IX_HostedDispatchMediaRuns_Lease] ON [HostedDispatchMediaRuns] ([DepartmentId], [LeaseUntilUtc]) WHERE [EndedOnUtc] IS NULL;");
		Create.Index("IX_HostedDispatchMediaRuns_Interaction").OnTable(Table).OnColumn("DepartmentId").Ascending().OnColumn("InteractionKey").Ascending();
	}

	public override void Down()
	{
		Execute.Sql("IF EXISTS (SELECT 1 FROM [HostedDispatchMediaRuns] WITH (TABLOCKX, HOLDLOCK)) THROW 50001, 'Retain voice media coverage when rolling back.', 1;");
		Delete.Table(Table);
	}
}
