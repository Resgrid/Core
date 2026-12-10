using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(473)]
	public sealed class M0473_AddCallNumberReviewAudit : Migration
	{
		private const string Jobs = "CallRenumberJobs";
		private const string Reviews = "CallNumberReviews";
		private const string Audit = "CallRenumberAudit";
		private const string History = "CallNumberHistory";

		public override void Up()
		{
			Alter.Table(Jobs).AddColumn("ApprovedOn").AsDateTime2().Nullable();
			Alter.Table(History).AddColumn("LoggedOn").AsDateTime2().Nullable();
			Alter.Table(History).AddColumn("PreviousNumberKey").AsAnsiString(64).Nullable();
			Alter.Table(History).AddColumn("NumberKey").AsAnsiString(64).Nullable();
			Create.Index("IX_CallNumberHistory_PreviousKey").OnTable(History)
				.OnColumn("DepartmentId").Ascending().OnColumn("PreviousNumberKey").Ascending();
			Create.Index("IX_CallNumberHistory_NumberKey").OnTable(History)
				.OnColumn("DepartmentId").Ascending().OnColumn("NumberKey").Ascending();

			Create.Table(Reviews)
				.WithColumn("JobId").AsGuid().PrimaryKey()
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("UserId").AsString(128).NotNullable()
				.WithColumn("Fingerprint").AsAnsiString(64).NotNullable()
				.WithColumn("ReferenceUtc").AsDateTime2().Nullable()
				.WithColumn("ReverseJobId").AsGuid().Nullable()
				.WithColumn("IsReassignment").AsBoolean().NotNullable()
				.WithColumn("ExpiresOn").AsDateTime2().NotNullable();
			Create.Index("IX_CallNumberReviews_Expiry").OnTable(Reviews).OnColumn("ExpiresOn").Ascending();

			Create.Table(Audit)
				.WithColumn("AuditId").AsInt64().PrimaryKey().Identity()
				.WithColumn("JobId").AsGuid().NotNullable()
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("UserId").AsString(128).NotNullable()
				.WithColumn("Action").AsAnsiString(32).NotNullable()
				.WithColumn("Reason").AsString(400).Nullable()
				.WithColumn("OccurredOn").AsDateTime2().NotNullable();
			Create.Index("IX_CallRenumberAudit_Job").OnTable(Audit)
				.OnColumn("DepartmentId").Ascending().OnColumn("JobId").Ascending().OnColumn("AuditId").Ascending();
			InstallCallGuard(requireReview: true);
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM [CallRenumberAudit] UNION ALL SELECT 1 FROM [CallNumberReviews]) OR EXISTS (SELECT 1 FROM [CallNumberHistory] WHERE [LoggedOn] IS NOT NULL) THROW 50001, 'Call numbering review and audit history must be preserved', 1;");
			InstallCallGuard(requireReview: false);
			Delete.Table(Audit);
			Delete.Table(Reviews);
			Delete.Index("IX_CallNumberHistory_NumberKey").OnTable(History);
			Delete.Index("IX_CallNumberHistory_PreviousKey").OnTable(History);
			Delete.Column("NumberKey").FromTable(History);
			Delete.Column("PreviousNumberKey").FromTable(History);
			Delete.Column("LoggedOn").FromTable(History);
			Delete.Column("ApprovedOn").FromTable(Jobs);
		}
		private void InstallCallGuard(bool requireReview)
		{
			if (Schema.Table("Calls").Exists())
				Execute.Sql(M0471_EnforceDepartmentNumberOwnership.GuardSql("call", "Calls", "CallId", "Number", null,
					replace: true, allowTransfer: true, requireReview: requireReview));
		}

	}
}
