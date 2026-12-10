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
			// Older jobs already delivered through the projection cursor. The worker uses that
			// cursor when this new, nullable column is missing a value.
			Alter.Table(Table).AddColumn(Cursor).AsInt32().Nullable();
		}

		public override void Down()
		{
			// Drain renumber workers before rollback. Only unfinished jobs with unsent notifications
			// need their projection cursor rewound for the older worker.
			Execute.Sql($"UPDATE {Table} SET LastProjectedCallId = COALESCE({Cursor}, LastProjectedCallId), State = 1 " +
				$"WHERE State = 7 OR (State = 1 AND {Cursor} <> LastProjectedCallId)");
			Delete.Column(Cursor).FromTable(Table);
		}
	}
}
