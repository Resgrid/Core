using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Protocols P5 analytics: ProtocolUsageDaily counts protocol reads per department, protocol, version, surface (web, API) and UTC day:
	/// opens, reader-days (each member once a day) and call views (each member once a day). It never names who read. No foreign keys:
	/// department deletion clears it (UnlinkedDepartmentCleanup on both databases). Guarded for safe retry.
	/// </summary>
	[Migration(512)]
	public class M0512_AddProtocolUsageDaily : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF OBJECT_ID('dbo.ProtocolUsageDaily', 'U') IS NULL
CREATE TABLE [dbo].[ProtocolUsageDaily] (
	[ProtocolUsageDailyId] bigint IDENTITY(1,1) NOT NULL CONSTRAINT [PK_ProtocolUsageDaily] PRIMARY KEY,
	[DepartmentId] int NOT NULL,
	[DispatchProtocolId] int NOT NULL,
	[ProtocolVersionId] int NOT NULL CONSTRAINT [DF_ProtocolUsageDaily_ProtocolVersionId] DEFAULT (0),
	[Surface] int NOT NULL CONSTRAINT [DF_ProtocolUsageDaily_Surface] DEFAULT (0),
	[Day] datetime2 NOT NULL,
	[Opens] int NOT NULL CONSTRAINT [DF_ProtocolUsageDaily_Opens] DEFAULT (0),
	[Readers] int NOT NULL CONSTRAINT [DF_ProtocolUsageDaily_Readers] DEFAULT (0),
	[Views] int NOT NULL CONSTRAINT [DF_ProtocolUsageDaily_Views] DEFAULT (0),
	[LastSeenOn] datetime2 NOT NULL
);");
			Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ProtocolUsageDaily_Key' AND object_id = OBJECT_ID('dbo.ProtocolUsageDaily'))
	CREATE UNIQUE NONCLUSTERED INDEX [UX_ProtocolUsageDaily_Key] ON [dbo].[ProtocolUsageDaily] ([DepartmentId], [Day], [DispatchProtocolId], [ProtocolVersionId], [Surface]);");
		}

		public override void Down()
		{
			Execute.Sql("IF OBJECT_ID('dbo.ProtocolUsageDaily', 'U') IS NOT NULL DROP TABLE [dbo].[ProtocolUsageDaily];");
		}
	}
}
