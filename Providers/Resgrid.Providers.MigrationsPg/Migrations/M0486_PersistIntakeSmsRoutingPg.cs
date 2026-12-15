using System.Data;
using System.Data.Common;
using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations;

// The schema statements and each backfill page commit independently. Up can restart after a partial apply.
[Migration(486, TransactionBehavior.None)]
public sealed class M0486_PersistIntakeSmsRoutingPg : Migration
{
	public override void Up()
	{
		if (!Schema.Table("intakeconversations").Column("firstofferlanguage").Exists())
			Alter.Table("intakeconversations").AddColumn("firstofferlanguage").AsString(16).Nullable();
		if (!Schema.Table("intakesmsstopreceipts").Exists())
			Create.Table("intakesmsstopreceipts")
				.WithColumn("receiptid").AsString(64).PrimaryKey()
				.WithColumn("threadids").AsCustom("text").NotNullable();

		if (Schema.Table("dispatcherqueueitems").Column("reporterlanguage").Exists())
			Execute.WithConnection(Backfill);
	}

	private static void Backfill(IDbConnection connection, IDbTransaction transaction)
	{
		using var command = connection.CreateCommand();
		command.Transaction = transaction;
		command.CommandText = """
			WITH page AS MATERIALIZED (
				SELECT intakeconversationid FROM intakeconversations WHERE intakeconversationid > @After
				ORDER BY intakeconversationid LIMIT 500
			), updated AS (
				UPDATE intakeconversations thread SET firstofferlanguage = item.reporterlanguage
				FROM page, dispatcherqueueitems item
				WHERE thread.intakeconversationid = page.intakeconversationid
					AND thread.departmentid = item.departmentid AND thread.deskitemid = item.dispatcherqueueitemid
					AND thread.channeltype = 1 AND thread.firstofferlanguage IS NULL AND item.reporterlanguage IS NOT NULL
				RETURNING thread.intakeconversationid
			)
			SELECT MAX(intakeconversationid) FROM page;
			""";
		var after = command.CreateParameter();
		after.ParameterName = "@After";
		after.DbType = DbType.String;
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
				DROP TABLE IF EXISTS intakesmsstopreceipts;
				ALTER TABLE intakeconversations DROP COLUMN IF EXISTS firstofferlanguage;
				""";
			command.ExecuteNonQuery();
			transaction.Commit();
		});
	}
}
