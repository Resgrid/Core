using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(465)]
	public class M0465_IndexPunchCorrections : Migration
	{
		public override void Up() => Execute.Sql("SET QUOTED_IDENTIFIER ON; IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_WorkforceTimePunches_Dept_ReplacesPunchId' AND object_id = OBJECT_ID('dbo.WorkforceTimePunches')) CREATE INDEX IX_WorkforceTimePunches_Dept_ReplacesPunchId ON dbo.WorkforceTimePunches (DepartmentId, ReplacesPunchId) WHERE ReplacesPunchId IS NOT NULL");

		public override void Down() => Execute.Sql("DROP INDEX IF EXISTS IX_WorkforceTimePunches_Dept_ReplacesPunchId ON dbo.WorkforceTimePunches");
	}
}
