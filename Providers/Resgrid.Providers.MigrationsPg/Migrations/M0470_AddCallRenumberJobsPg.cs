using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(470)]
	public sealed class M0470_AddCallRenumberJobsPg : Migration
	{
		private const string Table = "callrenumberjobs";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("jobid").AsGuid().PrimaryKey()
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("userid").AsString(128).NotNullable()
				.WithColumn("reason").AsString(400).NotNullable()
				.WithColumn("fingerprint").AsAnsiString(64).NotNullable()
				.WithColumn("referenceutc").AsDateTime2().NotNullable()
				.WithColumn("referenceiscurrent").AsBoolean().NotNullable().WithDefaultValue(false)
				.WithColumn("createdon").AsDateTime2().NotNullable()
				.WithColumn("expireson").AsDateTime2().NotNullable()
				.WithColumn("nextattempton").AsDateTime2().NotNullable()
				.WithColumn("finishedon").AsDateTime2().Nullable()
				.WithColumn("reversejobid").AsGuid().Nullable()
				.WithColumn("fromdate").AsDateTime2().Nullable()
				.WithColumn("calls").AsInt32().NotNullable()
				.WithColumn("changed").AsInt32().NotNullable()
				.WithColumn("lastprojectedcallid").AsInt32().NotNullable()
				.WithColumn("failures").AsInt32().NotNullable()
				.WithColumn("state").AsInt32().NotNullable();
			Create.Index("ix_callrenumberjobs_pending").OnTable("callrenumberjobs").OnColumn("state").Ascending().OnColumn("nextattempton").Ascending().OnColumn("createdon").Ascending();
			Create.Index("ix_callrenumberjobs_department").OnTable("callrenumberjobs").OnColumn("departmentid").Ascending().OnColumn("createdon").Ascending();
			Create.Index("ix_callnumberhistory_operation").OnTable("callnumberhistory").OnColumn("operationid").Ascending().OnColumn("callid").Ascending();
		}

		public override void Down()
		{
			Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM callrenumberjobs) THEN RAISE EXCEPTION 'Call renumbering jobs must be preserved'; END IF; END $$;");
			Delete.Index("ix_callnumberhistory_operation").OnTable("callnumberhistory");
			Delete.Table(Table);
		}
	}
}
