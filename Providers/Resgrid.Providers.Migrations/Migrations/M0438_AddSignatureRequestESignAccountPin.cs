using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// e-Sign shared team (plan §22.3 as amended 2026-12-04): SignatureRequests.ESignProviderAccountId pins the platform token an
	/// envelope was created with. NULL = the installation's shared team (ESignConfig.PlatformApiToken); a value = that department's
	/// own ESignProviderAccounts row (an operator-set override). Every envelope created before this migration used its
	/// department's own account, so those rows are backfilled from ESignProviderAccounts. No foreign key (the e-sign tables have
	/// none; UnlinkedDepartmentCleanup removes both). Guarded for safe retry.
	/// </summary>
	[Migration(438)]
	public class M0438_AddSignatureRequestESignAccountPin : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF COL_LENGTH('dbo.SignatureRequests', 'ESignProviderAccountId') IS NULL
	ALTER TABLE [dbo].[SignatureRequests] ADD [ESignProviderAccountId] int NULL;");

			// The backfill only runs while the legacy table exists: M0514 drops it, and a re-run after that (the migration fixtures roll
			// versions back and apply them again) has nothing to copy. sp_executesql keeps the batch compiling when the table is gone.
			Execute.Sql(@"
IF OBJECT_ID('dbo.ESignProviderAccounts', 'U') IS NOT NULL AND COL_LENGTH('dbo.SignatureRequests', 'ESignProviderAccountId') IS NOT NULL
	EXEC sp_executesql N'
UPDATE r SET r.[ESignProviderAccountId] = a.[ESignProviderAccountId]
FROM [dbo].[SignatureRequests] r
INNER JOIN [dbo].[ESignProviderAccounts] a ON a.[DepartmentId] = r.[DepartmentId] AND a.[ProviderKind] = r.[ProviderKind]
WHERE r.[ProviderKind] = 1 AND r.[ProviderEnvelopeId] IS NOT NULL AND r.[ESignProviderAccountId] IS NULL;';");
		}

		public override void Down()
		{
			Execute.Sql(@"
IF COL_LENGTH('dbo.SignatureRequests', 'ESignProviderAccountId') IS NOT NULL
	ALTER TABLE [dbo].[SignatureRequests] DROP COLUMN [ESignProviderAccountId];");
		}
	}
}
