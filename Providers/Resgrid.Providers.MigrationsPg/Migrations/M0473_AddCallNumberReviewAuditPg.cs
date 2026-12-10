using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(473)]
	public sealed class M0473_AddCallNumberReviewAuditPg : Migration
	{
		private const string Jobs = "callrenumberjobs";
		private const string Reviews = "callnumberreviews";
		private const string Audit = "callrenumberaudit";
		private const string History = "callnumberhistory";

		public override void Up()
		{
			Alter.Table(Jobs).AddColumn("approvedon").AsDateTime2().Nullable();
			Alter.Table(History).AddColumn("loggedon").AsDateTime2().Nullable();
			Alter.Table(History).AddColumn("previousnumberkey").AsAnsiString(64).Nullable();
			Alter.Table(History).AddColumn("numberkey").AsAnsiString(64).Nullable();
			Create.Index("ix_callnumberhistory_previouskey").OnTable(History)
				.OnColumn("departmentid").Ascending().OnColumn("previousnumberkey").Ascending();
			Create.Index("ix_callnumberhistory_numberkey").OnTable(History)
				.OnColumn("departmentid").Ascending().OnColumn("numberkey").Ascending();

			Create.Table(Reviews)
				.WithColumn("jobid").AsGuid().PrimaryKey()
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("userid").AsString(128).NotNullable()
				.WithColumn("fingerprint").AsAnsiString(64).NotNullable()
				.WithColumn("referenceutc").AsDateTime2().Nullable()
				.WithColumn("reversejobid").AsGuid().Nullable()
				.WithColumn("isreassignment").AsBoolean().NotNullable()
				.WithColumn("expireson").AsDateTime2().NotNullable();
			Create.Index("ix_callnumberreviews_expiry").OnTable(Reviews).OnColumn("expireson").Ascending();

			Create.Table(Audit)
				.WithColumn("auditid").AsInt64().PrimaryKey().Identity()
				.WithColumn("jobid").AsGuid().NotNullable()
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("userid").AsString(128).NotNullable()
				.WithColumn("action").AsAnsiString(32).NotNullable()
				.WithColumn("reason").AsString(400).Nullable()
				.WithColumn("occurredon").AsDateTime2().NotNullable();
			Create.Index("ix_callrenumberaudit_job").OnTable(Audit)
				.OnColumn("departmentid").Ascending().OnColumn("jobid").Ascending().OnColumn("auditid").Ascending();
			InstallCallGuard(requireReview: true);
		}

		public override void Down()
		{
			Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM callrenumberaudit UNION ALL SELECT 1 FROM callnumberreviews) OR EXISTS (SELECT 1 FROM callnumberhistory WHERE loggedon IS NOT NULL) THEN RAISE EXCEPTION 'Call numbering review and audit history must be preserved'; END IF; END $$;");
			InstallCallGuard(requireReview: false);
			Delete.Table(Audit);
			Delete.Table(Reviews);
			Delete.Index("ix_callnumberhistory_numberkey").OnTable(History);
			Delete.Index("ix_callnumberhistory_previouskey").OnTable(History);
			Delete.Column("numberkey").FromTable(History);
			Delete.Column("previousnumberkey").FromTable(History);
			Delete.Column("loggedon").FromTable(History);
			Delete.Column("approvedon").FromTable(Jobs);
		}
		private void InstallCallGuard(bool requireReview)
		{
			if (Schema.Table("calls").Exists())
				Execute.Sql(M0471_EnforceDepartmentNumberOwnershipPg.GuardSql("call", "calls", "callid", "number", null,
					allowTransfer: true, requireReview: requireReview));
		}

	}
}
