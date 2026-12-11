using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(477)]
	public sealed class M0477_AddDispatcherLanguageProfiles : Migration
	{
		private const string Table = "DispatcherLanguageProfiles";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("DepartmentMemberId").AsInt32().NotNullable()
				.WithColumn("Revision").AsInt32().NotNullable()
				.WithColumn("SpokenLanguagesJson").AsString(1024).NotNullable()
				.WithColumn("WrittenLanguagesJson").AsString(1024).NotNullable()
				.WithColumn("ConfirmedOnUtc").AsDateTime2().NotNullable()
				.WithColumn("ConfirmedByUserId").AsString(128).NotNullable();

			Create.PrimaryKey("PK_DispatcherLanguageProfiles").OnTable(Table).Columns("DepartmentId", "DepartmentMemberId", "Revision");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM [DispatcherLanguageProfiles]) THROW 50001, 'Keep dispatcher language profile history when rolling back.', 1;");
			Delete.Table(Table);
		}
	}
}
