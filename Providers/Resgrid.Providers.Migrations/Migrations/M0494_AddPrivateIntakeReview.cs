using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(494)]
public sealed class M0494_AddPrivateIntakeReview : Migration
{
	public override void Up()
	{
		Alter.Table("IntakeMessages").AddColumn("DeskReviewedOnUtc").AsDateTime2().Nullable();
		Alter.Table("IntakeMessages").AddColumn("DeskReviewedByUserId").AsString(128).Nullable();
		// Earlier workers could stop watching a saved call when a dispatcher chose Left Pending. Requeue only those still pending.
		Execute.Sql("""
			UPDATE m SET [NextDeskRecoveryOnUtc] = SYSUTCDATETIME()
			FROM [IntakeMessages] m INNER JOIN [Calls] c ON c.[CallId] = m.[CallId] AND c.[DepartmentId] = m.[DepartmentId]
			CROSS APPLY (SELECT TOP (1) q.[State], q.[Outcome], q.[CompletedByUserId] FROM [DispatcherQueueItems] q
				WHERE q.[DepartmentId] = m.[DepartmentId] AND q.[CallId] = m.[CallId] ORDER BY q.[CreatedOn] DESC, q.[DispatcherQueueItemId]) latest
			WHERE m.[DeskRecoveryKind] IS NOT NULL AND m.[NextDeskRecoveryOnUtc] IS NULL AND c.[State] = 8 AND c.[IsDeleted] = 0
				AND latest.[State] = 3 AND latest.[Outcome] = 3 AND latest.[CompletedByUserId] IS NOT NULL;
			""");
	}

	public override void Down()
	{
		Delete.Column("DeskReviewedOnUtc").FromTable("IntakeMessages");
		Delete.Column("DeskReviewedByUserId").FromTable("IntakeMessages");
	}
}
