using System;
using System.Text.Json.Nodes;
using System.IO;
using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

[Migration(501)]
public sealed class M0501_ReleaseNotes : Migration
{
	public override void Up()
	{
		var needsSeed = !Schema.Table("ReleaseNotes").Exists();
		if (needsSeed)
		{
			Create.Table("ReleaseNotes")
				.WithColumn("Id").AsGuid().PrimaryKey()
				.WithColumn("Product").AsInt32().NotNullable()
				.WithColumn("Variant").AsString(20).NotNullable()
				.WithColumn("VersionKey").AsInt32().NotNullable()
				.WithColumn("Status").AsInt32().NotNullable()
				.WithColumn("Generation").AsInt64().NotNullable()
				.WithColumn("Payload").AsString(int.MaxValue).NotNullable();
			Create.UniqueConstraint("UQ_ReleaseNotes_LineVersion").OnTable("ReleaseNotes").Columns("Product", "Variant", "VersionKey");
			Create.Index("IX_ReleaseNotes_Status").OnTable("ReleaseNotes").OnColumn("Status").Ascending()
				.OnColumn("Product").Ascending().OnColumn("Variant").Ascending().OnColumn("VersionKey").Descending();
		}
		if (!Schema.Table("ReleaseNoteItems").Exists())
		{
			Create.Table("ReleaseNoteItems")
				.WithColumn("ReleaseId").AsGuid().NotNullable().PrimaryKey().ForeignKey("ReleaseNotes", "Id")
				.WithColumn("SortOrder").AsInt32().NotNullable().PrimaryKey()
				.WithColumn("Payload").AsString(int.MaxValue).NotNullable();
		}
		if (!Schema.Table("ReleaseNoteSyncState").Exists())
		{
			Create.Table("ReleaseNoteSyncState")
				.WithColumn("Scope").AsString(20).PrimaryKey()
				.WithColumn("Generation").AsInt64().NotNullable()
				.WithColumn("Source").AsString(100).Nullable()
				.WithColumn("FeedScope").AsString(20).Nullable()
				.WithColumn("Revision").AsInt64().NotNullable().WithDefaultValue(0L)
				.WithColumn("LastCheckedTicks").AsInt64().Nullable()
				.WithColumn("LastImportedTicks").AsInt64().Nullable()
				.WithColumn("LastError").AsString(2000).Nullable();
		}
		if (!Schema.Table("ReleaseNoteFeedEntries").Exists())
		{
			Create.Table("ReleaseNoteFeedEntries")
				.WithColumn("Scope").AsString(20).NotNullable().PrimaryKey()
				.WithColumn("Product").AsInt32().NotNullable().PrimaryKey()
				.WithColumn("Variant").AsString(20).NotNullable().PrimaryKey()
				.WithColumn("VersionKey").AsInt32().NotNullable().PrimaryKey()
				.WithColumn("Revision").AsInt64().NotNullable()
				.WithColumn("Payload").AsString(int.MaxValue).Nullable();
			Create.Index("IX_ReleaseNoteFeedEntries_ScopeRevision").OnTable("ReleaseNoteFeedEntries")
				.OnColumn("Scope").Ascending().OnColumn("Revision").Ascending();
		}
		if (!Schema.Table("ReleaseNoteAuditPending").Exists())
		{
			Create.Table("ReleaseNoteAuditPending")
				.WithColumn("OperationId").AsGuid().PrimaryKey()
				.WithColumn("Generation").AsInt64().NotNullable()
				.WithColumn("Delivered").AsBoolean().NotNullable()
				.WithColumn("Payload").AsString(int.MaxValue).NotNullable();
		}

		if (!Schema.Table("ReleaseBuilds").Exists())
		{
			Create.Table("ReleaseBuilds")
				.WithColumn("Id").AsGuid().PrimaryKey()
				.WithColumn("ReceiptKey").AsString(64).NotNullable().Unique()
				.WithColumn("Producer").AsString(100).NotNullable()
				.WithColumn("Product").AsString(20).NotNullable()
				.WithColumn("Project").AsString(100).NotNullable()
				.WithColumn("CommitHash").AsString(128).NotNullable()
				.WithColumn("ReceivedTicks").AsInt64().NotNullable()
				.WithColumn("PayloadHash").AsString(64).NotNullable()
				.WithColumn("Payload").AsString(int.MaxValue).NotNullable();
			Create.Index("IX_ReleaseBuilds_ProductReceived").OnTable("ReleaseBuilds")
				.OnColumn("Product").Ascending().OnColumn("ReceivedTicks").Descending();
			Create.Index("IX_ReleaseBuilds_Commit").OnTable("ReleaseBuilds")
				.OnColumn("Product").Ascending().OnColumn("Project").Ascending().OnColumn("CommitHash").Ascending();
		}

		if (!Schema.Table("ReleaseNominations").Exists())
		{
			Create.Table("ReleaseNominations")
				.WithColumn("Id").AsGuid().PrimaryKey()
				.WithColumn("ReleaseId").AsGuid().NotNullable()
				.WithColumn("ReleaseGeneration").AsInt64().NotNullable()
				.WithColumn("Revoked").AsBoolean().NotNullable()
				.WithColumn("Payload").AsString(int.MaxValue).NotNullable();
			Create.UniqueConstraint("UQ_ReleaseNomination_Revision").OnTable("ReleaseNominations").Columns("ReleaseId", "ReleaseGeneration");
		}

		if (!Schema.Table("ReleasePublicationRevisions").Exists())
		{
			Create.Table("ReleasePublicationRevisions")
				.WithColumn("ReleaseId").AsGuid().NotNullable().PrimaryKey()
				.WithColumn("Generation").AsInt64().NotNullable().PrimaryKey()
				.WithColumn("Hash").AsString(64).NotNullable()
				.WithColumn("Payload").AsString(int.MaxValue).NotNullable();
		}

		if (!Schema.Table("ReleaseCompositions").Exists())
		{
			Create.Table("ReleaseCompositions")
				.WithColumn("Id").AsGuid().PrimaryKey()
				.WithColumn("Actor").AsString(200).NotNullable()
				.WithColumn("Status").AsInt32().NotNullable()
				.WithColumn("CreatedTicks").AsInt64().NotNullable()
				.WithColumn("LeaseUntil").AsInt64().Nullable()
				.WithColumn("Lease").AsGuid().Nullable()
				.WithColumn("Payload").AsString(int.MaxValue).NotNullable();
			Create.Index("IX_ReleaseCompositions_Status").OnTable("ReleaseCompositions")
				.OnColumn("Status").Ascending().OnColumn("CreatedTicks").Ascending();
		}
		if (!Schema.Table("ReleaseCompositionUsage").Exists())
		{
			Create.Table("ReleaseCompositionUsage")
				.WithColumn("Id").AsGuid().PrimaryKey()
				.WithColumn("JobId").AsGuid().NotNullable().ForeignKey("ReleaseCompositions", "Id")
				.WithColumn("DayTicks").AsInt64().NotNullable()
				.WithColumn("Model").AsString(200).NotNullable()
				.WithColumn("ChargedTokens").AsInt32().NotNullable()
				.WithColumn("InputTokens").AsInt32().Nullable()
				.WithColumn("OutputTokens").AsInt32().Nullable();
			Create.Index("IX_ReleaseCompositionUsage_Day").OnTable("ReleaseCompositionUsage").OnColumn("DayTicks").Ascending();
			Create.Index("IX_ReleaseCompositionUsage_Job").OnTable("ReleaseCompositionUsage").OnColumn("JobId").Ascending();
		}

		if (!needsSeed)
			return;
		using var stream = typeof(M0501_ReleaseNotes).Assembly.GetManifestResourceStream("Resgrid.Migrations.ReleaseNotes20261201.json")
			?? throw new InvalidDataException("Release history seed is missing.");
		var seed = JsonNode.Parse(stream)?.AsObject() ?? throw new InvalidDataException("Release history seed is empty.");
		var id = Guid.Parse(seed["Id"]!.GetValue<string>());
		var items = seed["Items"]!.AsArray();
		seed.Remove("Items");
		Insert.IntoTable("ReleaseNotes").Row(new { Id = id, Product = 0, Variant = "", VersionKey = 20261201, Status = 2, Generation = 1L, Payload = seed.ToJsonString() });
		for (var i = 0; i < items.Count; i++)
			Insert.IntoTable("ReleaseNoteItems").Row(new { ReleaseId = id, SortOrder = i, Payload = items[i]!.ToJsonString() });
		Insert.IntoTable("ReleaseNoteSyncState").Row(new { Scope = "catalog", Generation = 1L });
		seed["Items"] = items.DeepClone();
		Insert.IntoTable("ReleaseNoteFeedEntries").Row(new { Scope = "restricted", Product = 0, Variant = "",
			VersionKey = 20261201, Revision = 1L, Payload = seed.ToJsonString() });
	}

	public override void Down()
	{
		Delete.Table("ReleaseCompositionUsage");
		Delete.Table("ReleaseCompositions");
		Delete.Table("ReleasePublicationRevisions");
		Delete.Table("ReleaseNominations");
		Delete.Table("ReleaseBuilds");
		Delete.Table("ReleaseNoteAuditPending");
		Delete.Table("ReleaseNoteFeedEntries");
		Delete.Table("ReleaseNoteSyncState");
		Delete.Table("ReleaseNoteItems");
		Delete.Table("ReleaseNotes");
	}
}
