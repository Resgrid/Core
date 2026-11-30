using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro SM11 Supervisor review (shifts-scheduling-modernization-plan.md §11.5, §12.5). The review data lives in Workforce Pro side
	/// tables, so the free Checklists tables, run states and witness flow are untouched:
	/// <list type="bullet">
	/// <item>ChecklistReviewPolicies: one review policy per checklist definition (configuration, never protected; unique per definition);</item>
	/// <item>ChecklistReviews: the review of one submitted completion (ids, states, people, times and counts are operational columns; one row
	/// per completion), with the policy snapshot taken at submission, the correction links both ways and the once-only overdue marker;</item>
	/// <item>ChecklistReviewActions: the append-only review log (Content holds the reviewer's private comment, ADP
	/// checklistreviewactions.content, sealed for protected departments with the IsProtected marker);</item>
	/// <item>the Workforce.Reviews flag (child of Workforce.Pro), seeded off.</item>
	/// </list>
	/// GUID text ids like M0428. No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(429)]
	public class M0429_AddChecklistReviews : Migration
	{
		public const string FlagKey = "Workforce.Reviews";

		public override void Up()
		{
			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "') " +
				"INSERT INTO [FeatureFlags] ([FlagKey], [Name], [Description], [Category], [IsEnabledGlobally]) " +
				"VALUES ('" + FlagKey + "', 'Workforce Pro supervisor review', 'Workforce Pro supervisor review (SM11) rollout and kill switch, a child of Workforce.Pro: both must be on. Off: checklist review policies, review panels, the My reviews inbox, v4 routes and the review sweep are hidden or skipped, and no new review is opened; the data is kept. Seeded off.', 'Workforce', 0);");

			if (!Schema.Table("ChecklistReviewPolicies").Exists())
			{
				Create.Table("ChecklistReviewPolicies")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("DefinitionId").AsString(36).NotNullable()
					.WithColumn("Policy").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ReviewerKind").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("ReviewerId").AsString(128).Nullable()
					.WithColumn("DueMinutes").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("AllowSubmitterReview").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ApprovalSignatureLevel").AsInt32().Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("UpdatedBy").AsString(128).Nullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ChecklistReviewPolicies_DepartmentId_DefinitionId' AND object_id = OBJECT_ID('dbo.ChecklistReviewPolicies')) CREATE UNIQUE INDEX [UX_ChecklistReviewPolicies_DepartmentId_DefinitionId] ON [dbo].[ChecklistReviewPolicies] ([DepartmentId], [DefinitionId]);");

			if (!Schema.Table("ChecklistReviews").Exists())
			{
				Create.Table("ChecklistReviews")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("CompletionId").AsString(36).NotNullable()
					.WithColumn("DefinitionId").AsString(36).Nullable()
					.WithColumn("VersionId").AsString(36).Nullable()
					.WithColumn("OccurrenceId").AsString(36).Nullable()
					.WithColumn("SubmitterUserId").AsString(128).Nullable()
					.WithColumn("SubmittedOn").AsDateTime2().NotNullable()
					.WithColumn("FailedItemCount").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Policy").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("ReviewerKind").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("ReviewerId").AsString(128).Nullable()
					.WithColumn("AllowSubmitterReview").AsBoolean().NotNullable().WithDefaultValue(false)
					.WithColumn("ApprovalSignatureLevel").AsInt32().Nullable()
					.WithColumn("State").AsInt32().NotNullable().WithDefaultValue(1)
					.WithColumn("DueOn").AsDateTime2().Nullable()
					.WithColumn("ReviewedByUserId").AsString(128).Nullable()
					.WithColumn("ReviewedOn").AsDateTime2().Nullable()
					.WithColumn("SignatureId").AsString(64).Nullable()
					.WithColumn("CorrectsCompletionId").AsString(36).Nullable()
					.WithColumn("CorrectedByCompletionId").AsString(36).Nullable()
					.WithColumn("OverdueRaisedOn").AsDateTime2().Nullable()
					.WithColumn("UpdatedOn").AsDateTime2().NotNullable()
					.WithColumn("Revision").AsInt32().NotNullable().WithDefaultValue(1);
			}
			// One review per submitted completion: a replayed submit or two concurrent hooks never open a second review.
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ChecklistReviews_DepartmentId_CompletionId' AND object_id = OBJECT_ID('dbo.ChecklistReviews')) CREATE UNIQUE INDEX [UX_ChecklistReviews_DepartmentId_CompletionId] ON [dbo].[ChecklistReviews] ([DepartmentId], [CompletionId]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ChecklistReviews_DepartmentId_State_DueOn' AND object_id = OBJECT_ID('dbo.ChecklistReviews')) CREATE INDEX [IX_ChecklistReviews_DepartmentId_State_DueOn] ON [dbo].[ChecklistReviews] ([DepartmentId], [State], [DueOn]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ChecklistReviews_DepartmentId_ReviewerKind_ReviewerId_State' AND object_id = OBJECT_ID('dbo.ChecklistReviews')) CREATE INDEX [IX_ChecklistReviews_DepartmentId_ReviewerKind_ReviewerId_State] ON [dbo].[ChecklistReviews] ([DepartmentId], [ReviewerKind], [ReviewerId], [State]);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ChecklistReviews_DepartmentId_CorrectedByCompletionId' AND object_id = OBJECT_ID('dbo.ChecklistReviews')) CREATE INDEX [IX_ChecklistReviews_DepartmentId_CorrectedByCompletionId] ON [dbo].[ChecklistReviews] ([DepartmentId], [CorrectedByCompletionId]);");

			if (!Schema.Table("ChecklistReviewActions").Exists())
			{
				Create.Table("ChecklistReviewActions")
					.WithColumn("Id").AsString(36).NotNullable().PrimaryKey()
					.WithColumn("DepartmentId").AsInt32().NotNullable()
					.WithColumn("CreatedOn").AsDateTime2().NotNullable()
					.WithColumn("CreatedBy").AsString(128).Nullable()
					.WithColumn("ReviewId").AsString(36).NotNullable()
					.WithColumn("CompletionId").AsString(36).Nullable()
					.WithColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("Step").AsInt32().NotNullable().WithDefaultValue(0)
					.WithColumn("SubjectUserId").AsString(128).Nullable()
					.WithColumn("Content").AsString(int.MaxValue).Nullable()
					.WithColumn("IsProtected").AsBoolean().NotNullable().WithDefaultValue(false);
			}
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ChecklistReviewActions_DepartmentId_ReviewId_CreatedOn' AND object_id = OBJECT_ID('dbo.ChecklistReviewActions')) CREATE INDEX [IX_ChecklistReviewActions_DepartmentId_ReviewId_CreatedOn] ON [dbo].[ChecklistReviewActions] ([DepartmentId], [ReviewId], [CreatedOn]);");
		}

		public override void Down()
		{
			if (Schema.Table("ChecklistReviewActions").Exists())
				Delete.Table("ChecklistReviewActions");
			if (Schema.Table("ChecklistReviews").Exists())
				Delete.Table("ChecklistReviews");
			if (Schema.Table("ChecklistReviewPolicies").Exists())
				Delete.Table("ChecklistReviewPolicies");
			Execute.Sql("DELETE FROM [FeatureFlags] WHERE [FlagKey] = '" + FlagKey + "';");
		}
	}
}
