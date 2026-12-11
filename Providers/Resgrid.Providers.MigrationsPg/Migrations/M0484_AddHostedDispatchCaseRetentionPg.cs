using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(484)]
public sealed class M0484_AddHostedDispatchCaseRetentionPg : Migration
{
	public override void Up()
	{
		Alter.Table("hosteddispatchlanguageevidence")
			.AddColumn("callid").AsInt32().Nullable()
			.AddColumn("interactionkey").AsString(64).Nullable()
			.AddColumn("recordedonutc").AsDateTime().Nullable()
			.AddColumn("expiresonutc").AsDateTime().Nullable();
		Create.Index("ix_hosteddispatchlanguageevidence_expires").OnTable("hosteddispatchlanguageevidence").OnColumn("expiresonutc").Ascending();
		Create.Index("ix_hosteddispatchlanguageevidence_call").OnTable("hosteddispatchlanguageevidence")
			.OnColumn("departmentid").Ascending().OnColumn("callid").Ascending().OnColumn("recordedonutc").Descending();
		Create.Index("ix_hosteddispatchlanguageevidence_interaction").OnTable("hosteddispatchlanguageevidence")
			.OnColumn("departmentid").Ascending().OnColumn("interactionkey").Ascending();
		Create.Table("hosteddispatchevidenceinteractions").WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("interactionkey").AsString(64).NotNullable().WithColumn("callid").AsInt32().NotNullable();
		Create.PrimaryKey("pk_hosteddispatchevidenceinteractions").OnTable("hosteddispatchevidenceinteractions").Columns("departmentid", "interactionkey");
		Create.Table("hosteddispatchevidencecontrols").WithColumn("departmentid").AsInt32().NotNullable()
			.WithColumn("callid").AsInt32().NotNullable().WithColumn("revision").AsInt32().NotNullable()
			.WithColumn("state").AsInt32().NotNullable().WithColumn("evidence").AsString(int.MaxValue).NotNullable();
		Create.PrimaryKey("pk_hosteddispatchevidencecontrols").OnTable("hosteddispatchevidencecontrols").Columns("departmentid", "callid", "revision");
	}

	public override void Down()
	{
		Execute.Sql("LOCK TABLE hosteddispatchevidencecontrols, hosteddispatchlanguageevidence IN ACCESS EXCLUSIVE MODE;");
		Execute.Sql("""
			DO $$ BEGIN
				IF EXISTS (SELECT 1 FROM hosteddispatchevidencecontrols) OR EXISTS (SELECT 1 FROM hosteddispatchlanguageevidence WHERE recordedonutc IS NOT NULL)
				THEN RAISE EXCEPTION 'Retain hosted dispatch evidence controls when rolling back.'; END IF;
			END $$;
			""");
		Delete.Index("ix_hosteddispatchlanguageevidence_expires").OnTable("hosteddispatchlanguageevidence");
		Delete.Column("expiresonutc").FromTable("hosteddispatchlanguageevidence");
		Delete.Table("hosteddispatchevidencecontrols");
		Delete.Table("hosteddispatchevidenceinteractions");
		Delete.Index("ix_hosteddispatchlanguageevidence_call").OnTable("hosteddispatchlanguageevidence");
		Delete.Index("ix_hosteddispatchlanguageevidence_interaction").OnTable("hosteddispatchlanguageevidence");
		Delete.Column("recordedonutc").FromTable("hosteddispatchlanguageevidence");
		Delete.Column("interactionkey").FromTable("hosteddispatchlanguageevidence");
		Delete.Column("callid").FromTable("hosteddispatchlanguageevidence");
	}
}
