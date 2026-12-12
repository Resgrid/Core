using System;
using System.Text.Json.Nodes;
using System.IO;
using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

[Migration(501)]
public sealed class M0501_ReleaseNotesPg : Migration
{
	public override void Up()
	{
		var needsSeed = !Schema.Table("releasenotes").Exists();
		if (needsSeed)
		{
			Create.Table("releasenotes")
				.WithColumn("id").AsGuid().PrimaryKey()
				.WithColumn("product").AsInt32().NotNullable()
				.WithColumn("variant").AsString(20).NotNullable()
				.WithColumn("versionkey").AsInt32().NotNullable()
				.WithColumn("status").AsInt32().NotNullable()
				.WithColumn("generation").AsInt64().NotNullable()
				.WithColumn("payload").AsCustom("text").NotNullable();
			Create.UniqueConstraint("uq_releasenotes_lineversion").OnTable("releasenotes").Columns("product", "variant", "versionkey");
			Create.Index("ix_releasenotes_status").OnTable("releasenotes").OnColumn("status").Ascending()
				.OnColumn("product").Ascending().OnColumn("variant").Ascending().OnColumn("versionkey").Descending();
		}
		if (!Schema.Table("releasenoteitems").Exists())
		{
			Create.Table("releasenoteitems")
				.WithColumn("releaseid").AsGuid().NotNullable().PrimaryKey().ForeignKey("releasenotes", "id")
				.WithColumn("sortorder").AsInt32().NotNullable().PrimaryKey()
				.WithColumn("payload").AsCustom("text").NotNullable();
		}
		if (!Schema.Table("releasenotesyncstate").Exists())
		{
			Create.Table("releasenotesyncstate")
				.WithColumn("scope").AsString(20).PrimaryKey()
				.WithColumn("generation").AsInt64().NotNullable()
				.WithColumn("source").AsString(100).Nullable()
				.WithColumn("feedscope").AsString(20).Nullable()
				.WithColumn("revision").AsInt64().NotNullable().WithDefaultValue(0L)
				.WithColumn("lastcheckedticks").AsInt64().Nullable()
				.WithColumn("lastimportedticks").AsInt64().Nullable()
				.WithColumn("lasterror").AsCustom("text").Nullable();
		}
		if (!Schema.Table("releasenotefeedentries").Exists())
		{
			Create.Table("releasenotefeedentries")
				.WithColumn("scope").AsString(20).NotNullable().PrimaryKey()
				.WithColumn("product").AsInt32().NotNullable().PrimaryKey()
				.WithColumn("variant").AsString(20).NotNullable().PrimaryKey()
				.WithColumn("versionkey").AsInt32().NotNullable().PrimaryKey()
				.WithColumn("revision").AsInt64().NotNullable()
				.WithColumn("payload").AsCustom("text").Nullable();
			Create.Index("ix_releasenotefeedentries_scoperevision").OnTable("releasenotefeedentries")
				.OnColumn("scope").Ascending().OnColumn("revision").Ascending();
		}
		if (!Schema.Table("releasenoteauditpending").Exists())
		{
			Create.Table("releasenoteauditpending")
				.WithColumn("operationid").AsGuid().PrimaryKey()
				.WithColumn("generation").AsInt64().NotNullable()
				.WithColumn("delivered").AsBoolean().NotNullable()
				.WithColumn("payload").AsCustom("text").NotNullable();
		}

		if (!Schema.Table("releasebuilds").Exists())
		{
			Create.Table("releasebuilds")
				.WithColumn("id").AsGuid().PrimaryKey()
				.WithColumn("receiptkey").AsString(64).NotNullable().Unique()
				.WithColumn("producer").AsString(100).NotNullable()
				.WithColumn("product").AsString(20).NotNullable()
				.WithColumn("project").AsString(100).NotNullable()
				.WithColumn("commithash").AsString(128).NotNullable()
				.WithColumn("receivedticks").AsInt64().NotNullable()
				.WithColumn("payloadhash").AsString(64).NotNullable()
				.WithColumn("payload").AsCustom("text").NotNullable();
			Create.Index("ix_releasebuilds_productreceived").OnTable("releasebuilds")
				.OnColumn("product").Ascending().OnColumn("receivedticks").Descending();
			Create.Index("ix_releasebuilds_commit").OnTable("releasebuilds")
				.OnColumn("product").Ascending().OnColumn("project").Ascending().OnColumn("commithash").Ascending();
		}

		if (!Schema.Table("releasenominations").Exists())
		{
			Create.Table("releasenominations")
				.WithColumn("id").AsGuid().PrimaryKey()
				.WithColumn("releaseid").AsGuid().NotNullable()
				.WithColumn("releasegeneration").AsInt64().NotNullable()
				.WithColumn("revoked").AsBoolean().NotNullable()
				.WithColumn("payload").AsCustom("text").NotNullable();
			Create.UniqueConstraint("uq_releasenomination_revision").OnTable("releasenominations").Columns("releaseid", "releasegeneration");
		}

		if (!Schema.Table("releasepublicationrevisions").Exists())
		{
			Create.Table("releasepublicationrevisions")
				.WithColumn("releaseid").AsGuid().NotNullable().PrimaryKey()
				.WithColumn("generation").AsInt64().NotNullable().PrimaryKey()
				.WithColumn("hash").AsString(64).NotNullable()
				.WithColumn("payload").AsCustom("text").NotNullable();
		}

		if (!Schema.Table("releasecompositions").Exists())
		{
			Create.Table("releasecompositions")
				.WithColumn("id").AsGuid().PrimaryKey()
				.WithColumn("actor").AsString(200).NotNullable()
				.WithColumn("status").AsInt32().NotNullable()
				.WithColumn("createdticks").AsInt64().NotNullable()
				.WithColumn("leaseuntil").AsInt64().Nullable()
				.WithColumn("lease").AsGuid().Nullable()
				.WithColumn("payload").AsCustom("text").NotNullable();
			Create.Index("ix_releasecompositions_status").OnTable("releasecompositions")
				.OnColumn("status").Ascending().OnColumn("createdticks").Ascending();
		}
		if (!Schema.Table("releasecompositionusage").Exists())
		{
			Create.Table("releasecompositionusage")
				.WithColumn("id").AsGuid().PrimaryKey()
				.WithColumn("jobid").AsGuid().NotNullable().ForeignKey("releasecompositions", "id")
				.WithColumn("dayticks").AsInt64().NotNullable()
				.WithColumn("model").AsString(200).NotNullable()
				.WithColumn("chargedtokens").AsInt32().NotNullable()
				.WithColumn("inputtokens").AsInt32().Nullable()
				.WithColumn("outputtokens").AsInt32().Nullable();
			Create.Index("ix_releasecompositionusage_day").OnTable("releasecompositionusage").OnColumn("dayticks").Ascending();
			Create.Index("ix_releasecompositionusage_job").OnTable("releasecompositionusage").OnColumn("jobid").Ascending();
		}

		if (!needsSeed)
			return;
		using var stream = typeof(M0501_ReleaseNotesPg).Assembly.GetManifestResourceStream("Resgrid.Migrations.ReleaseNotes20261201.json")
			?? throw new InvalidDataException("Release history seed is missing.");
		var seed = JsonNode.Parse(stream)?.AsObject() ?? throw new InvalidDataException("Release history seed is empty.");
		var id = Guid.Parse(seed["Id"]!.GetValue<string>());
		var items = seed["Items"]!.AsArray();
		seed.Remove("Items");
		Insert.IntoTable("releasenotes").Row(new { id = id, product = 0, variant = "", versionkey = 20261201, status = 2, generation = 1L, payload = seed.ToJsonString() });
		for (var i = 0; i < items.Count; i++)
			Insert.IntoTable("releasenoteitems").Row(new { releaseid = id, sortorder = i, payload = items[i]!.ToJsonString() });
		Insert.IntoTable("releasenotesyncstate").Row(new { scope = "catalog", generation = 1L });
		seed["Items"] = items.DeepClone();
		Insert.IntoTable("releasenotefeedentries").Row(new { scope = "restricted", product = 0, variant = "",
			versionkey = 20261201, revision = 1L, payload = seed.ToJsonString() });
	}

	public override void Down()
	{
		Delete.Table("releasecompositionusage");
		Delete.Table("releasecompositions");
		Delete.Table("releasepublicationrevisions");
		Delete.Table("releasenominations");
		Delete.Table("releasebuilds");
		Delete.Table("releasenoteauditpending");
		Delete.Table("releasenotefeedentries");
		Delete.Table("releasenotesyncstate");
		Delete.Table("releasenoteitems");
		Delete.Table("releasenotes");
	}
}
