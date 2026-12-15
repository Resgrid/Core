using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

// Commit the column add before building the index so its schema lock is released first.
[Migration(492, TransactionBehavior.None)]
public sealed class M0492_AddGuidedVoiceReportRecovery : Migration
{
	private const string Table = "HostedDispatchLanguageEvidence";
	private const string Column = "NextGuidedReportAttemptOnUtc";
	private const string Index = "IX_HostedDispatchEvidence_GuidedReportDue";

	public override void Up()
	{
		if (!Schema.Table(Table).Column(Column).Exists())
			Alter.Table(Table).AddColumn(Column).AsDateTime2().Nullable();
		Execute.Sql(SqlServerOnlineIndex.Create(Index, Table, [$"[{Column}]", "[DepartmentId]", "[SubjectKey]"],
			filter: $"[{Column}] IS NOT NULL"));
	}

	public override void Down()
	{
		// Downgrade the application and stop workers before removing retry scheduling.
		if (Schema.Table(Table).Index(Index).Exists())
			Delete.Index(Index).OnTable(Table);
		if (Schema.Table(Table).Column(Column).Exists())
			Delete.Column(Column).FromTable(Table);
	}
}
