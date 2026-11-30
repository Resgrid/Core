using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Workforce Pro tasks: the client's request id of a create (Omni's offline outbox) gets its own column, DepartmentTasks.RequestId, unique
	/// per creator in a department (filtered unique index on DepartmentId, CreatedBy, RequestId). A resent create of any source (manual, call,
	/// violation, Records row, checklist item) finds the task it already stored, and two different request ids still create two tasks for the
	/// same source (the source index of M0428 is not unique and names the source, not the request). Manual tasks used to keep the id in
	/// SourceRef as "req:{id}": those rows move to the new column and their SourceRef is cleared. Existence-guarded for safe retry.
	/// </summary>
	[Migration(433)]
	public class M0433_AddDepartmentTaskRequestIds : Migration
	{
		public const string IndexName = "UX_DepartmentTasks_DepartmentId_CreatedBy_RequestId";

		public override void Up()
		{
			// FluentMigrator evaluates Schema.*.Exists() when Up() runs, before the deferred expressions: this reads the state before the migration.
			if (Schema.Table("DepartmentTasks").Exists() && !Schema.Table("DepartmentTasks").Column("RequestId").Exists())
				Alter.Table("DepartmentTasks").AddColumn("RequestId").AsString(64).Nullable();

			// The ids manual tasks carried in SourceRef (the old lookup kept them unique per creator, so the index below cannot collide).
			Execute.Sql(
				"UPDATE [dbo].[DepartmentTasks] SET [RequestId] = SUBSTRING([SourceRef], 5, 64), [SourceRef] = NULL " +
				"WHERE [SourceKind] = 0 AND [SourceRef] LIKE 'req:%' AND LEN([SourceRef]) > 4 AND [RequestId] IS NULL;");

			Execute.Sql(
				"IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = '" + IndexName + "' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) " +
				"CREATE UNIQUE INDEX [" + IndexName + "] ON [dbo].[DepartmentTasks] ([DepartmentId], [CreatedBy], [RequestId]) WHERE [RequestId] IS NOT NULL;");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = '" + IndexName + "' AND object_id = OBJECT_ID('dbo.DepartmentTasks')) DROP INDEX [" + IndexName + "] ON [dbo].[DepartmentTasks];");
			if (Schema.Table("DepartmentTasks").Exists() && Schema.Table("DepartmentTasks").Column("RequestId").Exists())
			{
				// Manual tasks get their "req:{id}" SourceRef back (the shape the code before this migration looks up).
				Execute.Sql(
					"UPDATE [dbo].[DepartmentTasks] SET [SourceRef] = 'req:' + [RequestId] " +
					"WHERE [SourceKind] = 0 AND [RequestId] IS NOT NULL AND [SourceRef] IS NULL;");
				Delete.Column("RequestId").FromTable("DepartmentTasks");
			}
		}
	}
}
