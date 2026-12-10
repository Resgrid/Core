using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(469)]
	public sealed class M0469_AddCallNumberHistoryPg : Migration
	{
		private const string Table = "callnumberhistory";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("historyid").AsInt64().PrimaryKey().Identity()
				.WithColumn("operationid").AsGuid().NotNullable()
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("callid").AsInt32().NotNullable()
				.WithColumn("previousnumber").AsString(int.MaxValue).Nullable()
				.WithColumn("number").AsString(64).NotNullable()
				.WithColumn("userid").AsString(128).NotNullable()
				.WithColumn("reason").AsString(400).NotNullable()
				.WithColumn("changedon").AsDateTime2().NotNullable();

			Create.Index("ix_callnumberhistory_department_call").OnTable(Table).OnColumn("departmentid").Ascending().OnColumn("callid").Ascending();
		}

		public override void Down() => Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM callnumberhistory) THEN RAISE EXCEPTION 'Historical assignments must be preserved'; END IF; DROP TABLE callnumberhistory; END $$;");
	}
}
