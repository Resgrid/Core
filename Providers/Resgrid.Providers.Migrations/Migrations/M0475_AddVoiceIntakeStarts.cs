using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	[Migration(475)]
	public sealed class M0475_AddVoiceIntakeStarts : Migration
	{
		public override void Up()
		{
			Create.Table("VoiceIntakeStarts")
				.WithColumn("CallKey").AsFixedLengthAnsiString(64).PrimaryKey()
				.WithColumn("DepartmentId").AsInt32().NotNullable()
				.WithColumn("StartedOn").AsDateTime2().NotNullable();

			Create.Index("IX_VoiceIntakeStarts_Department_StartedOn").OnTable("VoiceIntakeStarts")
				.OnColumn("DepartmentId").Ascending().OnColumn("StartedOn").Ascending();

			// Only starts that still have a session can be recovered at the initial migration.
			Execute.Sql("""
				INSERT INTO [VoiceIntakeStarts] ([CallKey], [DepartmentId], [StartedOn])
				SELECT CONVERT(char(64), HASHBYTES('SHA2_256', CONVERT(varchar(64), UPPER([ProviderCallId]))), 2),
					[DepartmentId], [StartedOn]
				FROM [VoiceIntakeSessions];
				""");
		}

		public override void Down()
		{
			Execute.Sql("IF EXISTS (SELECT 1 FROM [VoiceIntakeStarts]) THROW 50001, 'Preserve durable voice intake start counts.', 1;");
			Delete.Table("VoiceIntakeStarts");
		}
	}
}
