using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	/// <summary>
	/// Number-parity no-op for the SQL Server M0505. PostgreSQL created auditlogs.useragent as citext (M0017), which is
	/// unbounded, so there is nothing to widen.
	/// </summary>
	[Migration(505)]
	public class M0505_WidenAuditLogsUserAgentPg : Migration
	{
		public override void Up()
		{
			// citext has no length limit — nothing to alter.
		}

		public override void Down()
		{
			// Nothing to undo.
		}
	}
}
