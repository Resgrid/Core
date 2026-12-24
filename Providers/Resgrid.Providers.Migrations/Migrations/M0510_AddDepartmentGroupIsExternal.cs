using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Marks a group whose units and people belong to another organization (mutual aid), so dispatch and big board
	/// overviews can leave them out while run cards still use them. Groups beneath a flagged group follow it. Default off,
	/// which is every existing group.
	/// </summary>
	[Migration(510)]
	public class M0510_AddDepartmentGroupIsExternal : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF OBJECT_ID('dbo.DepartmentGroups', 'U') IS NOT NULL AND COL_LENGTH('dbo.DepartmentGroups', 'IsExternal') IS NULL
	ALTER TABLE [dbo].[DepartmentGroups] ADD [IsExternal] bit NOT NULL CONSTRAINT [DF_DepartmentGroups_IsExternal] DEFAULT (0);");
		}

		public override void Down()
		{
			Execute.Sql(@"
IF OBJECT_ID('DF_DepartmentGroups_IsExternal', 'D') IS NOT NULL ALTER TABLE [dbo].[DepartmentGroups] DROP CONSTRAINT [DF_DepartmentGroups_IsExternal];
IF COL_LENGTH('dbo.DepartmentGroups', 'IsExternal') IS NOT NULL ALTER TABLE [dbo].[DepartmentGroups] DROP COLUMN [IsExternal];");
		}
	}
}
