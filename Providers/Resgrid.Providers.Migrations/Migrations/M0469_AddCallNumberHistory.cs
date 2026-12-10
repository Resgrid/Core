using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(469)]
	public sealed class M0469_AddCallNumberHistory : Migration
	{
		private const string Table = "CallNumberHistory";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("HistoryId").AsInt64().PrimaryKey().Identity()
				.WithColumn("OperationId").AsGuid().NotNullable()
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("CallId").AsInt32().NotNullable()
				.WithColumn("PreviousNumber").AsString(int.MaxValue).Nullable()
				.WithColumn("Number").AsString(64).NotNullable()
				.WithColumn("UserId").AsString(128).NotNullable()
				.WithColumn("Reason").AsString(400).NotNullable()
				.WithColumn("ChangedOn").AsDateTime2().NotNullable();

			Create.Index("IX_CallNumberHistory_Department_Call").OnTable(Table).OnColumn("DepartmentId").Ascending().OnColumn("CallId").Ascending();
		}

		public override void Down() => Execute.Sql("IF EXISTS (SELECT 1 FROM [CallNumberHistory]) THROW 50001, 'Historical assignments must be preserved', 1; DROP TABLE [CallNumberHistory];");
	}
}
