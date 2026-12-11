using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(492)]
public sealed class M0492_AddGuidedVoiceReportRecoveryPg : Migration
{
	public override void Up()
	{
		Alter.Table("hosteddispatchlanguageevidence").AddColumn("nextguidedreportattemptonutc").AsDateTime().Nullable();
		Execute.Sql("""
			CREATE INDEX ix_hosteddispatchevidence_guidedreportdue ON hosteddispatchlanguageevidence
				(nextguidedreportattemptonutc, departmentid, subjectkey) WHERE nextguidedreportattemptonutc IS NOT NULL;
			""");
	}

	public override void Down()
	{
		Delete.Index("ix_hosteddispatchevidence_guidedreportdue").OnTable("hosteddispatchlanguageevidence");
		Delete.Column("nextguidedreportattemptonutc").FromTable("hosteddispatchlanguageevidence");
	}
}
