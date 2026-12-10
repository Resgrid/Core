using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(474)]
	public sealed class M0474_TrackCallRenumberNotifications : Migration
	{
		private const string Table = "CallRenumberJobs";
		private const string Cursor = "LastNotifiedCallId";

		public override void Up()
		{
			Alter.Table(Table).AddColumn(Cursor).AsInt32().NotNullable().WithDefaultValue(0);
			// Previous workers advanced the projection cursor only after delivering those notifications.
			Execute.Sql($"UPDATE {Table} SET {Cursor} = LastProjectedCallId WHERE LastProjectedCallId > 0");
		}

		public override void Down()
		{
			// Older workers use the projection cursor for both projection and delivery.
			Execute.Sql($"UPDATE {Table} SET LastProjectedCallId = {Cursor}, State = 1 WHERE State IN (1, 7)");
			Delete.Column(Cursor).FromTable(Table);
		}
	}
}
