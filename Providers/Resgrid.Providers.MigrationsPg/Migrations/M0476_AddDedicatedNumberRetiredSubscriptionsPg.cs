using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(476)]
	public sealed class M0476_AddDedicatedNumberRetiredSubscriptionsPg : Migration
	{
		private const string Table = "dedicatednumberretiredsubscriptions";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("provider").AsString(20).NotNullable()
				.WithColumn("istestmode").AsBoolean().NotNullable()
				.WithColumn("subscriptionid").AsString(100).NotNullable()
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("customerid").AsString(100).NotNullable()
				.WithColumn("planaddonid").AsString(36).NotNullable()
				.WithColumn("priceid").AsString(100).NotNullable()
				.WithColumn("endedon").AsDateTime2().NotNullable();
			Create.PrimaryKey("pk_dedicatednumberretiredsubscriptions").OnTable(Table).Columns("provider", "istestmode", "subscriptionid");
			Create.Index("ix_dedicatednumberretiredsubscriptions_department").OnTable(Table).OnColumn("departmentid").Ascending();
		}

		public override void Down()
		{
			Execute.Sql("""
				DO $$ BEGIN
					IF EXISTS (SELECT 1 FROM dedicatednumberretiredsubscriptions) THEN
						RAISE EXCEPTION 'Retired subscriptions exist. Keep this schema when rolling back the offer.';
					END IF;
				END $$;
				""");
			Delete.Table(Table);
		}
	}
}
