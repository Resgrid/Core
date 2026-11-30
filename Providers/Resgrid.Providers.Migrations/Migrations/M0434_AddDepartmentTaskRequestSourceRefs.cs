using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro tasks, after M0433: DepartmentTasks.RequestSourceRef keeps a create's own spelling of its source when the stored SourceRef
	/// normalizes it (a Records row named by its GroupId is stored by its RowKey), so a resent create is recognized without reading the source
	/// again. DepartmentTasks.RequestId moves to a binary collation (the validated id is ASCII letters, digits, '_' and '-'), so "JobA" and
	/// "joba" stay two requests on a case-insensitive database, as the service and PostgreSQL compare them; the filtered unique index of M0433
	/// is rebuilt around the change. Existing ids cannot collide (the case-insensitive index kept them apart). Existence-guarded for safe retry;
	/// rollback restores the database's default collation and refuses while two ids of one creator differ only in case.
	/// </summary>
	[Migration(434)]
	public class M0434_AddDepartmentTaskRequestSourceRefs : Migration
	{
		/// <summary>The request id's collation: code points, case-sensitive.</summary>
		public const string RequestIdCollation = "Latin1_General_100_BIN2";

		private const string RequestIdColumn = "SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('dbo.DepartmentTasks') AND name = 'RequestId'";
		private const string RequestIdIndex = "SELECT 1 FROM sys.indexes WHERE name = '" + M0433_AddDepartmentTaskRequestIds.IndexName + "' AND object_id = OBJECT_ID('dbo.DepartmentTasks')";
		private const string DropIndex = "IF EXISTS (" + RequestIdIndex + ") DROP INDEX [" + M0433_AddDepartmentTaskRequestIds.IndexName + "] ON [dbo].[DepartmentTasks]; ";
		private const string CreateIndex =
			"IF EXISTS (" + RequestIdColumn + ") AND NOT EXISTS (" + RequestIdIndex + ") " +
			"CREATE UNIQUE INDEX [" + M0433_AddDepartmentTaskRequestIds.IndexName + "] ON [dbo].[DepartmentTasks] ([DepartmentId], [CreatedBy], [RequestId]) WHERE [RequestId] IS NOT NULL;";

		public override void Up()
		{
			// FluentMigrator evaluates Schema.*.Exists() when Up() runs, before the deferred expressions: this reads the state before the migration.
			if (Schema.Table("DepartmentTasks").Exists() && !Schema.Table("DepartmentTasks").Column("RequestSourceRef").Exists())
				Alter.Table("DepartmentTasks").AddColumn("RequestSourceRef").AsString(200).Nullable();

			Execute.Sql(
				"IF EXISTS (" + RequestIdColumn + " AND ISNULL(collation_name, '') <> '" + RequestIdCollation + "') " +
				"BEGIN " + DropIndex +
				"ALTER TABLE [dbo].[DepartmentTasks] ALTER COLUMN [RequestId] nvarchar(64) COLLATE " + RequestIdCollation + " NULL; " +
				"END");
			Execute.Sql(CreateIndex);
		}

		public override void Down()
		{
			// Back to M0433's column (the database's default collation): two ids of one creator that differ only in case would collide in its
			// unique index, so that rollback is refused until one of them is cleared.
			if (Schema.Table("DepartmentTasks").Exists() && Schema.Table("DepartmentTasks").Column("RequestId").Exists())
				Execute.Sql(
					"IF EXISTS (" + RequestIdColumn + " AND ISNULL(collation_name, '') = '" + RequestIdCollation + "') " +
					"AND EXISTS (SELECT 1 FROM [dbo].[DepartmentTasks] WHERE [RequestId] IS NOT NULL " +
					"GROUP BY [DepartmentId], [CreatedBy], [RequestId] COLLATE DATABASE_DEFAULT HAVING COUNT(1) > 1) " +
					"THROW 51000, 'M0434 rollback refused: request ids of one creator differ only in case, which the case-insensitive column of M0433 cannot keep apart. Clear DepartmentTasks.RequestId on one of each pair first.', 1;");
			Execute.Sql(
				"IF EXISTS (" + RequestIdColumn + " AND ISNULL(collation_name, '') = '" + RequestIdCollation + "') " +
				"BEGIN " + DropIndex +
				"ALTER TABLE [dbo].[DepartmentTasks] ALTER COLUMN [RequestId] nvarchar(64) COLLATE DATABASE_DEFAULT NULL; " +
				"END");
			Execute.Sql(CreateIndex);
			if (Schema.Table("DepartmentTasks").Exists() && Schema.Table("DepartmentTasks").Column("RequestSourceRef").Exists())
				Delete.Column("RequestSourceRef").FromTable("DepartmentTasks");
		}
	}
}
