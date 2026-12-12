using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(494)]
public sealed class M0494_AddPrivateIntakeReviewPg : Migration
{
	public override void Up()
	{
		Execute.Sql("ALTER TABLE intakemessages ADD COLUMN deskreviewedonutc timestamp without time zone, ADD COLUMN deskreviewedbyuserid varchar(128);");
		// Earlier workers could stop watching a saved call when a dispatcher chose Left Pending. Requeue only those still pending.
		Execute.Sql("""
			UPDATE intakemessages m SET nextdeskrecoveryonutc = timezone('UTC', CURRENT_TIMESTAMP)
			FROM calls c WHERE c.callid = m.callid AND c.departmentid = m.departmentid AND c.state = 8 AND NOT c.isdeleted
				AND m.deskrecoverykind IS NOT NULL AND m.nextdeskrecoveryonutc IS NULL
				AND (SELECT q.state = 3 AND q.outcome = 3 AND q.completedbyuserid IS NOT NULL FROM dispatcherqueueitems q
					WHERE q.departmentid = m.departmentid AND q.callid = m.callid ORDER BY q.createdon DESC, q.dispatcherqueueitemid LIMIT 1);
			""");
	}

	public override void Down()
	{
		Execute.Sql("ALTER TABLE intakemessages DROP COLUMN deskreviewedonutc, DROP COLUMN deskreviewedbyuserid;");
	}
}
