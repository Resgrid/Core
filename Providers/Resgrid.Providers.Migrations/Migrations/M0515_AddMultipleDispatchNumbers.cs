using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Several private inbound dispatch numbers per department and described intake channels:
	/// - drops UX_DepartmentPhoneNumbers_DepartmentHeld (M0323: one held number per department). How many a department may hold is the
	///   quantity its add-on pays for, enforced by the claim insert (DepartmentPhoneNumbersRepository.TryClaimAsync). A number is still
	///   held by one department only (UX_DepartmentPhoneNumbers_Number), and an address still has one live channel per type
	///   (UX_IntakeChannels_Address).
	/// - adds IntakeChannels.Description.
	/// - adds DedicatedNumberBillingAccounts.CheckoutQuantity (numbers the open checkout sells) and ScheduledQuantity (numbers from the next
	///   billing date after a decrease). Both nullable: rows and writers from before this migration mean one number and no scheduled change.
	/// Down puts the one-number index back only while no department holds several numbers.
	/// </summary>
	[Migration(515)]
	public class M0515_AddMultipleDispatchNumbers : Migration
	{
		public override void Up()
		{
			Execute.Sql(@"
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_DepartmentPhoneNumbers_DepartmentHeld' AND object_id = OBJECT_ID(N'DepartmentPhoneNumbers'))
	DROP INDEX [UX_DepartmentPhoneNumbers_DepartmentHeld] ON [DepartmentPhoneNumbers];");
			Execute.Sql(@"
IF OBJECT_ID(N'IntakeChannels') IS NOT NULL AND COL_LENGTH(N'IntakeChannels', N'Description') IS NULL
	ALTER TABLE [IntakeChannels] ADD [Description] nvarchar(500) NULL;");
			Execute.Sql(@"
IF OBJECT_ID(N'DedicatedNumberBillingAccounts') IS NOT NULL AND COL_LENGTH(N'DedicatedNumberBillingAccounts', N'CheckoutQuantity') IS NULL
	ALTER TABLE [DedicatedNumberBillingAccounts] ADD [CheckoutQuantity] int NULL;");
			Execute.Sql(@"
IF OBJECT_ID(N'DedicatedNumberBillingAccounts') IS NOT NULL AND COL_LENGTH(N'DedicatedNumberBillingAccounts', N'ScheduledQuantity') IS NULL
	ALTER TABLE [DedicatedNumberBillingAccounts] ADD [ScheduledQuantity] int NULL;");
		}

		public override void Down()
		{
			Execute.Sql(@"
IF COL_LENGTH(N'DedicatedNumberBillingAccounts', N'ScheduledQuantity') IS NOT NULL
	ALTER TABLE [DedicatedNumberBillingAccounts] DROP COLUMN [ScheduledQuantity];");
			Execute.Sql(@"
IF COL_LENGTH(N'DedicatedNumberBillingAccounts', N'CheckoutQuantity') IS NOT NULL
	ALTER TABLE [DedicatedNumberBillingAccounts] DROP COLUMN [CheckoutQuantity];");
			Execute.Sql(@"
IF COL_LENGTH(N'IntakeChannels', N'Description') IS NOT NULL
	ALTER TABLE [IntakeChannels] DROP COLUMN [Description];");
			Execute.Sql(@"
IF OBJECT_ID(N'DepartmentPhoneNumbers') IS NOT NULL
	AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_DepartmentPhoneNumbers_DepartmentHeld' AND object_id = OBJECT_ID(N'DepartmentPhoneNumbers'))
	AND NOT EXISTS (SELECT 1 FROM [DepartmentPhoneNumbers] WHERE [Status] IN (1, 2, 3) GROUP BY [DepartmentId] HAVING COUNT(*) > 1)
	CREATE UNIQUE INDEX [UX_DepartmentPhoneNumbers_DepartmentHeld] ON [DepartmentPhoneNumbers] ([DepartmentId]) WHERE [Status] IN (1, 2, 3);");
		}
	}
}
