using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts SM2 VS7 (live roster): a Department Link share kind per direction for the shift roster. DepartmentShareRoster and
	/// LinkedDepartmentShareRoster let the other side of an accepted link read the sharing side's shift roster (names, groups, open
	/// positions; never contact data). Both default off. Existence-guarded; Down removes exactly what Up added.
	/// </summary>
	[Migration(456)]
	public class M0456_AddDepartmentLinkRosterShare : Migration
	{
		private static readonly string[] Columns = { "DepartmentShareRoster", "LinkedDepartmentShareRoster" };

		public override void Up()
		{
			foreach (var column in Columns)
				Execute.Sql($@"
IF OBJECT_ID('dbo.DepartmentLinks', 'U') IS NOT NULL AND COL_LENGTH('dbo.DepartmentLinks', '{column}') IS NULL
	ALTER TABLE [dbo].[DepartmentLinks] ADD [{column}] bit NOT NULL CONSTRAINT [DF_DepartmentLinks_{column}] DEFAULT (0);");
		}

		public override void Down()
		{
			foreach (var column in Columns)
				Execute.Sql($@"
IF OBJECT_ID('DF_DepartmentLinks_{column}', 'D') IS NOT NULL ALTER TABLE [dbo].[DepartmentLinks] DROP CONSTRAINT [DF_DepartmentLinks_{column}];
IF COL_LENGTH('dbo.DepartmentLinks', '{column}') IS NOT NULL ALTER TABLE [dbo].[DepartmentLinks] DROP COLUMN [{column}];");
		}
	}
}
