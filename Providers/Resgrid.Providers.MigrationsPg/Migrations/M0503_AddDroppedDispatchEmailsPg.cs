using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>Dispatch emails that did not become a call; see the SQL Server M0503_AddDroppedDispatchEmails.</summary>
	[Migration(503)]
	public class M0503_AddDroppedDispatchEmailsPg : Migration
	{
		public override void Up()
		{
			if (Schema.Table("droppeddispatchemails").Exists())
				return;

			Create.Table("droppeddispatchemails")
				.WithColumn("droppeddispatchemailid").AsCustom("citext").NotNullable().PrimaryKey()
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("departmentgroupid").AsInt32().Nullable()
				.WithColumn("source").AsInt32().NotNullable()
				.WithColumn("receivedon").AsDateTime2().NotNullable()
				.WithColumn("sender").AsCustom("citext").Nullable()
				.WithColumn("subject").AsCustom("citext").Nullable()
				.WithColumn("body").AsCustom("citext").Nullable()
				.WithColumn("bodystate").AsInt32().NotNullable()
				.WithColumn("formattype").AsInt32().NotNullable()
				.WithColumn("reason").AsInt32().NotNullable()
				.WithColumn("providermessageid").AsCustom("citext").Nullable();

			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_droppeddispatchemails_department_receivedon ON droppeddispatchemails (departmentid, receivedon DESC);");
			Execute.Sql("CREATE INDEX IF NOT EXISTS ix_droppeddispatchemails_receivedon ON droppeddispatchemails (receivedon);");
		}

		public override void Down()
		{
			if (Schema.Table("droppeddispatchemails").Exists())
				Delete.Table("droppeddispatchemails");
		}
	}
}
