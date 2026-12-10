using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(472)]
	public sealed class M0472_AddCallNumberTransfersPg : Migration
	{
		private const string Jobs = "callrenumberjobs";
		private const string Transfers = "callnumbertransfers";
		private const string Owners = "departmentnumberowners";
		private const string OwnerIndex = "ix_departmentnumberowners_sourceowner";

		public override void Up()
		{
			Alter.Table(Jobs).AddColumn("isreassignment").AsBoolean().NotNullable().WithDefaultValue(false);
			Create.Table(Transfers)
				.WithColumn("operationid").AsGuid().NotNullable()
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("numberkey").AsAnsiString(64).NotNullable()
				.WithColumn("number").AsString(64).NotNullable()
				.WithColumn("fromcallid").AsInt32().NotNullable()
				.WithColumn("tocallid").AsInt32().NotNullable()
				.WithColumn("tologgedon").AsDateTime2().NotNullable()
				.WithColumn("writertransaction").AsAnsiString(32).NotNullable()
				.WithColumn("userid").AsString(128).NotNullable()
				.WithColumn("reason").AsString(400).NotNullable()
				.WithColumn("changedon").AsDateTime2().NotNullable();

			Create.PrimaryKey("pk_callnumbertransfers").OnTable(Transfers).Columns("operationid", "numberkey");
			Create.Index("ix_callnumbertransfers_donor").OnTable(Transfers)
				.OnColumn("operationid").Ascending().OnColumn("fromcallid").Ascending().WithOptions().Unique();
			Create.Index("ix_callnumbertransfers_recipient").OnTable(Transfers)
				.OnColumn("operationid").Ascending().OnColumn("tocallid").Ascending().WithOptions().Unique();
			Create.Index("ix_callnumbertransfers_transaction").OnTable(Transfers)
				.OnColumn("departmentid").Ascending().OnColumn("writertransaction").Ascending().OnColumn("numberkey").Ascending();
			Create.Index(OwnerIndex).OnTable(Owners)
				.OnColumn("departmentid").Ascending().OnColumn("family").Ascending().OnColumn("sourcetable").Ascending().OnColumn("ownerid").Ascending();
			InstallGuard(allowTransfer: true);
		}

		public override void Down()
		{
			Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM callnumbertransfers) OR EXISTS (SELECT 1 FROM callrenumberjobs WHERE isreassignment) THEN RAISE EXCEPTION 'Call number transfer audit must be preserved'; END IF; END $$;");
			InstallGuard(allowTransfer: false);
			Delete.Index(OwnerIndex).OnTable(Owners);
			Delete.Table(Transfers);
			Delete.Column("isreassignment").FromTable(Jobs);
		}

		private void InstallGuard(bool allowTransfer)
		{
			if (Schema.Table("calls").Exists())
				Execute.Sql(M0471_EnforceDepartmentNumberOwnershipPg.GuardSql("call", "calls", "callid", "number", null, allowTransfer: allowTransfer));
		}
	}
}
