using FluentMigrator;

namespace Resgrid.Providers.MigrationsPg.Migrations
{
	[Migration(475)]
	public sealed class M0475_AddVoiceIntakeStartsPg : Migration
	{
		public override void Up()
		{
			Create.Table("voiceintakestarts")
				.WithColumn("callkey").AsFixedLengthAnsiString(64).PrimaryKey()
				.WithColumn("departmentid").AsInt32().NotNullable()
				.WithColumn("startedon").AsDateTime().NotNullable();

			Create.Index("ix_voiceintakestarts_department_startedon").OnTable("voiceintakestarts")
				.OnColumn("departmentid").Ascending().OnColumn("startedon").Ascending();

			Execute.Sql("""
				INSERT INTO voiceintakestarts (callkey, departmentid, startedon)
				SELECT upper(encode(sha256(convert_to(upper(providercallid::text), 'UTF8')), 'hex')),
					departmentid, startedon
				FROM voiceintakesessions;
				""");
		}

		public override void Down()
		{
			Delete.Table("voiceintakestarts");
		}
	}
}
