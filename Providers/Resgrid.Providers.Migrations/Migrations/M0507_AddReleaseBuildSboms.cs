using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

/// <summary>
/// SBOMs attached to release-note build receipts. ReleaseSbomDocuments holds each distinct document once, addressed by
/// the SHA-256 of the uploaded bytes and stored gzip-compressed. ReleaseBuildSboms binds a document to one build and
/// subject (a receipt artifact, or empty strings for the whole build); a build has at most one SBOM per subject.
/// </summary>
[Migration(507)]
public sealed class M0507_AddReleaseBuildSboms : Migration
{
	public override void Up()
	{
		if (!Schema.Table("ReleaseSbomDocuments").Exists())
		{
			Create.Table("ReleaseSbomDocuments")
				.WithColumn("Sha256").AsString(64).NotNullable().PrimaryKey()
				.WithColumn("Format").AsString(20).NotNullable()
				.WithColumn("SpecVersion").AsString(20).NotNullable()
				.WithColumn("Bytes").AsInt64().NotNullable()
				.WithColumn("Components").AsInt32().NotNullable()
				.WithColumn("StoredTicks").AsInt64().NotNullable()
				.WithColumn("Content").AsBinary(int.MaxValue).NotNullable();
		}

		if (!Schema.Table("ReleaseBuildSboms").Exists())
		{
			Create.Table("ReleaseBuildSboms")
				.WithColumn("Id").AsGuid().PrimaryKey()
				.WithColumn("BuildId").AsGuid().NotNullable().ForeignKey("FK_ReleaseBuildSboms_ReleaseBuilds", "ReleaseBuilds", "Id")
				.WithColumn("Subject").AsString(120).NotNullable()
				.WithColumn("Variant").AsString(20).NotNullable()
				.WithColumn("Platform").AsString(20).NotNullable()
				.WithColumn("Architecture").AsString(20).NotNullable()
				.WithColumn("ArtifactDigest").AsString(71).Nullable()
				.WithColumn("Sha256").AsString(64).NotNullable()
					.ForeignKey("FK_ReleaseBuildSboms_ReleaseSbomDocuments", "ReleaseSbomDocuments", "Sha256")
				.WithColumn("ReceivedTicks").AsInt64().NotNullable();
			Create.UniqueConstraint("UQ_ReleaseBuildSboms_Subject").OnTable("ReleaseBuildSboms")
				.Columns("BuildId", "Subject", "Variant", "Platform", "Architecture");
			Create.Index("IX_ReleaseBuildSboms_Sha256").OnTable("ReleaseBuildSboms").OnColumn("Sha256").Ascending();
		}
	}

	public override void Down()
	{
		Delete.Table("ReleaseBuildSboms");
		Delete.Table("ReleaseSbomDocuments");
	}
}
