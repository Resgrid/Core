using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(474)]
	public sealed class M0474_TrackCallRenumberNotificationsPg : Migration
	{
		private const string Table = "callrenumberjobs";
		private const string Cursor = "lastnotifiedcallid";

		public override void Up()
		{
			Alter.Table(Table).AddColumn(Cursor).AsInt32().NotNullable().WithDefaultValue(0);
			// Previous workers advanced the projection cursor only after delivering those notifications.
			Execute.Sql($"UPDATE {Table} SET {Cursor} = lastprojectedcallid WHERE lastprojectedcallid > 0");
		}

		public override void Down()
		{
			// Older workers use the projection cursor for both projection and delivery.
			Execute.Sql($"UPDATE {Table} SET lastprojectedcallid = {Cursor}, state = 1 WHERE state IN (1, 7)");
			Delete.Column(Cursor).FromTable(Table);
		}
	}
}
