using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Lets a unit status carry its own turnout time in seconds ("In quarters, crew on site" against "In quarters, crew
	/// at home"), used instead of the department's turnout times when run cards and the nearest unit board rank units.
	/// Null, which is every existing row, keeps the department's times.
	/// </summary>
	[Migration(509)]
	public class M0509_AddCustomStateDetailTurnout : Migration
	{
		public override void Up()
		{
			Execute.Sql("IF COL_LENGTH('CustomStateDetails', 'TurnoutSeconds') IS NULL ALTER TABLE [CustomStateDetails] ADD [TurnoutSeconds] int NULL;");
		}

		public override void Down()
		{
			Execute.Sql("IF COL_LENGTH('CustomStateDetails', 'TurnoutSeconds') IS NOT NULL ALTER TABLE [CustomStateDetails] DROP COLUMN [TurnoutSeconds];");
		}
	}
}
