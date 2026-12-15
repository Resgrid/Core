using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(500)]
public sealed class M0500_DurablePrivateDispatchReportingPg : Migration
{
	public override void Up()
	{
		Create.Table("privatedispatchsmsreports")
			.WithColumn("departmentid").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("callid").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("receivedonutc").AsDateTime().NotNullable();
		Create.Index("ix_privatedispatchsmsreports_month").OnTable("privatedispatchsmsreports")
			.OnColumn("departmentid").Ascending().OnColumn("receivedonutc").Ascending();
		Create.Table("privatedispatchsmsreportcoverage").WithColumn("startedonutc").AsDateTime().NotNullable().PrimaryKey();
		Execute.Sql("INSERT INTO privatedispatchsmsreportcoverage (startedonutc) VALUES (CURRENT_TIMESTAMP AT TIME ZONE 'UTC');");
		Alter.Table("privatedispatchusageevents").AddColumn("raterevision").AsString(40).Nullable();
		Execute.Sql("""
			INSERT INTO privatedispatchsmsreports (departmentid, callid, receivedonutc)
			SELECT departmentid, callid, MIN(receivedon) FROM intakemessages
			WHERE channeltype = 1 AND state = 2 AND callid IS NOT NULL GROUP BY departmentid, callid;

			CREATE FUNCTION observe_private_dispatch_sms_report() RETURNS trigger LANGUAGE plpgsql AS $$
			BEGIN
				IF NEW.channeltype = 1 AND NEW.state = 2 AND NEW.callid IS NOT NULL THEN
					INSERT INTO privatedispatchsmsreports (departmentid, callid, receivedonutc)
					VALUES (NEW.departmentid, NEW.callid, NEW.receivedon) ON CONFLICT DO NOTHING;
				END IF;
				RETURN NEW;
			END $$;
			CREATE TRIGGER observe_private_dispatch_sms_report AFTER INSERT OR UPDATE OF state, callid ON intakemessages
				FOR EACH ROW EXECUTE FUNCTION observe_private_dispatch_sms_report();
			""");
	}

	public override void Down()
	{
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM privatedispatchsmsreports) THEN RAISE EXCEPTION 'Preserve durable SMS reporting history'; END IF; END $$;");
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM privatedispatchusageevents WHERE raterevision IS NOT NULL) THEN RAISE EXCEPTION 'Preserve usage rate revision history'; END IF; END $$;");
		Execute.Sql("DROP TRIGGER observe_private_dispatch_sms_report ON intakemessages; DROP FUNCTION observe_private_dispatch_sms_report();");
		Delete.Column("raterevision").FromTable("privatedispatchusageevents");
		Delete.Table("privatedispatchsmsreportcoverage");
		Delete.Table("privatedispatchsmsreports");
	}
}
