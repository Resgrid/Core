using System;
using System.Data;
using System.Data.Common;
using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations;

// The schema statements and each backfill page commit independently. Up can restart after a partial apply.
[Migration(486, TransactionBehavior.None)]
public sealed class M0486_PersistIntakeSmsRouting : Migration
{
	public override void Up()
	{
		if (!Schema.Table("IntakeConversations").Column("FirstOfferLanguage").Exists())
			Alter.Table("IntakeConversations").AddColumn("FirstOfferLanguage").AsString(16).Nullable();
		if (!Schema.Table("IntakeSmsStopReceipts").Exists())
			Create.Table("IntakeSmsStopReceipts")
				.WithColumn("ReceiptId").AsString(64).PrimaryKey()
				.WithColumn("ThreadIds").AsString(int.MaxValue).NotNullable();

		if (Schema.Table("DispatcherQueueItems").Column("ReporterLanguage").Exists())
			Execute.WithConnection(Backfill);
	}

	private static void Backfill(IDbConnection connection, IDbTransaction transaction)
	{
		using var command = connection.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = """
			DECLARE @Page TABLE (Id nvarchar(36) PRIMARY KEY);
			INSERT INTO @Page (Id)
			SELECT TOP (500) IntakeConversationId FROM IntakeConversations
			WHERE IntakeConversationId > @After ORDER BY IntakeConversationId;

			UPDATE thread SET FirstOfferLanguage = item.ReporterLanguage
			FROM @Page page
			INNER JOIN IntakeConversations thread ON thread.IntakeConversationId = page.Id
			INNER JOIN DispatcherQueueItems item
				ON thread.DepartmentId = item.DepartmentId AND thread.DeskItemId = item.DispatcherQueueItemId
			WHERE thread.ChannelType = 1 AND thread.FirstOfferLanguage IS NULL AND item.ReporterLanguage IS NOT NULL;

			SELECT MAX(Id) FROM @Page;
			""";
		var after = command.CreateParameter();
		after.ParameterName = "@After";
		after.DbType = DbType.String;
		after.Size = 36;
		after.Value = string.Empty;
		command.Parameters.Add(after);
		try
		{
			while (command.ExecuteScalar() is string next)
				after.Value = next;
		}
		catch (DbException error)
		{
			throw new InvalidOperationException("Intake SMS routing backfill failed. Rerun migration 486 to resume the idempotent backfill.", error);
		}
	}

	public override void Down()
	{
		// Downgrade the application first and retain any needed preferences and STOP receipts before dropping their storage.
		Execute.WithConnection((connection, _) =>
		{
			using var transaction = connection.BeginTransaction();
			using var command = connection.CreateCommand();
			command.Transaction = transaction;
			command.CommandText = """
				DROP TABLE IF EXISTS IntakeSmsStopReceipts;
				ALTER TABLE IntakeConversations DROP COLUMN IF EXISTS FirstOfferLanguage;
				""";
			command.ExecuteNonQuery();
			transaction.Commit();
		});
	}
}
