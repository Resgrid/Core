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

			Execute.Sql(@"
UPDATE r SET r.[ESignProviderAccountId] = a.[ESignProviderAccountId]
FROM [dbo].[SignatureRequests] r
INNER JOIN [dbo].[ESignProviderAccounts] a ON a.[DepartmentId] = r.[DepartmentId] AND a.[ProviderKind] = r.[ProviderKind]
WHERE r.[ProviderKind] = 1 AND r.[ProviderEnvelopeId] IS NOT NULL AND r.[ESignProviderAccountId] IS NULL;");
		}

		public override void Down()
		{
			Execute.Sql(@"
IF COL_LENGTH('dbo.SignatureRequests', 'ESignProviderAccountId') IS NOT NULL
	ALTER TABLE [dbo].[SignatureRequests] DROP COLUMN [ESignProviderAccountId];");
		}
	}
}
