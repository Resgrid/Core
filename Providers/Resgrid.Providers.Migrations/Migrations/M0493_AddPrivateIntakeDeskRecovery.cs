using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(493, TransactionBehavior.None)]
public sealed class M0493_AddPrivateIntakeDeskRecovery : Migration
{
	private const string Table = "IntakeMessages";
	private const string Due = "NextDeskRecoveryOnUtc";
	private const string Index = "IX_IntakeMessages_DeskRecoveryDue";
	private const string CallIndex = "UX_Calls_IntakeClaim";

	public override void Up()
	{
		if (!Schema.Table(Table).Column("DeskRecoveryKind").Exists())
			Alter.Table(Table).AddColumn("DeskRecoveryKind").AsInt32().Nullable();
		if (!Schema.Table(Table).Column("DeskRecoveryLanguage").Exists())
			Alter.Table(Table).AddColumn("DeskRecoveryLanguage").AsString(16).Nullable();
		if (!Schema.Table(Table).Column("DeskReviewStartedOnUtc").Exists())
			Alter.Table(Table).AddColumn("DeskReviewStartedOnUtc").AsDateTime2().Nullable();
		if (!Schema.Table(Table).Column(Due).Exists())
			Alter.Table(Table).AddColumn(Due).AsDateTime2().Nullable();
		if (!Schema.Table(Table).Column("DeskEscalatedOnUtc").Exists())
			Alter.Table(Table).AddColumn("DeskEscalatedOnUtc").AsDateTime2().Nullable();
		Execute.Sql(SqlServerOnlineIndex.Create(Index, Table, [$"[{Due}]", "[IntakeMessageId]"], filter: $"[{Due}] IS NOT NULL"));
		if (!Schema.Table("Calls").Column("IntakeClaimId").Exists())
			Alter.Table("Calls").AddColumn("IntakeClaimId").AsString(36).Nullable();
		Execute.Sql(SqlServerOnlineIndex.Create(CallIndex, "Calls", ["[DepartmentId]", "[IntakeClaimId]"], unique: true,
			filter: "[IntakeClaimId] IS NOT NULL"));
	}

	public override void Down()
	{
		// Stop Desk workers and downgrade the writers before removing recovery scheduling.
		if (Schema.Table("Calls").Index(CallIndex).Exists())
			Delete.Index(CallIndex).OnTable("Calls");
		if (Schema.Table("Calls").Column("IntakeClaimId").Exists())
			Delete.Column("IntakeClaimId").FromTable("Calls");
		if (Schema.Table(Table).Index(Index).Exists())
			Delete.Index(Index).OnTable(Table);
		foreach (var column in new[] { Due, "DeskRecoveryKind", "DeskRecoveryLanguage", "DeskReviewStartedOnUtc", "DeskEscalatedOnUtc" })
			if (Schema.Table(Table).Column(column).Exists())
				Delete.Column(column).FromTable(Table);
	}
}
