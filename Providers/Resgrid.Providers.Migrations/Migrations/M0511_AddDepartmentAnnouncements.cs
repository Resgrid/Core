using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Department announcements: DepartmentAnnouncements (the message, its times and revision), DepartmentAnnouncementAudiences (who it is for,
	/// shared content audience kinds) and DepartmentAnnouncementAcks (key announcement + member + revision, so a replayed acknowledgement is
	/// harmless). No foreign keys; UnlinkedDepartmentCleanup removes the rows. Existence-guarded for safe retry.
	/// </summary>
	[Migration(511)]
	public class M0511_AddDepartmentAnnouncements : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF OBJECT_ID('dbo.DepartmentAnnouncements', 'U') IS NULL
	CREATE TABLE [dbo].[DepartmentAnnouncements] (
		[DepartmentAnnouncementId] int IDENTITY(1, 1) NOT NULL CONSTRAINT [PK_DepartmentAnnouncements] PRIMARY KEY CLUSTERED,
		[DepartmentId] int NOT NULL,
		[Title] nvarchar(150) NOT NULL,
		[Body] nvarchar(4000) NOT NULL,
		[StartsOn] datetime2 NOT NULL,
		[EndsOn] datetime2 NULL,
		[Revision] int NOT NULL CONSTRAINT [DF_DepartmentAnnouncements_Revision] DEFAULT (1),
		[SendPush] bit NOT NULL CONSTRAINT [DF_DepartmentAnnouncements_SendPush] DEFAULT (0),
		[PushedOn] datetime2 NULL,
		[CreatedOn] datetime2 NOT NULL,
		[CreatedByUserId] nvarchar(128) NULL,
		[UpdatedOn] datetime2 NOT NULL,
		[UpdatedByUserId] nvarchar(128) NULL,
		[WithdrawnOn] datetime2 NULL,
		[WithdrawnByUserId] nvarchar(128) NULL
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentAnnouncements_DepartmentId_StartsOn' AND object_id = OBJECT_ID('dbo.DepartmentAnnouncements'))
	CREATE NONCLUSTERED INDEX [IX_DepartmentAnnouncements_DepartmentId_StartsOn] ON [dbo].[DepartmentAnnouncements] ([DepartmentId], [StartsOn]);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentAnnouncements_SendPush' AND object_id = OBJECT_ID('dbo.DepartmentAnnouncements'))
	CREATE NONCLUSTERED INDEX [IX_DepartmentAnnouncements_SendPush] ON [dbo].[DepartmentAnnouncements] ([SendPush], [PushedOn], [StartsOn]);

IF OBJECT_ID('dbo.DepartmentAnnouncementAudiences', 'U') IS NULL
	CREATE TABLE [dbo].[DepartmentAnnouncementAudiences] (
		[DepartmentAnnouncementId] int NOT NULL,
		[Kind] int NOT NULL,
		[RefId] nvarchar(128) NOT NULL,
		[DepartmentId] int NOT NULL,
		CONSTRAINT [PK_DepartmentAnnouncementAudiences] PRIMARY KEY CLUSTERED ([DepartmentAnnouncementId], [Kind], [RefId])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentAnnouncementAudiences_DepartmentId' AND object_id = OBJECT_ID('dbo.DepartmentAnnouncementAudiences'))
	CREATE NONCLUSTERED INDEX [IX_DepartmentAnnouncementAudiences_DepartmentId] ON [dbo].[DepartmentAnnouncementAudiences] ([DepartmentId]);

IF OBJECT_ID('dbo.DepartmentAnnouncementAcks', 'U') IS NULL
	CREATE TABLE [dbo].[DepartmentAnnouncementAcks] (
		[DepartmentAnnouncementId] int NOT NULL,
		[UserId] nvarchar(128) NOT NULL,
		[Revision] int NOT NULL,
		[DepartmentId] int NOT NULL,
		[AcknowledgedOn] datetime2 NOT NULL,
		[ReceivedOn] datetime2 NOT NULL,
		CONSTRAINT [PK_DepartmentAnnouncementAcks] PRIMARY KEY CLUSTERED ([DepartmentAnnouncementId], [UserId], [Revision])
	);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_DepartmentAnnouncementAcks_DepartmentId' AND object_id = OBJECT_ID('dbo.DepartmentAnnouncementAcks'))
	CREATE NONCLUSTERED INDEX [IX_DepartmentAnnouncementAcks_DepartmentId] ON [dbo].[DepartmentAnnouncementAcks] ([DepartmentId]);");
		}

		public override void Down()
		{
			Execute.Sql(@"
IF OBJECT_ID('dbo.DepartmentAnnouncementAcks', 'U') IS NOT NULL DROP TABLE [dbo].[DepartmentAnnouncementAcks];
IF OBJECT_ID('dbo.DepartmentAnnouncementAudiences', 'U') IS NOT NULL DROP TABLE [dbo].[DepartmentAnnouncementAudiences];
IF OBJECT_ID('dbo.DepartmentAnnouncements', 'U') IS NOT NULL DROP TABLE [dbo].[DepartmentAnnouncements];");
		}
	}
}
