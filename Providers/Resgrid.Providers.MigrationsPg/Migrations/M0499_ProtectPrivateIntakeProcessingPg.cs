using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(499)]
public sealed class M0499_ProtectPrivateIntakeProcessingPg : Migration
{
	public override void Up()
	{
		Create.Table("hosteddispatchparticipantwithdrawals")
			.WithColumn("departmentid").AsInt32().NotNullable().PrimaryKey()
			.WithColumn("subjectkey").AsString(200).NotNullable().PrimaryKey()
			.WithColumn("withdrawnonutc").AsDateTime().NotNullable();
		Alter.Table("calls").AddColumn("isprivatedispatchintake").AsBoolean().NotNullable().WithDefaultValue(false);
		Alter.Table("intakeconversations").AddColumn("isprivatedispatchintake").AsBoolean().NotNullable().WithDefaultValue(false);
		Execute.Sql("""
			CREATE FUNCTION retain_private_dispatch_intake() RETURNS trigger LANGUAGE plpgsql AS $$
			BEGIN
				NEW.isprivatedispatchintake = OLD.isprivatedispatchintake OR NEW.isprivatedispatchintake;
				RETURN NEW;
			END $$;
			CREATE TRIGGER retain_private_dispatch_intake BEFORE UPDATE OF isprivatedispatchintake
				ON calls FOR EACH ROW EXECUTE FUNCTION retain_private_dispatch_intake();
			""");
	}

	public override void Down()
	{
		Execute.Sql("DO $$ BEGIN IF EXISTS (SELECT 1 FROM hosteddispatchparticipantwithdrawals) OR EXISTS (SELECT 1 FROM calls WHERE isprivatedispatchintake) THEN RAISE EXCEPTION 'Preserve private intake and consent history'; END IF; END $$;");
		Execute.Sql("DROP TRIGGER retain_private_dispatch_intake ON calls; DROP FUNCTION retain_private_dispatch_intake();");
		Delete.Table("hosteddispatchparticipantwithdrawals");
		Delete.Column("isprivatedispatchintake").FromTable("intakeconversations");
		Delete.Column("isprivatedispatchintake").FromTable("calls");
	}
}
