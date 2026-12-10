using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(470)]
	public sealed class M0470_AddCallRenumberJobs : Migration
	{
		private const string Table = "CallRenumberJobs";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("JobId").AsGuid().PrimaryKey()
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("UserId").AsString(128).NotNullable()
				.WithColumn("Reason").AsString(400).NotNullable()
				.WithColumn("Fingerprint").AsAnsiString(64).NotNullable()
				.WithColumn("ReferenceUtc").AsDateTime2().NotNullable()
				.WithColumn("ReferenceIsCurrent").AsBoolean().NotNullable().WithDefaultValue(false)
				.WithColumn("CreatedOn").AsDateTime2().NotNullable()
				.WithColumn("ExpiresOn").AsDateTime2().NotNullable()
				.WithColumn("NextAttemptOn").AsDateTime2().NotNullable()
				.WithColumn("FinishedOn").AsDateTime2().Nullable()
				.WithColumn("ReverseJobId").AsGuid().Nullable()
				.WithColumn("FromDate").AsDateTime2().Nullable()
				.WithColumn("Calls").AsInt32().NotNullable()
				.WithColumn("Changed").AsInt32().NotNullable()
				.WithColumn("LastProjectedCallId").AsInt32().NotNullable()
				.WithColumn("Failures").AsInt32().NotNullable()
				.WithColumn("State").AsInt32().NotNullable();
			Create.Index("IX_CallRenumberJobs_Pending").OnTable("CallRenumberJobs").OnColumn("State").Ascending().OnColumn("NextAttemptOn").Ascending().OnColumn("CreatedOn").Ascending();
			Create.Index("IX_CallRenumberJobs_Department").OnTable("CallRenumberJobs").OnColumn("DepartmentId").Ascending().OnColumn("CreatedOn").Ascending();
			Create.Index("IX_CallNumberHistory_Operation").OnTable("CallNumberHistory").OnColumn("OperationId").Ascending().OnColumn("CallId").Ascending();
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM [CallRenumberJobs]) THROW 50001, 'Call renumbering jobs must be preserved', 1;");
			Delete.Index("IX_CallNumberHistory_Operation").OnTable("CallNumberHistory");
			Delete.Table(Table);
		}
	}
}
