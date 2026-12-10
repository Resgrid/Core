using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(472)]
	public sealed class M0472_AddCallNumberTransfers : Migration
	{
		private const string Jobs = "CallRenumberJobs";
		private const string Transfers = "CallNumberTransfers";
		private const string Owners = "DepartmentNumberOwners";
		private const string OwnerIndex = "IX_DepartmentNumberOwners_SourceOwner";

		public override void Up()
		{
			Alter.Table(Jobs).AddColumn("IsReassignment").AsBoolean().NotNullable().WithDefaultValue(false);
			Create.Table(Transfers)
				.WithColumn("OperationId").AsGuid().NotNullable()
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("NumberKey").AsAnsiString(64).NotNullable()
				.WithColumn("Number").AsString(64).NotNullable()
				.WithColumn("FromCallId").AsInt32().NotNullable()
				.WithColumn("ToCallId").AsInt32().NotNullable()
				.WithColumn("ToLoggedOn").AsDateTime2().NotNullable()
				.WithColumn("WriterTransaction").AsAnsiString(32).NotNullable()
				.WithColumn("UserId").AsString(128).NotNullable()
				.WithColumn("Reason").AsString(400).NotNullable()
				.WithColumn("ChangedOn").AsDateTime2().NotNullable();

			Create.PrimaryKey("PK_CallNumberTransfers").OnTable(Transfers).Columns("OperationId", "NumberKey");
			Create.Index("IX_CallNumberTransfers_Donor").OnTable(Transfers)
				.OnColumn("OperationId").Ascending().OnColumn("FromCallId").Ascending().WithOptions().Unique();
			Create.Index("IX_CallNumberTransfers_Recipient").OnTable(Transfers)
				.OnColumn("OperationId").Ascending().OnColumn("ToCallId").Ascending().WithOptions().Unique();
			Create.Index("IX_CallNumberTransfers_Transaction").OnTable(Transfers)
				.OnColumn("DepartmentId").Ascending().OnColumn("WriterTransaction").Ascending().OnColumn("NumberKey").Ascending();
			Create.Index(OwnerIndex).OnTable(Owners)
				.OnColumn("DepartmentId").Ascending().OnColumn("Family").Ascending().OnColumn("SourceTable").Ascending().OnColumn("OwnerId").Ascending();
			InstallGuard(allowTransfer: true);
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM [CallNumberTransfers]) OR EXISTS (SELECT 1 FROM [CallRenumberJobs] WHERE [IsReassignment] = 1) THROW 50001, 'Call number transfer audit must be preserved', 1;");
			InstallGuard(allowTransfer: false);
			Delete.Index(OwnerIndex).OnTable(Owners);
			Delete.Table(Transfers);
			Delete.Column("IsReassignment").FromTable(Jobs);
		}

		private void InstallGuard(bool allowTransfer)
		{
			if (Schema.Table("Calls").Exists())
				Execute.Sql(M0471_EnforceDepartmentNumberOwnership.GuardSql("call", "Calls", "CallId", "Number", null, replace: true, allowTransfer: allowTransfer));
		}
	}
}
