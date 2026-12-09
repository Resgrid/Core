using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(465)]
	public class M0465_IndexPunchCorrectionsPg : Migration
	{
		public override void Up() => Execute.Sql("create index if not exists ix_workforcetimepunches_dept_replacespunchid on public.workforcetimepunches (departmentid, replacespunchid) where replacespunchid is not null");

		public override void Down() => Execute.Sql("drop index if exists public.ix_workforcetimepunches_dept_replacespunchid");
	}
}
