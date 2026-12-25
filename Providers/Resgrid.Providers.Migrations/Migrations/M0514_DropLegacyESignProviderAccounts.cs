using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// e-Sign shared team, last step (plan §22.3; owner decision 2026-12-07 "write with self-guard"): drops the legacy per-department
	/// Documenso accounts, ESignProviderAccounts and SignatureRequests.ESignProviderAccountId (M0359, M0438). Departments sign with the
	/// installation's shared team since 2026-12-05; a pin only remains on requests created before that, and only an open request
	/// (Draft 0, Sent 1, PartiallySigned 2) still calls the provider with its pinned token. While any open request carries a pin the
	/// migration changes nothing and prints why: FluentMigrator still records the version, so the drop then needs a later migration (or
	/// a manual re-run) once those requests have closed or expired. The application never writes the pin (IgnoredProperties), reads it
	/// only when the column exists, and the department cleanup skips a table that is gone, so the code works on either side of the drop.
	/// Down restores the empty column and table.
	/// </summary>
	[Migration(514)]
	public class M0514_DropLegacyESignProviderAccounts : Migration
	{
		public override void Up()
		{
			// The column is read through sp_executesql: a statement that names a missing column does not compile, even in a branch that never runs.
			Execute.Sql(@"
IF COL_LENGTH('dbo.SignatureRequests', 'ESignProviderAccountId') IS NOT NULL
BEGIN
	DECLARE @pinned int = 0;
	EXEC sp_executesql N'SELECT @count = COUNT(*) FROM [dbo].[SignatureRequests] WHERE [ESignProviderAccountId] IS NOT NULL AND [Status] IN (0, 1, 2)',
		N'@count int OUTPUT', @count = @pinned OUTPUT;
	IF @pinned > 0
		PRINT 'Legacy e-sign account drop: ' + CAST(@pinned AS nvarchar(12)) + ' open signature request(s) still use a legacy department e-sign account; ESignProviderAccounts and SignatureRequests.ESignProviderAccountId were kept. Re-run the drop after they close.';
	ELSE
	BEGIN
		ALTER TABLE [dbo].[SignatureRequests] DROP COLUMN [ESignProviderAccountId];
		IF OBJECT_ID('dbo.ESignProviderAccounts', 'U') IS NOT NULL DROP TABLE [dbo].[ESignProviderAccounts];
	END
END
ELSE IF OBJECT_ID('dbo.ESignProviderAccounts', 'U') IS NOT NULL
	DROP TABLE [dbo].[ESignProviderAccounts];");
		}

		public override void Down()
		{
			Execute.Sql(@"
IF COL_LENGTH('dbo.SignatureRequests', 'ESignProviderAccountId') IS NULL
	ALTER TABLE [dbo].[SignatureRequests] ADD [ESignProviderAccountId] int NULL;");

			Execute.Sql(@"
IF OBJECT_ID('dbo.ESignProviderAccounts', 'U') IS NULL
CREATE TABLE [dbo].[ESignProviderAccounts] (
	[ESignProviderAccountId] int IDENTITY(1,1) NOT NULL CONSTRAINT [PK_ESignProviderAccounts] PRIMARY KEY,
	[DepartmentId] int NOT NULL,
	[ProviderKind] int NOT NULL,
	[TeamId] nvarchar(128) NULL,
	[ApiTokenEncrypted] nvarchar(2000) NULL,
	[TokenHint] nvarchar(8) NULL,
	[IsActive] bit NOT NULL CONSTRAINT [DF_ESignProviderAccounts_IsActive] DEFAULT 1,
	[CreatedByUserId] nvarchar(128) NULL,
	[CreatedOn] datetime2 NOT NULL,
	[UpdatedByUserId] nvarchar(128) NULL,
	[UpdatedOn] datetime2 NULL
);");
			Execute.Sql("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_ESignProviderAccounts_Department' AND object_id = OBJECT_ID('dbo.ESignProviderAccounts')) " +
				"CREATE UNIQUE INDEX [UX_ESignProviderAccounts_Department] ON [dbo].[ESignProviderAccounts] ([DepartmentId], [ProviderKind]);");
		}
	}
}
