using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// §18.2 saved views: SavedListViews keeps a named filter query string of a list page (first: the protocol library) for one member or,
	/// when a manager shares it, the whole department. Generic: ListKey names the list. No foreign keys: department deletion clears it
	/// (UnlinkedDepartmentCleanup on both databases). Guarded for safe retry.
	/// </summary>
	[Migration(513)]
	public class M0513_AddSavedListViews : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF OBJECT_ID('dbo.SavedListViews', 'U') IS NULL
CREATE TABLE [dbo].[SavedListViews] (
	[SavedListViewId] int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_SavedListViews] PRIMARY KEY,
	[DepartmentId] int NOT NULL,
	[UserId] nvarchar(128) NOT NULL,
	[ListKey] nvarchar(64) NOT NULL,
	[Name] nvarchar(100) NOT NULL,
	[QueryString] nvarchar(1000) NOT NULL,
	[IsShared] bit NOT NULL CONSTRAINT [DF_SavedListViews_IsShared] DEFAULT (0),
	[CreatedOn] datetime2 NOT NULL
);");
			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_SavedListViews_Department_List' AND object_id = OBJECT_ID('dbo.SavedListViews'))
	CREATE NONCLUSTERED INDEX [IX_SavedListViews_Department_List] ON [dbo].[SavedListViews] ([DepartmentId], [ListKey]) INCLUDE ([UserId], [IsShared]);");
		}

		public override void Down()
		{
			Execute.Sql("IF OBJECT_ID('dbo.SavedListViews', 'U') IS NOT NULL DROP TABLE [dbo].[SavedListViews];");
		}
	}
}
