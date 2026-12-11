using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(476)]
	public sealed class M0476_AddDedicatedNumberRetiredSubscriptions : Migration
	{
		private const string Table = "DedicatedNumberRetiredSubscriptions";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("Provider").AsString(20).NotNullable()
				.WithColumn("IsTestMode").AsBoolean().NotNullable()
				.WithColumn("SubscriptionId").AsString(100).NotNullable()
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("CustomerId").AsString(100).NotNullable()
				.WithColumn("PlanAddonId").AsString(36).NotNullable()
				.WithColumn("PriceId").AsString(100).NotNullable()
				.WithColumn("EndedOn").AsDateTime2().NotNullable();
			Create.PrimaryKey("PK_DedicatedNumberRetiredSubscriptions").OnTable(Table).Columns("Provider", "IsTestMode", "SubscriptionId");
			Create.Index("IX_DedicatedNumberRetiredSubscriptions_Department").OnTable(Table).OnColumn("DepartmentId").Ascending();
		}

		public override void Down()
		{
			// Retired bindings are needed to service refunds after rollback to a prior list price.
			Execute.Sql("IF EXISTS (SELECT 1 FROM [DedicatedNumberRetiredSubscriptions]) THROW 50001, 'Retired subscriptions exist. Keep this schema when rolling back the offer.', 1;");
			Delete.Table(Table);
		}
	}
}
