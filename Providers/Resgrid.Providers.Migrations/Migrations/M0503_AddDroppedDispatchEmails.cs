using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// DroppedDispatchEmails: one row per inbound email that reached a department's (or a group's) dispatch address and did not
	/// become a call because the department's email format found no call in it. The provider is still answered 403; the row only
	/// lets the department see on Department → Call Settings → Updates from your CAD that the email arrived, and test it. Sender,
	/// subject (capped), format, reason and provider message id are operational metadata; the body is kept (capped) only for a
	/// department never enrolled in Advanced Data Protection (BodyState says which). No foreign keys: UnlinkedDepartmentCleanup
	/// removes the rows with the department, and the CleanOIDC worker purges them after 14 days. Existence-guarded for safe retry.
	/// </summary>
	[Migration(503)]
	public class M0503_AddDroppedDispatchEmails : Migration
	{
		public override void Up()
		{
			if (Schema.Table("DroppedDispatchEmails").Exists())
				return;

			Create.Table("DroppedDispatchEmails")
				.WithColumn("DroppedDispatchEmailId").AsString(36).NotNullable().PrimaryKey()
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("DepartmentGroupId").AsInt32().Nullable()
				.WithColumn("Source").AsInt32().NotNullable()
				.WithColumn("ReceivedOn").AsDateTime2().NotNullable()
				.WithColumn("Sender").AsString(256).Nullable()
				.WithColumn("Subject").AsString(500).Nullable()
				.WithColumn("Body").AsString(4000).Nullable()
				.WithColumn("BodyState").AsInt32().NotNullable()
				.WithColumn("FormatType").AsInt32().NotNullable()
				.WithColumn("Reason").AsInt32().NotNullable()
				.WithColumn("ProviderMessageId").AsString(128).Nullable();

			Create.Index("IX_DroppedDispatchEmails_Department_ReceivedOn").OnTable("DroppedDispatchEmails")
				.OnColumn("DepartmentId").Ascending()
				.OnColumn("ReceivedOn").Descending();

			Create.Index("IX_DroppedDispatchEmails_ReceivedOn").OnTable("DroppedDispatchEmails")
				.OnColumn("ReceivedOn").Ascending();
		}

		public override void Down()
		{
			if (Schema.Table("DroppedDispatchEmails").Exists())
				Delete.Table("DroppedDispatchEmails");
		}
	}
}
