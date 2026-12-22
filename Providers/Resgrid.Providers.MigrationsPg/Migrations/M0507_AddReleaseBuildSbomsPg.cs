using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

/// <summary>The PostgreSQL twin of M0507_AddReleaseBuildSboms.</summary>
[Migration(507)]
public sealed class M0507_AddReleaseBuildSbomsPg : Migration
{
	public override void Up()
	{
		if (!Schema.Table("releasesbomdocuments").Exists())
		{
			Create.Table("releasesbomdocuments")
				.WithColumn("sha256").AsString(64).NotNullable().PrimaryKey()
				.WithColumn("format").AsString(20).NotNullable()
				.WithColumn("specversion").AsString(20).NotNullable()
				.WithColumn("bytes").AsInt64().NotNullable()
				.WithColumn("components").AsInt32().NotNullable()
				.WithColumn("storedticks").AsInt64().NotNullable()
				.WithColumn("content").AsCustom("bytea").NotNullable();
		}

		if (!Schema.Table("releasebuildsboms").Exists())
		{
			Create.Table("releasebuildsboms")
				.WithColumn("id").AsGuid().PrimaryKey()
				.WithColumn("buildid").AsGuid().NotNullable().ForeignKey("fk_releasebuildsboms_releasebuilds", "releasebuilds", "id")
				.WithColumn("subject").AsString(120).NotNullable()
				.WithColumn("variant").AsString(20).NotNullable()
				.WithColumn("platform").AsString(20).NotNullable()
				.WithColumn("architecture").AsString(20).NotNullable()
				.WithColumn("artifactdigest").AsString(71).Nullable()
				.WithColumn("sha256").AsString(64).NotNullable()
					.ForeignKey("fk_releasebuildsboms_releasesbomdocuments", "releasesbomdocuments", "sha256")
				.WithColumn("receivedticks").AsInt64().NotNullable();
			Create.UniqueConstraint("uq_releasebuildsboms_subject").OnTable("releasebuildsboms")
				.Columns("buildid", "subject", "variant", "platform", "architecture");
			Create.Index("ix_releasebuildsboms_sha256").OnTable("releasebuildsboms").OnColumn("sha256").Ascending();
		}
	}

	public override void Down()
	{
		Delete.Table("releasebuildsboms");
		Delete.Table("releasesbomdocuments");
	}
}
