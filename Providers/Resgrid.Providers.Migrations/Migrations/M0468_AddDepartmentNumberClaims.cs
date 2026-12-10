using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(468)]
	public sealed class M0468_AddDepartmentNumberClaims : Migration
	{
		private const string Table = "DepartmentNumberClaims";

		public override void Up()
		{
			Create.Table(Table)
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("Family").AsAnsiString(32).NotNullable()
				.WithColumn("NumberKey").AsAnsiString(64).NotNullable()
				.WithColumn("CanonicalNumber").AsString(int.MaxValue).NotNullable()
				.WithColumn("ReservedOn").AsDateTime2().NotNullable();

			Create.PrimaryKey("PK_DepartmentNumberClaims").OnTable(Table).Columns("DepartmentId", "Family", "NumberKey");
		}

		public override void Down() => Execute.Sql("IF EXISTS (SELECT 1 FROM [DepartmentNumberClaims]) THROW 50001, 'Department numbering claims must be preserved', 1; DROP TABLE [DepartmentNumberClaims];");
	}
}
