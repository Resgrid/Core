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
			// Older jobs already delivered through the projection cursor. The worker uses that
			// cursor when this new, nullable column is missing a value.
			Alter.Table(Table).AddColumn(Cursor).AsInt32().Nullable();
		}

		public override void Down()
		{
			// Drain renumber workers before rollback. Only unfinished jobs with unsent notifications
			// need their projection cursor rewound for the older worker.
			Execute.Sql($"UPDATE {Table} SET lastprojectedcallid = COALESCE({Cursor}, lastprojectedcallid), state = 1 " +
				$"WHERE state = 7 OR (state = 1 AND {Cursor} <> lastprojectedcallid)");
			Delete.Column(Cursor).FromTable(Table);
		}
	}
}
